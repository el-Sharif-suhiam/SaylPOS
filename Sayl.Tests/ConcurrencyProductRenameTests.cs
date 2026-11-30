using Common.DTOs.RequestModels;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Sayl.Core.Data;
using Sayl.Core.Models;
using Sayl.Core.Services;
using Xunit;

namespace Sayl.Tests;

/// <summary>
/// تزامن إعادة تسمية وحدة الأساس (إكملة المرحلة 6): التسمية تحت قفل تطبيقي
/// مسمّى لكل منتج (Exclusive بمالك المعاملة) وكُتّاب الحركات/المخزون يأخذون
/// القفل نفسه Shared أول معاملاتهم — فلا تُدرج صفوف بوحدة الأساس القديمة
/// بين فحص التاريخ والتزام التسمية. التداخل هنا قاعدي حتمي (TCS + معاملة
/// مفتوحة ممسوكة — نمط Upgrade18ConcurrencyTests) بلا أي انتظارات نائمة:
/// كاتب شبه-حقيقي يمسك القفل ويدرج صفًا غير ملزم، فالتسمية تحجب حتى
/// التزامه ثم يرفضها إعادة قراءة التاريخ داخل المعاملة، والتسمية بلا تاريخ
/// تنتظر تحرّر القفل فتنجح، والقفل لكل منتج فمنتج غير مرتبط لا يُتسلسل،
/// والكاتب الحقيقي (استلام) الذي يجد القفل حاجزًا يفشل برسالة ازدحام بلا أثر.
/// </summary>
[Collection("database")]
public class ConcurrencyProductRenameTests
{
    private readonly DatabaseFixture _fx;
    public ConcurrencyProductRenameTests(DatabaseFixture fx) => _fx = fx;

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

    /// <summary>طرفية كاتب شبه-حقيقية: معاملة مفتوحة تمسك القفل المسمّى للمنتج
    /// (نفس المورد الذي تحجزه التسمية) — تستعمل لضبط التداخل حتميًا بلا انتظار نائم.</summary>
    private static async Task<SqlTransaction> TakeAppLockAsync(
        SqlConnection holder, int productId, string lockMode)
    {
        SqlTransaction tran = (SqlTransaction)await holder.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        await using (var cmd = holder.CreateCommand())
        {
            cmd.Transaction = tran;
            cmd.CommandText = "DECLARE @r int; EXEC @r = sys.sp_getapplock @Resource = @res, @LockMode = @mode, @LockOwner = 'Transaction', @LockTimeout = 10000; SELECT @r";
            cmd.Parameters.AddWithValue("@res", clsProductBaseUnitLock.Resource(productId));
            cmd.Parameters.AddWithValue("@mode", lockMode);
            Assert.True((int)(await cmd.ExecuteScalarAsync())! >= 0, "test setup: app lock must be acquired");
        }

        return tran;
    }

    // ══ 1) كاتب يحمل القفل وصفًا غير ملزم: التسمية تحجب حتى التزام الكاتب —
    //        إعادة القراءة داخل المعاملة تراها فترفض، والوحدة لم تُمسّ ══

    [Fact]
    public async Task Rename_WhileWriterHoldsUncommittedRows_BlocksThenRefusedByHistoryReread()
    {
        string marker = $"cpr1-{Guid.NewGuid():N}"[..12];
        var seed = await SeedAsync(marker);
        int productId = await SeedProductWithUnitAsync(seed, "سباق-رفض", "حبة");
        string batchNumber = $"B-{marker}";

        var csb = new SqlConnectionStringBuilder(DatabaseFixture.ConnectionString);
        await using var holder = new SqlConnection(csb.ConnectionString);
        await holder.OpenAsync();
        SqlTransaction writerTran = await TakeAppLockAsync(holder, productId, "Shared");
        await using (var cmd = holder.CreateCommand())
        {
            cmd.Transaction = writerTran;
            cmd.CommandText = "INSERT INTO dbo.Batches (ProductId, BatchNumber, BatchQuantity, IsQuarantined, CreatedAt) VALUES (@pid, @bn, @qty, 0, SYSUTCDATETIME())";
            cmd.Parameters.AddWithValue("@pid", productId);
            cmd.Parameters.AddWithValue("@bn", batchNumber);
            cmd.Parameters.AddWithValue("@qty", 5m);
            await cmd.ExecuteNonQueryAsync();
        }

        // التسمية تبدأ والكاتب ممسك بالقفل — تحجب (لا تنجح ولا تفشل قبل فك القفل)
        await using var renameDb = _fx.CreateContext();
        Task<Common.Results.Result> renameTask = new clsProductService(renameDb).UpdateProductAsync(
            new Common.DTOs.DtoProduct { ProductId = productId, Unit = "كيلو" }, seed.UserId);

        // التزام الكاتب: صف الدفعة يُحسم بينما التسمية ما تزال محجوبة على القفل
        await writerTran.CommitAsync();
        await holder.CloseAsync();

        var rename = await renameTask;
        Assert.False(rename.IsSuccess);
        Assert.Contains("وحدة الأساس", rename.Message);
        Assert.Contains("فواتير أو مخزون", rename.Message);

        // الوحدة وصف الأساس باسمهما الأصلي — الصف الملتزم يعرضهما بمعناهما التاريخي
        await using var verify = _fx.CreateContext();
        var product = await verify.Products.AsNoTracking().SingleAsync(p => p.ProductId == productId);
        Assert.Equal("حبة", product.Unit);
        var baseRow = await verify.ProductUnits.AsNoTracking().SingleAsync(u => u.ProductId == productId && u.IsBase);
        Assert.Equal("حبة", baseRow.Name);
        Assert.True(await verify.Batches.AsNoTracking().AnyAsync(b => b.ProductId == productId && b.BatchNumber == batchNumber));
    }

    // ══ 2) التسمية بلا تاريخ تنتظر تحرّر قفل الكاتب ثم تنجح — القفل لا يُفشل ══
    //        النجاح الصحيح ولا يبقي أثرًا على الكاتب ══

    [Fact]
    public async Task Rename_WaitsForWriterLockRelease_ZeroHistory_Succeeds()
    {
        string marker = $"cpr2-{Guid.NewGuid():N}"[..12];
        var seed = await SeedAsync(marker);
        int productId = await SeedProductWithUnitAsync(seed, "سباق-نجاح", "لتر");

        var csb = new SqlConnectionStringBuilder(DatabaseFixture.ConnectionString);
        await using var holder = new SqlConnection(csb.ConnectionString);
        await holder.OpenAsync();
        SqlTransaction writerTran = await TakeAppLockAsync(holder, productId, "Shared");

        // التسمية تبدأ والقفل ممسك — تحجب حتى التراجع أدناه ثم تنجح (لا صفوف إطلاقًا)
        await using var renameDb = _fx.CreateContext();
        Task<Common.Results.Result> renameTask = new clsProductService(renameDb).UpdateProductAsync(
            new Common.DTOs.DtoProduct { ProductId = productId, Unit = "مل" }, seed.UserId);

        await writerTran.RollbackAsync();
        await holder.CloseAsync();

        var rename = await renameTask;
        Assert.True(rename.IsSuccess, rename.Message);

        await using var verify = _fx.CreateContext();
        var product = await verify.Products.AsNoTracking().SingleAsync(p => p.ProductId == productId);
        Assert.Equal("مل", product.Unit);
        var baseRow = await verify.ProductUnits.AsNoTracking().SingleAsync(u => u.ProductId == productId && u.IsBase);
        Assert.Equal("مل", baseRow.Name);
    }

    // ══ 3) القفل لكل منتج: كاتب ممسك بمنتج آخر لا يحجب تسمية منتج غير مرتبط ══

    [Fact]
    public async Task Rename_IsPerProduct_UnrelatedProductWriterLockDoesNotBlock()
    {
        string marker = $"cpr3-{Guid.NewGuid():N}"[..12];
        var seed = await SeedAsync(marker);
        int productA = await SeedProductWithUnitAsync(seed, "حر-أ", "حبة");
        int productB = await SeedProductWithUnitAsync(seed, "مشغول-ب", "قطعة");

        var csb = new SqlConnectionStringBuilder(DatabaseFixture.ConnectionString);
        await using var holder = new SqlConnection(csb.ConnectionString);
        await holder.OpenAsync();
        SqlTransaction writerTran = await TakeAppLockAsync(holder, productB, "Shared");

        // تسمية المنتج (أ) تكمل بينما قفل المنتج (ب) ما زال ممسكًا — لو كان
        // القفل عامًا لانتظرت 10 ثوان ثم فشلت برسالة الازدحام
        await using var renameDb = _fx.CreateContext();
        var rename = await new clsProductService(renameDb).UpdateProductAsync(
            new Common.DTOs.DtoProduct { ProductId = productA, Unit = "حبة-جديدة" }, seed.UserId);
        Assert.True(rename.IsSuccess, rename.Message);

        await writerTran.RollbackAsync();
        await holder.CloseAsync();

        await using var verify = _fx.CreateContext();
        Assert.Equal("حبة-جديدة", (await verify.Products.AsNoTracking().SingleAsync(p => p.ProductId == productA)).Unit);
        Assert.Equal("قطعة", (await verify.Products.AsNoTracking().SingleAsync(p => p.ProductId == productB)).Unit);
    }

    // ══ 4) الكاتب الحقيقي (استلام مخزون) يجد قفل التسمية حاجزًا: يفشل برسالة
    //        ازدحام محددة وبلا أي أثر جانبي (لا دفعة ولا مخزون ولا حركة) ══

    [Fact]
    public async Task StockReceive_WhileRenameLockHeld_FailsCleanly_NoRowsCreated()
    {
        string marker = $"cpr4-{Guid.NewGuid():N}"[..12];
        var seed = await SeedAsync(marker);
        int productId = await SeedProductWithUnitAsync(seed, "سباق-استلام", "كغم");

        var csb = new SqlConnectionStringBuilder(DatabaseFixture.ConnectionString);
        await using var holder = new SqlConnection(csb.ConnectionString);
        await holder.OpenAsync();
        SqlTransaction renameTran = await TakeAppLockAsync(holder, productId, "Exclusive");

        // الكاتب الحقيقي يمر ببوابة الخدمة كاملة — قفله المشترك أول معاملته
        // ينتظر قفل التسمية حتى المهلة فيفشل برسالة الازدحام
        await using var receiveDb = _fx.CreateContext();
        var receive = await new clsStockService(receiveDb).ReceiveStockAsync(new DtoStockReceiveRequest
        {
            ProductId = productId,
            BatchNumber = $"B-{marker}",
            Quantity = 9m,
            UnitCost = 10m
        }, seed.UserId);

        Assert.False(receive.IsSuccess);
        Assert.Contains("ازدحام", receive.Message);

        await renameTran.RollbackAsync();
        await holder.CloseAsync();

        // لا أثر جانبي: لا دفعة ولا مخزون ولا حركة — والوحدة كما كانت
        await using var verify = _fx.CreateContext();
        Assert.False(await verify.Batches.AsNoTracking().AnyAsync(b => b.ProductId == productId));
        Assert.False(await verify.StockMovements.AsNoTracking().AnyAsync(m => m.ProductId == productId));
        var inventory = await verify.Inventories.AsNoTracking().FirstOrDefaultAsync(i => i.ProductId == productId);
        Assert.True(inventory == null || ((inventory.QuantityAvailable ?? 0m) == 0m && (inventory.QuantityReserved ?? 0m) == 0m));
        Assert.Equal("كغم", (await verify.Products.AsNoTracking().SingleAsync(p => p.ProductId == productId)).Unit);
    }
}
