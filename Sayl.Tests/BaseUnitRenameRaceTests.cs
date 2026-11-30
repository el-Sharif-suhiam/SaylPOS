using Common.DTOs.RequestModels;
using Microsoft.EntityFrameworkCore;
using Sayl.Core.Models;
using Sayl.Core.Services;
using Xunit;

namespace Sayl.Tests;

/// <summary>
/// سباق إعادة تسمية وحدة الأساس مع كُتّاب الحركات: التحويل الحاسم والتحقق
/// يعادان داخل معاملة الكاتب بعد قفل Shared حصرًا — ما كان يُقرأ قبل
/// المعاملة كان يسمح لتسمية التزمت بين القراءة والقفل أن تُفسِّر الكميات
/// بتكوين قديم. لقطة اسم وحدة الأساس (BaseUnitName على الطلب) تُتحقق داخل
/// القفل: اختلافها عن الصف الأساسي الحالي = طلب قديم يُرفض برسالة عربية
/// بلا أي أثر جانبي (لا بنود ولا دفعات ولا حركات ولا مخزون). التداخل حتمي
/// (ترتيب نداءات متسلسل بلا أي انتظار نائم — نمط ConcurrencyProductRenameTests):
/// الطلب يُبنى بلقطة الاسم القديم، ثم تُلتزم التسمية، ثم يُرسل الطلب.
/// الإرثي (بلا لقطة) يقبل بلا لقطة — سلوك قديم موثق، ووحدة الإدخال
/// (الاسم/المعامل/النشاط) تُتحقق داخل القفل على التكوين الحالي.
/// </summary>
[Collection("database")]
public class BaseUnitRenameRaceTests
{
    private readonly DatabaseFixture _fx;
    public BaseUnitRenameRaceTests(DatabaseFixture fx) => _fx = fx;

    private async Task<TestSeed> SeedAsync(string marker)
    {
        await using var db = _fx.CreateContext();
        return await TestSeed.SeedAsync(db, marker);
    }

    /// <summary>منتج مخزني بوحدة أساس مسماة وصف أساس مضمون — بلا تاريخ ولا مخزون.</summary>
    private async Task<int> SeedProductWithUnitAsync(TestSeed seed, string name, string unit)
    {
        await using var db = _fx.CreateContext();
        var product = new Product
        {
            Name = $"{name}-{Guid.NewGuid():N}"[..20],
            Type = "stock",
            Unit = unit,
            BasePrice = 20m,
            CostPrice = 10m,
            ReorderLevel = 0m,
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        };
        db.Products.Add(product);
        await db.SaveChangesAsync();
        await new clsProductService(db).EnsureProductUnitsSchemaAsync();
        return product.ProductId;
    }

    /// <summary>وحدة إدخال غير أساسية — نفس مسار MultiUnitTests.</summary>
    private async Task AddUnitAsync(int productId, string name, decimal factor)
    {
        await using var db = _fx.CreateContext();
        db.ProductUnits.Add(new ProductUnit
        {
            ProductId = productId,
            Name = name,
            FactorToBase = factor,
            IsBase = false,
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
    }

    /// <summary>إعادة تسمية وحدة الأساس عبر مسار الإنتاج (قفل Exclusive + مرآة).</summary>
    private async Task<Common.Results.Result> RenameBaseUnitAsync(TestSeed seed, int productId, string newUnit)
    {
        await using var db = _fx.CreateContext();
        return await new clsProductService(db).UpdateProductAsync(
            new Common.DTOs.DtoProduct { ProductId = productId, Unit = newUnit }, seed.UserId);
    }

    private async Task<decimal> AvailableAsync(int productId)
    {
        await using var db = _fx.CreateContext();
        var inv = await db.Inventories.AsNoTracking().FirstOrDefaultAsync(i => i.ProductId == productId);
        return inv == null ? 0m : (inv.QuantityAvailable ?? 0m) + (inv.QuantityReserved ?? 0m);
    }

    // ══ 1) بيع بطلب وحدة الأساس يحمل لقطة الاسم القديم: التسمية تلتزم أولًا —
    //        الرفض داخل القفل بلا أي أثر (لا بنود ولا دفعات ولا حركات ولا مخزون) ══

    [Fact]
    public async Task Checkout_BaseUnitRenamedBeforeSubmit_Rejected_ZeroSideEffects()
    {
        string marker = $"brr1-{Guid.NewGuid():N}"[..12];
        var seed = await SeedAsync(marker);
        int productId = await SeedProductWithUnitAsync(seed, "سباق-بيع", "حبة");

        // لقطة الشاشة: الطلب يُبنى بوحدة الأساس «حبة» كما عُرضت (UnitName فارغ
        // + BaseUnitName = الاسم المعروض)
        var staleRequest = new DtoCheckoutRequest
        {
            UserId = seed.UserId,
            Items =
            {
                new DtoCheckoutItem
                {
                    ProductId = productId, ProductName = "x", Quantity = 3m,
                    BaseUnitName = "حبة"
                }
            },
            Payment = new DtoPaymentInfo { Amount = 60m, Method = "cash" }
        };

        // التسمية تلتزم بين العرض والإرسال (منتج بلا تاريخ — التسمية مشروعة)
        var rename = await RenameBaseUnitAsync(seed, productId, "كيلو");
        Assert.True(rename.IsSuccess, rename.Message);

        await using var db = _fx.CreateContext();
        var r = await new clsCheckoutService(db).ProcessCheckoutAsync(staleRequest);

        // الرفض داخل القفل برسالة عربية — الكمية لو قُبلت لخُزنت بوحدة «كيلو»
        Assert.False(r.IsSuccess);
        Assert.Contains("وحدة الأساس", r.Message);
        Assert.Contains("أعد تحميل", r.Message);

        // صفر أثر جانبي: لا بنود ولا حركات ولا دفعات ولا مخزون
        Assert.False(await db.InvoiceItems.AsNoTracking().AnyAsync(ii => ii.ProductId == productId));
        Assert.False(await db.StockMovements.AsNoTracking().AnyAsync(m => m.ProductId == productId));
        Assert.False(await db.Batches.AsNoTracking().AnyAsync(b => b.ProductId == productId));
        Assert.Equal(0m, await AvailableAsync(productId));
        Assert.Equal("كيلو", (await db.Products.AsNoTracking().SingleAsync(p => p.ProductId == productId)).Unit);
    }

    // ══ 2) استلام مخزون بطلب يحمل لقطة الاسم القديم: التسمية تلتزم أولًا —
    //        الرفض داخل القفل بلا دفعة ولا مخزون ولا حركة ══

    [Fact]
    public async Task ReceiveStock_BaseUnitRenamedBeforeSubmit_Rejected_ZeroSideEffects()
    {
        string marker = $"brr2-{Guid.NewGuid():N}"[..12];
        var seed = await SeedAsync(marker);
        int productId = await SeedProductWithUnitAsync(seed, "سباق-استلام", "كغم");

        var staleRequest = new DtoStockReceiveRequest
        {
            ProductId = productId,
            BatchNumber = $"B-{marker}",
            Quantity = 9m,
            UnitCost = 10m,
            BaseUnitName = "كغم"
        };

        var rename = await RenameBaseUnitAsync(seed, productId, "لتر");
        Assert.True(rename.IsSuccess, rename.Message);

        await using var db = _fx.CreateContext();
        var r = await new clsStockService(db).ReceiveStockAsync(staleRequest, seed.UserId);

        Assert.False(r.IsSuccess);
        Assert.Contains("وحدة الأساس", r.Message);
        Assert.Contains("أعد تحميل", r.Message);

        // صفر أثر جانبي: لا دفعة ولا حركة ولا مخزون
        Assert.False(await db.Batches.AsNoTracking().AnyAsync(b => b.ProductId == productId));
        Assert.False(await db.StockMovements.AsNoTracking().AnyAsync(m => m.ProductId == productId));
        Assert.Equal(0m, await AvailableAsync(productId));
        Assert.Equal("لتر", (await db.Products.AsNoTracking().SingleAsync(p => p.ProductId == productId)).Unit);
    }

    // ══ 3) الطلب الإرثي (بلا لقطة BaseUnitName) يقبل بلا لقطة حتى بعد تسمية —
    //        سلوك قديم موثق: استلام ثم بيع كاملان من طرف إلى طرف ══

    [Fact]
    public async Task LegacyRequestWithoutBaseUnitName_StillAccepted_EndToEnd()
    {
        string marker = $"brr3-{Guid.NewGuid():N}"[..12];
        var seed = await SeedAsync(marker);
        int productId = await SeedProductWithUnitAsync(seed, "إرثي", "حبة");

        // التسمية تلتزم أولًا — الطلب الإرثي بلا لقطة يقبل (موثق: لا لقطة = لا فحص)
        var rename = await RenameBaseUnitAsync(seed, productId, "كيلو");
        Assert.True(rename.IsSuccess, rename.Message);

        // استلام إرثي من طرف إلى طرف
        await using (var db = _fx.CreateContext())
        {
            var r = await new clsStockService(db).ReceiveStockAsync(new DtoStockReceiveRequest
            {
                ProductId = productId,
                BatchNumber = $"B-{marker}",
                Quantity = 10m,
                UnitCost = 10m
            }, seed.UserId);
            Assert.True(r.IsSuccess, r.Message);
        }
        Assert.Equal(10m, await AvailableAsync(productId));

        // بيع إرثي من طرف إلى طرف — الكمية بالأساس كما هي
        await using (var db = _fx.CreateContext())
        {
            var r = await new clsCheckoutService(db).ProcessCheckoutAsync(new DtoCheckoutRequest
            {
                UserId = seed.UserId,
                Items = { new DtoCheckoutItem { ProductId = productId, ProductName = "x", Quantity = 4m } },
                Payment = new DtoPaymentInfo { Amount = 80m, Method = "cash" }
            });
            Assert.True(r.IsSuccess, r.Message);
        }
        Assert.Equal(6m, await AvailableAsync(productId));
    }

    // ══ 4) طلب بوحدة إدخال أعيد تسميتها/عُطّلت قبل الإرسال: التحقق داخل القفل
    //        على التكوين الحالي يرفضه بلا أي أثر (الواجهة ليست حد الثقة) ══

    [Fact]
    public async Task Checkout_NamedUnitRenamedThenDeactivatedBeforeSubmit_RejectedInLock()
    {
        string marker = $"brr4-{Guid.NewGuid():N}"[..12];
        var seed = await SeedAsync(marker);
        int productId = await SeedProductWithUnitAsync(seed, "سباق-وحدة", "حبة");
        await AddUnitAsync(productId, "كرتون", 12m);

        // مخزون قائم (استلام إرثي) — لقياس الرفض عليه
        await using (var db = _fx.CreateContext())
        {
            var stockUp = await new clsStockService(db).ReceiveStockAsync(new DtoStockReceiveRequest
            {
                ProductId = productId,
                BatchNumber = $"B-{marker}",
                Quantity = 24m
            }, seed.UserId);
            Assert.True(stockUp.IsSuccess, stockUp.Message);
        }

        var staleRequest = new DtoCheckoutRequest
        {
            UserId = seed.UserId,
            Items =
            {
                new DtoCheckoutItem
                {
                    ProductId = productId, ProductName = "x",
                    Quantity = 12m, EnteredQuantity = 1m,
                    UnitName = "كرتون", UnitFactorToBase = 12m
                }
            },
            Payment = new DtoPaymentInfo { Amount = 240m, Method = "cash" }
        };

        // 1) إعادة تسمية الوحدة قبل الإرسال: الاسم لم يعد معروفًا داخل القفل
        await using (var db = _fx.CreateContext())
        {
            await db.ProductUnits.Where(u => u.ProductId == productId && u.Name == "كرتون")
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.Name, "صندوق"));
        }
        await using (var db = _fx.CreateContext())
        {
            var r = await new clsCheckoutService(db).ProcessCheckoutAsync(staleRequest);
            Assert.False(r.IsSuccess);
            Assert.Contains("غير معروفة أو غير نشطة", r.Message);
        }

        // 2) استرجاع الاسم وتعطيلها: النشاط أيضًا يُحكم داخل القفل
        await using (var db = _fx.CreateContext())
        {
            await db.ProductUnits.Where(u => u.ProductId == productId && u.Name == "صندوق")
                .ExecuteUpdateAsync(u => u
                    .SetProperty(p => p.Name, "كرتون")
                    .SetProperty(p => p.IsActive, false));
        }
        await using (var db = _fx.CreateContext())
        {
            var r = await new clsCheckoutService(db).ProcessCheckoutAsync(staleRequest);
            Assert.False(r.IsSuccess);
            Assert.Contains("غير معروفة أو غير نشطة", r.Message);
        }

        // صفر أثر على الحالتين: لا بنود ولا حركات، والمخزون كما كان
        await using var verify = _fx.CreateContext();
        Assert.False(await verify.InvoiceItems.AsNoTracking().AnyAsync(ii => ii.ProductId == productId));
        Assert.False(await verify.StockMovements.AsNoTracking().AnyAsync(
            m => m.ProductId == productId && m.MovementType == Common.Enums.enStockMovementType.sale));
        Assert.Equal(24m, await AvailableAsync(productId));
    }
}
