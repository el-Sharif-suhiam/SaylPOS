using Common.DTOs;
using Common.Results;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Sayl.Core.Data;
using Sayl.Core.Services;
using Xunit;

namespace Sayl.Tests;

/// <summary>
/// المرحلة 7 — منطق أعمال الباركودات على clsProductService: المسار الوحيد
/// لحلّ الباركود (ResolveBarcodeAsync) بحالاته المميزة (مجهول/باركود معطَّل/
/// منتج معطَّل/وحدة معطَّلة/صالح)، وإدارة الباركودات (سرد/إضافة/تعطيل/حذف/
/// إعادة تنشيط) برسائلها العربية وحاجزَي التكرار (فحص مسبق + فهرس فريد
/// مُرشَّح في المحرك)، وصيانة المرآة Products.Barcode (أدنى صف نشط)،
/// وتكامل الإنشاء/التعديل والبحث الفُضّي، وحفظ الأصفار البادئة، وسباق
/// الإضافة المتوازي على قاعدة SQL حقيقية. نمط MultiUnitTests: سياق جديد
/// لكل عملية (كما في الإنتاج) وبذر مرجعي عبر TestSeed.
/// </summary>
[Collection("database")]
public class ProductBarcodeServiceTests
{
    private readonly DatabaseFixture _fx;
    public ProductBarcodeServiceTests(DatabaseFixture fx) => _fx = fx;

    // ───────────────── أدوات مساعدة (سياق جديد لكل عملية — كما في الإنتاج) ─────────────────

    private async Task<TestSeed> SeedAsync(string marker)
    {
        await using var db = _fx.CreateContext();
        var seed = await TestSeed.SeedAsync(db, marker);
        // المنتج المبذور أُنشئ بعد سريان Upgrade_20 في الفيكسر فلا صف أساس
        // له حتى يمرّ مسار الإقلاع الحقيقي (وحدات قبل باركودات) — ما يفعله
        // Program.cs لأي قاعدة قائمة عند إقلاعها
        await new clsProductService(db).EnsureProductUnitsSchemaAsync();
        return seed;
    }

    /// <summary>معرف صف أساس منتج (حارس الترحيل في 20/الإقلاع يكمله دائمًا).</summary>
    private async Task<int> BaseUnitIdAsync(int productId)
    {
        await using var db = _fx.CreateContext();
        return await db.ProductUnits.AsNoTracking()
            .Where(u => u.ProductId == productId && u.IsBase)
            .Select(u => u.ProductUnitId)
            .SingleAsync();
    }

    /// <summary>منتج ثانٍ عبر مسار الإنتاج (AddNewProductAsync) — ينشئ صف
    /// الأساس والمخزون الابتدائي معه، فبوابات الإضافة عليه تعمل كما هي.
    /// المنتج المخزني يشترط وحدة أساس نصية عند الحد (تحقق المرحلة 6).</summary>
    private async Task<int> CreateProductAsync(TestSeed actor, string name)
    {
        await using var db = _fx.CreateContext();
        var r = await new clsProductService(db).AddNewProductAsync(new DtoProduct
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

    /// <summary>وحدة إدخال بديلة لمنتج غير المبذور — نفس مسار الإنتاج
    /// (AddProductUnitAsync) فبوابات الوحدة تعمل كما هي.</summary>
    private async Task<int> AddAltUnitForAsync(TestSeed actor, int productId, string name, decimal factor)
    {
        await using var db = _fx.CreateContext();
        var r = await new clsProductService(db).AddProductUnitAsync(
            productId, name, factor, actor.UserId);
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

    private async Task<Result<int>> AddBarcodeAsync(int productId, int unitId, string? code, int actorUserId)
    {
        await using var db = _fx.CreateContext();
        return await new clsProductService(db).AddProductBarcodeAsync(productId, unitId, code, actorUserId);
    }

    private async Task<Result<DtoBarcodeResolution>> ResolveAsync(string? code)
    {
        await using var db = _fx.CreateContext();
        return await new clsProductService(db).ResolveBarcodeAsync(code);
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

    /// <summary>عدد صفوف الباركود برمز معين عبر القاعدة كلها (خارج سياق الخدمة).</summary>
    private async Task<int> CountRowsAsync(string code)
    {
        await using var db = _fx.CreateContext();
        return await db.ProductBarcodes.AsNoTracking()
            .Where(b => b.Barcode == code)
            .CountAsync();
    }

    // ═══ a) ثلاثة باركودات على منتج واحد (وحدة الأساس): السرد والحل والمرآة ═══

    [Fact]
    public async Task MultipleBarcodes_OneProduct_AllResolve_MirrorIsLowestId()
    {
        var seed = await SeedAsync($"pb-a-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);

        var r1 = await AddBarcodeAsync(seed.ProductId, baseUnit, "1111000000011", seed.UserId);
        var r2 = await AddBarcodeAsync(seed.ProductId, baseUnit, "1111000000022", seed.UserId);
        var r3 = await AddBarcodeAsync(seed.ProductId, baseUnit, "1111000000033", seed.UserId);
        Assert.True(r1.IsSuccess, r1.Message);
        Assert.True(r2.IsSuccess, r2.Message);
        Assert.True(r3.IsSuccess, r3.Message);

        // السرد: 3 صفوف نشطة مرتبة برقم الصف، والوحدة محمَّلة
        await using (var db = _fx.CreateContext())
        {
            var list = await new clsProductService(db).GetProductBarcodesAsync(seed.ProductId);
            Assert.True(list.IsSuccess, list.Message);
            Assert.Equal(3, list.Data!.Count);
            Assert.All(list.Data, b => Assert.True(b.IsActive));
            Assert.Equal(new[] { r1.Data, r2.Data, r3.Data }, list.Data.Select(b => b.ProductBarcodeId));
            Assert.All(list.Data, b =>
            {
                Assert.True(b.UnitIsBase);
                Assert.Equal(1m, b.UnitFactorToBase);
            });
        }

        // الحل: كل رمز صالح للمنتج نفسه
        foreach (var code in new[] { "1111000000011", "1111000000022", "1111000000033" })
        {
            var res = await ResolveAsync(code);
            Assert.True(res.IsSuccess, res.Message);
            Assert.Equal(seed.ProductId, res.Data!.ProductId);
            Assert.Equal(code, res.Data!.Barcode);
            Assert.True(res.Data!.UnitIsBase);
        }

        // المرآة: الصف النشط صاحب أدنى معرف
        Assert.Equal("1111000000011", await MirrorAsync(seed.ProductId));
    }

    // ═══ b) باركود على الأساس وباركود على وحدة بديلة: كلٌّ يحلّ بلقطته الخاصة ═══

    [Fact]
    public async Task Barcodes_OnDifferentUnits_ResolveWithOwnUnitSnapshot()
    {
        var seed = await SeedAsync($"pb-b-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);
        int cartonUnit = await AddAltUnitAsync(seed, "كرتون-pb-b", 12m);

        var rA = await AddBarcodeAsync(seed.ProductId, baseUnit, "2222000000011", seed.UserId);
        var rB = await AddBarcodeAsync(seed.ProductId, cartonUnit, "2222000000022", seed.UserId);
        Assert.True(rA.IsSuccess, rA.Message);
        Assert.True(rB.IsSuccess, rB.Message);

        var resA = await ResolveAsync("2222000000011");
        var resB = await ResolveAsync("2222000000022");
        Assert.True(resA.IsSuccess, resA.Message);
        Assert.True(resB.IsSuccess, resB.Message);

        // الأساس: لقطة صف الأساس
        Assert.True(resA.Data!.UnitIsBase);
        Assert.Equal(1m, resA.Data!.UnitFactorToBase);
        Assert.Equal("وحدة", resA.Data!.UnitName); // بذر TestSeed بلا Unit — الأساس بالافتراضي

        // البديل: لقطة وحدة الإدخال (الاسم والمعامل وغير الأساس)
        Assert.False(resB.Data!.UnitIsBase);
        Assert.Equal("كرتون-pb-b", resB.Data!.UnitName);
        Assert.Equal(12m, resB.Data!.UnitFactorToBase);
        Assert.Equal(cartonUnit, resB.Data!.ProductUnitId);
    }

    // ═══ c) باركودات متعددة mapped إلى نفس الوحدة ═══

    [Fact]
    public async Task MultipleBarcodes_SameUnit_ShareUnitSnapshot()
    {
        var seed = await SeedAsync($"pb-c-{Guid.NewGuid():N}"[..12]);
        int bagUnit = await AddAltUnitAsync(seed, "كيس-pb-c", 5m);

        var r1 = await AddBarcodeAsync(seed.ProductId, bagUnit, "3333000000011", seed.UserId);
        var r2 = await AddBarcodeAsync(seed.ProductId, bagUnit, "3333000000022", seed.UserId);
        Assert.True(r1.IsSuccess, r1.Message);
        Assert.True(r2.IsSuccess, r2.Message);

        var res1 = await ResolveAsync("3333000000011");
        var res2 = await ResolveAsync("3333000000022");
        Assert.True(res1.IsSuccess, res1.Message);
        Assert.True(res2.IsSuccess, res2.Message);

        Assert.Equal(res1.Data!.ProductUnitId, res2.Data!.ProductUnitId);
        Assert.Equal("كيس-pb-c", res1.Data!.UnitName);
        Assert.Equal("كيس-pb-c", res2.Data!.UnitName);
        Assert.Equal(5m, res1.Data!.UnitFactorToBase);
        Assert.Equal(5m, res2.Data!.UnitFactorToBase);
        Assert.False(res1.Data!.UnitIsBase);
        Assert.False(res2.Data!.UnitIsBase);
    }

    // ═══ d) رفض التكرار عبر المنتجات: بالفحص وبالمحرك ═══

    [Fact]
    public async Task DuplicateBarcode_RejectedAcrossProducts_ByCheckAndByEngine()
    {
        var seed = await SeedAsync($"pb-d-{Guid.NewGuid():N}"[..12]);
        int p1 = seed.ProductId;
        int p2 = await CreateProductAsync(seed, "منتج-d-ثانٍ");
        int base1 = await BaseUnitIdAsync(p1);
        int base2 = await BaseUnitIdAsync(p2);

        var first = await AddBarcodeAsync(p1, base1, "4444000000011", seed.UserId);
        Assert.True(first.IsSuccess, first.Message);

        // الفحص المسبق: نفس الرمز على منتج آخر يُرفض بالرسالة العربية
        var second = await AddBarcodeAsync(p2, base2, "4444000000011", seed.UserId);
        Assert.False(second.IsSuccess);
        Assert.Equal("الباركود مستخدم لمنتج آخر.", second.Message);

        // القاعدة: صف واحد بالضبط بالرمز (الرفض لم يدخل شيئًا)
        Assert.Equal(1, await CountRowsAsync("4444000000011"));

        // مسار المحرك: إدراج خام يتجاوز الفحص — الفهرس الفريد المُرشَّح يرفض
        await using var rawDb = _fx.CreateContext();
        await Assert.ThrowsAnyAsync<SqlException>(() => rawDb.Database.ExecuteSqlRawAsync($@"
INSERT INTO dbo.ProductBarcodes (ProductId, ProductUnitId, Barcode, IsActive)
VALUES ({p2}, {base2}, N'4444000000011', 1)"));

        // لا صفوف مكررة بعد المحرك
        Assert.Equal(1, await CountRowsAsync("4444000000011"));
    }

    // ═══ e) الأصفار البادئة: نص لا رقم — تُحفظ عبر الإضافة والحل والمرآة ═══

    [Fact]
    public async Task LeadingZeros_PreservedThroughAddResolveMirror()
    {
        var seed = await SeedAsync($"pb-e-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);

        var r = await AddBarcodeAsync(seed.ProductId, baseUnit, "0001234567890", seed.UserId);
        Assert.True(r.IsSuccess, r.Message);

        var res = await ResolveAsync("0001234567890");
        Assert.True(res.IsSuccess, res.Message);
        Assert.Equal("0001234567890", res.Data!.Barcode); // الأصفار محفوظة في الحل
        Assert.Equal("0001234567890", await MirrorAsync(seed.ProductId)); // وفي المرآة

        await using var db = _fx.CreateContext();
        var list = await new clsProductService(db).GetProductBarcodesAsync(seed.ProductId);
        Assert.True(list.IsSuccess, list.Message);
        Assert.Equal("0001234567890", list.Data!.Single().Barcode);
    }

    // ═══ f) الحل تام المطابقة (لا بادئة ولا لاحقة) والبحث الفُضّي يجد جزء الرمز ═══

    [Fact]
    public async Task ExactLookup_NoPrefixOrSuffixMatch_FuzzyFragmentFinds()
    {
        var seed = await SeedAsync($"pb-f-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);

        var r = await AddBarcodeAsync(seed.ProductId, baseUnit, "12345", seed.UserId);
        Assert.True(r.IsSuccess, r.Message);

        // بادئة الرمز: لا مطابقة تامة — NotFound
        var pre = await ResolveAsync("1234");
        Assert.False(pre.IsSuccess);
        Assert.Equal("لا يوجد منتج بهذا الباركود.", pre.Message);

        // لاحقة الرمز: كذلك لا مطابقة
        var suf = await ResolveAsync("123456");
        Assert.False(suf.IsSuccess);
        Assert.Equal("لا يوجد منتج بهذا الباركود.", suf.Message);

        // البحث الفُضّي: جزء من الرمز يجد المنتج (EXISTS على باركودات نشطة)
        await using var db = _fx.CreateContext();
        var fuzzy = await new clsProductService(db).GetProductsListAsync("234");
        Assert.Contains(fuzzy, p => p.ProductId == seed.ProductId);
    }

    // ═══ g) تكامل الإنشاء: منتج بباركود من AddNewProductAsync يُوجد بالمسارين ═══

    [Fact]
    public async Task AddNewProduct_WithBarcode_FindableThroughNewAndLegacyPaths()
    {
        var seed = await SeedAsync($"pb-g-{Guid.NewGuid():N}"[..12]);

        await using (var db = _fx.CreateContext())
        {
            var r = await new clsProductService(db).AddNewProductAsync(new DtoProduct
            {
                Name = "منتج-g-مبذور",
                Unit = "قطعة",
                Type = "stock",
                BasePrice = 25m,
                CostPrice = 10m,
                Barcode = "6280000000007"
            }, seed.UserId);
            Assert.True(r.IsSuccess, r.Message);
        }

        // المسار الجديد: الحل صالح ومرتبط بصف أساس المنتج
        var res = await ResolveAsync("6280000000007");
        Assert.True(res.IsSuccess, res.Message);
        Assert.True(res.Data!.UnitIsBase);
        Assert.Equal(1m, res.Data!.UnitFactorToBase);

        // الغلاف الإرثي: نفس المنتج بنفس النص المحفوظ
        await using (var db = _fx.CreateContext())
        {
            var legacy = await new clsProductService(db).GetProductByBarcodeAsync("6280000000007");
            Assert.True(legacy.IsSuccess, legacy.Message);
            Assert.Equal(res.Data!.ProductId, legacy.Data!.ProductId);
            Assert.Equal("6280000000007", legacy.Data!.Barcode);

            // البحث الفُضّي يجده بجزء من رمزه
            var fuzzy = await new clsProductService(db).GetProductsListAsync("0000007");
            Assert.Contains(fuzzy, p => p.ProductId == res.Data!.ProductId);
        }

        // المرآة = الرمز (الصف الوحيد النشط)
        Assert.Equal("6280000000007", await MirrorAsync(res.Data!.ProductId));
    }

    // ═══ h) ربط وحدة لا تنتمي للمنتج / وحدة غير موجودة / وحدة معطَّلة ═══

    [Fact]
    public async Task ForeignOrMissingOrDeactivatedUnit_MappedCorrectly()
    {
        var seed = await SeedAsync($"pb-h-{Guid.NewGuid():N}"[..12]);
        int p2 = await CreateProductAsync(seed, "منتج-h-ثانٍ");
        int base2 = await BaseUnitIdAsync(p2);

        // وحدة منتج آخر → رفض الارتباط
        var foreign = await AddBarcodeAsync(seed.ProductId, base2, "5555000000011", seed.UserId);
        Assert.False(foreign.IsSuccess);
        Assert.Equal("الوحدة لا تنتمي لهذا المنتج.", foreign.Message);

        // معرف وحدة غير موجود → الرفض نفسه
        var missing = await AddBarcodeAsync(seed.ProductId, 999999, "5555000000022", seed.UserId);
        Assert.False(missing.IsSuccess);
        Assert.Equal("الوحدة لا تنتمي لهذا المنتج.", missing.Message);

        // وحدة تُعطَّل بعد إضافة باركود عليها → الحل يرفض برسالة الوحدة المعطَّلة
        int altUnit = await AddAltUnitAsync(seed, "علبة-pb-h", 6m);
        var ok = await AddBarcodeAsync(seed.ProductId, altUnit, "5555000000033", seed.UserId);
        Assert.True(ok.IsSuccess, ok.Message);

        await using (var db = _fx.CreateContext())
        {
            var deact = await new clsProductService(db).DeactivateProductUnitAsync(altUnit, seed.UserId);
            Assert.True(deact.IsSuccess, deact.Message);
        }

        var res = await ResolveAsync("5555000000033");
        Assert.False(res.IsSuccess);
        Assert.Equal("وحدة الباركود معطَّلة.", res.Message);
    }

    // ═══ i) منتج غير نشط: الحل يرفض برسالة المنتج ═══

    [Fact]
    public async Task InactiveProduct_ResolveFails_ProductInactiveMessage()
    {
        var seed = await SeedAsync($"pb-i-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);

        var r = await AddBarcodeAsync(seed.ProductId, baseUnit, "6666000000011", seed.UserId);
        Assert.True(r.IsSuccess, r.Message);

        await using (var db = _fx.CreateContext())
        {
            var deact = await new clsProductService(db).DeactivateProductAsync(seed.ProductId, seed.UserId);
            Assert.True(deact.IsSuccess, deact.Message);
        }

        var res = await ResolveAsync("6666000000011");
        Assert.False(res.IsSuccess);
        Assert.Equal("المنتج غير نشط.", res.Message);
    }

    // ═══ j) باركود معطَّل: رسالة مميزة عن غير الموجود ═══

    [Fact]
    public async Task InactiveBarcode_ResolveFails_BarcodeInactiveMessage()
    {
        var seed = await SeedAsync($"pb-j-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);

        var r = await AddBarcodeAsync(seed.ProductId, baseUnit, "7777000000011", seed.UserId);
        Assert.True(r.IsSuccess, r.Message);

        await using (var db = _fx.CreateContext())
        {
            var deact = await new clsProductService(db).DeactivateProductBarcodeAsync(r.Data!, seed.UserId);
            Assert.True(deact.IsSuccess, deact.Message);
        }

        var res = await ResolveAsync("7777000000011");
        Assert.False(res.IsSuccess);
        Assert.Equal("الباركود معطَّل.", res.Message);
    }

    // ═══ k) رمز مجهول: NotFound ═══

    [Fact]
    public async Task UnknownBarcode_Fails_NotFoundMessage()
    {
        var res = await ResolveAsync("9999999999999");
        Assert.False(res.IsSuccess);
        Assert.Equal("لا يوجد منتج بهذا الباركود.", res.Message);
    }

    // ═══ l) صيانة المرآة: إضافة/تعطيل/حذف معطَّل ═══

    [Fact]
    public async Task MirrorMaintenance_FallbackOnDeactivate_UnaffectedByInactiveDelete()
    {
        var seed = await SeedAsync($"pb-l-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);

        // منتج بذر بلا باركود — المرآة NULL إرثيًا، فالإضافة تكتبها
        Assert.Null(await MirrorAsync(seed.ProductId));
        var r1 = await AddBarcodeAsync(seed.ProductId, baseUnit, "8888000000011", seed.UserId);
        Assert.True(r1.IsSuccess, r1.Message);
        Assert.Equal("8888000000011", await MirrorAsync(seed.ProductId));

        // باركود ثانٍ: المرآة تبقى للأدنى معرفًا
        var r2 = await AddBarcodeAsync(seed.ProductId, baseUnit, "8888000000022", seed.UserId);
        Assert.True(r2.IsSuccess, r2.Message);
        Assert.Equal("8888000000011", await MirrorAsync(seed.ProductId));

        // تعطيل الأول: المرآة ترجع للنشط التالي
        await using (var db = _fx.CreateContext())
        {
            var deact = await new clsProductService(db).DeactivateProductBarcodeAsync(r1.Data!, seed.UserId);
            Assert.True(deact.IsSuccess, deact.Message);
        }
        Assert.Equal("8888000000022", await MirrorAsync(seed.ProductId));

        // حذف الصف المعطَّل (r1): المرآة لا تتأثر
        await using (var db = _fx.CreateContext())
        {
            var del = await new clsProductService(db).DeleteProductBarcodeAsync(r1.Data!, seed.UserId);
            Assert.True(del.IsSuccess, del.Message);
        }
        Assert.Equal("8888000000022", await MirrorAsync(seed.ProductId));

        // تعطيل الباقي: المرآة NULL (منتج بلا باركود نشط — حالة صالحة)
        await using (var db = _fx.CreateContext())
        {
            var deact2 = await new clsProductService(db).DeactivateProductBarcodeAsync(r2.Data!, seed.UserId);
            Assert.True(deact2.IsSuccess, deact2.Message);
        }
        Assert.Null(await MirrorAsync(seed.ProductId));
    }

    // ═══ m) صراع إعادة التنشيط: رمز حيَزه منتج آخر نشط ═══

    [Fact]
    public async Task Reactivation_ConflictWithOtherProduct_Fails()
    {
        var seed = await SeedAsync($"pb-m-{Guid.NewGuid():N}"[..12]);
        int base1 = await BaseUnitIdAsync(seed.ProductId);

        // منتج 1: رمز X ثم يُعطَّل
        var r1 = await AddBarcodeAsync(seed.ProductId, base1, "1212000000011", seed.UserId);
        Assert.True(r1.IsSuccess, r1.Message);
        await using (var db = _fx.CreateContext())
        {
            var deact = await new clsProductService(db).DeactivateProductBarcodeAsync(r1.Data!, seed.UserId);
            Assert.True(deact.IsSuccess, deact.Message);
        }

        // منتج 2 يسجل X نشطًا
        int p2 = await CreateProductAsync(seed, "منتج-m-ثانٍ");
        int base2 = await BaseUnitIdAsync(p2);
        var r2 = await AddBarcodeAsync(p2, base2, "1212000000011", seed.UserId);
        Assert.True(r2.IsSuccess, r2.Message);

        // إعادة تنشيط صف منتج 1 → رفض التكرار نفسه
        await using (var db = _fx.CreateContext())
        {
            var react = await new clsProductService(db).SetProductBarcodeActiveAsync(r1.Data!, true, seed.UserId);
            Assert.False(react.IsSuccess);
            Assert.Equal("الباركود مستخدم لمنتج آخر.", react.Message);
        }
    }

    // ═══ n) سباق إضافة متوازٍ بنفس الرمز: فائز واحد وصف واحد ═══

    [Fact]
    public async Task ConcurrentAdd_SameCode_DifferentProducts_ExactlyOneWins()
    {
        var seed = await SeedAsync($"pb-n-{Guid.NewGuid():N}"[..12]);
        int p1 = seed.ProductId;
        int p2 = await CreateProductAsync(seed, "منتج-n-ثانٍ");
        int base1 = await BaseUnitIdAsync(p1);
        int base2 = await BaseUnitIdAsync(p2);

        // خدمتان على سياقين (طرفيتان) — نفس نمط PaymentConcurrencyTests
        await using var db1 = _fx.CreateContext();
        await using var db2 = _fx.CreateContext();
        var svc1 = new clsProductService(db1);
        var svc2 = new clsProductService(db2);

        var results = await Task.WhenAll(
            svc1.AddProductBarcodeAsync(p1, base1, "1313000000011", seed.UserId),
            svc2.AddProductBarcodeAsync(p2, base2, "1313000000011", seed.UserId));

        // فائز واحد بالضبط — والخاسر برسالة التكرار (الفهرس هو السلطة النهائية)
        Assert.Equal(1, results.Count(r => r.IsSuccess));
        Assert.Equal(1, results.Count(r => !r.IsSuccess && r.Message == "الباركود مستخدم لمنتج آخر."));

        // القاعدة: صف واحد بالضبط بالرمز
        Assert.Equal(1, await CountRowsAsync("1313000000011"));
    }

    // ═══ o) الفراغ يُرفض والمدخل المبطَّن يُطبَّع ═══

    [Fact]
    public async Task EmptyWhitespace_Rejected_PaddedInputNormalized()
    {
        var seed = await SeedAsync($"pb-o-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);

        var empty = await AddBarcodeAsync(seed.ProductId, baseUnit, "", seed.UserId);
        Assert.False(empty.IsSuccess);
        Assert.Equal("الباركود مطلوب.", empty.Message);

        var ws = await AddBarcodeAsync(seed.ProductId, baseUnit, "   ", seed.UserId);
        Assert.False(ws.IsSuccess);
        Assert.Equal("الباركود مطلوب.", ws.Message);

        // المبطَّن يُخزَّن مقصوصًا — يُوجد بالرمز النظيف وبالمطبَّع من الواجهة
        // (رمز فريد للاختبار — فحص التكرار عالمي عبر المنتجات والاختبارات)
        var r = await AddBarcodeAsync(seed.ProductId, baseUnit, " 9876543210987 ", seed.UserId);
        Assert.True(r.IsSuccess, r.Message);

        var clean = await ResolveAsync("9876543210987");
        Assert.True(clean.IsSuccess, clean.Message);
        Assert.Equal("9876543210987", clean.Data!.Barcode);

        var padded = await ResolveAsync(" 9876543210987 "); // الإدخال المبطَّن يُطبَّع أولًا
        Assert.True(padded.IsSuccess, padded.Message);

        Assert.Equal(1, await CountRowsAsync("9876543210987"));
    }

    // ═══ p) الاختيار المُرتَّب: النشط يفوز على التوأم المعطَّل لمنتج آخر ═══

    [Fact]
    public async Task Resolve_PrefersActiveRow_WhenInactiveTwinExistsOnOtherProduct()
    {
        var seed = await SeedAsync($"pb-p-{Guid.NewGuid():N}"[..12]);
        int baseA = await BaseUnitIdAsync(seed.ProductId);

        // المنتج A يسجل الرمز ثم يُعطِّله — الصف المعطَّل معفى من الفهرس
        // الفريد المُرشَّح فلا يمنع غيره من تسجيل الرمز نشطًا
        var rA = await AddBarcodeAsync(seed.ProductId, baseA, "1414000000011", seed.UserId);
        Assert.True(rA.IsSuccess, rA.Message);
        await using (var db = _fx.CreateContext())
        {
            var deact = await new clsProductService(db).DeactivateProductBarcodeAsync(rA.Data!, seed.UserId);
            Assert.True(deact.IsSuccess, deact.Message);
        }

        // المنتج B يسجل الرمز نفسه نشطًا (مسموح بإعفاء الفهرس)
        int pB = await CreateProductAsync(seed, "منتج-p-ثانٍ");
        int baseB = await BaseUnitIdAsync(pB);
        var rB = await AddBarcodeAsync(pB, baseB, "1414000000011", seed.UserId);
        Assert.True(rB.IsSuccess, rB.Message);

        // الحل يفضّل النشط حتمًا: صالح لـB — لا رسالة «الباركود معطَّل.»
        // (الاختيار غير المُرتَّب كان قد يمسك المعطَّل الأقدم فيرفض مسحًا صالحًا)
        var res = await ResolveAsync("1414000000011");
        Assert.True(res.IsSuccess, res.Message);
        Assert.Equal(pB, res.Data!.ProductId);
        Assert.True(res.Data!.BarcodeIsActive);
        Assert.Equal("1414000000011", res.Data!.Barcode);
    }

    // ═══ q) فرع التعديل: إعادة تنشيط الصف بوحدته المحفوظة (لا تنكير وحدة) ═══

    [Fact]
    public async Task UpdateProduct_ReactivatesSavedUnitRow_UnitNotSilentlyChanged()
    {
        var seed = await SeedAsync($"pb-q-{Guid.NewGuid():N}"[..12]);
        // منتج عبر مسار الإنتاج — وحدته معلومة (قطعة) فبوابة وحدة الأساس تمرّ
        int p = await CreateProductAsync(seed, "منتج-q-كامل");
        int alt = await AddAltUnitForAsync(seed, p, "كرتون-pb-q", 12m);

        // باركود على الوحدة البديلة ثم يُعطَّل — المرآة ترجع NULL
        var r = await AddBarcodeAsync(p, alt, "1515000000011", seed.UserId);
        Assert.True(r.IsSuccess, r.Message);
        await using (var db = _fx.CreateContext())
        {
            var deact = await new clsProductService(db).DeactivateProductBarcodeAsync(r.Data!, seed.UserId);
            Assert.True(deact.IsSuccess, deact.Message);
        }
        Assert.Null(await MirrorAsync(p));

        // التحديث بنفس الرمز يعيد تنشيط الصف بوحدته المحفوظة — وحدة الرمز
        // جزء من معناه المحفوظ فلا يُقلج إلى الأساس بصمت
        await using (var db = _fx.CreateContext())
        {
            var upd = await new clsProductService(db).UpdateProductAsync(new DtoProduct
            {
                ProductId = p,
                Barcode = "1515000000011"
            }, seed.UserId);
            Assert.True(upd.IsSuccess, upd.Message);
        }

        await using (var db = _fx.CreateContext())
        {
            var list = await new clsProductService(db).GetProductBarcodesAsync(p);
            Assert.True(list.IsSuccess, list.Message);
            var row = Assert.Single(list.Data!);
            Assert.True(row.IsActive);
            Assert.Equal(alt, row.ProductUnitId);      // الوحدة المحفوظة — لا الأساس
            Assert.Equal("كرتون-pb-q", row.UnitName);
            Assert.Equal(12m, row.UnitFactorToBase);
            Assert.False(row.UnitIsBase);
        }
        Assert.Equal("1515000000011", await MirrorAsync(p));
    }

    // ═══ r) فرع التعديل: رمز جديد كليًا يُربط بصف الأساس الحالي ═══

    [Fact]
    public async Task UpdateProduct_NewBarcode_InsertsOnCurrentBaseRow_MirrorSet()
    {
        var seed = await SeedAsync($"pb-r-{Guid.NewGuid():N}"[..12]);
        int p = await CreateProductAsync(seed, "منتج-r-كامل");

        // منتج بلا أي صفوف باركود: التحديث برمز جديد يُنشئ الصف على أساسه
        Assert.Equal(0, await ProductBarcodeRowCountAsync(p));

        await using (var db = _fx.CreateContext())
        {
            var upd = await new clsProductService(db).UpdateProductAsync(new DtoProduct
            {
                ProductId = p,
                Barcode = "1616000000011"
            }, seed.UserId);
            Assert.True(upd.IsSuccess, upd.Message);
        }

        int baseRow = await BaseUnitIdAsync(p);
        await using (var db = _fx.CreateContext())
        {
            var list = await new clsProductService(db).GetProductBarcodesAsync(p);
            Assert.True(list.IsSuccess, list.Message);
            var row = Assert.Single(list.Data!);
            Assert.True(row.IsActive);
            Assert.Equal("1616000000011", row.Barcode);
            Assert.Equal(baseRow, row.ProductUnitId); // مرتبط بالأساس الحالي
            Assert.True(row.UnitIsBase);
        }
        Assert.Equal("1616000000011", await MirrorAsync(p));
    }

    // ═══ s) فرع التعديل: المرآة تتبع قاعدة أدنى صف نشط كمسار CRUD ═══

    [Fact]
    public async Task UpdateProduct_MirrorFollowsLowestActiveId_NotNecessarilySentCode()
    {
        var seed = await SeedAsync($"pb-s-{Guid.NewGuid():N}"[..12]);
        int p = await CreateProductAsync(seed, "منتج-s-كامل");
        int baseRow = await BaseUnitIdAsync(p);
        int alt = await AddAltUnitForAsync(seed, p, "كرتون-pb-s", 12m);

        // صفان نشطان: id الأدنى = X على البديل، id الأعلى = Y على الأساس —
        // المرآة للنشط الأدنى معرفًا (X) كما في مسار CRUD
        var rx = await AddBarcodeAsync(p, alt, "1717000000011", seed.UserId);
        var ry = await AddBarcodeAsync(p, baseRow, "1717000000022", seed.UserId);
        Assert.True(rx.IsSuccess, rx.Message);
        Assert.True(ry.IsSuccess, ry.Message);
        Assert.True(rx.Data! < ry.Data!, "ترتيب الإنشاء يجب أن يعطي X المعرف الأدنى");
        Assert.Equal("1717000000011", await MirrorAsync(p));

        // التحديث برمز Y (نشط أصلًا): لا عمل على الصف — والمرآة تبقى X
        // (أدنى صف نشط) لا Y: حساب المرآة في مسار التعديل مطابق لقاعدة CRUD
        await using (var db = _fx.CreateContext())
        {
            var upd = await new clsProductService(db).UpdateProductAsync(new DtoProduct
            {
                ProductId = p,
                Barcode = "1717000000022"
            }, seed.UserId);
            Assert.True(upd.IsSuccess, upd.Message);
        }
        Assert.Equal("1717000000011", await MirrorAsync(p));

        await using (var db = _fx.CreateContext())
        {
            var list = await new clsProductService(db).GetProductBarcodesAsync(p);
            Assert.True(list.IsSuccess, list.Message);
            Assert.Equal(2, list.Data!.Count);
            var x = list.Data!.Single(b => b.Barcode == "1717000000011");
            var y = list.Data!.Single(b => b.Barcode == "1717000000022");
            Assert.True(x.IsActive && y.IsActive);       // كلاهما نشط — لا صف قُلص
            Assert.Equal(alt, x.ProductUnitId);          // وحدتا الرمزين لم تُمسّا
            Assert.Equal(baseRow, y.ProductUnitId);
        }
    }

    // ═══ pb-t) الحالات المجهولة: null/فراغ أبيض → رفض «الباركود مطلوب.» ═══
    // (الحارس يسبق أي قراءة في القاعدة — بلا بذر)

    [Fact]
    public async Task Resolve_NullOrWhitespace_Fails_Required()
    {
        var nullCase = await ResolveAsync(null);
        Assert.False(nullCase.IsSuccess);
        Assert.Equal("الباركود مطلوب.", nullCase.Message);

        var emptyCase = await ResolveAsync("");
        Assert.False(emptyCase.IsSuccess);
        Assert.Equal("الباركود مطلوب.", emptyCase.Message);

        var blankCase = await ResolveAsync("   ");
        Assert.False(blankCase.IsSuccess);
        Assert.Equal("الباركود مطلوب.", blankCase.Message);
    }

    // ═══ pb-u) بوابات الصلاحية على عمليات CRUD الأربع: دور بلا بت شاشة
    // المنتجات → رفض كل عملية بلا أي كتابة (نمط بوابة التوليد في المilestone 4) ═══

    [Fact]
    public async Task AuthGates_RoleWithoutProductsPermission_AllCrudRefused()
    {
        var seed = await SeedAsync($"pb-u-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);

        // مستخدم بدور يملك بت فواتير البيع حصرًا — لا بت المنتجات
        int actorId;
        await using (var db = _fx.CreateContext())
        {
            var role = await TestSeed.GetOrCreateRoleAsync(db, Common.Utils.AppPermissions.SalesInvoices);
            var user = new Sayl.Core.Models.User
            {
                Username = $"user-pb-u-{Guid.NewGuid():N}"[..40],
                PasswordHash = "x",
                Role = role,
                IsActive = true
            };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            actorId = user.UserId;
        }

        // إضافة باركود → رفض
        var add = await AddBarcodeAsync(seed.ProductId, baseUnit, "7770000000017", actorId);
        Assert.False(add.IsSuccess);
        Assert.Contains("صلاحية", add.Message);

        // صف موجود (بالفاعل المصرَّح) لاختبار بقية العمليات عليه
        const string code = "7770000000018";
        var pre = await AddBarcodeAsync(seed.ProductId, baseUnit, code, seed.UserId);
        Assert.True(pre.IsSuccess, pre.Message);

        // تعطيل → رفض
        await using (var db = _fx.CreateContext())
        {
            var deact = await new clsProductService(db).DeactivateProductBarcodeAsync(pre.Data!, actorId);
            Assert.False(deact.IsSuccess);
            Assert.Contains("صلاحية", deact.Message);
        }

        // تفعيل → رفض
        await using (var db = _fx.CreateContext())
        {
            var activate = await new clsProductService(db).SetProductBarcodeActiveAsync(pre.Data!, true, actorId);
            Assert.False(activate.IsSuccess);
            Assert.Contains("صلاحية", activate.Message);
        }

        // حذف → رفض
        await using (var db = _fx.CreateContext())
        {
            var del = await new clsProductService(db).DeleteProductBarcodeAsync(pre.Data!, actorId);
            Assert.False(del.IsSuccess);
            Assert.Contains("صلاحية", del.Message);
        }

        // لا كتابة أية عملية مرفوضة: الصف الوحيد كما هو تمامًا (نشط)
        Assert.Equal(1, await ProductBarcodeRowCountAsync(seed.ProductId));
        await using (var verify = _fx.CreateContext())
        {
            var row = await verify.ProductBarcodes.AsNoTracking()
                .SingleAsync(b => b.ProductId == seed.ProductId);
            Assert.True(row.IsActive);
            Assert.Equal(code, row.Barcode);
        }
    }

    // ═══ pb-v) المرحلة 6: لا باركود نشط فوق وحدة معطَّلة — الإضافة مرفوضة
    // برسالة الوحدة المعطَّلة نفسها وصفر صفوف جديدة ═══

    [Fact]
    public async Task AddBarcode_OnInactiveUnit_Refused_NoRowCreated()
    {
        var seed = await SeedAsync($"pb-v-{Guid.NewGuid():N}"[..12]);
        int altUnit = await AddAltUnitAsync(seed, "علبة-pb-v", 6m);
        int before = await ProductBarcodeRowCountAsync(seed.ProductId);

        await using (var db = _fx.CreateContext())
        {
            var deact = await new clsProductService(db).DeactivateProductUnitAsync(altUnit, seed.UserId);
            Assert.True(deact.IsSuccess, deact.Message);
        }

        var r = await AddBarcodeAsync(seed.ProductId, altUnit, $"pbv{Guid.NewGuid():N}"[..12], seed.UserId);
        Assert.False(r.IsSuccess);
        Assert.Equal("وحدة الباركود معطَّلة.", r.Message);
        Assert.Equal(before, await ProductBarcodeRowCountAsync(seed.ProductId)); // صفر صفوف جديدة
    }

    // ═══ pb-w) المرحلة 6 — دورة الحياة الكاملة: تعطيل وحدة فوق صف نشط →
    // الواجهة ترى UnitIsActive=false والحل يرفض والتعطيل يبقى مسموحًا
    // وإعادة التنشيط فوق وحدة ميتة مرفوضة وإحياء الوحدة يفتح التنشيط ═══

    [Fact]
    public async Task InactiveUnit_FullLifecycle_GateAtEveryPath()
    {
        var seed = await SeedAsync($"pb-w-{Guid.NewGuid():N}"[..12]);
        // وحدة بديلة (الأساس لا يُعطَّل — حماية المرآة القانونية) يوضع عليها
        // الباركود حيًّا ثم تُعطَّل فوقه — الصف يبقى نشطًا فوق وحدة ميتة
        int altUnit = await AddAltUnitAsync(seed, "علبة-pb-w", 6m);
        string code = $"pbw{Guid.NewGuid():N}"[..12];

        var add = await AddBarcodeAsync(seed.ProductId, altUnit, code, seed.UserId);
        Assert.True(add.IsSuccess, add.Message);
        int pbId = add.Data!;

        // 1) تعطيل الوحدة (الصف يبقى نشطًا — لقطات تاريخية بلا مساس)
        await using (var db = _fx.CreateContext())
        {
            var deact = await new clsProductService(db).DeactivateProductUnitAsync(altUnit, seed.UserId);
            Assert.True(deact.IsSuccess, deact.Message);
        }

        // 2) الواجهة ترى الصف نشطًا فوق وحدة معطَّلة (UnitIsActive=false)
        await using (var db = _fx.CreateContext())
        {
            var listed = await new clsProductService(db).GetProductBarcodesAsync(seed.ProductId);
            Assert.True(listed.IsSuccess);
            var row = Assert.Single(listed.Data!, b => b.ProductBarcodeId == pbId);
            Assert.True(row.IsActive);
            Assert.False(row.UnitIsActive);
        }

        // 3) الحل يرفض برسالة الوحدة المعطَّلة (البوابة الحلّية القائمة)
        var res = await ResolveAsync(code);
        Assert.False(res.IsSuccess);
        Assert.Equal("وحدة الباركود معطَّلة.", res.Message);

        // 4) تعطيل الصف نفسه يبقى مسموحًا (الواجهة تنظّف حالتها)
        await using (var db = _fx.CreateContext())
        {
            var deact = await new clsProductService(db).SetProductBarcodeActiveAsync(pbId, false, seed.UserId);
            Assert.True(deact.IsSuccess, deact.Message);
        }

        // 5) إعادة التنشيط فوق وحدة ميتة → مرفوضة برسالة الوحدة المعطَّلة
        await using (var db = _fx.CreateContext())
        {
            var re = await new clsProductService(db).SetProductBarcodeActiveAsync(pbId, true, seed.UserId);
            Assert.False(re.IsSuccess);
            Assert.Equal("وحدة الباركود معطَّلة.", re.Message);
        }

        // 6) إحياء الوحدة مباشرة (لا مسار خدمة لإحياء الوحدات — تعطيلها فقط)
        await using (var db = _fx.CreateContext())
        {
            var unit = await db.ProductUnits.SingleAsync(u => u.ProductUnitId == altUnit);
            unit.IsActive = true;
            await db.SaveChangesAsync();
        }

        // 7) التنشيط الآن ينجح — الدورة كاملة مغلقة
        await using (var db = _fx.CreateContext())
        {
            var re = await new clsProductService(db).SetProductBarcodeActiveAsync(pbId, true, seed.UserId);
            Assert.True(re.IsSuccess, re.Message);
        }

        // 8) والمرآة بقاعدتها: أدنى صف نشط عاد ليُظهر الرمز
        Assert.Equal(code, await MirrorAsync(seed.ProductId));
    }

    // ═══ pb-x) المرحلة 6 — المرآة لا تتأثر بتعطيل وحدة: الصف نشط يبقى
    // نشطًا فتبقى المرآة تُظهره (حالة الوحدة بوابة حلّ منفصلة لا تلمس الصف) ═══

    [Fact]
    public async Task UnitDeactivation_LeavesMirrorUntouched()
    {
        var seed = await SeedAsync($"pb-x-{Guid.NewGuid():N}"[..12]);
        // وحدة بديلة (الأساس لا يُعطَّل — حماية المرآة القانونية)
        int altUnit = await AddAltUnitAsync(seed, "علبة-pb-x", 6m);
        string code = $"pbx{Guid.NewGuid():N}"[..12];

        var add = await AddBarcodeAsync(seed.ProductId, altUnit, code, seed.UserId);
        Assert.True(add.IsSuccess, add.Message);
        Assert.Equal(code, await MirrorAsync(seed.ProductId));

        await using (var db = _fx.CreateContext())
        {
            var deact = await new clsProductService(db).DeactivateProductUnitAsync(altUnit, seed.UserId);
            Assert.True(deact.IsSuccess, deact.Message);
        }

        // المرآة كما هي (الصف نشط) — وحالة الوحدة ترفض الحلّ على حدة
        Assert.Equal(code, await MirrorAsync(seed.ProductId));
        var res = await ResolveAsync(code);
        Assert.Equal("وحدة الباركود معطَّلة.", res.Message);
    }
}
