using Common.DTOs.RequestModels;
using Common.Enums;
using Common.Results;
using Common.Utils;
using Microsoft.EntityFrameworkCore;
using Sayl.Core.Data;
using Sayl.Core.Models;

namespace Sayl.Core.Services
{
    public class DtoRefundPayment
    {
        public string Method { get; }
        public decimal Amount { get; }

        public DtoRefundPayment(string method, decimal amount)
        {
            Method = method;
            Amount = amount;
        }
    }

    public class DtoRefundPlan
    {
        public List<DtoRefundPayment> Payments { get; } = new();
        public decimal BalanceRefund { get; set; }
    }

    public class clsReturnService
    {
        private readonly SaylDbContext _dbContext;
        private readonly clsStoreClockService _storeClock;

        public clsReturnService(SaylDbContext dbContext, clsStoreClockService? storeClock = null)
        {
            _dbContext = dbContext;
            _storeClock = storeClock ?? new clsStoreClockService(dbContext);
        }

        // ─────────────────────────────────────────────────
        // صلاحيات المرتجعات — في الخدمة لا الواجهة (الواجهة تخفي فقط):
        //  • مرتجع البيع: عملية شاشة بيع — هوية الكاشير (شاشة POS تُفتح
        //    بالهوية لا بالبت: راجع AppPermissions) أو صلاحية فواتير البيع
        //    (بت 16) — نفس قاعدة إغلاق الجلسة في clsPosSessionService،
        //    فلا يتغيّر سلوك الكاشير في نقطة البيع.
        //  • مرتجع الشراء: عملية شاشة فواتير الشراء (بت 32) حصرًا.
        // الفحص مستقل عن الجلسة: تمرير SessionId = null لا يتجاوزه إطلاقًا.
        // (يرجع null = مسموح؛ Result فاشل = يُرفض الطلب.)
        // ─────────────────────────────────────────────────
        private async Task<Result<int>?> CheckCustomerReturnPermissionAsync(int userId)
        {
            int actorRole = await clsPermissions.GetUserRoleValueAsync(_dbContext, userId);
            if (actorRole < 0 || (!AppPermissions.IsCashier(actorRole)
                && !AppPermissions.Has(actorRole, AppPermissions.SalesInvoices)))
            {
                await clsAudit.LogRejectedAsync(_dbContext, userId, "ReturnDenied",
                    "مرتجع بيع مرفوض: يتطلب هوية الكاشير أو صلاحية شاشة فواتير البيع.");
                return Result<int>.Fail("إنشاء مرتجع البيع يتطلب هوية الكاشير أو صلاحية شاشة فواتير البيع.");
            }
            return null;
        }

        private async Task<Result<int>?> CheckSupplierReturnPermissionAsync(int userId)
        {
            int actorRole = await clsPermissions.GetUserRoleValueAsync(_dbContext, userId);
            if (actorRole < 0 || !AppPermissions.Has(actorRole, AppPermissions.PurchaseInvoices))
            {
                await clsAudit.LogRejectedAsync(_dbContext, userId, "ReturnDenied",
                    "مرتجع شراء مرفوض: يتطلب صلاحية شاشة فواتير الشراء.");
                return Result<int>.Fail("إنشاء مرتجع الشراء يتطلب صلاحية شاشة فواتير الشراء.");
            }
            return null;
        }

        // ─────────────────────────────────────────────────
        // مرتجع بيع من عميل: إعادة للمخزون + استرداد/تخفيض رصيد
        // ─────────────────────────────────────────────────
        public async Task<Result<int>> CreateCustomerReturnAsync(DtoReturnRequest request)
        {
            if (request.Items == null || !request.Items.Any())
                return Result<int>.Fail("يجب إضافة بنود إلى المرتجع.");

            foreach (var item in request.Items)
            {
                if (item.Quantity <= 0)
                    return Result<int>.Fail("الكمية يجب أن تكون أكبر من صفر.");

                // تقريب مرة واحدة عند المدخل إلى مقياس 3 منازل عشرية (سياسة الكميات العشرية)
                item.Quantity = Math.Round(item.Quantity, 3, MidpointRounding.AwayFromZero);
            }

            var permissionCheck = await CheckCustomerReturnPermissionAsync(request.UserId);
            if (permissionCheck != null)
                return permissionCheck;

            var originalInvoice = await _dbContext.Invoices
                .Include(i => i.InvoiceItems)
                    .ThenInclude(ii => ii.Batch)
                .FirstOrDefaultAsync(i => i.InvoiceId == request.OriginalInvoiceId
                                       && i.Type == enInvoicesType.sale
                                       && i.Status == enInvoicesStatus.completed);

            if (originalInvoice == null)
                return Result<int>.Fail("الفاتورة الأصلية غير موجودة أو ليست فاتورة بيع مكتملة.");

            // لقطة SQL واحدة لكل عملية المرتجع (Task 2) — من ساعة SQL Server:
            // فاتورة المرتجع وبنودها ودفعات الاسترداد وحركات المخزون والتدقيق
            // كلها تشترك في هذه اللحظة الواحدة
            DateTime nowUtc = await _storeClock.GetUtcNowAsync(_dbContext);
            DateOnly today = _storeClock.GetStoreToday(nowUtc);

            // ══ حماية السنة المالية المغلقة ══
            // مرتجع على فاتورة سنة مغلقة كان يعيد للفترة القديمة مخزونًا واستردادًا
            // فيقلب نتائج سنة مؤرشفة بصمت. سياسة التسوية: الاعتراف بالمرتجع في
            // الفترة الحالية عبر قيد محاسبي معتمد — لا إعادة فعل على السجلات القديمة.
            // الطابع التاريخي يُحوَّل بيوم المتجر بتوقيته (لا التاريخ UTC الخام)،
            // واحتياط غياب الطابع يكون لقطة SQL الملتقطة لا ساعة الجهاز (Task 2)
            if (await IsBeforeCurrentFiscalYearAsync(DateOnly.FromDateTime(_storeClock.ToStoreLocal(originalInvoice.CreatedAt ?? nowUtc))))
                return Result<int>.Fail("الفاتورة الأصلية تعود لسنة مالية مغلقة — لا يمكن إنشاء مرتجع مباشر عليها. سجّل تسوية بالفترة الحالية عبر قيد محاسبي معتمد.");

            var alreadyReturned = await GetReturnedQuantitiesAsync(originalInvoice.InvoiceId, enInvoicesType.customer_return);

            // ══ المرحلة 5: وحدة الإرجاع = لقطة السطر الأصلي — لا قراءة من
            // ProductUnits الحالية أبدًا. السعة لكل مفتاح لقطة (المنتج، الاسم،
            // المعامل): المرتجع السابق يُطابق من لقطة سطره المنسوخة، والإرثي
            // (بلا لقطة) سعة مستقلة. لا استعارة عبر الوحدات.
            var unitValidation = await ValidateReturnUnitsPreTransactionAsync(
                originalInvoice, request.Items, enInvoicesType.customer_return);
            if (unitValidation != null)
                return unitValidation;

            // ══ VULN-01: حارس الازدواج داخل الطلب الواحد ══
            // نفس المنتخ مرتين في الطلب (مثال هجومي: {X:5},{X:5} على فاتورة بِيعت 8)
            // كان يجتاز الفحص الفردي (5≤8 و5≤8) فيُرتجَع 10 ويُخزَّن 10 — سرقة نقد
            // ومخزون وهمي. التجميع أولاً يجعل الفحص ضد المجموع لا ضد كل سطر وحده.
            foreach (var g in GroupRequestItems(request.Items))
            {
                var originalItems = originalInvoice.InvoiceItems.Where(ii => ii.ProductId == g.ProductId).ToList();
                if (originalItems.Count == 0)
                    return Result<int>.Fail($"المنتج {g.ProductId} غير موجود في الفاتورة الأصلية.");

                decimal sold = originalItems.Sum(ii => ii.Quantity);
                decimal returnedSoFar = alreadyReturned.GetValueOrDefault(g.ProductId);
                if (g.Quantity > sold - returnedSoFar)
                    return Result<int>.Fail($"الكمية المرتجعة أكبر من الكمية المتبقية للمنتج {g.ProductId} (المتبقي: {sold - returnedSoFar}).");
            }

            // Serializable يمنع إرجاعين متوازيين لنفس الفاتورة من تجاوز الكمية المسموحة
            // (إعادة فحص الكميات المرتجعة داخل المعاملة بعد أن يقفل النطاق الإدراج المتوازي)
            using var transaction = await _dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);

            // قفل Shared لكل منتج أول المعاملة (نمط clsProductBaseUnitLock) — بنود
            // المرتجع وإعادة التوريد لا تُدرج بوحدة أساس قديمة أثناء إعادة تسميتها.
            string? renameLockError = await clsProductBaseUnitLock.AcquireSharedAsync(
                _dbContext, request.Items.Select(i => i.ProductId));
            if (renameLockError != null)
                return Result<int>.Fail(renameLockError);

            try
            {
                // VULN-05: التحقق الجلسي داخل المعاملة — درج الفعل موجود ومفتوح
                // ومملوك للفاعل (أو مدير) قبل أن يُقيد له أي استرداد
                var sessionCheck = await clsPermissions.ValidateDrawerSessionAsync(
                    _dbContext, request.SessionId, request.UserId);
                if (!sessionCheck.IsSuccess)
                    return Result<int>.Fail(sessionCheck.Message);

                // إعادة-فحص داخل المعاملة: طلب إرجاع متوازٍ commit بين الفحص الأول وبداية المعاملة
                // (السعة لكل مفتاح لقطة + حارس الازدواج داخل الطلب — فشل السباق
                // رسالة عربية واضحة وتراجع بلا أثر جانبي)
                await RevalidateReturnCapacityInTransactionAsync(
                    originalInvoice, request.Items, enInvoicesType.customer_return);

                // ══ VULN-03 (الحل ب): الاسترداد النسبي الدقيق ══
                // الفاتورة الأصلية بُنيت: صافي = (إجمالي − خصم) + ضريبة.
                // الاسترداد القديم كان بسعر البند الخام → خصم وضريبة يتسربان:
                // خصم 10%: العميل دفع 90 ويُرد 100 (ربح وهمي 10)؛
                // ضريبة 10%: دفع 110 ويُرد 100 (خسارة ضريبته بصمت).
                //
                // 📖 دقة المعادلة (المطلب: أدق تقريب ممكن):
                //  1) النسبة = الصافي/الإجمالي تُحفظ decimal كاملة — بلا أي
                //     تقريب وسيط (كل تقريب وسيط يضاعف الخطأ عبر البنود).
                //  2) الاسترداد التراكمي يُحسب كسرًا كاملًا ثم يُقرَّب إلى
                //     المنزلتين مرة واحدة أخيرة فقط.
                //  3) حارس القسمة على صفر: فاتورة إجماليها صفر (هدية كاملة)
                //     لا تُقسَّم — الاسترداد صفر لكل بنودها (صافيها صفر).
                //
                // مثال التحقق: إجمالي 100 خصم 10 ضريبة 0 → صافي 90.
                // نسبة = 0.9. إرجاع بند 30×2: استرداد = 60×0.9 = 54.00
                // — يطابق ما دفعه العميل عن هذه الوحدات فعلًا.
                decimal invTotal = originalInvoice.TotalAmount;
                decimal invNet = originalInvoice.NetAmount;
                decimal netRatio = invTotal > 0 ? invNet / invTotal : 0m;

                var returnedByBatch = await GetReturnedQuantitiesByBatchAsync(originalInvoice.InvoiceId, enInvoicesType.customer_return);
                var allocations = AllocateAcrossOriginalLines(originalInvoice.InvoiceItems, GroupRequestItemsByUnit(request.Items), returnedByBatch);
                // حارس الاكتمال: المطلوب لكل مفتاح لقطة موزَّع بالكامل قبل أي كتابة
                // — فشل التوزيع تراجع كامل بلا أثر جانبي
                EnsureAllocationsComplete(GroupRequestItemsByUnit(request.Items), allocations);
                decimal rawRefund = allocations.Sum(a => a.ItemPrice * a.Quantity) * netRatio;
                // تقريب واحد نهائي — لا تقارب متسلسل يتراكم خطؤه
                decimal total = Math.Round(rawRefund, 2, MidpointRounding.AwayFromZero);

                // أثر هذا المرتجع على مستوى الفاتورة الأصلية — للتقرير والتدقيق:
                // الخصم المسترد = نصيب البنود من الخصم (نسبة الخصم × القيمة الخام)
                // الضريبة المستردة = نسبة الضريبة × (الخام المسترد − الخصم المسترد)
                // (نفس ترتيب بناء الفاتورة الأصلية بالضبط — معادلة لا اجتهاد)
                decimal returnedGross = allocations.Sum(a => a.ItemPrice * a.Quantity);
                decimal discountRatio = invTotal > 0
                    ? originalInvoice.DiscountAmount / invTotal
                    : 0m;
                decimal returnedDiscount = Math.Round(returnedGross * discountRatio, 2, MidpointRounding.AwayFromZero);
                decimal afterDiscountPortion = returnedGross - returnedDiscount;
                decimal taxBase = invTotal - originalInvoice.DiscountAmount; // قاعدة الضريبة الأصلية
                decimal taxRatio = taxBase > 0
                    ? originalInvoice.TaxAmount / taxBase
                    : 0m;
                decimal returnedTax = Math.Round(afterDiscountPortion * taxRatio, 2, MidpointRounding.AwayFromZero);

                var returnInvoice = new Invoice
                {
                    Type = enInvoicesType.customer_return,
                    Status = enInvoicesStatus.completed,
                    PaymentStatus = enPaymentStatus.paid,
                    PartyType = originalInvoice.PartyType,
                    PartyId = originalInvoice.PartyId,
                    UserId = request.UserId,
                    // VULN-05: فاتورة المرتجع تنتمي لجلسة الفعل (درج اليوم)
                    SessionId = request.SessionId,
                    OriginalInvoiceId = originalInvoice.InvoiceId,
                    Notes = request.Notes,
                    CreatedAt = nowUtc,
                    TotalAmount = -returnedGross,
                    DiscountAmount = -returnedDiscount,
                    TaxAmount = -returnedTax,
                    NetAmount = -total
                };

                // Upgrade_19: إسناد الرقم التجاري السنوي داخل معاملة المرتجع نفسها
                // قبل الإدراج — فشل الإسناد يفشل المرتجع وتراجع العدّاد معه.
                // سنة العدّاد من يوم المتجر للقطة nowUtc الملتقطة للعملية (CreatedAt
                // نفسها) — لا ساعة العميل ولا افتراض ساكن.
                var invoiceNumber = await clsInvoiceNumberGenerator.NextAsync(
                    _dbContext, _storeClock.GetStoreToday(nowUtc).Year);
                if (!invoiceNumber.IsSuccess)
                    throw new InvalidOperationException(invoiceNumber.Message);
                returnInvoice.InvoiceNumber = invoiceNumber.Data;

                _dbContext.Invoices.Add(returnInvoice);
                await _dbContext.SaveChangesAsync();

                foreach (var g in GroupRequestItems(request.Items))
                {
                    var productAllocations = allocations
                        .Where(a => a.ProductId == g.ProductId)
                        .OrderBy(a => a.LineIndex)
                        .ToList();

                    // صف لكل دفعة أصلية مستلمة في المرتجع — الكمية والتكلفة التاريخية
                    // (وBatchId) تُعاد كما كانت على بند الفاتورة الأصلي بالضبط:
                    // المرتجع يقلب تكلفة الاستهلاك الفعلية لا Product.CostPrice الحالية.
                    foreach (var a in productAllocations)
                    {
                        _dbContext.InvoiceItems.Add(new InvoiceItem
                        {
                            InvoiceId = returnInvoice.InvoiceId,
                            ProductId = g.ProductId,
                            Quantity = a.Quantity,
                            BatchId = a.BatchId,
                            ItemPrice = a.ItemPrice,
                            ItemCost = a.ItemCost,
                            // المرحلة 5: لقطة وحدة الإرجاع منسوخة من السطر الأصلي
                            // (اسم + معامل) — الكمية المُدخلة للمرتجع الكلي لقته
                            // الأصلية والجزئي قسمة على المعامل. لا تُشتق من التكوين.
                            UnitName = a.UnitName,
                            UnitFactorToBase = a.UnitFactorToBase,
                            EnteredQuantity = a.EnteredQuantity
                        });

                        await RestockProductAsync(g.ProductId, a.Quantity, a.BatchId, returnInvoice, nowUtc);
                    }
                }

                await ProcessCustomerRefundAsync(originalInvoice, returnInvoice, total, request.SessionId, nowUtc);

                clsAudit.Log(_dbContext, request.UserId, "CustomerReturn",
                    $"مرتجع بيع على الفاتورة #{originalInvoice.InvoiceId} — القيمة: {total:N2}",
                    nowUtc);

                await _dbContext.SaveChangesAsync();
                await transaction.CommitAsync();
                return Result<int>.Ok(returnInvoice.InvoiceId, "تم إنشاء مرتجع البيع بنجاح.");
            }
            catch (ReturnValidationException rvx)
            {
                await transaction.RollbackAsync();
                return Result<int>.Fail(rvx.Message);
            }
            catch
            {
                await transaction.RollbackAsync();
                return Result<int>.Fail("فشل إنشاء مرتجع البيع.");
            }
        }

        // ─────────────────────────────────────────────────
        // مرتجع شراء لمورد: خصم من المخزون + استرداد/تخفيض رصيد
        // ─────────────────────────────────────────────────
        public async Task<Result<int>> CreateSupplierReturnAsync(DtoReturnRequest request)
        {
            if (request.Items == null || !request.Items.Any())
                return Result<int>.Fail("يجب إضافة بنود إلى المرتجع.");

            foreach (var item in request.Items)
            {
                if (item.Quantity <= 0)
                    return Result<int>.Fail("الكمية يجب أن تكون أكبر من صفر.");

                // تقريب مرة واحدة عند المدخل إلى مقياس 3 منازل عشرية (سياسة الكميات العشرية)
                item.Quantity = Math.Round(item.Quantity, 3, MidpointRounding.AwayFromZero);
            }

            var permissionCheck = await CheckSupplierReturnPermissionAsync(request.UserId);
            if (permissionCheck != null)
                return permissionCheck;

            var originalInvoice = await _dbContext.Invoices
                .Include(i => i.InvoiceItems)
                    .ThenInclude(ii => ii.Batch)
                .FirstOrDefaultAsync(i => i.InvoiceId == request.OriginalInvoiceId
                                       && i.Type == enInvoicesType.purchase
                                       && i.Status == enInvoicesStatus.completed);

            if (originalInvoice == null)
                return Result<int>.Fail("الفاتورة الأصلية غير موجودة أو ليست فاتورة شراء مكتملة.");

            // لقطة SQL واحدة لكل عملية المرتجع (Task 2) — من ساعة SQL Server
            DateTime nowUtc = await _storeClock.GetUtcNowAsync(_dbContext);
            DateOnly today = _storeClock.GetStoreToday(nowUtc);

            // ══ حماية السنة المالية المغلقة ══ (نفس سياسة مرتجع العميل أعلاه)
            if (await IsBeforeCurrentFiscalYearAsync(DateOnly.FromDateTime(_storeClock.ToStoreLocal(originalInvoice.CreatedAt ?? nowUtc))))
                return Result<int>.Fail("فاتورة الشراء الأصلية تعود لسنة مالية مغلقة — لا يمكن إنشاء مرتجع مباشر عليها. سجّل تسوية بالفترة الحالية عبر قيد محاسبي معتمد.");

            var alreadyReturned = await GetReturnedQuantitiesAsync(originalInvoice.InvoiceId, enInvoicesType.supplier_return);

            // ══ المرحلة 5: وحدة الإرجاع = لقطة السطر الأصلي — نفس قاعدة
            // مرتجع العميل أعلاه: السعة لكل مفتاح لقطة، لا استعارة عبر الوحدات.
            var unitValidation = await ValidateReturnUnitsPreTransactionAsync(
                originalInvoice, request.Items, enInvoicesType.supplier_return);
            if (unitValidation != null)
                return unitValidation;

            // VULN-01: حارس الازدواج داخل الطلب — التجميع قبل الفحص (نفس مرتجع العميل)
            foreach (var g in GroupRequestItems(request.Items))
            {
                var originalItems = originalInvoice.InvoiceItems.Where(ii => ii.ProductId == g.ProductId).ToList();
                if (originalItems.Count == 0)
                    return Result<int>.Fail($"المنتج {g.ProductId} غير موجود في الفاتورة الأصلية.");

                decimal sold = originalItems.Sum(ii => ii.Quantity);
                decimal returnedSoFar = alreadyReturned.GetValueOrDefault(g.ProductId);
                if (g.Quantity > sold - returnedSoFar)
                    return Result<int>.Fail($"الكمية المرتجعة أكبر من الكمية المتبقية للمنتج {g.ProductId} (المتبقي: {sold - returnedSoFar}).");
            }

            // Serializable يمنع إرجاعين متوازيين لنفس الفاتورة من تجاوز الكمية المسموحة
            using var transaction = await _dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);

            // قفل Shared لكل منتج أول المعاملة (نمط clsProductBaseUnitLock) — بنود
            // مرتجع المورد وخصم مخزونه لا يُدرجان بوحدة أساس قديمة أثناء إعادة تسميتها.
            string? renameLockError = await clsProductBaseUnitLock.AcquireSharedAsync(
                _dbContext, request.Items.Select(i => i.ProductId));
            if (renameLockError != null)
                return Result<int>.Fail(renameLockError);

            try
            {
                // VULN-05: التحقق الجلسي داخل المعاملة — درج الفعل موجود ومفتوح
                // ومملوك للفاعل (أو مدير) قبل أن يُقيد له أي استرداد
                var sessionCheck = await clsPermissions.ValidateDrawerSessionAsync(
                    _dbContext, request.SessionId, request.UserId);
                if (!sessionCheck.IsSuccess)
                    return Result<int>.Fail(sessionCheck.Message);

                // إعادة-فحص داخل المعاملة بعد قفل النطاق (نفس قاعدة مرتجع العميل)
                await RevalidateReturnCapacityInTransactionAsync(
                    originalInvoice, request.Items, enInvoicesType.supplier_return);

                // ══ VULN-03 (الحل ب): الاسترداد النسبي الدقيق — مرتجع المورد ══
                // فاتورة الشراء الأصلية بُنيت بنفس المعادلة (خصم → ضريبة على الباقي).
                // استرداد المورد القديم كان بالتكلفة الخام — نفس تسرب الخصم/الضريبة
                // لكن معكوسًا: التاجر يسترد من المورد أكثر مما دفع له (خصم) أو
                // أقل (ضريبة شراء) — فساد ميزانية المورد بالطريقتين.
                // المعادلة مطابقة لمرتجع العميل أعلاه (نسبة الصافي/الإجمالي
                // بلا تقريب وسيط، تقريب نهائي واحد) — راجع التعليق الكامل هناك.
                decimal invTotalSup = originalInvoice.TotalAmount;
                decimal invNetSup = originalInvoice.NetAmount;
                decimal netRatioSup = invTotalSup > 0 ? invNetSup / invTotalSup : 0m;

                var returnedByBatchSup = await GetReturnedQuantitiesByBatchAsync(originalInvoice.InvoiceId, enInvoicesType.supplier_return);
                var allocationsSup = AllocateAcrossOriginalLines(originalInvoice.InvoiceItems, GroupRequestItemsByUnit(request.Items), returnedByBatchSup);
                // حارس الاكتمال: المطلوب لكل مفتاح لقطة موزَّع بالكامل قبل أي كتابة
                // — فشل التوزيع تراجع كامل بلا أثر جانبي (نفس مرتجع العميل)
                EnsureAllocationsComplete(GroupRequestItemsByUnit(request.Items), allocationsSup);
                decimal rawRefundSup = allocationsSup.Sum(a => a.ItemPrice * a.Quantity) * netRatioSup;
                decimal total = Math.Round(rawRefundSup, 2, MidpointRounding.AwayFromZero);

                // التفصيل التدقيقي: نصيب البنود من الخصم والضريبة الأصلية
                decimal returnedGrossSup = allocationsSup.Sum(a => a.ItemPrice * a.Quantity);
                decimal discountRatioSup = invTotalSup > 0
                    ? originalInvoice.DiscountAmount / invTotalSup
                    : 0m;
                decimal returnedDiscountSup = Math.Round(returnedGrossSup * discountRatioSup, 2, MidpointRounding.AwayFromZero);
                decimal taxBaseSup = invTotalSup - originalInvoice.DiscountAmount;
                decimal taxRatioSup = taxBaseSup > 0
                    ? originalInvoice.TaxAmount / taxBaseSup
                    : 0m;
                decimal returnedTaxSup = Math.Round((returnedGrossSup - returnedDiscountSup) * taxRatioSup, 2, MidpointRounding.AwayFromZero);

                var returnInvoice = new Invoice
                {
                    Type = enInvoicesType.supplier_return,
                    Status = enInvoicesStatus.completed,
                    PaymentStatus = enPaymentStatus.paid,
                    PartyType = originalInvoice.PartyType,
                    PartyId = originalInvoice.PartyId,
                    UserId = request.UserId,
                    // VULN-05: جلسة الفعل — نقد الاسترداد يعود لدرج من دفعه اليوم
                    SessionId = request.SessionId,
                    OriginalInvoiceId = originalInvoice.InvoiceId,
                    Notes = request.Notes,
                    CreatedAt = nowUtc,
                    TotalAmount = -returnedGrossSup,
                    DiscountAmount = -returnedDiscountSup,
                    TaxAmount = -returnedTaxSup,
                    NetAmount = -total
                };

                // Upgrade_19: إسناد الرقم التجاري السنوي داخل معاملة المرتجع نفسها
                // قبل الإدراج — فشل الإسناد يفشل المرتجع وتراجع العدّاد معه.
                // سنة العدّاد من يوم المتجر للقطة nowUtc الملتقطة للعملية (CreatedAt
                // نفسها) — لا ساعة العميل ولا افتراض ساكن.
                var invoiceNumberSup = await clsInvoiceNumberGenerator.NextAsync(
                    _dbContext, _storeClock.GetStoreToday(nowUtc).Year);
                if (!invoiceNumberSup.IsSuccess)
                    throw new InvalidOperationException(invoiceNumberSup.Message);
                returnInvoice.InvoiceNumber = invoiceNumberSup.Data;

                _dbContext.Invoices.Add(returnInvoice);
                await _dbContext.SaveChangesAsync();

                foreach (var g in GroupRequestItems(request.Items))
                {
                    var productAllocations = allocationsSup
                        .Where(a => a.ProductId == g.ProductId)
                        .OrderBy(a => a.LineIndex)
                        .ToList();

                    // صف لكل دفعة أصلية مستلمة في المرتجع — الكمية وتكلفتها التاريخية
                    // (وBatchId) كما على بند الشراء الأصلي: خصم المخزون والتكلفة
                    // من الدفعة نفسها التي جاءت منها الكمية.
                    foreach (var a in productAllocations)
                    {
                        _dbContext.InvoiceItems.Add(new InvoiceItem
                        {
                            InvoiceId = returnInvoice.InvoiceId,
                            ProductId = g.ProductId,
                            Quantity = a.Quantity,
                            BatchId = a.BatchId,
                            ItemPrice = a.ItemPrice,
                            ItemCost = a.ItemCost,
                            // المرحلة 5: لقطة وحدة الإرجاع منسوخة من سطر الشراء
                            // الأصلي (نفس قاعدة مرتجع العميل أعلاه).
                            UnitName = a.UnitName,
                            UnitFactorToBase = a.UnitFactorToBase,
                            EnteredQuantity = a.EnteredQuantity
                        });

                        await DeductProductStockAsync(g.ProductId, a.Quantity, a.BatchId, returnInvoice, nowUtc);
                    }
                }

                await ProcessSupplierRefundAsync(originalInvoice, returnInvoice, total, request.SessionId, nowUtc);

                await _dbContext.SaveChangesAsync();
                await transaction.CommitAsync();
                return Result<int>.Ok(returnInvoice.InvoiceId, "تم إنشاء مرتجع الشراء بنجاح.");
            }
            catch (ReturnValidationException rvx)
            {
                await transaction.RollbackAsync();
                return Result<int>.Fail(rvx.Message);
            }
            catch
            {
                await transaction.RollbackAsync();
                return Result<int>.Fail("فشل إنشاء مرتجع الشراء.");
            }
        }

        // ═════════════════════════════════════════════════
        // الدوال الخاصة
        // ═════════════════════════════════════════════════

        /// <summary>كميات المرتجع السابقة (لكل منتج) على فاتورة أصلية — للعرض في
        /// شاشة المرتجع: المباع والمرتجع سابقًا والمتبقي. عرض وحسب: الفيصل النهائي
        /// في الصلاحية يبقى حارس CreateCustomerReturnAsync/CreateSupplierReturnAsync
        /// داخل المعاملة، فلا يُعتمد على الواجهة وحدها أبدًا.</summary>
        public async Task<Dictionary<int, decimal>> GetPreviouslyReturnedQuantitiesAsync(
            int originalInvoiceId, enInvoicesType returnType) =>
            await GetReturnedQuantitiesAsync(originalInvoiceId, returnType);

        /// <summary>هل التاريخ يقع قبل بداية السنة المالية الحالية (سنة مغلقة)؟
        /// حماية السجلات التاريخية — نفس سياسة clsFiscalYearService.</summary>
        private async Task<bool> IsBeforeCurrentFiscalYearAsync(DateOnly date)
        {
            var setting = await _dbContext.Settings.FindAsync(clsFiscalYearService.KeyFiscalYearStart);
            if (setting != null && DateOnly.TryParse(setting.SettingValue, out var fiscalYearStart))
                return date < fiscalYearStart;

            var today = await _storeClock.GetStoreTodayAsync(_dbContext); /* اليوم بمعنى المتجر من لقطة SQL (Task 2) */
            return date < new DateOnly(today.Year, 1, 1);
        }

        /// <summary>
        /// VULN-01: تجميع بنود طلب المرتجع حسب المنتخ — المجموع لا السطر.
        /// يُستعمل في كل فحوص الكميات وبناء البنود في المرتجعين معًا،
        /// فلا يمر طلب ببنود مزدوجة حتى لو تكرر المنتخ عشر مرات.
        /// </summary>
        private static IEnumerable<(int ProductId, decimal Quantity)> GroupRequestItems(
            List<DtoReturnItem> items) =>
            items
                .GroupBy(i => i.ProductId)
                .Select(g => (g.Key, g.Sum(i => i.Quantity)));

        /// <summary>
        /// مجموعات الطلب للتوزيع: (المنتج، مفتاح الوحدة) — المفتاح null
        /// لإرجاع وحدة الأساس واسم الوحدة المُقصّ لإرجاع اللقطة. الفاتورة
        /// المختلطة (1 كرتون + 3 حبات) تُجمَّع في مجموعتين؛ الأعداد كلها
        /// بالوحدة الأساس، لكن كل مجموعة تُوزَّع على سطورها المطابقة فقط:
        /// إرجاع الأساس يُسحب من السطور الإرثية بلا لقطة ويُخزَّن بلا لقطة،
        /// وإرجاع اللقطة يُسحب من سطور وحدتها — لا يُختم إرجاع الأساس
        /// بلقطة سطر أخرى ولا العكس.
        /// </summary>
        private static IEnumerable<(int ProductId, string? UnitName, decimal? UnitFactorToBase, decimal Quantity)> GroupRequestItemsByUnit(
            List<DtoReturnItem> items) =>
            items
                .GroupBy(i => (i.ProductId,
                               UnitName: string.IsNullOrWhiteSpace(i.UnitName) ? (string?)null : i.UnitName!.Trim(),
                               UnitFactorToBase: string.IsNullOrWhiteSpace(i.UnitName) ? (decimal?)null : i.UnitFactorToBase))
                .Select(g => (g.Key.ProductId, g.Key.UnitName, g.Key.UnitFactorToBase, g.Sum(i => i.Quantity)));

        /// <summary>فشل تحقق داخل معاملة Serializable: الرسالة عربية واضحة
        /// تصل للمستخدم كما هي، والتراجع كامل بلا أي أثر جانبي.</summary>
        private class ReturnValidationException : Exception
        {
            public ReturnValidationException(string message) : base(message) { }
        }

        /// <summary>
        /// المرحلة 5: وحدة الإرجاع تُتحقق مقابل اللقطة المخزنة على سطر الفاتورة
        /// الأصلي — لا قراءة من ProductUnits الحالية أبدًا (تعديل/تعطيل الوحدة
        /// بعد البيع لا يغيّر ما يُرتجع). السطور الإرثية (بلا لقطة) تُرتجع
        /// بوحدة الأساس فقط؛ والمنتج المباع بلقطة يجب أن يُرتجع بوحدتها نفسها
        /// (اسم مطابق + معامل مطابق ضمن التسامح). تُعيد الكمية بالوحدة الأساس
        /// (التحويل مرة واحدة لكل سطر عند حد الخدمة).
        ///
        /// سعة لقطة الوحدة: مفتاح (المنتج، الاسم، المعامل) — بركة مستقلة لا
        /// استعارة عبرها. السعة = مجموع سطور اللقطة المطابقة ناقص المرتجع
        /// السابق المطابق للقطة نفسها (مفتاح null/null = الإرثي) ناقص ما
        /// أُرجع بنفس المفتاح في هذا الطلب (snapshotUsed). الفاتورة المختلطة:
        /// إرجاع الأساس مقيد بسعة السطور الإرثية وحدها ويُخزَّن بلا لقطة.
        /// </summary>
        /// <summary>حلقة تحقق بنود المرتجع مقابل لقطات السطور الأصلية —
        /// مشتركة بين مرتجع العميل ومرتجع المورد (لا انحراف). تُعيد null عند
        /// النجاح (بعد تحويل الكميات إلى الأساس)، أو فشلاً برسالة عربية واضحة.
        /// التجميع داخل الطلب (snapshotUsed) بمفتاح اللقطة الكامل: الطلب
        /// المختلط (كرتون + أساس + وحدة أخرى) لا يستطيع إنفاق سعة مفتاح
        /// مرتين في الطلب الواحد.</summary>
        private async Task<Result<int>?> ValidateReturnUnitsPreTransactionAsync(
            Invoice originalInvoice, List<DtoReturnItem> items, enInvoicesType returnType)
        {
            var returnedBySnapshot = await GetReturnedQuantitiesBySnapshotAsync(originalInvoice.InvoiceId, returnType);
            var snapshotUsed = new Dictionary<(int ProductId, string? UnitName, decimal? UnitFactorToBase), decimal>();

            foreach (var item in items)
            {
                var unitCheck = ValidateReturnUnitAgainstOriginal(
                    item,
                    originalInvoice.InvoiceItems.Where(ii => ii.ProductId == item.ProductId).ToList(),
                    returnedBySnapshot,
                    snapshotUsed);
                if (!unitCheck.IsSuccess)
                    return Result<int>.Fail(unitCheck.Message);

                item.Quantity = unitCheck.Data;
            }

            return null;
        }

        /// <summary>إعادة-فحص داخل معاملة Serializable: السعة لكل مفتاح لقطة
        /// (المنتج، الاسم، المعامل) تُقاس على بيانات المرتجعات السابقة المُجلب
        /// حديثًا بعد قفل النطاق — مرتجعان متوازيان لا يستطيعان إنفاق نفس
        /// السعة. الحارس الإجمالي لكل منتج يبقى معه. الفشل يرمي
        /// ReturnValidationException برسالة عربية واضحة → تراجع كامل بلا أثر
        /// جانبي، والرسالة تصل للمستخدم كما هي.</summary>
        private async Task RevalidateReturnCapacityInTransactionAsync(
            Invoice originalInvoice, List<DtoReturnItem> items, enInvoicesType returnType)
        {
            var alreadyReturned = await GetReturnedQuantitiesAsync(originalInvoice.InvoiceId, returnType);
            foreach (var g in GroupRequestItems(items))
            {
                var originalItems = originalInvoice.InvoiceItems.Where(ii => ii.ProductId == g.ProductId).ToList();
                decimal sold = originalItems.Sum(ii => ii.Quantity);
                decimal returnedSoFar = alreadyReturned.GetValueOrDefault(g.ProductId);
                if (g.Quantity > sold - returnedSoFar)
                    throw new ReturnValidationException($"الكمية المرتجعة أكبر من الكمية المتبقية للمنتج {g.ProductId} (المتبقي: {sold - returnedSoFar}).");
            }

            var returnedBySnapshot = await GetReturnedQuantitiesBySnapshotAsync(originalInvoice.InvoiceId, returnType);
            var snapshotUsed = new Dictionary<(int ProductId, string? UnitName, decimal? UnitFactorToBase), decimal>();
            foreach (var item in items)
            {
                var unitCheck = ValidateReturnUnitAgainstOriginal(
                    item,
                    originalInvoice.InvoiceItems.Where(ii => ii.ProductId == item.ProductId).ToList(),
                    returnedBySnapshot,
                    snapshotUsed);
                if (!unitCheck.IsSuccess)
                    throw new ReturnValidationException(unitCheck.Message);
            }
        }

        private static Result<decimal> ValidateReturnUnitAgainstOriginal(
            DtoReturnItem item, List<InvoiceItem> originalLines,
            IReadOnlyDictionary<(int ProductId, string? UnitName, decimal? UnitFactorToBase), decimal> returnedBySnapshot,
            Dictionary<(int ProductId, string? UnitName, decimal? UnitFactorToBase), decimal> snapshotUsed)
        {
            bool hasSnapshotLines = originalLines.Any(l => !string.IsNullOrWhiteSpace(l.UnitName));
            bool hasLegacyLines = originalLines.Any(l => string.IsNullOrWhiteSpace(l.UnitName));

            // ── إرجاع بوحدة الأساس: مسموح للفواتير الإرثية وللجزء الإرثي من فاتورة مختلطة ──
            if (string.IsNullOrWhiteSpace(item.UnitName))
            {
                if (!hasLegacyLines && hasSnapshotLines)
                    return Result<decimal>.Fail("هذا المنتج بِيع بوحدة إدخال محددة — يجب الإرجاع بنفس وحدة الفاتورة الأصلية.");

                if (item.EnteredQuantity.HasValue && item.EnteredQuantity.Value <= 0)
                    return Result<decimal>.Fail("الكمية يجب أن تكون أكبر من صفر.");

                decimal legacyBaseQty = Math.Round(item.Quantity, 3, MidpointRounding.AwayFromZero);
                if (legacyBaseQty <= 0)
                    return Result<decimal>.Fail("الكمية يجب أن تكون أكبر من صفر.");

                // فاتورة مختلطة: سعة الأساس = السطور الإرثية فقط — ناقص المرتجع
                // الأساسي السابق (سطور المرتجع بلا لقطة) ناقص المُجمَّع في هذا
                // الطلب على مفتاح الأساس. اللقطات سعة منفصلة لا تُستعار.
                if (hasSnapshotLines)
                {
                    var baseKey = (item.ProductId, (string?)null, (decimal?)null);
                    decimal baseLineSum = originalLines
                        .Where(l => string.IsNullOrWhiteSpace(l.UnitName))
                        .Sum(l => l.Quantity);
                    decimal remainingCapacity = baseLineSum - returnedBySnapshot.GetValueOrDefault(baseKey)
                        - snapshotUsed.GetValueOrDefault(baseKey);
                    if (legacyBaseQty > remainingCapacity + UnitConversion.QuantityTolerance)
                        return Result<decimal>.Fail(
                            $"الكمية المتاحة للإرجاع بوحدة الأساس من هذا المنتج هي {Math.Max(remainingCapacity, 0m):0.###} فقط — لا يمكن إرجاع {legacyBaseQty:0.###}.");

                    snapshotUsed[baseKey] = snapshotUsed.GetValueOrDefault(baseKey) + legacyBaseQty;
                }

                return Result<decimal>.Ok(legacyBaseQty);
            }

            // ── إرجاع بوحدة إدخال: يجب أن يطابق لقطة سطر أصلي (الاسم + المعامل المخزن حرفيًا) ──
            // هوية اللقطة = المعامل المخزن حرفيًا: التسامح ليس له دور هنا أبدًا —
            // لقطتان بنفس الاسم ومعاملين متقريبين (12 و12.000001) بركتان مستقلتان
            // ولا يُدمجان مهما اقترب معاملاهما. الطلب يُحلّ إلى لقطة واحدة بلا لبس:
            //  • المعامل المُرسل يطابق معاملًا مخزنًا واحدًا → تلك اللقطة.
            //  • لا يطابق أي معامل مخزن → رفض (كل معامل بركة سعة مستقلة).
            //  • معامل مفقود (null) ومع أكثر من لقطة بنفس الاسم → رفض اللبس.
            if (!hasSnapshotLines)
                return Result<decimal>.Fail($"الفاتورة الأصلية لهذا المنتج بوحدة الأساس — لا يمكن الإرجاع بوحدة «{item.UnitName}».");

            var nameLines = originalLines
                .Where(l => string.Equals(l.UnitName?.Trim(), item.UnitName!.Trim(), StringComparison.Ordinal))
                .ToList();
            if (nameLines.Count == 0)
                return Result<decimal>.Fail($"وحدة الإرجاع «{item.UnitName}» لا تطابق وحدة الفاتورة الأصلية لهذا المنتج.");

            var storedFactors = nameLines
                .Select(l => l.UnitFactorToBase ?? 1m)
                .Distinct()
                .ToList();

            decimal itemFactor;
            if (!item.UnitFactorToBase.HasValue)
            {
                if (storedFactors.Count > 1)
                    return Result<decimal>.Fail(
                        $"الوحدة «{item.UnitName}» لها أكثر من لقطة معامل على فاتورة الأصلية لهذا المنتج " +
                        $"({string.Join("، ", storedFactors.Select(f => f.ToString("0.######")))}) — يجب إرسال المعامل المخزن حرفيًا لحلّ لقطة الإرجاع دون لبس.");
                itemFactor = storedFactors[0];
            }
            else if (!storedFactors.Contains(item.UnitFactorToBase.Value))
            {
                return Result<decimal>.Fail(
                    $"معامل تحويل الوحدة «{item.UnitName}» لا يطابق أي لقطة مخزنة على فاتورة الأصلية لهذا المنتج " +
                    $"— المعاملات المخزنة: {string.Join("، ", storedFactors.Select(f => f.ToString("0.######")))} — كل معامل بركة سعة مستقلة.");
            }
            else
            {
                itemFactor = item.UnitFactorToBase.Value;
            }

            var matchingLines = nameLines
                .Where(l => (l.UnitFactorToBase ?? 1m) == itemFactor)
                .ToList();

            if (!item.EnteredQuantity.HasValue || item.EnteredQuantity.Value <= 0)
                return Result<decimal>.Fail($"الكمية المُدخلة بوحدة «{item.UnitName}» يجب أن تكون أكبر من صفر.");

            // توحيد لقطة البند على القيم المخزنة عند الحل — التجميع والسعة
            // والتوزيع لاحقًا على مفتاح اللقطة المخزن حصرًا (الاسم المقصّ +
            // المعامل المخزن حرفيًا): ما بعد الحل يرى مفتاحًا كانونيًا واحدًا
            // لا القيم المُرسلة، فمفاتيح التحقق والتوزيع متطابقة بالبناء.
            decimal storedFactor = matchingLines.First().UnitFactorToBase ?? 1m;
            string storedName = matchingLines.First().UnitName!.Trim();

            decimal recomputedBase = Math.Round(
                item.EnteredQuantity.Value * storedFactor, 3, MidpointRounding.AwayFromZero);
            if (Math.Abs(item.Quantity - recomputedBase) >= UnitConversion.QuantityTolerance)
                return Result<decimal>.Fail(
                    $"الكمية بالوحدة الأساس ({item.Quantity:0.###}) لا تطابق الكمية المُدخلة " +
                    $"({item.EnteredQuantity.Value:0.###} × {storedFactor:0.######} = {recomputedBase:0.###}) لوحدة «{item.UnitName}».");

            // ══ سعة لقطة الوحدة: مفتاح (المنتج، الاسم، المعامل) ══
            // السعة = مجموع كميات سطور اللقطة المطابقة ناقص المرتجع السابق
            // المطابق للقطة نفسها (من سطور المرتجع المنسوخة) ناقص ما أُرجع
            // بنفس المفتاح في هذا الطلب. لا استعارة من سعة وحدة أخرى ولا من
            // الأساس — كل مفتاح بركة مستقلة.
            var snapshotKey = (item.ProductId, storedName, (decimal?)storedFactor);
            decimal snapshotCapacity = matchingLines.Sum(l => l.Quantity)
                - returnedBySnapshot.GetValueOrDefault(snapshotKey)
                - snapshotUsed.GetValueOrDefault(snapshotKey);
            if (recomputedBase > snapshotCapacity + UnitConversion.QuantityTolerance)
                return Result<decimal>.Fail(
                    $"الكمية المتاحة للإرجاع بوحدة «{storedName}» من هذا المنتج هي {Math.Max(snapshotCapacity, 0m):0.###} (بالوحدة الأساس) فقط — لا يمكن إرجاع {recomputedBase:0.###}.");

            snapshotUsed[snapshotKey] = snapshotUsed.GetValueOrDefault(snapshotKey) + recomputedBase;

            item.UnitName = storedName;
            item.UnitFactorToBase = storedFactor;
            return Result<decimal>.Ok(recomputedBase);
        }

        /// <summary>
        /// توزيع الكميات المطلوبة على سطور الفاتورة الأصلية بنفس الترتيب القائم
        /// (FEFO: الأقرب انتهاءً ثم الأقدم ثم الأرخص ثم ترتيب السطر).
        ///
        /// تصحيح تسريب الكمية: سعة كل دفعة = مجموع ما بِيع/اشتري منها عبر سطور
        /// الفاتورة الأصلية ناقص المرتجع سابقًا من الدفعة نفسها (returnedByBatch).
        /// كان التوزيع يعامل كمية السطر الأصلية كأنها كاملة صالحة في كل مرة —
        /// مرتجعان جزئيان متتاليان يعيدان إلى الدفعة الأولى أكثر مما بِيع منها
        /// (مخزون وهمي في الدفعة، وحرمان الدفعات الأخرى من حصتها).
        /// الدفعات التي تشاركها سطور متعددة تُجمع سعاتها (السحب عند البيع يقسم
        /// السطر صفًا لكل دفعة، فقد تكرر الدفعة نفسها على أكثر من سطر).
        /// الحارس الإجمالي لكل منتج يبقى مسؤول الرفض النهائي خارج هذه الدالة.
        /// </summary>
        private static List<(int LineIndex, int ProductId, decimal Quantity, decimal ItemPrice, decimal? ItemCost, int? BatchId, string? UnitName, decimal? UnitFactorToBase, decimal? EnteredQuantity)> AllocateAcrossOriginalLines(
            IEnumerable<InvoiceItem> originalItems,
            IEnumerable<(int ProductId, string? UnitName, decimal? UnitFactorToBase, decimal Quantity)> groupedRequestByUnit,
            IReadOnlyDictionary<(int ProductId, int? BatchId, string? UnitName, decimal? UnitFactorToBase), decimal> returnedByBatch)
        {
            var ordered = originalItems
                .Select((ii, index) => (Item: ii, Index: index))
                .OrderBy(x => x.Item.Batch == null
                    ? 0
                    : x.Item.Batch.ExpiryDate.HasValue ? x.Item.Batch.ExpiryDate.Value.DayNumber : int.MaxValue)
                .ThenBy(x => x.Item.Batch == null ? DateTime.MinValue : (x.Item.Batch.CreatedAt ?? DateTime.MinValue))
                .ThenBy(x => x.Item.ItemPrice)
                .ThenBy(x => x.Index)
                .ToList();

            // سعة كل (دفعة × لقطة وحدة) المتبقية للإرجاع: ما بِيع منها عبر
            // سطور الفاتورة على هذه اللقطة ناقص المرتجع سابقًا من الدفعة نفسها
            // بنفس اللقطة. المفتاح يشمل اللقطة — سعة الكرتون لا تُستعار من
            // سعة الأساس على الدفعة نفسها ولا العكس.
            var batchRemaining = ordered
                .GroupBy(x => (x.Item.ProductId, x.Item.BatchId,
                               UnitName: string.IsNullOrWhiteSpace(x.Item.UnitName) ? (string?)null : x.Item.UnitName!.Trim(),
                               UnitFactorToBase: string.IsNullOrWhiteSpace(x.Item.UnitName) ? (decimal?)null : x.Item.UnitFactorToBase))
                .ToDictionary(
                    g => g.Key,
                    g => g.Sum(x => x.Item.Quantity)
                         - returnedByBatch.GetValueOrDefault(g.Key));

            // الطلب مفهرس بمفتاح اللقطة الكامل (المنتج، الاسم، المعامل) —
            // كل مجموعة تستهلك سعة سطور لقعتها وحدها: FEFO داخل سطور المفتاح
            // نفسه، ولا استعارة عبر الوحدات ولا عبر الدفعات الأخرى.
            var request = groupedRequestByUnit.ToDictionary(g => (g.ProductId, g.UnitName, g.UnitFactorToBase), g => g.Quantity);
            var result = new List<(int LineIndex, int ProductId, decimal Quantity, decimal ItemPrice, decimal? ItemCost, int? BatchId, string? UnitName, decimal? UnitFactorToBase, decimal? EnteredQuantity)>();

            foreach (var x in ordered)
            {
                string? lineUnitKey = string.IsNullOrWhiteSpace(x.Item.UnitName) ? null : x.Item.UnitName!.Trim();
                decimal? lineFactor = lineUnitKey == null ? null : x.Item.UnitFactorToBase ?? 1m;
                if (!request.TryGetValue((x.Item.ProductId, lineUnitKey, lineFactor), out decimal remaining) || remaining <= 0)
                    continue;

                var key = (x.Item.ProductId, x.Item.BatchId, lineUnitKey, lineFactor);
                if (!batchRemaining.TryGetValue(key, out decimal lineCapacity) || lineCapacity <= 0)
                    continue;

                decimal take = Math.Min(remaining, lineCapacity);
                if (take <= 0)
                    continue;

                // المرحلة 5: لقطة وحدة الإرجاع من السطر الأصلي (لا من التكوين
                // الحالي). الإرجاع الكلي للسطر يحمل الكمية المُدخلة الأصلية كما
                // هي؛ الجزئي يُشتق قسمةً على معامل اللقطة (5 كجم = 1 كيس).
                string? takeUnitName = x.Item.UnitName;
                decimal? takeUnitFactor = takeUnitName == null ? null : x.Item.UnitFactorToBase ?? 1m;
                decimal? takeEntered = takeUnitName == null
                    ? null
                    : (take >= x.Item.Quantity - 0.0005m && x.Item.EnteredQuantity.HasValue
                        ? x.Item.EnteredQuantity
                        : Math.Round(take / takeUnitFactor!.Value, 3, MidpointRounding.AwayFromZero));

                result.Add((x.Index, x.Item.ProductId, take, x.Item.ItemPrice, x.Item.ItemCost, x.Item.BatchId, takeUnitName, takeUnitFactor, takeEntered));
                request[(x.Item.ProductId, lineUnitKey, lineFactor)] = remaining - take;
                batchRemaining[key] = lineCapacity - take;
            }

            return result;
        }

        /// <summary>
        /// حارس الاكتمال داخل معاملة Serializable: مجموع المُوزَّع على كل مفتاح
        /// لقطة (المنتج، الاسم، المعامل) يجب أن يساوي المطلوب للمفتاح نفسه
        /// مساواة تامة — لا تسامح. الكميات decimal ومُعاد تقريبها عند الحل
        /// (Math.Round) فلا بقايا فائقة حسابية، وأي رصيد غير موزَّع يعني انحراف
        /// مفاتيح بين التحقق والتوزيع أو سعة دفعة ناقصة. الفشل يرمي
        /// ReturnValidationException برسالة عربية تسمّي اللقطة والمقدار الناقص
        /// → تراجع كامل قبل أي كتابة تُثبَّت، بلا أي أثر جانبي.
        /// </summary>
        private static void EnsureAllocationsComplete(
            IEnumerable<(int ProductId, string? UnitName, decimal? UnitFactorToBase, decimal Quantity)> groupedRequestByUnit,
            List<(int LineIndex, int ProductId, decimal Quantity, decimal ItemPrice, decimal? ItemCost, int? BatchId, string? UnitName, decimal? UnitFactorToBase, decimal? EnteredQuantity)> allocations)
        {
            var allocatedByKey = allocations
                .GroupBy(a => (a.ProductId, a.UnitName, a.UnitFactorToBase))
                .ToDictionary(g => g.Key, g => g.Sum(a => a.Quantity));

            foreach (var g in groupedRequestByUnit)
            {
                decimal allocated = allocatedByKey.GetValueOrDefault((g.ProductId, g.UnitName, g.UnitFactorToBase));
                if (allocated != g.Quantity)
                    throw new ReturnValidationException(
                        $"تعذّر توزيع كمية المرتجع كاملةً على سطور الفاتورة الأصلية " +
                        $"(المنتج {g.ProductId}، الوحدة {(g.UnitName == null ? "الأساس" : $"«{g.UnitName}»")}" +
                        $"{(g.UnitFactorToBase.HasValue ? $" بمعامل {g.UnitFactorToBase.Value:0.######}" : "")}) " +
                        $"— المطلوب {g.Quantity:0.###} والموزَّع {allocated:0.###} — أُلغي المرتجع بالكامل.");
            }
        }

        private async Task<Dictionary<int, decimal>> GetReturnedQuantitiesAsync(int originalInvoiceId, enInvoicesType returnType)
        {
            var returnedItems = await _dbContext.InvoiceItems
                .Where(ii => ii.Invoice.OriginalInvoiceId == originalInvoiceId
                          && ii.Invoice.Type == returnType
                          && ii.Invoice.Status == enInvoicesStatus.completed)
                .GroupBy(ii => ii.ProductId)
                .Select(g => new { ProductId = g.Key, Quantity = g.Sum(ii => ii.Quantity) })
                .ToListAsync();

            return returnedItems.ToDictionary(x => x.ProductId, x => x.Quantity);
        }

        /// <summary>
        /// الكميات المرتجعة سابقًا على الفاتورة الأصلية مصنّفة حسب (المنتج، الدفعة).
        /// بند المرتجع يحمل BatchId الدفعة الأصلية كما سُجلت على سطر البيع/الشراء
        /// (السحب عند البيع يقسم السطر صفًا لكل دفعة فعلية) — فالتتبع دقيق
        /// ولا يُخمَّن الدفعة من ProductId وحده. هذا المفتاح يصحح سعة كل
        /// سطر/دفعة في AllocateAcrossOriginalLines: التوزيع لا يعيد إلى دفعة
        /// أكثر مما بِيع منها أصلًا عند تكرار المرتجعات الجزئية.
        /// </summary>
        private async Task<Dictionary<(int ProductId, string? UnitName, decimal? UnitFactorToBase), decimal>> GetReturnedQuantitiesBySnapshotAsync(
            int originalInvoiceId, enInvoicesType returnType)
        {
            var returnedItems = await _dbContext.InvoiceItems
                .Where(ii => ii.Invoice.OriginalInvoiceId == originalInvoiceId
                          && ii.Invoice.Type == returnType
                          && ii.Invoice.Status == enInvoicesStatus.completed)
                .GroupBy(ii => new { ii.ProductId, ii.UnitName, ii.UnitFactorToBase })
                .Select(g => new { g.Key.ProductId, g.Key.UnitName, g.Key.UnitFactorToBase, Quantity = g.Sum(ii => ii.Quantity) })
                .ToListAsync();

            return returnedItems.ToDictionary(
                x => (x.ProductId,
                      string.IsNullOrWhiteSpace(x.UnitName) ? (string?)null : x.UnitName!.Trim(),
                      string.IsNullOrWhiteSpace(x.UnitName) ? (decimal?)null : x.UnitFactorToBase),
                x => x.Quantity);
        }

        /// <summary>
        /// الكميات المرتجعة سابقًا على الفاتورة الأصلية مصنّفة حسب (المنتج، الدفعة،
        /// لقطة الوحدة). بند المرتجع يحمل BatchId الدفعة الأصلية كما سُجلت على سطر
        /// البيع/الشراء (السحب عند البيع يقسم السطر صفًا لكل دفعة فعلية) ولقطة
        /// الوحدة المنسوخة من سطر الأصلي — فالتتبع دقيق ولا يُخمَّن الدفعة من
        /// ProductId وحده. هذا المفتاح يصحح سعة كل (سطر/دفعة × لقطة) في
        /// AllocateAcrossOriginalLines: التوزيع لا يعيد إلى دفعة/لقطة أكثر مما
        /// بِيع منها أصلًا عند تكرار المرتجعات الجزئية.
        /// </summary>
        private async Task<Dictionary<(int ProductId, int? BatchId, string? UnitName, decimal? UnitFactorToBase), decimal>> GetReturnedQuantitiesByBatchAsync(
            int originalInvoiceId, enInvoicesType returnType)
        {
            var returnedItems = await _dbContext.InvoiceItems
                .Where(ii => ii.Invoice.OriginalInvoiceId == originalInvoiceId
                          && ii.Invoice.Type == returnType
                          && ii.Invoice.Status == enInvoicesStatus.completed)
                .GroupBy(ii => new { ii.ProductId, ii.BatchId, ii.UnitName, ii.UnitFactorToBase })
                .Select(g => new { g.Key.ProductId, g.Key.BatchId, g.Key.UnitName, g.Key.UnitFactorToBase, Quantity = g.Sum(ii => ii.Quantity) })
                .ToListAsync();

            return returnedItems.ToDictionary(
                x => (x.ProductId, x.BatchId,
                      string.IsNullOrWhiteSpace(x.UnitName) ? (string?)null : x.UnitName!.Trim(),
                      string.IsNullOrWhiteSpace(x.UnitName) ? (decimal?)null : x.UnitFactorToBase),
                x => x.Quantity);
        }

        private async Task RestockProductAsync(int productId, decimal quantity, int? batchId, Invoice returnInvoice, DateTime nowUtc)
        {
            var product = await _dbContext.Products.FindAsync(productId);
            if (product == null || product.Type != "stock") return;

            var inventory = await _dbContext.Inventories.FindAsync(productId);
            if (inventory == null)
            {
                inventory = new Inventory
                {
                    ProductId = productId,
                    QuantityAvailable = 0,
                    QuantityReserved = 0
                };
                _dbContext.Inventories.Add(inventory);
            }

            // B5 + التوازن: كل زيادة مخزون تمر عبر دفعة تحملها — لا مخزون قابل
            // للبيع بلا مصدر دفعة صالح.
            // اليوم بمعنى المتجر من لقطة SQL الملتقطة للعملية (Task 2) لا التاريخ
            // UTC الخام — وإلا بقيت دفعة منتهية أمس قابلة للبيع حتى 03:00 فجرًا.
            DateOnly today = _storeClock.GetStoreToday(nowUtc);
            Batch? batch = null;

            if (batchId.HasValue)
            {
                var source = await _dbContext.Batches.FindAsync(batchId.Value);
                if (source != null && source.ProductId == productId)
                    batch = source;
            }

            if (batch != null && batch.ExpiryDate.HasValue && batch.ExpiryDate.Value < today)
            {
                // B5: دفعة المصدر منتهية الصلاحية — الكمية تعود إلى دفعتها المنتهية
                // نفسها فتبقى محجوبة عن البيع تلقائيًا (البيع يستبعد المنتهية).
                // كانت تُصنع دفعة جديدة بلا صلاحية فيتحول المرتجع المنتهي إلى
                // مخزون صالح للبيع دون أي فحص — تلف قديم يُباع كأنه جديد.
                batch.BatchQuantity += quantity;
            }
            else if (batch != null)
            {
                batch.BatchQuantity += quantity;
            }
            else
            {
                // بلا دفعة مصدر صالحة (بند قديم بلا BatchId أو دفعة لمنتج آخر):
                // المخزون يعود إلى دفعة مرتجع محجوبة (حجر) — تظل مستثناة من
                // البيع وحساب المتاح حتى يُفحص ويُفرج عنه صراحة (نقل/اعتماد)،
                // فلا يُخلق مخزون قابل للبيع بلا مصدر دفعة.
                batch = new Batch
                {
                    ProductId = productId,
                    // معرّف المرتجع من لقطة SQL الملتقطة (Task 2) — التفرد مضمون
                    // أصلًا بمعرّف الفاتورة ومعرّف المنتج فالتيكس توثيق اللحظة فقط
                    BatchNumber = $"RET-{returnInvoice.InvoiceId}-{productId}-{nowUtc.Ticks}",
                    ExpiryDate = null,
                    BatchQuantity = quantity,
                    IsQuarantined = true,
                    CreatedAt = nowUtc
                };
                _dbContext.Batches.Add(batch);
            }

            _dbContext.StockMovements.Add(new StockMovement
            {
                ProductId = productId,
                Batch = batch,
                MovementType = enStockMovementType.customer_return,
                Quantity = quantity,
                SourceType = "Invoice",
                SourceId = returnInvoice.InvoiceId,
                CreatedAt = nowUtc
            });

            inventory.QuantityAvailable += quantity;
            inventory.UpdatedAt = nowUtc;
        }

        private async Task DeductProductStockAsync(int productId, decimal quantity, int? batchId, Invoice returnInvoice, DateTime nowUtc)
        {
            var product = await _dbContext.Products.FindAsync(productId);
            if (product == null || product.Type != "stock") return;

            var inventory = await _dbContext.Inventories.FindAsync(productId);
            if (inventory == null)
                throw new InvalidOperationException($"لا يوجد سجل مخزون للمنتج {productId}");

            decimal available = (inventory.QuantityAvailable ?? 0) - (inventory.QuantityReserved ?? 0);
            if (available < quantity)
                throw new InvalidOperationException($"المخزون غير كافٍ لمرتجع المورد للمنتج {product.Name}");

            if (batchId.HasValue)
            {
                var batch = await _dbContext.Batches.FindAsync(batchId.Value);
                if (batch != null && batch.ProductId == productId)
                {
                    if (batch.BatchQuantity < quantity)
                        throw new InvalidOperationException($"كمية الدفعة غير كافية لمرتجع المورد للمنتج {product.Name}");

                    batch.BatchQuantity -= quantity;

                    _dbContext.StockMovements.Add(new StockMovement
                    {
                        ProductId = productId,
                        BatchId = batch.BatchId,
                        MovementType = enStockMovementType.supplier_return,
                        Quantity = -quantity,
                        SourceType = "Invoice",
                        SourceId = returnInvoice.InvoiceId,
                        CreatedAt = nowUtc
                    });
                }
                else
                {
                    await DeductAcrossBatchesAsync(productId, quantity, returnInvoice, nowUtc);
                }
            }
            else
            {
                // بند بلا دفعة مصدر: الخصم يمر عبر الدفعات حصرًا (FEFO) — خصم
                // Inventory وحده يترك الدفعات أعلى من المخزون الكلي (مخزون شبح).
                await DeductAcrossBatchesAsync(productId, quantity, returnInvoice, nowUtc);
            }

            inventory.QuantityAvailable -= quantity;
            inventory.UpdatedAt = nowUtc;
        }

        /// <summary>خصم عبر الدفعات FEFO (الأقرب انتهاءً ثم المحجوبة أولًا) —
        /// يضمن أن كل نقصان مخزون يحمل من دفعة فعلية فتبقى معادلة
        /// «مجموع الدفعات = المخزون الكلي» قائمة.</summary>
        private async Task DeductAcrossBatchesAsync(int productId, decimal quantity, Invoice returnInvoice, DateTime nowUtc)
        {
            DateOnly today = _storeClock.GetStoreToday(nowUtc); /* اليوم بمعنى المتجر من لقطة SQL (Task 2) */
            var batches = await _dbContext.Batches
                .Where(b => b.ProductId == productId && b.BatchQuantity > 0)
                .OrderBy(b => b.ExpiryDate.HasValue ? b.ExpiryDate.Value : DateOnly.MaxValue)
                .ThenBy(b => b.IsQuarantined ? 0 : 1)
                .ThenBy(b => b.CreatedAt)
                .ToListAsync();

            decimal remaining = quantity;
            foreach (var b in batches)
            {
                if (remaining <= 0) break;
                decimal take = Math.Min(remaining, b.BatchQuantity);
                b.BatchQuantity -= take;
                remaining -= take;

                _dbContext.StockMovements.Add(new StockMovement
                {
                    ProductId = productId,
                    BatchId = b.BatchId,
                    MovementType = enStockMovementType.supplier_return,
                    Quantity = -take,
                    SourceType = "Invoice",
                    SourceId = returnInvoice.InvoiceId,
                    CreatedAt = nowUtc
                });
            }

            if (remaining > 0)
                throw new InvalidOperationException($"المخزون غير كافٍ لتغطية مرتجع المورد (دفعات المنتج {productId})");
        }

        // VULN-05: refundSessionId = درج الجلسة التي تُخرج نقد الاسترداد —
        // تقرير Z لليوم يرى المرتجع الذي دُفع اليوم، لا يُحمَّل على جلسة مجمدة.
        //
        private async Task ProcessCustomerRefundAsync(Invoice originalInvoice, Invoice returnInvoice, decimal refundTotal, int? refundSessionId, DateTime nowUtc)
        {
            var refundPlan = await BuildRefundPlanAsync(originalInvoice, returnInvoice.InvoiceId, refundTotal);

            // VULN-19: حالة رأس المرتجع تُشتق من النقد المُردَّد فعليًا (Payments) —
            // لا من إجمالي الاسترداد ولا من BalanceRefund (تعديل رصيد ليس دفعًا نقديًا):
            // كامل النقد = paid، جزء نقد وجزء رصيد = partial، رصيد بالكامل = unpaid.
            decimal cashRefunded = refundPlan.Payments.Sum(p => p.Amount);
            returnInvoice.PaymentStatus = cashRefunded <= 0m
                ? enPaymentStatus.unpaid
                : cashRefunded >= refundTotal ? enPaymentStatus.paid : enPaymentStatus.partial;

            foreach (var refund in refundPlan.Payments)
            {
                _dbContext.Payments.Add(new Payment
                {
                    Type = enPaymentType.outcome,
                    InvoiceId = returnInvoice.InvoiceId,
                    PartyType = 'C',
                    PartyId = originalInvoice.PartyId,
                    SessionId = refundSessionId, // VULN-05: درج الفعل
                    Amount = refund.Amount,
                    // PaymentDate = يوم المتجر من لقطة SQL الملتقطة (Task 2) لا
                    // التاريخ UTC الخام — استرداد بعد منتصف الليل المحلي (00:00–03:00)
                    // كان يُختَم بتاريخ الأمس فيختفي من تقرير Z لليوم الفعلي
                    // (clsReportService يصفّي Payments على PaymentDate = يوم المتجر).
                    PaymentDate = _storeClock.GetStoreToday(nowUtc),
                    PaymentMethod = refund.Method,
                    Notes = $"قيد استرداد عن الفاتورة {originalInvoice.InvoiceId}",
                    CreatedAt = nowUtc
                });
            }

            decimal balanceRefund = refundPlan.BalanceRefund;
            if (balanceRefund > 0 && originalInvoice.PartyId.HasValue)
            {
                var customer = await _dbContext.Customers.FindAsync(originalInvoice.PartyId.Value);
                if (customer != null)
                {
                    customer.Balance -= balanceRefund;
                    if (customer.Balance < 0) customer.Balance = 0;
                }
            }
        }

        // VULN-05: نفس توجيه مرتجع العميل — نقد الاسترداد يعود لدرج جلسة الفعل.
        private async Task ProcessSupplierRefundAsync(Invoice originalInvoice, Invoice returnInvoice, decimal refundTotal, int? refundSessionId, DateTime nowUtc)
        {
            var refundPlan = await BuildRefundPlanAsync(originalInvoice, returnInvoice.InvoiceId, refundTotal);

            // VULN-19: نفس اشتقاق مرتجع العميل — الحالة من النقد المُردَّد فعليًا لا من BalanceRefund.
            decimal cashRefunded = refundPlan.Payments.Sum(p => p.Amount);
            returnInvoice.PaymentStatus = cashRefunded <= 0m
                ? enPaymentStatus.unpaid
                : cashRefunded >= refundTotal ? enPaymentStatus.paid : enPaymentStatus.partial;

            foreach (var refund in refundPlan.Payments)
            {
                _dbContext.Payments.Add(new Payment
                {
                    Type = enPaymentType.income,
                    InvoiceId = returnInvoice.InvoiceId,
                    PartyType = 'S',
                    PartyId = originalInvoice.PartyId,
                    SessionId = refundSessionId, // VULN-05: درج الفعل
                    Amount = refund.Amount,
                    // PaymentDate = يوم المتجر من لقطة SQL الملتقطة (Task 2) لا التاريخ UTC الخام.
                    PaymentDate = _storeClock.GetStoreToday(nowUtc),
                    PaymentMethod = refund.Method,
                    Notes = $"قيد استرداد من المورد عن الفاتورة {originalInvoice.InvoiceId}",
                    CreatedAt = nowUtc
                });
            }

            decimal balanceRefund = refundPlan.BalanceRefund;
            if (balanceRefund > 0 && originalInvoice.PartyId.HasValue)
            {
                var supplier = await _dbContext.Suppliers.FindAsync(originalInvoice.PartyId.Value);
                if (supplier != null)
                {
                    supplier.Balance -= balanceRefund;
                    if (supplier.Balance < 0) supplier.Balance = 0;
                }
            }
        }

        // ═════════════════════════════════════════════════
        // خطة الاسترداد: الدَّين أولًا ثم النقد
        // ═════════════════════════════════════════════════
        // مثال المطلب: فاتورة 100 دفع فيها العميل 50 (دين متبقٍ 50)، ثم أرجع بضاعة
        // قيمتها 80. الصحيح: الدين ينخفض 50 (إلى صفر) ويُسترد نقدًا 30.
        // المنطق القديم كان يرد المدفوع النقدي أولًا (50 كاش) ويخفض الدين 30 فقط —
        // فيبقى على العميل دَين 20 عن بضاعة لم يبق منها شيء.
        //
        // الترتيب الجديد الحتمي:
        //  1) مستحق الفاتورة الآن (بتسوية الدفعات المرتبطة والعامة والمرتجعات —
        //     clsPaymentAllocation) ناقص ما خفّضته مرتجعات سابقة من الرصيد
        //     → يُخفَّض أولًا (BalanceRefund).
        //  2) الباقي يُرد نقدًا بطرق الدفع الأصلية، وسقف كل طريقة هو ما دُفع بها
        //     فعلًا (مرتبط + نصيب الدفعات العامة بتخصيصها الزمني) ناقص ما رُدّ
        //     سابقًا بنفس الطريقة — لا استرداد نقدي يتجاوز ما دخل الدرج أبدًا.
        private async Task<DtoRefundPlan> BuildRefundPlanAsync(
            Invoice originalInvoice, int currentReturnInvoiceId, decimal refundTotal)
        {
            char partyType = originalInvoice.PartyType ?? 'C';
            int partyId = originalInvoice.PartyId ?? 0;

            enInvoicesType returnType = originalInvoice.Type == enInvoicesType.purchase
                ? enInvoicesType.supplier_return
                : enInvoicesType.customer_return;

            // 1) مستحق الفاتورة وفق التسوية الحتمية (مرتبط + نصيب الدفعات العامة)
            //    مع استبعاد مرتجع الجلسة الحالية من صافي الالتزام (توزيعه لم يُقرَّر بعد)
            var outstandingRows = await clsPaymentAllocation
                .GetPartyOutstandingAsync(_dbContext, partyType, partyId, currentReturnInvoiceId);
            var row = outstandingRows.FirstOrDefault(r => r.InvoiceId == originalInvoice.InvoiceId);

            // 2) ما خفّضته مرتجعات سابقة من الرصيد على هذه الفاتورة:
            //    مجموع قيم المرتجعات السابقة ناقص ما رُدّ نقدًا عليها — الباقي
            //    بالضرورة هو ما خفّض الرصيد (معادلة هذه الخطة نفسها).
            //    نستثني مرتجع الجلسة الحالية: فاتورته حُفظت داخل المعاملة قبل
            //    استدعاء هذه الدالة، لكن توزيع استردادها لم يُقرَّر بعد.
            decimal priorReturnNet = await _dbContext.Invoices
                .Where(r => r.OriginalInvoiceId == originalInvoice.InvoiceId
                         && r.InvoiceId != currentReturnInvoiceId
                         && r.Type == returnType
                         && r.Status == enInvoicesStatus.completed)
                .SumAsync(r => (decimal?)r.NetAmount) ?? 0m; // سالبة بالتصميم
            decimal priorReturnTotals = -priorReturnNet;

            var priorRefunds = await _dbContext.Payments
                .Where(p => p.InvoiceId != null
                         && p.Invoice!.OriginalInvoiceId == originalInvoice.InvoiceId
                         && p.Invoice.Type == returnType
                         && p.Invoice.Status == enInvoicesStatus.completed
                         && p.InvoiceId != currentReturnInvoiceId)
                .Select(p => new { p.PaymentMethod, p.Amount })
                .ToListAsync();

            var priorByMethod = priorRefunds
                .GroupBy(p => p.PaymentMethod)
                .ToDictionary(g => g.Key, g => g.Sum(p => p.Amount));

            decimal priorCashRefunds = priorRefunds.Sum(p => p.Amount);
            decimal priorBalanceReduction = Math.Max(0m, priorReturnTotals - priorCashRefunds);

            decimal invoiceOutstanding = Math.Max(0m,
                (row?.Outstanding ?? 0m) - priorBalanceReduction);

            // 3) الدَّين أولًا — ثم ما تبقى يُرد نقدًا
            var plan = new DtoRefundPlan();
            decimal balanceRefund = Math.Min(refundTotal, invoiceOutstanding);
            plan.BalanceRefund = Math.Round(balanceRefund, 2, MidpointRounding.AwayFromZero);
            decimal remaining = refundTotal - balanceRefund;

            if (remaining <= 0m)
                return plan;

            // 4) سقوف النقد لكل طريقة
            var originalPayments = await _dbContext.Payments
                .Where(p => p.InvoiceId == originalInvoice.InvoiceId)
                .Select(p => new { p.PaymentMethod, p.Amount })
                .ToListAsync();

            var linkedByMethod = originalPayments
                .GroupBy(p => p.PaymentMethod)
                .ToDictionary(g => g.Key, g => g.Sum(p => p.Amount));

            // نصيب الفاتورة من الدفعات العامة يُنسَب لطرقها بترتيبها الزمني
            decimal allocatedGeneral = row?.AllocatedGeneral ?? 0m;
            var generalAvailByMethod = new Dictionary<string, decimal>();
            if (allocatedGeneral > 0m)
            {
                var generalRows = await _dbContext.Payments
                    .Where(p => p.InvoiceId == null
                             && p.PartyType == partyType && p.PartyId == partyId
                             && p.Type == (partyType == 'S'
                                 ? enPaymentType.outcome : enPaymentType.income))
                    .OrderBy(p => p.CreatedAt).ThenBy(p => p.PaymentId)
                    .Select(p => new { p.PaymentMethod, p.Amount })
                    .ToListAsync();

                decimal pool = allocatedGeneral;
                foreach (var g in generalRows)
                {
                    if (pool <= 0m) break;
                    decimal take = Math.Min(g.Amount, pool);
                    generalAvailByMethod[g.PaymentMethod] =
                        generalAvailByMethod.GetValueOrDefault(g.PaymentMethod) + take;
                    pool -= take;
                }
            }

            foreach (var method in linkedByMethod.Keys.Union(generalAvailByMethod.Keys)
                         .OrderBy(m => m == "cash" ? 0 : 1))
            {
                if (remaining <= 0m)
                    break;

                decimal linkedAvail = Math.Max(0m,
                    (linkedByMethod.TryGetValue(method, out decimal paid) ? paid : 0m)
                    - (priorByMethod.TryGetValue(method, out decimal refunded) ? refunded : 0m));
                decimal available = linkedAvail + generalAvailByMethod.GetValueOrDefault(method);
                if (available <= 0m)
                    continue;

                decimal amount = Math.Min(remaining, available);
                plan.Payments.Add(new DtoRefundPayment(method, Math.Round(amount, 2, MidpointRounding.AwayFromZero)));
                remaining -= amount;
            }

            // حارس نظري: ما تعذّر توزيعه نقدًا (لا طرق متاحة) يُخفِّض الدين هو الآخر —
            // لا يُفقد مبلغ مستحق للطرف ولا يُرد من عدم (الاسترداد لا يتجاوز المدفوع).
            if (remaining > 0m)
                plan.BalanceRefund = Math.Round(plan.BalanceRefund + remaining, 2, MidpointRounding.AwayFromZero);

            return plan;
        }
    }
}
