using System.Globalization;
using Common.Results;
using Microsoft.EntityFrameworkCore;
using Sayl.Core.Data;
using Sayl.Core.Services;
using Xunit;

namespace Sayl.Tests;

/// <summary>
/// M4 — التوليد الداخلي للباركود على clsProductService: مولّد الرمز
/// «S + تاريخ المتجر + 5 أرقام» (ASCII حصرًا ليقرأه Code128 — محايد الثقافة
/// مثبَّتًا)، ومسار GenerateInternalBarcodeAsync بإعادة المحاولة عند التصادم
/// (الفهرس الفريد سلطة نهائية — لا فحص مسبق)، والتوليد يضيف صفًا فقط فلا يمسّ
/// رمزًا قائمًا، وبوابات التحقق (منتج/وحدة/وحدة معطَّلة/صلاحية) بنفس رسائل
/// AddProductBarcodeAsync ما عدا بوابة الوحدة المعطَّلة المضافة عمدًا.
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

    /// <summary>وحدة إدخال بديلة عبر مسار الإنتاج (AddProductUnitAsync).</summary>
    private async Task<int> AddAltUnitAsync(TestSeed seed, string name, decimal factor)
    {
        await using var db = _fx.CreateContext();
        var r = await new clsProductService(db).AddProductUnitAsync(
            seed.ProductId, name, factor, null, seed.UserId);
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
        int maxAttempts = 5, Func<string>? codeFactory = null)
    {
        await using var db = _fx.CreateContext();
        return await new clsProductService(db).GenerateInternalBarcodeAsync(
            productId, unitId, actorUserId, maxAttempts, codeFactory);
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

    /// <summary>شكل الرمز الداخلي: 12 خانة، «S» أولًا، ثم 11 رقمًا ASCII حصرًا
    /// (‎\d في .NET يطابق أرقامًا يونيكودية أيضًا — الفحص هنا مدى ASCII صريح).</summary>
    private static void AssertInternalShape(string code)
    {
        Assert.Equal(12, code.Length);
        Assert.Equal('S', code[0]);
        Assert.All(code[1..], c => Assert.True(c is >= '0' and <= '9', $"غير ASCII رقمي: {c}"));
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

        // الشكل: S + 11 رقمًا ASCII (يقرأه أي ماسح Code128)
        AssertInternalShape(code);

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

    // ═══ d) تصادم ثم نجاح: codeFactory يُعيد رمزًا مسجَّلًا ثم رمزًا فريدًا —
    // محاولتان بالضبط (غلاف عَدّ)، الصف النهائي بالرمز الفريد بلا مكرر ═══

    [Fact]
    public async Task CollisionRetry_SecondAttemptWins_ExactlyTwoAttempts()
    {
        var seed = await SeedAsync($"ib-d-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);

        // رمز مسجَّل مسبقًا (يصطدم به فحص الفهرس) ورمز فريد للمحاولة الثانية
        const string registered = "9191000000011";
        const string fresh = "9191000000022";
        var pre = await AddBarcodeAsync(seed.ProductId, baseUnit, registered, seed.UserId);
        Assert.True(pre.IsSuccess, pre.Message);
        Assert.Equal(1, await ProductBarcodeRowCountAsync(seed.ProductId));

        int attempts = 0;
        var r = await GenerateAsync(seed.ProductId, baseUnit, seed.UserId, codeFactory: () =>
        {
            attempts++;
            return attempts == 1 ? registered : fresh;
        });

        // نجاح بعد محاولتين بالضبط — الرمز النهائي هو الفريد
        Assert.True(r.IsSuccess, r.Message);
        Assert.Equal(2, attempts);

        await using var db = _fx.CreateContext();
        var byCode = await db.ProductBarcodes.AsNoTracking()
            .Where(b => b.Barcode == fresh)
            .ToListAsync();
        Assert.Single(byCode); // بلا صفوف مكررة بالرمز الفريد

        var rows = await db.ProductBarcodes.AsNoTracking()
            .Where(b => b.ProductId == seed.ProductId)
            .ToListAsync();
        Assert.Equal(2, rows.Count); // المسجَّل + المولَّد فقط
        Assert.Contains(rows, b => b.Barcode == registered && b.IsActive);
        Assert.Contains(rows, b => b.ProductBarcodeId == r.Data! && b.Barcode == fresh && b.IsActive);
    }

    // ═══ e) نُفدت المحاولات: مصنع يُعيد رمزًا مسجَّلًا دائمًا → فشل برسالة
    // التعذر وصفر صفوف جديدة ═══

    [Fact]
    public async Task ExhaustedRetries_AlwaysColliding_Fail_NoNewRows()
    {
        var seed = await SeedAsync($"ib-e-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);

        const string registered = "9291000000011";
        var pre = await AddBarcodeAsync(seed.ProductId, baseUnit, registered, seed.UserId);
        Assert.True(pre.IsSuccess, pre.Message);
        int before = await ProductBarcodeRowCountAsync(seed.ProductId);

        int attempts = 0;
        var r = await GenerateAsync(seed.ProductId, baseUnit, seed.UserId, codeFactory: () =>
        {
            attempts++;
            return registered; // تصادم حتمي كل مرة
        });

        Assert.False(r.IsSuccess);
        Assert.Contains("تعذر توليد باركود فريد", r.Message);
        Assert.Equal(5, attempts); // maxAttempts الافتراضي نُفد كاملًا
        Assert.Equal(before, await ProductBarcodeRowCountAsync(seed.ProductId)); // صفر صفوف جديدة

        // تدقيق الاستنفاد كُتب بالفاعل الصحيح على اتصال مستقل ينجو من كل التراجعات
        await using var verify = _fx.CreateContext();
        var log = await verify.SystemLogs.AsNoTracking()
            .Where(l => l.Action == "GenerateInternalBarcodeExhausted" && l.UserId == seed.UserId)
            .ToListAsync();
        Assert.Single(log);
        Assert.Contains($"للمنتج رقم {seed.ProductId} بعد", log[0].Details);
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

    // ═══ k) مولّد الرمز محايد الثقافة: حتى على ثقافة عربية (أرقام هندية +
    // تقويم هجري افتراضيًا) يبقى الخرج S + تاريخ غريغوري + أرقام ASCII —
    // الماسح لا يقرأ إلا ذلك (اختبار متزامن صرف: المصنع بلا await) ═══

    [Fact]
    public void GenerateInternalBarcodeCode_InvariantUnderArabicCulture()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("ar-SA");
            string code = clsProductService.GenerateInternalBarcodeCode(new DateTime(2026, 12, 3));
            AssertInternalShape(code);
            Assert.StartsWith("S261203", code); // التاريخ غريغوري مثبَّت لا هجري
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }
}
