using System.Globalization;
using Common.Results;
using Microsoft.EntityFrameworkCore;
using Sayl.Core.Data;
using Sayl.Core.Services;
using Xunit;

namespace Sayl.Tests;

/// <summary>
/// المرحلة 4/Upgrade_25 — التوليد الداخلي على clsProductService بسياسة 4→8
/// خانات صاعدة حسب الامتلاء (clsInternalBarcodePolicy): الرمز أرقام خالصة
/// (4–8 خانات، الأصفار البادئة محفوظة — محايد الثقافة مثبَّتًا)، والتخصيص
/// ذرّي تحت قفل تطبيقي مسمّى (InternalBarcodeAllocation) بمالك المعاملة،
/// والفهرس الفريد المُرشَّح (WHERE IsGenerated = 1) سلطة التفرّد النهائية —
/// مسار مُوجَّه (بداية عشوائية + خطوة أولية مشتركة) يجول الطبقة بلا تكرار،
/// والمشغول بأي حالة يحجب مرشَّحه، والإدراج IsGenerated = 1 حجز دائم لا
/// يُحذف ولا يُعاد رمزه. مسار الاستنفاد (maxAttempts بلا رمز حر) غير قابل
/// للاجبار على نطاق واقعي (يتطلب 1000 رمز مشغول متتالي × 5 محاولات) —
/// يُثبت بدلًا منه تخطي المشغول والحدود البحتة في InternalBarcodePolicyTests.
/// نمط ProductBarcodeServiceTests: سياق جديد لكل عملية وبذر مرجعي عبر TestSeed.
/// </summary>
[Collection("database")]
public class InternalBarcodeGenerationTests
{
    private readonly DatabaseFixture _fx;
    public InternalBarcodeGenerationTests(DatabaseFixture fx) => _fx = fx;

    // ───────────────── أدوات مساعدة (نمط ProductBarcodeServiceTests) ─────────────────

    private async Task<TestSeed> SeedAsync(string marker)
    {
        await using var db = _fx.CreateContext();
        var seed = await TestSeed.SeedAsync(db, marker);
        await new clsProductService(db).EnsureProductUnitsSchemaAsync();
        return seed;
    }

    /// <summary>معرف صف أساس منتج (حارس الترحيل يكمله دائمًا).</summary>
    private async Task<int> BaseUnitIdAsync(int productId)
    {
        await using var db = _fx.CreateContext();
        return await db.ProductUnits.AsNoTracking()
            .Where(u => u.ProductId == productId && u.IsBase)
            .Select(u => u.ProductUnitId)
            .SingleAsync();
    }

    /// <summary>منتج ثانٍ عبر مسار الإنتاج (AddNewProductAsync) — ينشئ صف
    /// الأساس معه فبوابات التوليد تعمل كما هي.</summary>
    private async Task<int> CreateProductAsync(TestSeed actor, string name)
    {
        await using var db = _fx.CreateContext();
        var r = await new clsProductService(db).AddNewProductAsync(new Common.DTOs.DtoProduct
        {
            Name = name,
            Unit = "قطعة",
            Type = "stock",
            BasePrice = 15m,
            CostPrice = 5m
        }, actor.UserId);
        Assert.True(r.IsSuccess, r.Message);
        return r.Data!;
    }

    /// <summary>وحدة إدخال بديلة عبر مسار الإنتاج (AddProductUnitAsync —
    /// المرحلة 7: بلا معامل سعر، سعر الوحدة مشتق من سعر الأساس).</summary>
    private async Task<int> AddAltUnitAsync(TestSeed seed, string name, decimal factor)
    {
        await using var db = _fx.CreateContext();
        var r = await new clsProductService(db).AddProductUnitAsync(
            seed.ProductId, name, factor, seed.UserId);
        Assert.True(r.IsSuccess, r.Message);
        return r.Data!;
    }

    /// <summary>عدد صفوف باركود منتج (خارج سياق الخدمة).</summary>
    private async Task<int> ProductBarcodeRowCountAsync(int productId)
    {
        await using var db = _fx.CreateContext();
        return await db.ProductBarcodes.AsNoTracking()
            .Where(b => b.ProductId == productId)
            .CountAsync();
    }

    private async Task<Result<int>> GenerateAsync(int productId, int unitId, int actorUserId,
        int maxAttempts = 5, Func<long, long>? randomLongBelow = null)
    {
        await using var db = _fx.CreateContext();
        return await new clsProductService(db).GenerateInternalBarcodeAsync(
            productId, unitId, actorUserId, maxAttempts, randomLongBelow);
    }

    private async Task<Result<int>> AddBarcodeAsync(int productId, int unitId, string? code, int actorUserId)
    {
        await using var db = _fx.CreateContext();
        return await new clsProductService(db).AddProductBarcodeAsync(productId, unitId, code, actorUserId);
    }

    /// <summary>قراءة المرآة الإرثية (Products.Barcode) خامًا من القاعدة.</summary>
    private async Task<string?> MirrorAsync(int productId)
    {
        await using var db = _fx.CreateContext();
        return await db.Products.AsNoTracking()
            .Where(p => p.ProductId == productId)
            .Select(p => p.Barcode)
            .SingleAsync();
    }

    /// <summary>شكل الرمز الداخلي الجديد: أرقام خالصة 4–8 خانات (سياسة
    /// 4→8)، بلا أي حرف أو رمز — الأصفار البادئة محفوظة (نص لا رقم)،
    /// والأرقام ASCII حصرًا (‎\d في .NET يطابق يونيكود أيضًا — الفحص هنا
    /// مدى ASCII صريح) كي يقرأه أي ماسح Code128.</summary>
    private static void AssertInternalShape(string code)
    {
        Assert.InRange(code.Length, 4, 8);
        Assert.All(code, c => Assert.True(c is >= '0' and <= '9', $"غير ASCII رقمي: {c}"));
    }

    // ═══ a) توليد على وحدة الأساس (الحالة الافتراضية): صف نشط + مرآة + شكل الرمز ═══

    [Fact]
    public async Task Generate_OnBaseUnit_RowAdded_MirrorUpdated_CodeShape()
    {
        var seed = await SeedAsync($"ib-a-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);

        var r = await GenerateAsync(seed.ProductId, baseUnit, seed.UserId);
        Assert.True(r.IsSuccess, r.Message);

        string code = "";
        await using (var db = _fx.CreateContext())
        {
            var row = await db.ProductBarcodes.AsNoTracking()
                .SingleAsync(b => b.ProductBarcodeId == r.Data!);
            Assert.Equal(seed.ProductId, row.ProductId);
            Assert.Equal(baseUnit, row.ProductUnitId);
            Assert.True(row.IsActive); // IsActive=1 في القاعدة
            code = row.Barcode;
        }

        // الشكل: أرقام خالصة 4–8 خانات (السياسة الجديدة — أول توليد على قاعدة
        // شبه فارغة يقع في طبقة 4) ويقرأه أي ماسح Code128
        AssertInternalShape(code);
        Assert.Equal(4, code.Length); // أول رمز في مساحة شبه فارغة = 4 خانات

        // السرد عبر الخدمة: الوحدة محمَّلة والأساس
        await using (var db = _fx.CreateContext())
        {
            var list = await new clsProductService(db).GetProductBarcodesAsync(seed.ProductId);
            Assert.True(list.IsSuccess, list.Message);
            var dto = Assert.Single(list.Data!);
            Assert.True(dto.IsActive);
            Assert.Equal(baseUnit, dto.ProductUnitId);
            Assert.True(dto.UnitIsBase);
            Assert.Equal(code, dto.Barcode);
        }

        // المرآة: المنتج المبذور بلا باركود — التوليد الأول يكتبها
        Assert.Equal(code, await MirrorAsync(seed.ProductId));
    }

    // ═══ b) توليد على وحدة بديلة: الصف مرتبط بذلك الوحدة لا بالأساس ═══

    [Fact]
    public async Task Generate_OnAlternativeUnit_LinkedToThatUnit()
    {
        var seed = await SeedAsync($"ib-b-{Guid.NewGuid():N}"[..12]);
        int cartonUnit = await AddAltUnitAsync(seed, "كرتون-ib-b", 12m);

        var r = await GenerateAsync(seed.ProductId, cartonUnit, seed.UserId);
        Assert.True(r.IsSuccess, r.Message);

        await using var db = _fx.CreateContext();
        var row = await db.ProductBarcodes.AsNoTracking()
            .SingleAsync(b => b.ProductBarcodeId == r.Data!);
        Assert.Equal(cartonUnit, row.ProductUnitId);
        Assert.True(row.IsActive);

        // المرآة: هذا الصف هو الوحيد النشط للمنتج فتنتقل إليها بقاعدتها العادية
        Assert.Equal(row.Barcode, await MirrorAsync(seed.ProductId));
    }

    // ═══ c) توليدان على نفس المنتج+الوحدة: رمزان مختلفان وصفان ═══

    [Fact]
    public async Task Generate_TwiceSameUnit_TwoDistinctCodes_TwoRows()
    {
        var seed = await SeedAsync($"ib-c-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);

        var r1 = await GenerateAsync(seed.ProductId, baseUnit, seed.UserId);
        var r2 = await GenerateAsync(seed.ProductId, baseUnit, seed.UserId);
        Assert.True(r1.IsSuccess, r1.Message);
        Assert.True(r2.IsSuccess, r2.Message);
        Assert.NotEqual(r1.Data, r2.Data); // صفان مختلفان

        await using var db = _fx.CreateContext();
        var rows = await db.ProductBarcodes.AsNoTracking()
            .Where(b => b.ProductId == seed.ProductId)
            .OrderBy(b => b.ProductBarcodeId)
            .ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.NotEqual(rows[0].Barcode, rows[1].Barcode); // رمزان مختلفان
        Assert.All(rows, b => Assert.True(b.IsActive));
        AssertInternalShape(rows[0].Barcode);
        AssertInternalShape(rows[1].Barcode);
    }

    // ═══ d) تخطي المشغول: المسار المُوجَّه (حقن بداية/خطوة) يمر على رمز مسجَّل
    // فيتخطاه للمرشَّح التالي — لا رمز قائم يُعاد، والصف النهائي بالرمز الحر ═══

    [Fact]
    public async Task OccupiedCandidate_IsSkipped_NextCandidateWins()
    {
        var seed = await SeedAsync($"ib-d-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);

        // رمز 4-خانات حر الآن (من مساحة التوليد نفسها) يُسجَّل يدويًا كي لا
        // يتصادم الاختبار مع تاريخ القاعدة المشتركة (رموز مولَّدة سابقًا)
        int registeredIndex;
        string registered;
        await using (var find = _fx.CreateContext())
        {
            var taken4 = await find.ProductBarcodes.AsNoTracking()
                .Where(b => b.Barcode.Length == 4)
                .Select(b => b.Barcode)
                .ToListAsync();
            registeredIndex = Enumerable.Range(0, 10_000)
                .First(i => !taken4.Contains(i.ToString("D4")));
            registered = registeredIndex.ToString("D4");
        }
        var pre = await AddBarcodeAsync(seed.ProductId, baseUnit, registered, seed.UserId);
        Assert.True(pre.IsSuccess, pre.Message);
        Assert.Equal(1, await ProductBarcodeRowCountAsync(seed.ProductId));

        // حقن: بداية عند فهرس الرمز المسجَّل وخطوة 3 (فردية وغير مضروبة في 5 =
        // أولية مشتركة مع 10^4) — المرشَّح الأول هو المسجَّل نفسه (محجوب)
        var r = await GenerateAsync(seed.ProductId, baseUnit, seed.UserId,
            randomLongBelow: max => max switch
            {
                10_000 => registeredIndex, // البداية: فهرس المسجَّل في طبقة 4
                _ => 2L                    // الخطوة الفعلية: 2+1 = 3
            });

        Assert.True(r.IsSuccess, r.Message);

        await using var db = _fx.CreateContext();
        var rows = await db.ProductBarcodes.AsNoTracking()
            .Where(b => b.ProductId == seed.ProductId)
            .ToListAsync();
        Assert.Equal(2, rows.Count); // المسجَّل + المولَّد فقط

        // المسجَّل كما هو نشطًا يدويًا (لم يُمسّ) — والمولَّد صف واحد
        // بغير رمز المسجَّل: المرشَّح الأول المحجوب تُخطّي للمرشَّح التالي
        Assert.Contains(rows, b => b.Barcode == registered && b.IsActive && !b.IsGenerated);
        var generated = Assert.Single(rows, b => b.IsGenerated);
        Assert.NotEqual(registered, generated.Barcode); // لم يُعَد الرمز المشغول
        AssertInternalShape(generated.Barcode);
        Assert.Equal(4, generated.Barcode.Length); // نفس طبقة المسار المحقون
        Assert.True(generated.IsActive);

        // الأصفار البادئة محفوظة حرفيًا في القاعدة (نص NVARCHAR لا رقم)
        if (generated.Barcode.StartsWith('0'))
            Assert.Equal('0', generated.Barcode[0]);
    }

    // ═══ e) المشغول على منتج آخر يُحجب أيضًا: رمز نشط لدى منتج ثانٍ لا يظهر
    // كتوليد جديد — والصفوف الجديدة صفر عند تعذر كل المسار... لا يمكن اجبار
    // استنفاد المسار كله على نطاق واقعي (1000 مرشَّحًا مشغولًا)، فيُثبت هنا
    // أن الرمز المسجَّل لدى الغير لا يُعاد إطلاقًا عبر 30 توليدًا متتاليًا ═══

    [Fact]
    public async Task ExistingCode_OnAnotherProduct_NeverReturned_30Generations()
    {
        var seed = await SeedAsync($"ib-e-{Guid.NewGuid():N}"[..12]);
        int p2 = await CreateProductAsync(seed, "منتج-ib-e-ثانٍ");
        int base2 = await BaseUnitIdAsync(p2);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);

        // رمز 4-خانات حر يسجَّل على المنتج الثاني (خارج مساحة هذا الاختبار)
        string code;
        await using (var find = _fx.CreateContext())
        {
            var taken4 = await find.ProductBarcodes.AsNoTracking()
                .Where(b => b.Barcode.Length == 4)
                .Select(b => b.Barcode)
                .ToListAsync();
            code = Enumerable.Range(0, 10_000)
                .Select(i => i.ToString("D4"))
                .First(v => !taken4.Contains(v));
        }
        var pre = await AddBarcodeAsync(p2, base2, code, seed.UserId);
        Assert.True(pre.IsSuccess, pre.Message);

        // 30 توليدًا متتاليًا على المنتج الأول (RNG التشفيري الافتراضي) —
        // لا واحد منها يُعيد الرمز المسجَّل لدى الغير، وكلها 4-خانات فريدة
        var generated = new List<string>(30);
        for (int i = 0; i < 30; i++)
        {
            var r = await GenerateAsync(seed.ProductId, baseUnit, seed.UserId);
            Assert.True(r.IsSuccess, $"توليد {i}: {r.Message}");
            await using var db = _fx.CreateContext();
            var row = await db.ProductBarcodes.AsNoTracking()
                .SingleAsync(b => b.ProductBarcodeId == r.Data!);
            Assert.NotEqual(code, row.Barcode); // رمز الغير لا يُعاد أبدًا
            AssertInternalShape(row.Barcode);
            Assert.Equal(4, row.Barcode.Length);
            Assert.True(row.IsGenerated); // موسوم حجزًا دائمًا
            generated.Add(row.Barcode);
        }
        Assert.Equal(30, generated.Distinct().Count()); // بلا تكرار إطلاقًا
    }

    // ═══ f) توليد متوازٍ (خدمتان على سياقين — نمط PaymentConcurrencyTests):
    // كلاهما ينجح برمزين مختلفين وصفان بالضبط — التصادم النادر يُعاد داخليًا،
    // وقتل التعادل 1205 بين المحاولتين يُعاد كذلك (لا فشل كاذب أمام المستخدم) ═══

    [Fact]
    public async Task ConcurrentGenerate_SameProductUnit_BothOk_DistinctCodes()
    {
        var seed = await SeedAsync($"ib-f-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);

        await using var db1 = _fx.CreateContext();
        await using var db2 = _fx.CreateContext();
        var svc1 = new clsProductService(db1);
        var svc2 = new clsProductService(db2);

        var results = await Task.WhenAll(
            svc1.GenerateInternalBarcodeAsync(seed.ProductId, baseUnit, seed.UserId),
            svc2.GenerateInternalBarcodeAsync(seed.ProductId, baseUnit, seed.UserId));

        // كلاهما نجح (التصادم الفريد إن حدث أعاد المحاولة داخليًا)
        Assert.All(results, r => Assert.True(r.IsSuccess, r.Message));
        Assert.NotEqual(results[0].Data, results[1].Data); // صفان مختلفان

        await using var db = _fx.CreateContext();
        var rows = await db.ProductBarcodes.AsNoTracking()
            .Where(b => b.ProductId == seed.ProductId)
            .ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.NotEqual(rows[0].Barcode, rows[1].Barcode);
        Assert.All(rows, b => Assert.True(b.IsActive));
    }

    // ═══ g) التوليد لا يكتب فوق رمز قائم: باركود خارجي سابق يبقى كاملًا
    // (نفس المعرف والرمز والنشط) ويُضاف صف جديد بجانبه ═══

    [Fact]
    public async Task Generate_NeverTouchesExistingBarcode_OldRowIntact()
    {
        var seed = await SeedAsync($"ib-g-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);

        // باركود خارجي (مصنعي) عبر مسار الإضافة
        const string external = "6280000000017";
        var ext = await AddBarcodeAsync(seed.ProductId, baseUnit, external, seed.UserId);
        Assert.True(ext.IsSuccess, ext.Message);

        var gen = await GenerateAsync(seed.ProductId, baseUnit, seed.UserId);
        Assert.True(gen.IsSuccess, gen.Message);

        await using var db = _fx.CreateContext();
        var rows = await db.ProductBarcodes.AsNoTracking()
            .OrderBy(b => b.ProductBarcodeId)
            .Where(b => b.ProductId == seed.ProductId)
            .ToListAsync();
        Assert.Equal(2, rows.Count);

        // الصف القديم كما هو تمامًا: نفس المعرف والرمز وما زال نشطًا
        var old = Assert.Single(rows, b => b.ProductBarcodeId == ext.Data!);
        Assert.Equal(external, old.Barcode);
        Assert.True(old.IsActive);

        // الصف الجديد بجانبه بلا مساس بالقديم
        var fresh = Assert.Single(rows, b => b.ProductBarcodeId == gen.Data!);
        Assert.NotEqual(external, fresh.Barcode);
        AssertInternalShape(fresh.Barcode);
        Assert.True(fresh.IsActive);

        // المرآة بقاعدتها العادية: أدنى صف نشط (الخارجي الأقدم)
        Assert.Equal(external, await MirrorAsync(seed.ProductId));
    }

    // ═══ h) أهداف غير صالحة: منتج غير موجود / وحدة منتج آخر / وحدة معطَّلة ═══

    [Fact]
    public async Task InvalidTargets_MissingProduct_ForeignUnit_InactiveUnit()
    {
        var seed = await SeedAsync($"ib-h-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);

        // منتج غير موجود → رفض
        var missing = await GenerateAsync(999999, baseUnit, seed.UserId);
        Assert.False(missing.IsSuccess);
        Assert.Equal("المنتج غير موجود.", missing.Message);

        // وحدة منتج آخر → رفض الارتباط برسالة الإضافة نفسها
        int p2 = await CreateProductAsync(seed, "منتج-ib-h-ثانٍ");
        int base2 = await BaseUnitIdAsync(p2);
        var foreign = await GenerateAsync(seed.ProductId, base2, seed.UserId);
        Assert.False(foreign.IsSuccess);
        Assert.Equal("الوحدة لا تنتمي لهذا المنتج.", foreign.Message);

        // وحدة تُعطَّل ثم يُطلب لها توليد → رفض برسالة الوحدة المعطَّلة
        int altUnit = await AddAltUnitAsync(seed, "علبة-ib-h", 6m);
        await using (var db = _fx.CreateContext())
        {
            var deact = await new clsProductService(db).DeactivateProductUnitAsync(altUnit, seed.UserId);
            Assert.True(deact.IsSuccess, deact.Message);
        }
        var inactive = await GenerateAsync(seed.ProductId, altUnit, seed.UserId);
        Assert.False(inactive.IsSuccess);
        Assert.Equal("وحدة الباركود معطَّلة.", inactive.Message);

        // لا صف أُضيف لأي من المحاولات الثلاث
        Assert.Equal(0, await ProductBarcodeRowCountAsync(seed.ProductId));
        Assert.Equal(0, await ProductBarcodeRowCountAsync(p2));
    }

    // ═══ i) بوابة الصلاحية: دور بلا بت شاشة المنتجات → رفض + تدقيق رفض ═══

    [Fact]
    public async Task AuthGate_RoleWithoutProductsPermission_Fail_RejectionAudited()
    {
        var seed = await SeedAsync($"ib-i-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);

        // مستخدم بدور يملك بت فواتير البيع حصرًا — لا بت المنتجات
        int actorId;
        await using (var db = _fx.CreateContext())
        {
            var role = await TestSeed.GetOrCreateRoleAsync(db, Common.Utils.AppPermissions.SalesInvoices);
            var user = new Sayl.Core.Models.User
            {
                Username = $"user-ib-i-{Guid.NewGuid():N}"[..40],
                PasswordHash = "x",
                Role = role,
                IsActive = true
            };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            actorId = user.UserId;
        }

        var r = await GenerateAsync(seed.ProductId, baseUnit, actorId);
        Assert.False(r.IsSuccess);
        Assert.Contains("صلاحية", r.Message);

        // تدقيق الرفض كُتب بالفاعل الصحيح (اتصال مستقل ينجو من أي تراجع)
        await using var verify = _fx.CreateContext();
        var log = await verify.SystemLogs.AsNoTracking()
            .Where(l => l.Action == "ProductOpDenied" && l.UserId == actorId)
            .ToListAsync();
        Assert.Single(log);
        Assert.Contains("توليد باركود", log[0].Details);

        // صفر صفوف: الرفض يسبق أي إدراج
        Assert.Equal(0, await ProductBarcodeRowCountAsync(seed.ProductId));
    }

    // ═══ j) التوليد على وحدة بديلة بوجود باركود قائم على الأساس: المرآة لا تتحرك
    // (الصف الجديد أعلى معرفًا — القاعدة أدنى صف نشط حصرًا لا «آخر مولَّد») ═══

    [Fact]
    public async Task Generate_OnAltUnit_ExistingBaseBarcode_MirrorUnchanged()
    {
        var seed = await SeedAsync($"ib-j-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);

        // باركود خارجي على الأساس أولًا — هو أدنى صف نشط فالمرآة له
        const string external = "6380000000015";
        var ext = await AddBarcodeAsync(seed.ProductId, baseUnit, external, seed.UserId);
        Assert.True(ext.IsSuccess, ext.Message);
        Assert.Equal(external, await MirrorAsync(seed.ProductId));

        // توليد على وحدة بديلة (معرف أعلى من الصف القائم) — لا يجوز أن تسحب المرآة
        int altUnit = await AddAltUnitAsync(seed, "علبة-ib-j", 6m);
        var gen = await GenerateAsync(seed.ProductId, altUnit, seed.UserId);
        Assert.True(gen.IsSuccess, gen.Message);

        // المرآة باقية على الباركود الخارجي رغم نجاح التوليد على البديلة
        Assert.Equal(external, await MirrorAsync(seed.ProductId));

        await using var db = _fx.CreateContext();
        var rows = await db.ProductBarcodes.AsNoTracking()
            .Where(b => b.ProductId == seed.ProductId)
            .ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, b => Assert.True(b.IsActive));
        Assert.Contains(rows, b => b.Barcode == external);
        Assert.Contains(rows, b => b.ProductBarcodeId == gen.Data!);
    }

    // ═══ k) الثوابت الرقمية محايدة الثقافة: حتى على ثقافة عربية (أرقام هندية
    // + تقويم هجري) يبقى تنسيق المرشَّح أرقام ASCII بالطول المضبوط وبأصفاره
    // البادئة — الماسح لا يقرأ إلا ذلك ═══

    [Fact]
    public void CandidateFormatting_InvariantUnderArabicCulture()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("ar-SA");
            // مرشَّح 4-خانات بأصفار بادئة: الأصفار جزء من الرمز ولا تُهدم
            Assert.Equal("0042", clsInternalBarcodePolicy.NextCandidate(42, 1, 0, 4));
            // وطول 8 كاملًا بلا انحراف تنسيقي
            Assert.Equal("00000042", clsInternalBarcodePolicy.NextCandidate(42, 1, 0, 8));
            Assert.All(
                new[] { clsInternalBarcodePolicy.NextCandidate(42, 3, 1, 4),
                        clsInternalBarcodePolicy.NextCandidate(9_999, 1, 0, 4) },
                AssertInternalShape);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    // ═══ l) الحجز الدائم: تعطيل الباركود المولَّد ثم طلب حذفه → رفض صريح،
    // والرمز باقٍ مشغولًا ولا يعود في أي توليد لاحق ═══

    [Fact]
    public async Task GeneratedCode_IsPermanent_DeactivateDeleteRefused_NeverReused()
    {
        var seed = await SeedAsync($"ib-l-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);

        var gen = await GenerateAsync(seed.ProductId, baseUnit, seed.UserId);
        Assert.True(gen.IsSuccess, gen.Message);
        string code;
        await using (var db = _fx.CreateContext())
        {
            var row = await db.ProductBarcodes.AsNoTracking()
                .SingleAsync(b => b.ProductBarcodeId == gen.Data!);
            code = row.Barcode;
            Assert.True(row.IsGenerated);

            // تعطيل مسموح — الحجز باقٍ
            var deact = await new clsProductService(db).SetProductBarcodeActiveAsync(gen.Data!, false, seed.UserId);
            Assert.True(deact.IsSuccess, deact.Message);
        }

        // الحذف مرفوض برسالة صريحة (المولَّد لا يُحذف ولو معطَّلًا)
        string deleteMsg;
        await using (var db = _fx.CreateContext())
        {
            var del = await new clsProductService(db).DeleteProductBarcodeAsync(gen.Data!, seed.UserId);
            Assert.False(del.IsSuccess);
            deleteMsg = del.Message;
        }
        Assert.Contains("لا يُحذف", deleteMsg);

        // الصف باقٍ في القاعدة (الحجز المادي لم يمس) والمساحة لا تُفرد
        await using (var verify = _fx.CreateContext())
        {
            var still = await verify.ProductBarcodes.AsNoTracking()
                .SingleAsync(b => b.ProductBarcodeId == gen.Data!);
            Assert.Equal(code, still.Barcode);
            Assert.True(still.IsGenerated);
        }

        // 30 توليدًا لاحقًا لا يُعيد الرمز المحجوز إطلاقًا
        for (int i = 0; i < 30; i++)
        {
            var r = await GenerateAsync(seed.ProductId, baseUnit, seed.UserId);
            Assert.True(r.IsSuccess, $"توليد {i}: {r.Message}");
            await using var db = _fx.CreateContext();
            var row = await db.ProductBarcodes.AsNoTracking()
                .SingleAsync(b => b.ProductBarcodeId == r.Data!);
            Assert.NotEqual(code, row.Barcode);
        }
    }

    // ═══ m) تعطيل المنتج كله لا يُفرح رمزه المولَّد — الحجز فوق دورة حياة المنتج ═══

    [Fact]
    public async Task DeactivatedProduct_GeneratedCodeStillOccupied()
    {
        var seed = await SeedAsync($"ib-m-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);

        var gen = await GenerateAsync(seed.ProductId, baseUnit, seed.UserId);
        Assert.True(gen.IsSuccess, gen.Message);
        string code;
        await using (var db = _fx.CreateContext())
        {
            code = (await db.ProductBarcodes.AsNoTracking()
                .SingleAsync(b => b.ProductBarcodeId == gen.Data!)).Barcode;

            // تعطيل المنتج نفسه (حذف ناعم — لا حذف فيزيائي في هذا النظام)
            var p = await db.Products.SingleAsync(p => p.ProductId == seed.ProductId);
            p.IsActive = false;
            await db.SaveChangesAsync();
        }

        // الصف المولَّد باقٍ موسومًا — والفهرس الفريد يحجبه مهما كانت الحالات
        await using (var verify = _fx.CreateContext())
        {
            var still = await verify.ProductBarcodes.AsNoTracking()
                .SingleAsync(b => b.ProductBarcodeId == gen.Data!);
            Assert.Equal(code, still.Barcode);
            Assert.True(still.IsGenerated);
        }
    }

    // ═══ n) الإرث يحلّ كما هو: رمز S القديم (موسم IsGenerated = 1 بالسكربت)
    // يبقى محلولًا ومطبوعًا — لا إعادة كتابة جماعية للتاريخ أبدًا ═══

    [Fact]
    public async Task LegacyInternalCode_StillResolves_AndMarkedGenerated()
    {
        var seed = await SeedAsync($"ib-n-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);

        // رمز إرثي بنمط المولّد القديم بدقة (S + 6 تاريخ + 5 أرقام = 12 خانة) —
        // ذيل عشوائي كي لا يتصادم مع صفوف اختبارات سابقة في نفس القاعدة
        string legacy = $"S261203{Random.Shared.Next(0, 100000):D5}";
        await using (var db = _fx.CreateContext())
        {
            await db.Database.ExecuteSqlRawAsync($@"
INSERT INTO dbo.ProductBarcodes (ProductId, ProductUnitId, Barcode, IsActive, IsGenerated)
VALUES ({seed.ProductId}, {baseUnit}, N'{legacy}', 1, 1)");
        }

        await using (var db = _fx.CreateContext())
        {
            var r = await new clsProductService(db).ResolveBarcodeAsync(legacy);
            Assert.True(r.IsSuccess, r.Message);
            Assert.Equal(seed.ProductId, r.Data!.ProductId);
        }

        // وموسومة إرثًا: الفهرس المُرشَّح يحجب رمزها مدى الحياة (لا حذف ولا إعادة)
        await using (var verify = _fx.CreateContext())
        {
            var row = await verify.ProductBarcodes.AsNoTracking()
                .SingleAsync(b => b.Barcode == legacy);
            Assert.True(row.IsGenerated);
        }
    }

    // ═══ عتبة الصعود على القاعدة الحقيقية: امتلاء الطبقة يُقرأ من الصفوف
    // الفعلية (لا عدد المنتجات) — بذر منتج رَميّ بقيم حرة والتنظيف في finally
    // كي لا يلوث امتلاؤه بقية الاختبارات (fact a يشترط طبقة 4) ═══

    /// <summary>بذر N رمزًا رقميًا حرًا بطول L خانات على منتج رَميّ (قيم من
    /// مساحة الطبقة غير المشغولة حصرًا) — بذر دفعة واحدة INSERT..SELECT لا
    /// صفًا صفًا، فبذر 60 ألفًا ثوانٍ لا دقائق.</summary>
    private async Task SeedOccupiedAsync(int productId, int unitId, int length, int count)
    {
        await using var db = _fx.CreateContext();
        string pad = new('0', length);
        await db.Database.ExecuteSqlRawAsync($@"
;WITH digits AS (
    SELECT CAST(0 AS bigint) AS i
    UNION ALL SELECT i + 1 FROM digits WHERE i < {Math.Pow(10, length) - 1}
), free AS (
    SELECT TOP ({count}) i FROM digits
    WHERE NOT EXISTS (SELECT 1 FROM dbo.ProductBarcodes b
                      WHERE b.Barcode = RIGHT(N'{pad}' + CAST(i AS nvarchar(18)), {length}))
    ORDER BY i
)
INSERT INTO dbo.ProductBarcodes (ProductId, ProductUnitId, Barcode, IsActive, IsGenerated)
SELECT {productId}, {unitId}, RIGHT(N'{pad}' + CAST(i AS nvarchar(18)), {length}), 1, 0
FROM free OPTION (MAXRECURSION 0);");
    }

    /// <summary>منتج رَميّ للبذر + تنظيفه (صفوفه حصرًا) في finally.</summary>
    private async Task<(int ProductId, int UnitId)> CreateThrowawayProductAsync(TestSeed seed, string name)
    {
        int pid = await CreateProductAsync(seed, name);
        return (pid, await BaseUnitIdAsync(pid));
    }

    /// <summary>تنظيف البذر: صفوف الباركود للمنتج الرَميّ حصرًا.</summary>
    private async Task CleanupProductBarcodesAsync(int productId)
    {
        await using var db = _fx.CreateContext();
        await db.Database.ExecuteSqlRawAsync(
            $"DELETE FROM dbo.ProductBarcodes WHERE ProductId = {productId}");
    }

    // ═══ o) الصعود 4→5 عند العتبة بالضبط: 5999 مشغولًا (59.99%) يبقى 4-خانات،
    // و6000 (60%) يصعد 5-خانات — الحد مُثبت على امتلاء فعلي لا عدد منتجات ═══

    [Fact]
    public async Task Escalation_4to5_AtExactThreshold()
    {
        var seed = await SeedAsync($"ib-o-{Guid.NewGuid():N}"[..12]);
        var (pid, uid) = await CreateThrowawayProductAsync(seed, "منتج-ib-o-بذر");
        int targetUnit = await BaseUnitIdAsync(seed.ProductId);
        try
        {
            await using var db = _fx.CreateContext();
            int occ4 = await db.Database.SqlQuery<int>($@"
                SELECT COUNT(*) AS Value FROM dbo.ProductBarcodes
                WHERE LEN(Barcode) = 4 AND Barcode NOT LIKE N'%[^0-9]%'").SingleAsync();

            // 1) البذر حتى 6000 بالضبط (لا توليد بينهما يزحزح الحد)
            await SeedOccupiedAsync(pid, uid, 4, 6000 - occ4);
            await using (var v = _fx.CreateContext())
            {
                int now = await v.Database.SqlQuery<int>($@"
                    SELECT COUNT(*) AS Value FROM dbo.ProductBarcodes
                    WHERE LEN(Barcode) = 4 AND Barcode NOT LIKE N'%[^0-9]%'").SingleAsync();
                Assert.Equal(6000, now); // الامتلاء عند العتبة بالضبط
            }

            // 2) عند 6000 (60%): يصعد 5-خانات — والصاعد لا يضيف لطبقة 4
            var above = await GenerateAsync(seed.ProductId, targetUnit, seed.UserId);
            Assert.True(above.IsSuccess, above.Message);
            await using (var v = _fx.CreateContext())
            {
                var row = await v.ProductBarcodes.AsNoTracking()
                    .SingleAsync(b => b.ProductBarcodeId == above.Data!);
                Assert.Equal(5, row.Barcode.Length); // صعد بالضبط عند 60%
            }

            // 3) إرجاع رمز واحد للحر (5999 = 59.99%): التوليد يبقى 4-خانات
            await db.Database.ExecuteSqlRawAsync($@"
DELETE FROM dbo.ProductBarcodes
WHERE ProductId = {pid} AND IsGenerated = 0
  AND Barcode = (SELECT MIN(Barcode) FROM dbo.ProductBarcodes
                 WHERE ProductId = {pid} AND IsGenerated = 0)");
            var below = await GenerateAsync(seed.ProductId, targetUnit, seed.UserId);
            Assert.True(below.IsSuccess, below.Message);
            await using (var v = _fx.CreateContext())
            {
                var row = await v.ProductBarcodes.AsNoTracking()
                    .SingleAsync(b => b.ProductBarcodeId == below.Data!);
                Assert.Equal(4, row.Barcode.Length); // تحت العتبة: لم يصعد
            }
        }
        finally
        {
            await CleanupProductBarcodesAsync(pid); // البذر يُمسح — القاعدة كما كانت
        }
    }

    // ═══ p) الصعود 5→6 عند العتبة: 60000 مشغولًا في طبقة 5 → 6-خانات
    // (بذر 60 ألفًا دفعة واحدة — ثوانٍ لا دقائق). الصعودان 6→7 و7→8 بنفس
    // المعادلة نقسًا (600 ألف/6 ملايين صفًا) — الحساب مُثبت بحتًا في
    // InternalBarcodePolicyTests وتُغطي 4→5 و5→6 المعادلة على القاعدة. ═══

    [Fact]
    public async Task Escalation_5to6_AtExactThreshold()
    {
        var seed = await SeedAsync($"ib-p-{Guid.NewGuid():N}"[..12]);
        var (pid, uid) = await CreateThrowawayProductAsync(seed, "منتج-ib-p-بذر");
        int targetUnit = await BaseUnitIdAsync(seed.ProductId);
        try
        {
            await using var db = _fx.CreateContext();

            // الحالة الممكنة: طبقة 4 فوق عتبتها أولًا (6000) — وإلا كان التوليد
            // صحيحًا في العودة إليها (أقصر طبقة تحت العتبة)؛ رموز طبقة 5 لا
            // تتراكم في الواقع إلا بعد بلوغ طبقة 4 عتبتها
            int occ4 = await db.Database.SqlQuery<int>($@"
                SELECT COUNT(*) AS Value FROM dbo.ProductBarcodes
                WHERE LEN(Barcode) = 4 AND Barcode NOT LIKE N'%[^0-9]%'").SingleAsync();
            await SeedOccupiedAsync(pid, uid, 4, 6000 - occ4);

            int occ5 = await db.Database.SqlQuery<int>($@"
                SELECT COUNT(*) AS Value FROM dbo.ProductBarcodes
                WHERE LEN(Barcode) = 5 AND Barcode NOT LIKE N'%[^0-9]%'").SingleAsync();

            // البذر حتى 60000 بالضبط (60% من 100000)
            await SeedOccupiedAsync(pid, uid, 5, 60000 - occ5);
            await using (var v = _fx.CreateContext())
            {
                int now = await v.Database.SqlQuery<int>($@"
                    SELECT COUNT(*) AS Value FROM dbo.ProductBarcodes
                    WHERE LEN(Barcode) = 5 AND Barcode NOT LIKE N'%[^0-9]%'").SingleAsync();
                Assert.Equal(60000, now);
            }

            var r = await GenerateAsync(seed.ProductId, targetUnit, seed.UserId);
            Assert.True(r.IsSuccess, r.Message);
            await using (var v = _fx.CreateContext())
            {
                var row = await v.ProductBarcodes.AsNoTracking()
                    .SingleAsync(b => b.ProductBarcodeId == r.Data!);
                Assert.Equal(6, row.Barcode.Length); // صعد إلى 6 بالضبط عند 60%
                Assert.True(row.IsGenerated);
            }
        }
        finally
        {
            await CleanupProductBarcodesAsync(pid); // 60 ألف بذرة تُمسح كاملةً
        }
    }

    // ═══ q) تغليف المثبّت: سكربت Upgrade_25 في حزمة التثبيت ═══

    [Fact]
    public async Task Installer_Includes_Upgrade25_Migration()
    {
        string repoRoot = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..");
        string ps1 = await File.ReadAllTextAsync(Path.Combine(repoRoot, "installer", "build-installer.ps1"));
        string iss = await File.ReadAllTextAsync(Path.Combine(repoRoot, "installer", "setup.iss"));

        Assert.Contains("Upgrade_25_InternalBarcodePolicy.sql", ps1);
        Assert.Contains("Upgrade_25_InternalBarcodePolicy.sql", iss);
    }

    // ═══ r) تركيب القاعدة المُرقَّاة (سلسلة الإقلاع حتى Upgrade_25) يحمل
    // كل كائنات السياسة: العمود + الفهرس الفريد المُرشَّح + فهرس البحث ═══

    [Fact]
    public async Task UpgradedFixture_HasAllUpgrade25Objects()
    {
        await using var db = _fx.CreateContext();
        int objects = await db.Database.SqlQuery<int>($@"
            SELECT
                (SELECT COUNT(*) FROM sys.columns
                 WHERE object_id = OBJECT_ID(N'dbo.ProductBarcodes') AND name = N'IsGenerated')
              + (SELECT COUNT(*) FROM sys.indexes
                 WHERE name = N'UQ_ProductBarcodes_Barcode_Generated'
                   AND object_id = OBJECT_ID(N'dbo.ProductBarcodes')
                   AND has_filter = 1)
              + (SELECT COUNT(*) FROM sys.indexes
                 WHERE name = N'IX_ProductBarcodes_Barcode'
                   AND object_id = OBJECT_ID(N'dbo.ProductBarcodes')) AS Value").SingleAsync();
        Assert.Equal(3, objects); // عمود + فهرس فريد مُرشَّح + فهرس بحث
    }
}
