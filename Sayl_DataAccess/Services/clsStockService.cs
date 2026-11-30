using Common.DTOs.RequestModels;
using Common.Enums;
using Common.Results;
using Common.Utils;
using Microsoft.EntityFrameworkCore;
using Sayl.Core.Data;
using Sayl.Core.Models;

namespace Sayl.Core.Services
{
    public class clsStockService
    {
        private readonly SaylDbContext _dbContext;
        private readonly clsStoreClockService _storeClock;

        public clsStockService(SaylDbContext dbContext, clsStoreClockService? storeClock = null)
        {
            _dbContext = dbContext;
            // ساعة المتجر (Task 2): مُمرَّرة عبر DI أو نسخة على السياق نفسه في
            // التركيب اليدوي/الاختبارات — اللحظة دائمًا من SQL Server لا ساعة الجهاز.
            _storeClock = storeClock ?? new clsStoreClockService(dbContext);
        }

        private async Task<int> GetUserRoleValueAsync(int userId)
        {
            if (userId <= 0)
                return -1;

            return await _dbContext.Users
                .Where(u => u.UserId == userId && u.IsActive && u.Role.IsActive)
                .Select(u => (int?)u.Role.RoleValue)
                .FirstOrDefaultAsync() ?? -1;
        }

        // ─────────────────────────────────────────────────
        // استلام مخزون: إنشاء/زيادة دفعة وتحديث المخزون
        // ─────────────────────────────────────────────────
        public async Task<Result> ReceiveStockAsync(DtoStockReceiveRequest request, int actorUserId = 0)
        {
            int actorRole = await GetUserRoleValueAsync(actorUserId);
            if (actorRole < 0 || !AppPermissions.Has(actorRole, AppPermissions.Inventory))
            {
                await clsAudit.LogRejectedAsync(_dbContext, actorUserId, "StockReceiveDenied",
                    "استلام مخزون مرفوض: يتطلب صلاحية شاشة المخزون.");
                return Result.Fail("استلام المخزون يتطلب صلاحية شاشة المخزون.");
            }

            if (request.Quantity <= 0)
                return Result.Fail("الكمية يجب أن تكون أكبر من صفر.");

            // تقريب مرة واحدة عند المدخل إلى مقياس 3 منازل عشرية (سياسة الكميات العشرية)
            request.Quantity = Math.Round(request.Quantity, 3, MidpointRounding.AwayFromZero);

            if (request.UnitCost is < 0)
                return Result.Fail("سعر التكلفة يجب أن يكون صفرا أو أكثر.");

            if (string.IsNullOrWhiteSpace(request.BatchNumber))
                return Result.Fail("رقم الدفعة مطلوب.");

            // سباق إعادة تسمية وحدة الأساس: التحويل/التحقق الحاسم لا يُقرأ هنا
            // (قبل المعاملة) — كله يعاد داخل المعاملة بعد قفل Shared أدناه،
            // فلا تُفسَّر الكمية/التكلفة بتكوين قديم التزمت التسمية بين
            // القراءة والقفل (انظر داخل المعاملة).

            var product = await _dbContext.Products.FindAsync(request.ProductId);
            if (product == null)
                return Result.Fail("المنتج غير موجود.");

            if (product.Type != "stock")
                return Result.Fail("لا يمكن استلام مخزون لمنتج غير مخزني.");

            using var transaction = await _dbContext.Database.BeginTransactionAsync();

            // قفل Shared أول المعاملة (نمط clsProductBaseUnitLock) — الدفعة والحركة
            // والمخزون لا تُدرج بوحدة أساس قديمة أثناء إعادة تسميتها.
            string? renameLockError = await clsProductBaseUnitLock.AcquireSharedAsync(
                _dbContext, new[] { request.ProductId });
            if (renameLockError != null)
                return Result.Fail(renameLockError);

            // المرحلة 5 + سباق إعادة تسمية وحدة الأساس: التحويل الحاسم (الكمية
            // بالأساس + تكلفة وحدة الإدخال → تكلفة الأساس) يعاد الآن — داخل
            // المعاملة وبعد قفل Shared (كان يُقرأ قبل المعاملة فتلتقط تسمية
            // التزمت بينها وبين القفل الكميات/التكاليف بتكوين قديم). ولقطة
            // وحدة الأساس تُتحقق داخل القفل: اختلاف الاسم = طلب قديم يُرفض
            // بلا أي أثر جانبي (لا دفعة ولا مخزون ولا حركة).
            var baseUnitCheck = await UnitConversion.ValidateBaseUnitSnapshotAsync(
                _dbContext, request.ProductId, request.BaseUnitName);
            if (!baseUnitCheck.IsSuccess)
                return Result.Fail(baseUnitCheck.Message);

            var receiveConversion = await UnitConversion.ValidateAndConvertAsync(
                _dbContext, request.ProductId,
                request.EnteredQuantity, request.UnitName, request.UnitFactorToBase,
                request.Quantity);
            if (!receiveConversion.IsSuccess)
                return Result.Fail(receiveConversion.Message);

            request.Quantity = receiveConversion.Data!.BaseQuantity;
            if (receiveConversion.Data!.Snapshot != null && request.UnitCost.HasValue)
                request.UnitCost = UnitConversion.ConvertCostToBase(
                    request.UnitCost.Value, receiveConversion.Data!.Snapshot.UnitFactorToBase);

            try
            {
                // لقطة SQL واحدة للعملية كلها (Task 2): الدفعة والمخزون والحركة
                // لحظة واحدة من ساعة SQL Server على معاملة العملية.
                DateTime nowUtc = await _storeClock.GetUtcNowAsync(_dbContext);

                var batch = await _dbContext.Batches
                    .FirstOrDefaultAsync(b => b.ProductId == request.ProductId && b.BatchNumber == request.BatchNumber);

                if (batch == null)
                {
                    batch = new Batch
                    {
                        ProductId = request.ProductId,
                        BatchNumber = request.BatchNumber.Trim(),
                        ExpiryDate = request.ExpiryDate,
                        BatchQuantity = request.Quantity,
                        UnitCost = request.UnitCost, // تكلفة الاقتناء التاريخية إن وُجدت
                        CreatedAt = nowUtc
                    };
                    _dbContext.Batches.Add(batch);
                    // فهرس UQ_Batches_Product_Batch يمنع التكرار المتوازي — نلتقطه ونزيد الدفعة الموجودة
                    try
                    {
                        await _dbContext.SaveChangesAsync();
                    }
                    catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex, "UQ_Batches_Product_Batch"))
                    {
                        _dbContext.ChangeTracker.Clear();
                        batch = await _dbContext.Batches
                            .FirstAsync(b => b.ProductId == request.ProductId && b.BatchNumber == request.BatchNumber.Trim());
                        // دفعة أنشأها طلب متوازٍ: لا دمج بصلاحية مختلفة (نفس قاعدة الدمج أعلاه)
                        if (request.ExpiryDate.HasValue && request.ExpiryDate.Value != batch.ExpiryDate)
                        {
                            await transaction.RollbackAsync();
                            string existingStr = batch.ExpiryDate.HasValue
                                ? batch.ExpiryDate.Value.ToString("yyyy-MM-dd")
                                : "(بدون)";
                            string newStr = request.ExpiryDate.Value.ToString("yyyy-MM-dd");
                            return Result.Fail(
                                $"لا يمكن دمج الكمية: رقم الدفعة '{request.BatchNumber.Trim()}' موجود بتاريخ صلاحية '{existingStr}' — لا يمكن دمج كميات بتواريخ صلاحية مختلفة (الجديد: {newStr}). استخدم رقم دفعة جديدًا.");
                        }
                        // زيادة ذرية — محصّنة من استلام متوازٍ
                        // (SqlQty: باراميتر الكمية بمقياس (10,3) — الافتراضي (18,2) يقرّب 1.235 إلى 1.24)
                        await _dbContext.Database.ExecuteSqlInterpolatedAsync(
                            $"UPDATE Batches SET BatchQuantity = BatchQuantity + {SqlQty.Param("@qty", request.Quantity)} WHERE BatchId = {batch.BatchId}");
                        // دفعة أنشأها طلب متوازٍ: نفس قاعدة الدمج — متوسط مرجح بالوزن
                        // إن كان لها تكلفة مختلفة، لا تطميس ولا تكلفة مُخترعة
                        if (request.UnitCost.HasValue)
                            await MergeReceiveCostAsync(batch.BatchId, request.UnitCost.Value, request.Quantity);
                    }
                }
                else
                {
                    // دفعة قائمة: تاريخ صلاحية الدفعة القائمة لا يُمس أبدًا —
                    // توريد نفس رقم الدفعة بصلاحية مختلفة يُرفض (يتوافق مع TransferBatchAsync).
                    // الدمج المتوافق يزيد الكمية ويوسّط التكلفة بالوزن (أدناه).
                    if (request.ExpiryDate.HasValue && request.ExpiryDate.Value != batch.ExpiryDate)
                    {
                        await transaction.RollbackAsync();
                        string existingStr = batch.ExpiryDate.HasValue
                            ? batch.ExpiryDate.Value.ToString("yyyy-MM-dd")
                            : "(بدون)";
                        string newStr = request.ExpiryDate.Value.ToString("yyyy-MM-dd");
                        return Result.Fail(
                            $"لا يمكن دمج الكمية: رقم الدفعة '{request.BatchNumber.Trim()}' موجود بتاريخ صلاحية '{existingStr}' — لا يمكن دمج كميات بتواريخ صلاحية مختلفة (الجديد: {newStr}). استخدم رقم دفعة جديدًا.");
                    }
                    // زيادة ذرية — محصّنة من استلام متوازٍ
                    // (SqlQty: باراميتر الكمية بمقياس (10,3) — الافتراضي (18,2) يقرّب 1.235 إلى 1.24)
                    await _dbContext.Database.ExecuteSqlInterpolatedAsync(
                        $"UPDATE Batches SET BatchQuantity = BatchQuantity + {SqlQty.Param("@qty", request.Quantity)} WHERE BatchId = {batch.BatchId}");
                    // دمج في دفعة قائمة: التكلفة تتوسط بالوزن بالكمية (نفس معادلة
                    // دمج الشراء ودمج النقل — COSTING.md) فيظل إجمالي تكلفة الدفعة
                    // مطابقًا لما اقتُني فعليًا عبر عمر الدفعة. الاستلام اليدوي بلا
                    // تكلفة لا يُطمس تكلفة القائمة ولا يخترع بديلًا.
                    if (request.UnitCost.HasValue)
                        await MergeReceiveCostAsync(batch.BatchId, request.UnitCost.Value, request.Quantity);
                }

                await _dbContext.SaveChangesAsync();

                var inventory = await _dbContext.Inventories.FindAsync(request.ProductId);
                if (inventory == null)
                {
                    inventory = new Inventory
                    {
                        ProductId = request.ProductId,
                        QuantityAvailable = 0,
                        QuantityReserved = 0
                    };
                    _dbContext.Inventories.Add(inventory);
                    await _dbContext.SaveChangesAsync(); // تثبيت سجل المخزون قبل الزيادة الذرية
                }

                // زيادة ذرية للمخزون — محصّنة من فاتورة شراء/استلام متوازٍ
                // UpdatedAt من لقطة SQL للعملية (Task 2): مصدر واحد لا تعبير ساعة مستقل
                await _dbContext.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE Inventory SET QuantityAvailable = QuantityAvailable + {SqlQty.Param("@qty", request.Quantity)}, UpdatedAt = {nowUtc} WHERE ProductId = {request.ProductId}");

                _dbContext.StockMovements.Add(new StockMovement
                {
                    ProductId = request.ProductId,
                    BatchId = batch.BatchId,
                    MovementType = enStockMovementType.purchase,
                    Quantity = request.Quantity,
                    SourceType = request.InvoiceId.HasValue ? "Invoice" : "StockReceive",
                    SourceId = request.InvoiceId,
                    CreatedAt = nowUtc
                });

                await _dbContext.SaveChangesAsync();
                await transaction.CommitAsync();
                return Result.Ok("تم استلام المخزون بنجاح.");
            }
            catch
            {
                await transaction.RollbackAsync();
                return Result.Fail("فشلت عملية استلام المخزون.");
            }
        }

        /// <summary>هل الاستثناء نتيجة انتهاك قيد فريد؟</summary>
        private static bool IsUniqueConstraintViolation(DbUpdateException ex, string constraintName)
        {
            for (Exception? e = ex; e != null; e = e.InnerException)
            {
                if (e is Microsoft.Data.SqlClient.SqlException sql
                    && sql.Message.Contains(constraintName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        // ─────────────────────────────────────────────────
        // بيع مخزون: خصم تلقائي حسب FEFO
        // ─────────────────────────────────────────────────
        /// <summary>
        /// ⚠️ نقطة خصم مخزون للاختبار/الجودة حصرًا (QA/test-only) — لا يمر عبرها الإنتاج.
        /// بلا هوية فاعل ولا بوابة صلاحيات عمدًا: مسار البيع الحقيقي يخصم المخزون عبر
        /// clsCheckoutService.DeductStockAndCreateMovementsAsync داخل معاملة الخروج
        /// المخوّلة (ProcessCheckoutAsync تتحقق من هوية/صلاحيات الكاشير بنفسها).
        /// المنادون الوحيدون اليوم: أداة الجودة (consol app) واختبارات Sayl.Tests.
        /// لا تستدعِها من كود إنتاجي جديد — وأي بوابة هنا تكسر اختبارات الجودة القائمة
        /// دون حماية إضافية (الخروج الحقيقي مقيّد سلفًا في clsCheckoutService).
        /// </summary>
        public async Task<Result> SellStockAsync(int productId, decimal quantity, int? invoiceId = null)
        {
            if (quantity <= 0)
                return Result.Fail("الكمية يجب أن تكون أكبر من صفر.");

            // تقريب مرة واحدة عند المدخل إلى مقياس 3 منازل عشرية (سياسة الكميات العشرية)
            quantity = Math.Round(quantity, 3, MidpointRounding.AwayFromZero);

            var product = await _dbContext.Products.FindAsync(productId);
            if (product == null)
                return Result.Fail("المنتج غير موجود.");

            if (product.Type != "stock")
                return Result.Fail("لا يمكن بيع مخزون لمنتج غير مخزني.");

            using var transaction = await _dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);

            // قفل Shared أول المعاملة (نمط clsProductBaseUnitLock) — حركات البيع
            // لا تُدرج بوحدة أساس قديمة أثناء إعادة تسميته.
            string? renameLockError = await clsProductBaseUnitLock.AcquireSharedAsync(
                _dbContext, new[] { productId });
            if (renameLockError != null)
                return Result.Fail(renameLockError);

            try
            {
                // لقطة SQL واحدة للعملية (Task 2): الحركات والتحديث لحظة واحدة،
                // و«اليوم» بمعنى المتجر يُشتق من اللحظة نفسها (FEFO بمعنى المحل).
                DateTime nowUtc = await _storeClock.GetUtcNowAsync(_dbContext);

                var inventory = await _dbContext.Inventories.FindAsync(productId);
                if (inventory == null)
                    return Result.Fail("لا يوجد سجل مخزون لهذا المنتج.");

                // إعادة-فحص داخل المعاملة بعد قفل النطاق — يمنع بيعين متوازيين يتجاوزان المتاح
                decimal available = (inventory.QuantityAvailable ?? 0) - (inventory.QuantityReserved ?? 0);
                if (available < quantity)
                    return Result.Fail($"المخزون المتاح غير كافٍ للمنتج {product.Name}.");

                // FEFO — مع استبعاد الدفعات المنتهية الصلاحية والمحجوبة (حجر)
                // اليوم بمعنى المتجر من لقطة SQL (Task 2) لا التاريخ UTC الخام —
                // وإلا بقيت دفعة منتهية أمس قابلة للبيع حتى 03:00 فجرًا.
                DateOnly today = _storeClock.GetStoreToday(nowUtc);
                var batches = await _dbContext.Batches
                    .Where(b => b.ProductId == productId && b.BatchQuantity > 0
                             && !b.IsQuarantined
                             && (b.ExpiryDate == null || b.ExpiryDate >= today))
                    .OrderBy(b => b.ExpiryDate.HasValue ? b.ExpiryDate.Value : DateOnly.MaxValue)
                    .ThenBy(b => b.CreatedAt)
                    .ToListAsync();

                decimal remaining = quantity;
                foreach (var batch in batches)
                {
                    if (remaining <= 0) break;

                    decimal take = Math.Min(remaining, batch.BatchQuantity);
                    batch.BatchQuantity -= take;
                    remaining -= take;

                    _dbContext.StockMovements.Add(new StockMovement
                    {
                        ProductId = productId,
                        BatchId = batch.BatchId,
                        MovementType = enStockMovementType.sale,
                        Quantity = -take,
                        SourceType = invoiceId.HasValue ? "Invoice" : "StockSale",
                        SourceId = invoiceId,
                        CreatedAt = nowUtc
                    });
                }

                if (remaining > 0)
                    return Result.Fail($"المخزون غير كافٍ لتغطية الطلب للمنتج {product.Name}.");

                inventory.QuantityAvailable -= quantity;
                inventory.UpdatedAt = nowUtc;

                await _dbContext.SaveChangesAsync();
                await transaction.CommitAsync();
                return Result.Ok("تم خصم المخزون بنجاح.");
            }
            catch
            {
                await transaction.RollbackAsync();
                return Result.Fail("فشلت عملية خصم المخزون.");
            }
        }

        // ─────────────────────────────────────────────────
        // تسوية مخزون يدوية (زيادة أو نقصان)
        // ─────────────────────────────────────────────────
        public async Task<Result> AdjustStockAsync(DtoStockAdjustmentRequest request)
        {
            if (request.Quantity <= 0)
                return Result.Fail("الكمية يجب أن تكون أكبر من صفر.");

            // تقريب مرة واحدة عند المدخل إلى مقياس 3 منازل عشرية (سياسة الكميات العشرية)
            request.Quantity = Math.Round(request.Quantity, 3, MidpointRounding.AwayFromZero);

            if (string.IsNullOrWhiteSpace(request.Reason))
                return Result.Fail("سبب التسوية مطلوب.");

            // سباق إعادة تسمية وحدة الأساس: التحويل/التحقق الحاسم لا يُقرأ هنا
            // (قبل المعاملة) — كله يعاد داخل المعاملة بعد قفل Shared أدناه،
            // فلا تُفسَّر الكمية بتكوين قديم التزمت التسمية بين القراءة
            // والقفل (انظر داخل المعاملة).

            // التسوية اليدوية للمخزون تتطلب شاشة المخزون (بت 2).
            // فحص صريح للهوية الفاشلة (actorRole < 0) بنفس شكل بوابة ReceiveStockAsync —
            // تحصين إضافي: Has(-1, x) = false بعد إغلاق ثغر متممة الاثنين، والفحص الصريح
            // يوثّق النية ويظل صحيحًا وإن تغيّر Has مستقبلًا.
            int actorRole = await GetUserRoleValueAsync(request.UserId);
            if (actorRole < 0 || !AppPermissions.Has(actorRole, AppPermissions.Inventory))
            {
                await clsAudit.LogRejectedAsync(_dbContext, request.UserId, "StockAdjustmentDenied",
                    "تسوية مخزون مرفوضة: تتطلب صلاحية شاشة المخزون.");
                return Result.Fail("تسوية المخزون تتطلب صلاحية شاشة المخزون.");
            }

            var product = await _dbContext.Products.FindAsync(request.ProductId);
            if (product == null)
                return Result.Fail("المنتج غير موجود.");

            if (product.Type != "stock")
                return Result.Fail("لا يمكن تسوية مخزون لمنتج غير مخزني.");

            // Serializable: التسوية قد تنقص مخزونًا — حماية من بيع/تسوية متوازية تتجاوز المتاح
            using var transaction = await _dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);

            // قفل Shared أول المعاملة (نمط clsProductBaseUnitLock) — الدفعة والحركة
            // والمخزون لا تُدرج/تُعدَّل بوحدة أساس قديمة أثناء إعادة تسميته
            // (ترحيل الجرد يمر من هنا فهو محكوم بالقفل نفسه).
            string? renameLockError = await clsProductBaseUnitLock.AcquireSharedAsync(
                _dbContext, new[] { request.ProductId });
            if (renameLockError != null)
                return Result.Fail(renameLockError);

            // المرحلة 5 + سباق إعادة تسمية وحدة الأساس: التحويل الحاسم يعاد
            // الآن — داخل المعاملة وبعد قفل Shared (كان يُقرأ قبل المعاملة
            // فتلتقط تسمية التزمت بينها وبين القفل الكمية بتكوين قديم).
            // ولقطة وحدة الأساس تُتحقق داخل القفل: اختلاف الاسم = طلب قديم
            // يُرفض بلا أي أثر جانبي (لا دفعة ولا مخزون ولا حركة).
            var baseUnitCheck = await UnitConversion.ValidateBaseUnitSnapshotAsync(
                _dbContext, request.ProductId, request.BaseUnitName);
            if (!baseUnitCheck.IsSuccess)
                return Result.Fail(baseUnitCheck.Message);

            var adjustConversion = await UnitConversion.ValidateAndConvertAsync(
                _dbContext, request.ProductId,
                request.EnteredQuantity, request.UnitName, request.UnitFactorToBase,
                request.Quantity);
            if (!adjustConversion.IsSuccess)
                return Result.Fail(adjustConversion.Message);

            request.Quantity = adjustConversion.Data!.BaseQuantity;

            try
            {
                // لقطة SQL واحدة للعملية كلها (Task 2): الدفعة والمخزون والحركات وسجل
                // النظام لحظة واحدة — ومعرّف التسوية ADJ مشتق من اللقطة نفسها.
                DateTime nowUtc = await _storeClock.GetUtcNowAsync(_dbContext);

                var inventory = await _dbContext.Inventories.FindAsync(request.ProductId);
                if (inventory == null)
                {
                    inventory = new Inventory
                    {
                        ProductId = request.ProductId,
                        QuantityAvailable = 0,
                        QuantityReserved = 0
                    };
                    _dbContext.Inventories.Add(inventory);
                    await _dbContext.SaveChangesAsync(); // تثبيت السجل قبل الزيادة الذرية/الفحص
                }

                if (request.IsIncrease)
                {
                    int? batchId = null;

                    if (!string.IsNullOrWhiteSpace(request.BatchNumber))
                    {
                        var batch = await _dbContext.Batches
                            .FirstOrDefaultAsync(b => b.ProductId == request.ProductId && b.BatchNumber == request.BatchNumber);

                        if (batch == null)
                        {
                            batch = new Batch
                            {
                                ProductId = request.ProductId,
                                BatchNumber = request.BatchNumber.Trim(),
                                ExpiryDate = request.ExpiryDate,
                                BatchQuantity = request.Quantity,
                                CreatedAt = nowUtc
                            };
                            _dbContext.Batches.Add(batch);
                            // التقاط الدفعة المتنافسة (فهرس فريد) وتحويلها إلى زيادة
                            try
                            {
                                await _dbContext.SaveChangesAsync();
                            }
                            catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex, "UQ_Batches_Product_Batch"))
                            {
                                _dbContext.ChangeTracker.Clear();
                                // إعادة جلب الدفعة المتنافسة فقط. لا نُسند نتيجة
                                // FindAsync القابلة للفراغ إلى inventory: المسار هنا
                                // (زيادة) لا يعدّل المخزون عبر الكيان — التحديث SQL
                                // خام أعلاه — وإسنادها كان يُبطل حالة عدم-الفراغ
                                // المضمونة من الفحص أعلاه.
                                _ = await _dbContext.Inventories.FindAsync(request.ProductId);
                                batch = await _dbContext.Batches
                                    .FirstAsync(b => b.ProductId == request.ProductId && b.BatchNumber == request.BatchNumber.Trim());
                                // دفعة أنشأها طلب متوازٍ: لا دمج بصلاحية مختلفة (نفس قاعدة الدمج أعلاه)
                                if (request.ExpiryDate.HasValue && request.ExpiryDate.Value != batch.ExpiryDate)
                                {
                                    await transaction.RollbackAsync();
                                    string existingStr = batch.ExpiryDate.HasValue
                                        ? batch.ExpiryDate.Value.ToString("yyyy-MM-dd")
                                        : "(بدون)";
                                    string newStr = request.ExpiryDate.Value.ToString("yyyy-MM-dd");
                                    return Result.Fail(
                                        $"لا يمكن دمج الكمية: رقم الدفعة '{request.BatchNumber.Trim()}' موجود بتاريخ صلاحية '{existingStr}' — لا يمكن دمج كميات بتواريخ صلاحية مختلفة (الجديد: {newStr}). استخدم رقم دفعة جديدًا.");
                                }
                                await _dbContext.Database.ExecuteSqlInterpolatedAsync(
                                    $"UPDATE Batches SET BatchQuantity = BatchQuantity + {SqlQty.Param("@qty", request.Quantity)} WHERE BatchId = {batch.BatchId}");
                            }
                        }
                        else
                        {
                            // دفعة قائمة: تاريخ صلاحية الدفعة القائمة لا يُمس —
                            // تسوية بصلاحية مختلفة تُرفض (يتوافق مع TransferBatchAsync).
                            if (request.ExpiryDate.HasValue && request.ExpiryDate.Value != batch.ExpiryDate)
                            {
                                await transaction.RollbackAsync();
                                string existingStr = batch.ExpiryDate.HasValue
                                    ? batch.ExpiryDate.Value.ToString("yyyy-MM-dd")
                                    : "(بدون)";
                                string newStr = request.ExpiryDate.Value.ToString("yyyy-MM-dd");
                                return Result.Fail(
                                    $"لا يمكن دمج الكمية: رقم الدفعة '{request.BatchNumber.Trim()}' موجود بتاريخ صلاحية '{existingStr}' — لا يمكن دمج كميات بتواريخ صلاحية مختلفة (الجديد: {newStr}). استخدم رقم دفعة جديدًا.");
                            }
                            // زيادة ذرية — محصّنة من تسوية/استلام متوازٍ
                            await _dbContext.Database.ExecuteSqlInterpolatedAsync(
                                $"UPDATE Batches SET BatchQuantity = BatchQuantity + {SqlQty.Param("@qty", request.Quantity)} WHERE BatchId = {batch.BatchId}");
                        }

                        batchId = batch.BatchId;
                    }
                    else
                    {
                        // زيادة بلا رقم دفعة — نصنع دفعة تجميعية تلقائيًا:
                        // الخصم يمر عبر الدفعات حصرًا (FEFO)، ومخزون بلا دفعة
                        // يظل «غير قابل للبيع» رغم ظهوره في Inventory (خطأ
                        // خبز البرجر الحي: تسوية +300 بلا دفعة = رفض بيع).
                        // الدفعة التجميعية بلا انتهاء تُبقي المنتج قابلًا للبيع
                        // وتحفظ التوازن: مجموع الدفعات = المتاح دائمًا.
                        var autoBatch = new Batch
                        {
                            ProductId = request.ProductId,
                            // معرّف التسوية من لقطة SQL للعملية (Task 2) لا ساعة الجهاز —
                            // نفس التنسيق، والفريدية محفوظة (ثانية SQL واحدة لكل تسوية)
                            BatchNumber = $"ADJ-{nowUtc:yyyyMMdd-HHmmss}",
                            ExpiryDate = request.ExpiryDate,
                            BatchQuantity = request.Quantity,
                            CreatedAt = nowUtc
                        };
                        _dbContext.Batches.Add(autoBatch);
                        await _dbContext.SaveChangesAsync(); // توليد BatchId قبل الحركة
                        batchId = autoBatch.BatchId;
                    }

                    // زيادة ذرية للمخزون
                    // UpdatedAt/LastCountedAt من لقطة SQL للعملية (Task 2): لقطة واحدة
                    // لحقلي السطر نفسه ومصدر واحد SYSUTCDATETIME لا تعبير ساعة مستقل
                    await _dbContext.Database.ExecuteSqlInterpolatedAsync(
                        $"UPDATE Inventory SET QuantityAvailable = QuantityAvailable + {SqlQty.Param("@qty", request.Quantity)}, UpdatedAt = {nowUtc}, LastCountedAt = {nowUtc} WHERE ProductId = {request.ProductId}");

                    _dbContext.StockMovements.Add(new StockMovement
                    {
                        ProductId = request.ProductId,
                        BatchId = batchId,
                        MovementType = enStockMovementType.adjustment_in,
                        Quantity = request.Quantity,
                        SourceType = "ManualAdjustment",
                        SourceId = request.SourceId, // StockCount idempotency: يربط الحركة بسطر الجرد
                        CreatedAt = nowUtc
                    });
                }
                else
                {
                    // (BatchId, Quantity) لكل دفعة خُصمت فعلًا — حركة لكل منها أدناه
                    var deductions = new List<(int? BatchId, decimal Quantity)>();

                    // إعادة-فحص داخل المعاملة بعد قفل النطاق
                    decimal available = (inventory.QuantityAvailable ?? 0) - (inventory.QuantityReserved ?? 0);
                    if (available < request.Quantity)
                    {
                        // تدقيق الرفض — كتابة مستقلة تنجو من تراجع المعاملة
                        await clsAudit.LogRejectedAsync(_dbContext, request.UserId, "StockAdjustmentRejected",
                            $"تسوية مرفوضة: الكمية {request.Quantity} أكبر من المتاح ({available}) للمنتج '{product.Name}'.",
                            nowUtc);
                        return Result.Fail($"الكمية المطلوبة أكبر من المخزون المتاح للمنتج {product.Name}.");
                    }

                    if (!string.IsNullOrWhiteSpace(request.BatchNumber))
                    {
                        var batch = await _dbContext.Batches
                            .FirstOrDefaultAsync(b => b.ProductId == request.ProductId && b.BatchNumber == request.BatchNumber);

                        if (batch == null)
                            return Result.Fail("الدفعة المحددة غير موجودة.");

                        if (batch.BatchQuantity < request.Quantity)
                            return Result.Fail("كمية الدفعة غير كافية.");

                        batch.BatchQuantity -= request.Quantity;
                        deductions.Add((batch.BatchId, request.Quantity));
                    }
                    else
                    {
                        // النقصان بلا رقم دفعة يمر عبر الدفعات حصرًا (FEFO) — خصم
                        // Inventory وحده يكسر المعادلة «مجموع الدفعات = المتاح»
                        // فيخلق مخزونًا شبحًا على الورق بلا دفعة يحمله (المطلوب:
                        // كل زيادة/نقصان تحرك الدفعة والمخزون معًا). نقص أولاً من
                        // الأقرب انتهاءً ثم المحجوبة — عجز الكل = رفض.
                        DateOnly today = _storeClock.GetStoreToday(nowUtc); /* اليوم بمعنى المتجر من لقطة SQL (Task 2) */
                        var batches = await _dbContext.Batches
                            .Where(b => b.ProductId == request.ProductId && b.BatchQuantity > 0)
                            .OrderBy(b => b.ExpiryDate.HasValue ? b.ExpiryDate.Value : DateOnly.MaxValue)
                            .ThenBy(b => b.IsQuarantined ? 0 : 1)
                            .ThenBy(b => b.CreatedAt)
                            .ToListAsync();

                        decimal remaining = request.Quantity;
                        foreach (var b in batches)
                        {
                            if (remaining <= 0) break;
                            decimal take = Math.Min(remaining, b.BatchQuantity);
                            b.BatchQuantity -= take;
                            remaining -= take;
                            deductions.Add((b.BatchId, take));
                        }

                        if (remaining > 0)
                        {
                            await clsAudit.LogRejectedAsync(_dbContext, request.UserId, "StockAdjustmentRejected",
                                $"تسوية نقصان مرفوضة: المخزون غير كافٍ لتغطية {request.Quantity} عبر الدفعات للمنتج '{product.Name}'.",
                                nowUtc);
                            return Result.Fail($"المخزون غير كافٍ لتغطية التسوية للمنتج {product.Name}.");
                        }
                    }

                    inventory.QuantityAvailable -= request.Quantity;

                    // حركة لكل دفعة خُصمت فعلًا (نفس نمط SellStockAsync): كل حركة
                    // تحمل رقم دفعتها وكميتها الفعلية، ومجموع الحركات = النقصان
                    // الكلي — التاريخ يعكس أي دفعة غذّت التسوية بدل حركة واحدة
                    // تُسقَط بكمية كاملة على آخر دفعة
                    foreach (var d in deductions)
                    {
                        _dbContext.StockMovements.Add(new StockMovement
                        {
                            ProductId = request.ProductId,
                            BatchId = d.BatchId,
                            MovementType = enStockMovementType.adjustment_out,
                            Quantity = -d.Quantity,
                            SourceType = "ManualAdjustment",
                            SourceId = request.SourceId, // StockCount idempotency: يربط الحركة بسطر الجرد
                            CreatedAt = nowUtc
                        });
                    }
                }

                if (!request.IsIncrease)
                {
                    inventory.UpdatedAt = nowUtc;
                    inventory.LastCountedAt = nowUtc;
                }

                _dbContext.SystemLogs.Add(new SystemLog
                {
                    UserId = request.UserId,
                    Action = "StockAdjustment",
                    Details = $"تسوية مخزون للمنتج '{product.Name}': {(request.IsIncrease ? "زيادة" : "نقصان")} {request.Quantity}. السبب: {request.Reason}",
                    CreatedAt = nowUtc
                });

                await _dbContext.SaveChangesAsync();
                await transaction.CommitAsync();
                return Result.Ok("تمت تسوية المخزون بنجاح.");
            }
            catch
            {
                await transaction.RollbackAsync();
                return Result.Fail("فشلت عملية تسوية المخزون.");
            }
        }

        // ─────────────────────────────────────────────────
        // نقل كمية بين دفعتين لنفس المنتج
        // ─────────────────────────────────────────────────
        public async Task<Result> TransferBatchAsync(DtoBatchTransferRequest request)
        {
            // بوابة الصلاحية أولاً — قبل أي قراءة-كتابة وأي معاملة أو إنشاء دفعة:
            // نقل الكمية بين الدفعات عملية مخزنية تتطلب شاشة المخزون (بت 2)،
            // والواجهة تخفي الزر تجميلًا فقط — البوابة الحقيقية هنا.
            // فشل الهوية (مجهول/غير نشط/دور غير نشط) يُرفض دائمًا: GetUserRoleValueAsync
            // تعيد -1 و(-1 لا يملك أي بت) — ومحاولة الرفض تُدقَّق بلا أي أثر على البيانات
            // (لا دفعة، لا حركة، لا تغيير كميات — التدقيق يُكتب على اتصال مستقل).
            int actorRole = await GetUserRoleValueAsync(request.UserId);
            if (actorRole < 0 || !AppPermissions.Has(actorRole, AppPermissions.Inventory))
            {
                await clsAudit.LogRejectedAsync(_dbContext, request.UserId, "StockTransferDenied",
                    "نقل بين الدفعات مرفوض: يتطلب صلاحية شاشة المخزون.");
                return Result.Fail("نقل الكمية بين الدفعات يتطلب صلاحية شاشة المخزون.");
            }

            if (request.Quantity <= 0)
                return Result.Fail("الكمية يجب أن تكون أكبر من صفر.");

            // تقريب مرة واحدة عند المدخل إلى مقياس 3 منازل عشرية (سياسة الكميات العشرية)
            request.Quantity = Math.Round(request.Quantity, 3, MidpointRounding.AwayFromZero);

            if (string.IsNullOrWhiteSpace(request.TargetBatchNumber))
                return Result.Fail("رقم الدفعة الهدف مطلوب.");

            var sourceBatch = await _dbContext.Batches.FindAsync(request.SourceBatchId);
            if (sourceBatch == null)
                return Result.Fail("الدفعة المصدر غير موجودة.");

            // Serializable: فحص كمية المصدر وإعادة-فحصها داخل المعاملة —
            // يمنع نقلين متوازيين يتجاوزان كمية الدفعة المصدر
            using var transaction = await _dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);

            // قفل Shared أول المعاملة (نمط clsProductBaseUnitLock) — النقل كله
            // (الدفعة الهدف وحركتاه) داخل منتج واحد لا يمر أثناء إعادة تسمية وحدته.
            string? renameLockError = await clsProductBaseUnitLock.AcquireSharedAsync(
                _dbContext, new[] { sourceBatch.ProductId });
            if (renameLockError != null)
                return Result.Fail(renameLockError);

            try
            {
                // لقطة SQL واحدة للعملية (Task 2): الدفعة الهدف والحركتان وسجل النظام لحظة واحدة
                DateTime nowUtc = await _storeClock.GetUtcNowAsync(_dbContext);

                if (sourceBatch.BatchQuantity < request.Quantity)
                    return Result.Fail("كمية الدفعة المصدر غير كافية.");

                var targetBatch = await _dbContext.Batches
                    .FirstOrDefaultAsync(b => b.ProductId == sourceBatch.ProductId && b.BatchNumber == request.TargetBatchNumber);

                if (targetBatch == null)
                {
                    targetBatch = new Batch
                    {
                        ProductId = sourceBatch.ProductId,
                        BatchNumber = request.TargetBatchNumber.Trim(),
                        ExpiryDate = request.TargetExpiryDate ?? sourceBatch.ExpiryDate,
                        BatchQuantity = request.Quantity,
                        // الكمية المنقولة تحمل تكلفتها التاريخية (COSTING.md: التكلفة من
                        // الدفعة المستهلكة فعليًا) — نهايتها الجديدة بلا تكلفة تجعل بيعها
                        // يرجع إلى Product.CostPrice ويشوّه COGS والتقييم
                        UnitCost = sourceBatch.UnitCost,
                        CreatedAt = nowUtc
                    };
                    _dbContext.Batches.Add(targetBatch);
                    // التقاط دفعة هدف مُنشأة بالتوازي (فهرس فريد) وتحويلها إلى زيادة
                    try
                    {
                        await _dbContext.SaveChangesAsync();
                    }
                    catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex, "UQ_Batches_Product_Batch"))
                    {
                        _dbContext.ChangeTracker.Clear();
                        sourceBatch = await _dbContext.Batches.FindAsync(request.SourceBatchId);
                        if (sourceBatch == null)
                            return Result.Fail("الدفعة المصدر غير موجودة.");
                        if (sourceBatch.BatchQuantity < request.Quantity)
                            return Result.Fail("كمية الدفعة المصدر غير كافية.");
                        targetBatch = await _dbContext.Batches
                            .FirstAsync(b => b.ProductId == sourceBatch.ProductId && b.BatchNumber == request.TargetBatchNumber.Trim());
                        await _dbContext.Database.ExecuteSqlInterpolatedAsync(
                            $"UPDATE Batches SET BatchQuantity = BatchQuantity + {SqlQty.Param("@qty", request.Quantity)} WHERE BatchId = {targetBatch.BatchId}");
                        // دفعة أنشأها طلب متوازٍ قد تحمل تكلفة خاصة بها — الدمج
                        // يتوسط بالوزن (نفس معادلة دمج الشراء) لا يطمسها
                        await MergeTransferCostAsync(targetBatch.BatchId, sourceBatch.UnitCost, request.Quantity);
                    }
                }
                else
                {
                    if (targetBatch.BatchId == sourceBatch.BatchId)
                        return Result.Fail("لا يمكن نقل الكمية إلى نفس الدفعة.");

                    // دمج دفعات غير متوافقة ممنوع: الصلاحية الفعلية للكمية المنقولة
                    // (الصريحة من الطلب، وإلا صلاحية المصدر) يجب أن تطابق صلاحية
                    // الدفعة الهدف القائمة — تغيير صلاحية مخزون موجود يفسد تاريخ
                    // الدفعة ويخلط منتهيًا بصالح فيكذب FEFO بعدها. النقل إلى صلاحية
                    // مختلفة يتطلب رقم دفعة جديدًا.
                    DateOnly? requestedExpiry = request.TargetExpiryDate ?? sourceBatch.ExpiryDate;
                    if (targetBatch.ExpiryDate != requestedExpiry)
                        return Result.Fail("لا يمكن دمج دفعات بتواريخ صلاحية مختلفة — استخدم رقم دفعة جديدًا.");

                    // المخزون المحجوب لا يذوب صامتًا في مخزون صالح: الدمج في دفعة
                    // قائمة يتطلب تطابق حالة الحجر. إفراج محجوب = نقل صريح إلى
                    // دفعة جديدة بصلاحية معتمدة (يُسجل في سجل النظام).
                    if (targetBatch.IsQuarantined != sourceBatch.IsQuarantined)
                        return Result.Fail("لا يمكن دمج مخزون محجوب مع مخزون صالح — استخدم رقم دفعة جديدًا.");

                    // زيادة ذرية للدفعة الهدف — محصّنة من استلام/نقل متوازٍ
                    // (صلاحية الدفعة القائمة لا تُمس أبدًا)
                    await _dbContext.Database.ExecuteSqlInterpolatedAsync(
                        $"UPDATE Batches SET BatchQuantity = BatchQuantity + {SqlQty.Param("@qty", request.Quantity)} WHERE BatchId = {targetBatch.BatchId}");

                    // دمج في دفعة قائمة: التكلفة تتوسط بالوزن بالكمية (نفس معادلة
                    // دمج الشراء — COSTING.md) فيظل إجمالي تكلفة الدفعة مطابقًا
                    // لتكلفة ما اقتُني فعليًا عبر عمر الدفعة
                    await MergeTransferCostAsync(targetBatch.BatchId, sourceBatch.UnitCost, request.Quantity);
                }

                // خصم ذري من المصدر بشرط الكمية — لا يمكن أن يتجاوز المتاح حتى مع تزامن كامل
                int deducted = await _dbContext.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE Batches SET BatchQuantity = BatchQuantity - {SqlQty.Param("@q1", request.Quantity)} WHERE BatchId = {sourceBatch.BatchId} AND BatchQuantity >= {SqlQty.Param("@q2", request.Quantity)}");
                if (deducted == 0)
                {
                    await transaction.RollbackAsync();
                    return Result.Fail("كمية الدفعة المصدر غير كافية.");
                }

                _dbContext.StockMovements.Add(new StockMovement
                {
                    ProductId = sourceBatch.ProductId,
                    BatchId = sourceBatch.BatchId,
                    MovementType = enStockMovementType.adjustment_out,
                    Quantity = -request.Quantity,
                    SourceType = "BatchTransfer",
                    SourceId = targetBatch.BatchId,
                    CreatedAt = nowUtc
                });

                _dbContext.StockMovements.Add(new StockMovement
                {
                    ProductId = sourceBatch.ProductId,
                    BatchId = targetBatch.BatchId,
                    MovementType = enStockMovementType.adjustment_in,
                    Quantity = request.Quantity,
                    SourceType = "BatchTransfer",
                    SourceId = sourceBatch.BatchId,
                    CreatedAt = nowUtc
                });

                _dbContext.SystemLogs.Add(new SystemLog
                {
                    UserId = request.UserId,
                    Action = "BatchTransfer",
                    Details = $"نقل {request.Quantity} من الدفعة '{sourceBatch.BatchNumber}' إلى الدفعة '{targetBatch.BatchNumber}'.",
                    CreatedAt = nowUtc
                });

                await _dbContext.SaveChangesAsync();
                await transaction.CommitAsync();
                return Result.Ok("تم نقل الكمية بين الدفعات بنجاح.");
            }
            catch
            {
                await transaction.RollbackAsync();
                return Result.Fail("فشلت عملية نقل الكمية بين الدفعات.");
            }
        }

        /// <summary>دمج تكلفة الكمية المستلامة يدويًا في الدفعة — متوسط مرجح بالكمية،
        /// نفس معادلة دمج الشراء في clsPurchaseService ودمج النقل في
        /// MergeTransferCostAsync (COSTING.md: «إجمالي الدفعة يظل مطابقًا لما دُفع
        /// فعليًا»). يُستدعى بعد زيادة BatchQuantity بالكمية المستلمة، فالقسمة على
        /// BatchQuantity الحالي تعيد القسمة القديمة. UPDATE خام بعد الزيادة،
        /// والخصائص المتتبعة لا تُمس حتى لا يكتبها SaveChanges فوقها.
        /// قواعد null (لا تُخترع تكلفة بديل ولا Product.CostPrice):
        /// - تكلفة الاستلام null: لا يُستدعى أصلًا — تكلفة الدفعة القائمة تبقى كما هي.
        /// - تكلفة الدفعة null: تُملأ بتكلفة الاستلام — أول تكلفة صريحة تملؤها.
        /// - دفعة قائمة فارغة (كمية 0 قبل الزيادة): كل وحداتها من الاستلام → تكلفة الاستلام.
        /// (مقارنة الفراغ بتسامح 0.0005 — بقايا أقل من مقياس 3 منازل تُعد دفعة فارغة).</summary>
        private async Task MergeReceiveCostAsync(int batchId, decimal incomingUnitCost, decimal incomingQuantity)
        {
            // (SqlQty: باراميترات الكمية بمقياس (10,3) — الافتراضي (18,2) يقرّب 1.235 إلى 1.24)
            await _dbContext.Database.ExecuteSqlInterpolatedAsync($@"
UPDATE Batches
SET UnitCost = CASE
                   WHEN UnitCost IS NULL OR BatchQuantity < {SqlQty.Param("@q1", incomingQuantity)} + 0.0005 THEN {incomingUnitCost}
                   ELSE ROUND((UnitCost * (BatchQuantity - {SqlQty.Param("@q2", incomingQuantity)}) + {incomingUnitCost} * {SqlQty.Param("@q3", incomingQuantity)}) / BatchQuantity, 2)
               END
WHERE BatchId = {batchId}");
        }

        /// <summary>دمج تكلفة الكمية المنقولة في الدفعة الهدف — متوسط مرجح بالكمية،
        /// نفس معادلة دمج الشراء في clsPurchaseService (COSTING.md: «إجمالي الدفعة
        /// يظل مطابقًا لما دُفع فعليًا»). يُستدعى بعد زيادة BatchQuantity بالكمية
        /// المنقولة، فالقسمة على BatchQuantity الحالي تعيد القسمة القديمة.
        /// UPDATE خام بعد الزيادة، والخصائص المتتبعة لا تُمس حتى لا يكتبها
        /// SaveChanges فوقها.
        /// قواعد null (لا تُخترع تكلفة بديل ولا Product.CostPrice):
        /// - تكلفة المصدر null: لا شيء يُكتب — تكلفة الهدف القائمة تبقى كما هي
        ///   (والهدف القديم بلا تكلفة يظل بلا تكلفة).
        /// - تكلفة الهدف null: تُملأ بتكلفة المصدر — أول تكلفة صريحة تملؤها
        ///   (نفس قاعدة ReceiveStockAsync)، والكمية المنقولة تحملها فعلًا.
        /// - دفعة هدف فارغة (كمية 0): كل وحداتها منقولة من المصدر → تكلفة المصدر.
        /// (مقارنة الفراغ بتسامح 0.0005 — بقايا أقل من مقياس 3 منازل تُعد دفعة فارغة).</summary>
        private async Task MergeTransferCostAsync(int targetBatchId, decimal? sourceUnitCost, decimal transferredQuantity)
        {
            if (sourceUnitCost is null)
                return;

            // (SqlQty: باراميترات الكمية بمقياس (10,3) — الافتراضي (18,2) يقرّب 1.235 إلى 1.24)
            await _dbContext.Database.ExecuteSqlInterpolatedAsync($@"
UPDATE Batches
SET UnitCost = CASE
                   WHEN UnitCost IS NULL OR BatchQuantity < {SqlQty.Param("@q1", transferredQuantity)} + 0.0005 THEN {sourceUnitCost.Value}
                   ELSE ROUND((UnitCost * (BatchQuantity - {SqlQty.Param("@q2", transferredQuantity)}) + {sourceUnitCost.Value} * {SqlQty.Param("@q3", transferredQuantity)}) / BatchQuantity, 2)
               END
WHERE BatchId = {targetBatchId}");
        }
    }
}
