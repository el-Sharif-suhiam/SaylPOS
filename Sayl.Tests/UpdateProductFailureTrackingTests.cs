using Common.DTOs;
using Microsoft.EntityFrameworkCore;
using Sayl.Core.Services;
using Xunit;

namespace Sayl.Tests;

/// <summary>
/// Finding 2: UpdateProductAsync كان يعدّل كيانات متتبَّعة (اسم المنتج،
/// تنشيط صف باركود، صف باركود مُضاف) قبل اجتياز بوابات الرفض، ومسارات الفشل
/// كانت تتركها معلقة في المتتبع أو تمسح المتتبع كله. النتيجة: SaveChanges لاحق
/// على السياق نفسه يحفظ المرفوض، أو يُفقد تغيير مشروع آخر معلق.
///
/// هذه الاختبارات تُثبت السلوك المطلوب:
/// - الرفض لا يغيّر القاعدة.
/// - SaveChanges لاحق على السياق نفسه لا يحفظ المرفوض.
/// - التغيير المشروع المعلَّق في المتتبع نفسه يبقى ويُحفظ (لا مسح أعمى).
/// </summary>
[Collection("database")]
public class UpdateProductFailureTrackingTests
{
    private readonly DatabaseFixture _fx;
    public UpdateProductFailureTrackingTests(DatabaseFixture fx) => _fx = fx;

    // ───────────────── أدوات مساعدة ─────────────────

    private async Task<TestSeed> SeedAsync(string marker)
    {
        await using var db = _fx.CreateContext();
        var seed = await TestSeed.SeedAsync(db, marker);
        // صف أساس لكل منتج (كما في إقلاع الإنتاج) كي يمرّ فرع الباركود
        await new clsProductService(db).EnsureProductUnitsSchemaAsync();
        return seed;
    }

    private async Task<(string Name, string? Barcode)> ReadProductAsync(int productId)
    {
        await using var db = _fx.CreateContext();
        var p = await db.Products.AsNoTracking().SingleAsync(p => p.ProductId == productId);
        return (p.Name, p.Barcode);
    }

    private async Task<decimal> ReadBasePriceAsync(int productId)
    {
        await using var db = _fx.CreateContext();
        return await db.Products.AsNoTracking()
            .Where(p => p.ProductId == productId)
            .Select(p => p.BasePrice)
            .SingleAsync();
    }

    /// <summary>منتج ثانٍ عبر مسار الإنتاج (له صف أساس ومخزون) ليكون كيانًا
    /// آخر في السياق نفسه أو هدفًا لعملية لاحقة.</summary>
    private async Task<int> CreateProductAsync(TestSeed seed, string name)
    {
        await using var db = _fx.CreateContext();
        var r = await new clsProductService(db).AddNewProductAsync(new DtoProduct
        {
            Name = name,
            Unit = "قطعة",
            Type = "stock",
            BasePrice = 10m,
            CostPrice = 5m
        }, seed.UserId);
        Assert.True(r.IsSuccess, r.Message);
        return r.Data!;
    }

    private async Task<int> AddBarcodeAsync(int productId, string code, int actorUserId)
    {
        await using var db = _fx.CreateContext();
        int unitId = await db.ProductUnits.AsNoTracking()
            .Where(u => u.ProductId == productId && u.IsBase)
            .Select(u => u.ProductUnitId)
            .SingleAsync();
        var r = await new clsProductService(db).AddProductBarcodeAsync(productId, unitId, code, actorUserId);
        Assert.True(r.IsSuccess, r.Message);
        return r.Data!;
    }

    private async Task<int> AddUnitAsync(int productId, string name, int actorUserId)
    {
        await using var db = _fx.CreateContext();
        var r = await new clsProductService(db).AddProductUnitAsync(productId, name, 12m, actorUserId);
        Assert.True(r.IsSuccess, r.Message);
        return r.Data!;
    }

    private async Task<int> AddBarcodeOnUnitAsync(int productId, int unitId, string code, int actorUserId)
    {
        await using var db = _fx.CreateContext();
        var r = await new clsProductService(db).AddProductBarcodeAsync(productId, unitId, code, actorUserId);
        Assert.True(r.IsSuccess, r.Message);
        return r.Data!;
    }

    private async Task DeactivateBarcodeAsync(int productBarcodeId, int actorUserId)
    {
        await using var db = _fx.CreateContext();
        var r = await new clsProductService(db).DeactivateProductBarcodeAsync(productBarcodeId, actorUserId);
        Assert.True(r.IsSuccess, r.Message);
    }

    private static string UniqueName(string prefix)
        => $"{prefix}-{Guid.NewGuid():N}"[..Math.Min(prefix.Length + 9, 60)];

    // ── 1) طول الباركود > 50 بعد اسم مقترح: رفض + لا تسرب عبر SaveChanges لاحق ──

    [Fact]
    public async Task BarcodeTooLong_Rejected_NameNotPersisted_UnrelatedChangeKept()
    {
        var seed = await SeedAsync($"uft-a-{Guid.NewGuid():N}"[..12]);
        int targetId = await CreateProductAsync(seed, UniqueName("منتج-هدف"));
        int otherId = await CreateProductAsync(seed, UniqueName("منتج-أخرى"));
        var original = await ReadProductAsync(targetId);
        string rejectedName = UniqueName("اسم-مرفوض");

        await using var db = _fx.CreateContext();
        var svc = new clsProductService(db);

        // تغيير مشروع معلَّق على كيان آخر في المتتبع نفسه — لا علاقة له بالتحديث
        var other = await db.Products.SingleAsync(p => p.ProductId == otherId);
        other.BasePrice = 77m;

        var r = await svc.UpdateProductAsync(new DtoProduct
        {
            ProductId = targetId,
            Name = rejectedName,
            Barcode = new string('1', 51) // أطول من الحد
        }, seed.UserId);

        Assert.False(r.IsSuccess);
        Assert.Equal("الباركود أطول من الحد المسموح (50).", r.Message);

        // القاعدة كما هي بعد الرفض مباشرة
        Assert.Equal(original.Name, (await ReadProductAsync(targetId)).Name);

        // إعادة استخدام السياق نفسه: الحفظ اللاحق يلتزم المشروع فقط
        await db.SaveChangesAsync();

        Assert.Equal(original.Name, (await ReadProductAsync(targetId)).Name);
        Assert.Equal(77m, await ReadBasePriceAsync(otherId));
    }

    // ── 2) باركود مكرر (يخص منتجًا آخر) بعد اسم مقترح: رفض + لا تسرب ──

    [Fact]
    public async Task DuplicateBarcode_Rejected_NameNotPersisted_UnrelatedChangeKept()
    {
        var seed = await SeedAsync($"uft-b-{Guid.NewGuid():N}"[..12]);
        string code = $"DUP{Guid.NewGuid():N}"[..24];
        await AddBarcodeAsync(seed.ProductId, code, seed.UserId);

        int targetId = await CreateProductAsync(seed, UniqueName("منتج-هدف"));
        int otherId = await CreateProductAsync(seed, UniqueName("منتج-أخرى"));
        var original = await ReadProductAsync(targetId);
        string rejectedName = UniqueName("اسم-مرفوض");

        await using var db = _fx.CreateContext();
        var other = await db.Products.SingleAsync(p => p.ProductId == otherId);
        other.BasePrice = 88m;

        var r = await new clsProductService(db).UpdateProductAsync(new DtoProduct
        {
            ProductId = targetId,
            Name = rejectedName,
            Barcode = code // مسجَّل على منتج آخر
        }, seed.UserId);

        Assert.False(r.IsSuccess);
        Assert.Equal("الباركود مستخدم لمنتج آخر.", r.Message);

        Assert.Equal(original.Name, (await ReadProductAsync(targetId)).Name);

        await db.SaveChangesAsync();

        Assert.Equal(original.Name, (await ReadProductAsync(targetId)).Name);
        Assert.Equal(88m, await ReadBasePriceAsync(otherId));
    }

    // ── 3) محارف غير مدعومة بعد اسم مقترح: رفض + لا تسرب ──

    [Fact]
    public async Task UnsupportedBarcodeChars_Rejected_NameNotPersisted_UnrelatedChangeKept()
    {
        var seed = await SeedAsync($"uft-c-{Guid.NewGuid():N}"[..12]);
        int targetId = await CreateProductAsync(seed, UniqueName("منتج-هدف"));
        int otherId = await CreateProductAsync(seed, UniqueName("منتج-أخرى"));
        var original = await ReadProductAsync(targetId);
        string rejectedName = UniqueName("اسم-مرفوض");

        await using var db = _fx.CreateContext();
        var other = await db.Products.SingleAsync(p => p.ProductId == otherId);
        other.BasePrice = 66m;

        var r = await new clsProductService(db).UpdateProductAsync(new DtoProduct
        {
            ProductId = targetId,
            Name = rejectedName,
            Barcode = "ABCع123" // محرف عربي خارج ASCII المطبوع
        }, seed.UserId);

        Assert.False(r.IsSuccess);
        Assert.Contains("محارف غير مدعومة", r.Message);

        Assert.Equal(original.Name, (await ReadProductAsync(targetId)).Name);

        await db.SaveChangesAsync();

        Assert.Equal(original.Name, (await ReadProductAsync(targetId)).Name);
        Assert.Equal(66m, await ReadBasePriceAsync(otherId));
    }

    // ── 4) إعادة استخدام السياق نفسه بعد فشل: العملية الناجحة التالية فقط تُحفظ ──

    [Fact]
    public async Task ReuseSameContext_AfterRejectedUpdate_NextSuccessfulUpdatePersistsOnlyItself()
    {
        var seed = await SeedAsync($"uft-d-{Guid.NewGuid():N}"[..12]);
        int firstId = await CreateProductAsync(seed, UniqueName("منتج-أول"));
        int secondId = await CreateProductAsync(seed, UniqueName("منتج-ثانٍ"));
        var original = await ReadProductAsync(firstId);
        string rejectedName = UniqueName("اسم-مرفوض");
        string acceptedName = UniqueName("اسم-مقبول");

        await using var db = _fx.CreateContext();
        var svc = new clsProductService(db);

        var rejected = await svc.UpdateProductAsync(new DtoProduct
        {
            ProductId = firstId,
            Name = rejectedName,
            Barcode = new string('2', 51)
        }, seed.UserId);
        Assert.False(rejected.IsSuccess);

        // نفس السياق يستخدمه المتدعي لعملية مشروعة أخرى
        var accepted = await svc.UpdateProductAsync(new DtoProduct
        {
            ProductId = secondId,
            Name = acceptedName
        }, seed.UserId);
        Assert.True(accepted.IsSuccess, accepted.Message);

        // الناجحة حُفظت، والمرفوضة السابقة لم تُحفظ معها
        Assert.Equal(acceptedName, (await ReadProductAsync(secondId)).Name);
        Assert.Equal(original.Name, (await ReadProductAsync(firstId)).Name);
    }

    // ── 5) نوع غير صالح: لا مسح أعمى للمتتبع (تغيير مشروع آخر يبقى) ──

    [Fact]
    public async Task InvalidType_Rejected_UnrelatedTrackedChangeKept()
    {
        var seed = await SeedAsync($"uft-e-{Guid.NewGuid():N}"[..12]);
        int otherId = await CreateProductAsync(seed, UniqueName("منتج-أخرى"));
        var original = await ReadProductAsync(seed.ProductId);
        string rejectedName = UniqueName("اسم-مرفوض");

        await using var db = _fx.CreateContext();
        var other = await db.Products.SingleAsync(p => p.ProductId == otherId);
        other.BasePrice = 99m;

        var r = await new clsProductService(db).UpdateProductAsync(new DtoProduct
        {
            ProductId = seed.ProductId,
            Name = rejectedName,
            Type = "bogus"
        }, seed.UserId);

        Assert.False(r.IsSuccess);
        Assert.Equal("نوع المنتج غير صالح.", r.Message);
        Assert.Equal(original.Name, (await ReadProductAsync(seed.ProductId)).Name);

        await db.SaveChangesAsync();

        Assert.Equal(original.Name, (await ReadProductAsync(seed.ProductId)).Name);
        Assert.Equal(99m, await ReadBasePriceAsync(otherId));
    }

    // ── 6) انحدار النجاح: الاسم والباركود يُحفظان معًا والمرآة والصف سليمان ──

    [Fact]
    public async Task SuccessfulUpdate_NameAndBarcode_PersistWithMirrorAndRow()
    {
        var seed = await SeedAsync($"uft-f-{Guid.NewGuid():N}"[..12]);
        int targetId = await CreateProductAsync(seed, UniqueName("منتج-هدف"));
        string code = $"OK{Guid.NewGuid():N}"[..24];
        string newName = UniqueName("اسم-مقبول");

        await using (var db = _fx.CreateContext())
        {
            var r = await new clsProductService(db).UpdateProductAsync(new DtoProduct
            {
                ProductId = targetId,
                Name = newName,
                Barcode = code
            }, seed.UserId);
            Assert.True(r.IsSuccess, r.Message);
        }

        var persisted = await ReadProductAsync(targetId);
        Assert.Equal(newName, persisted.Name);
        Assert.Equal(code, persisted.Barcode); // المرآة = الرمز (الصف الوحيد النشط)

        await using var verify = _fx.CreateContext();
        var row = await verify.ProductBarcodes.AsNoTracking()
            .SingleAsync(b => b.ProductId == targetId && b.Barcode == code);
        Assert.True(row.IsActive);
    }

    // ── 7) فشل بعد تجهيز الباركود: صف أُعيد تنشيطه يُسترجع معطَّلًا وصف مُضاف
    //       يُفصل — فلا يلتزمهما SaveChanges لاحق على السياق نفسه ──

    [Fact]
    public async Task FailureAfterBarcodePrep_RestoresReactivation_AndDetachesAddedRow()
    {
        var seed = await SeedAsync($"uft-g-{Guid.NewGuid():N}"[..12]);
        int reactivateProduct = await CreateProductAsync(seed, UniqueName("منتج-إحياء"));
        int insertProduct = await CreateProductAsync(seed, UniqueName("منتج-إدراج"));
        int otherId = await CreateProductAsync(seed, UniqueName("منتج-أخرى"));
        string reactivateCode = $"REA{Guid.NewGuid():N}"[..24];
        string insertCode = $"INS{Guid.NewGuid():N}"[..24];
        string altUnitName = $"وحدة-{Guid.NewGuid():N}"[..18]; // ≤ 20 (حد اسم الوحدة)

        // وحدة بديلة بالاسم نفسه على المنتجين: طلب إعادة التسمية إليها يُرفض
        // (الاسم مستخدم بوحدة أخرى) بعد أن يكون فرع الباركود قد جهّز تغييراته
        int altUnit = await AddUnitAsync(reactivateProduct, altUnitName, seed.UserId);
        await AddUnitAsync(insertProduct, altUnitName, seed.UserId);

        // صف باركود قائم على الوحدة البديلة ثم يُعطَّل (مسار إعادة التنشيط)
        int barcodeRowId = await AddBarcodeOnUnitAsync(reactivateProduct, altUnit, reactivateCode, seed.UserId);
        await DeactivateBarcodeAsync(barcodeRowId, seed.UserId);

        await using var db = _fx.CreateContext();
        var svc = new clsProductService(db);

        // تغيير مشروع معلَّق على كيان آخر — يجب ألا يمسحه استرجاع الفشل
        var other = await db.Products.SingleAsync(p => p.ProductId == otherId);
        other.BasePrice = 55m;

        // 1) إعادة تنشيط في المتتبع ثم فشل التسمية → الصف يعود معطَّلًا
        var r1 = await svc.UpdateProductAsync(new DtoProduct
        {
            ProductId = reactivateProduct,
            Barcode = reactivateCode,
            Unit = altUnitName
        }, seed.UserId);
        Assert.False(r1.IsSuccess);
        Assert.Contains("الاسم مستخدم بوحدة أخرى", r1.Message);

        // 2) إدراج صف جديد في المتتبع ثم فشل التسمية → الصف يُفصل
        var r2 = await svc.UpdateProductAsync(new DtoProduct
        {
            ProductId = insertProduct,
            Barcode = insertCode,
            Unit = altUnitName
        }, seed.UserId);
        Assert.False(r2.IsSuccess);
        Assert.Contains("الاسم مستخدم بوحدة أخرى", r2.Message);

        // حفظ لاحق على السياق نفسه: لا إحياء ولا إدراج، والمشروع يُحفظ
        await db.SaveChangesAsync();

        Assert.Equal(55m, await ReadBasePriceAsync(otherId));
        await using var verify = _fx.CreateContext();
        Assert.False((await verify.ProductBarcodes.AsNoTracking()
            .SingleAsync(b => b.ProductBarcodeId == barcodeRowId)).IsActive);
        Assert.Equal(0, await verify.ProductBarcodes.AsNoTracking()
            .CountAsync(b => b.Barcode == insertCode));
    }
}
