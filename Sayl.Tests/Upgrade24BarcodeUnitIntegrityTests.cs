using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Sayl.Core.Data;
using Sayl.Core.Services;
using Xunit;

namespace Sayl.Tests;

/// <summary>
/// Upgrade_24 — سلامة ربط الباركود بوحدة منتجِه: المفتاح الأجنبي المركّب
/// FK_ProductBarcodes_Product_Unit (ProductId, ProductUnitId) →
/// UQ_ProductUnits_Product_UnitId على ProductUnits. يُثبت: رفض المحرك (547)
/// لأي صف باركود يشير إلى وحدة ليست من وحدات منتجِه (كان المفتاحان
/// مستقلَّين)، المسار السليم عبر الخدمة يمرّ، idempotency السكربت (تشغيلان
/// على قاعدة إرثية مُحاكاة — القيد مرة واحدة بالضبط بلا أخطاء)، والتغليف
/// في حزمة المثبّت. تكافؤ التركيب/الترقية للقيد الجديد مُثبت عبر ذراع
/// PB.FK الموسّعة في ProductUnitsSchemaTests (اللافتة تشمل Upgrade_24).
/// السلامة: اسم القاعدة المؤقتة بنمط SaylCogsTest_{32hex} الحصري والإسقاط
/// عبر حاجز الاسم + التحقق باراميتر — نمط DatabaseFixture دون لمس قواعده.
/// </summary>
[Collection("database")]
public class Upgrade24BarcodeUnitIntegrityTests
{
    private readonly DatabaseFixture _fx;
    public Upgrade24BarcodeUnitIntegrityTests(DatabaseFixture fx) => _fx = fx;

    /// <summary>معرف وحدة الأساس لمنتج (الترحيل في 20/الإقلاع يضمن صفوف الأساس).</summary>
    private async Task<int> BaseUnitIdAsync(DatabaseFixture fx, int productId)
    {
        await using var db = fx.CreateContext();
        return await db.Database.SqlQuery<int>($@"
            SELECT pu.ProductUnitId AS Value
            FROM dbo.ProductUnits pu
            WHERE pu.ProductId = {productId} AND pu.IsBase = 1").SingleAsync();
    }

    // ═══ 1) الرفض عند المحرك: باركود منتج (أ) على وحدة منتج (ب) = 547 ═══

    /// <summary>الحقيقة المطلوبة SQL-مستوى: منتجان بصفوف أساس، محاولة INSERT خام
    /// (منتج أ، وحدة أساس ب) يجب أن ترمي انتهاك FK رقم 547 — والمحاولة لا تترك
    /// صفًا خلفها (تنظيف في finally وتأكيد عدم الوجود).</summary>
    [Fact]
    public async Task CompositeFk_Insert_CrossProductUnit_IsRejected_547()
    {
        await using var db = _fx.CreateContext();
        string marker = $"up24-{Guid.NewGuid():N}"[..12];
        var seedA = await TestSeed.SeedAsync(db, marker + "a");
        var seedB = await TestSeed.SeedAsync(db, marker + "b");
        // ترتيب الإقلاع: وحدات قبل الباركودات — يمنح المنتجَين صفّي أساسهما
        await new clsProductService(db).EnsureProductUnitsSchemaAsync();
        int baseB = await BaseUnitIdAsync(_fx, seedB.ProductId);
        string code = $"24X{Guid.NewGuid():N}"[..14];

        var ex = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlRawAsync($@"
INSERT INTO dbo.ProductBarcodes (ProductId, ProductUnitId, Barcode, IsActive)
VALUES ({seedA.ProductId}, {baseB}, N'{code}', 1)"));
        Assert.Equal(547, ex.Number); // FK_ProductBarcodes_Product_Unit — لا CASCADE ولا قبول

        try
        {
            Assert.Equal(0, await db.ProductBarcodes.AsNoTracking()
                .CountAsync(b => b.ProductId == seedA.ProductId && b.Barcode == code));
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync(
                $"DELETE FROM dbo.ProductBarcodes WHERE ProductId = {seedA.ProductId} AND Barcode = N'{code}'");
        }
    }

    // ═══ 2) المسار السليم عبر الخدمة: (منتج، وحدة منتجِه) يُدرج بلا مانع ═══

    [Fact]
    public async Task CompositeFk_ValidPair_ViaService_Succeeds()
    {
        await using var db = _fx.CreateContext();
        string marker = $"up24v{Guid.NewGuid():N}"[..12];
        var seed = await TestSeed.SeedAsync(db, marker);
        await new clsProductService(db).EnsureProductUnitsSchemaAsync();
        int baseUnit = await BaseUnitIdAsync(_fx, seed.ProductId);
        string code = $"24V{Guid.NewGuid():N}"[..14];

        var r = await new clsProductService(db)
            .AddProductBarcodeAsync(seed.ProductId, baseUnit, code, seed.UserId);
        Assert.True(r.IsSuccess, r.Message);

        try
        {
            Assert.Equal(1, await db.ProductBarcodes.AsNoTracking().CountAsync(
                b => b.ProductId == seed.ProductId && b.ProductUnitId == baseUnit
                     && b.Barcode == code && b.IsActive));
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync(
                $"DELETE FROM dbo.ProductBarcodes WHERE ProductId = {seed.ProductId} AND Barcode = N'{code}'");
        }
    }

    // ═══ 3) Idempotency: السكربت مرتان على قاعدة إرثية مُحاكاة ═══

    private const string RevertToPre24Sql = @"
-- محاكاة حالة pre-24: مفتاحان مستقلَّان (بلا مرشّح مركّب) كي يمرّ السكربت
-- بالانتقال الحقيقي 23→24 لا noop — إسقاط/إعادة بحوارا الوجود الحصريين.
IF EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_ProductBarcodes_Product_Unit')
    ALTER TABLE dbo.ProductBarcodes DROP CONSTRAINT FK_ProductBarcodes_Product_Unit;
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_ProductBarcodes_ProductUnit')
    ALTER TABLE dbo.ProductBarcodes ADD CONSTRAINT FK_ProductBarcodes_ProductUnit
        FOREIGN KEY (ProductUnitId) REFERENCES dbo.ProductUnits(ProductUnitId);
IF EXISTS (SELECT 1 FROM sys.key_constraints WHERE name = N'UQ_ProductUnits_Product_UnitId')
    ALTER TABLE dbo.ProductUnits DROP CONSTRAINT UQ_ProductUnits_Product_UnitId;";

    /// <summary>قاعدة مؤقتة من SaylDB.sql (بالاسم المستبدل) ثم عودة لمخطط
    /// pre-24 — ثم سكربت Upgrade_24 مرتان: بلا خطأ، والمرشّح والمفتاح المركّب
    /// موجودان مرة واحدة بالضبط والمفتاح الأحادي رحل.</summary>
    [Fact]
    public async Task Upgrade24_Script_Twice_IsIdempotent_ConstraintsExactlyOnce()
    {
        string dbName = $"{DatabaseFixture.TestDbPrefix}_{Guid.NewGuid():N}";
        string script = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "SaylDB.sql"));
        script = script.Replace("SaylDB", dbName);
        DatabaseFixture.ExecuteBatches(script, master: true);
        try
        {
            DatabaseFixture.ExecuteBatches(RevertToPre24Sql);

            string upgrade24 = File.ReadAllText(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..", "Upgrade_24_BarcodeUnitIntegrity.sql"));
            DatabaseFixture.ExecuteBatches(upgrade24); // الأولى
            DatabaseFixture.ExecuteBatches(upgrade24); // إعادة التشغيل — بلا خطأ

            await using var cn = new SqlConnection(
                $@"Server=(localdb)\MSSQLLocalDB;Database={dbName};Trusted_Connection=True;TrustServerCertificate=True");
            await cn.OpenAsync();
            using var cmd = cn.CreateCommand();
            cmd.CommandText = @"
SELECT
    (SELECT COUNT(*) FROM sys.key_constraints
     WHERE name = N'UQ_ProductUnits_Product_UnitId'
       AND parent_object_id = OBJECT_ID(N'dbo.ProductUnits'))
  + (SELECT COUNT(*) FROM sys.foreign_keys
     WHERE name = N'FK_ProductBarcodes_Product_Unit'
       AND parent_object_id = OBJECT_ID(N'dbo.ProductBarcodes')
       AND delete_referential_action = 0) -- NO ACTION: لا CASCADE
  + (SELECT COUNT(*) FROM sys.foreign_keys
     WHERE name = N'FK_ProductBarcodes_ProductUnit') AS Value";
            // مرشّح مركّب (1) + FK مركّب (1) + المفتاح الأحادي أُسقِط (0) = 2
            Assert.Equal(2, Convert.ToInt32(await cmd.ExecuteScalarAsync()));
        }
        finally
        {
            DropScratchDatabase(dbName);
        }
    }

    /// <summary>إسقاط القاعدة المؤقتة — حاجزا الـfixture نفسهما (نمط حصري + تحقق باراميتر).</summary>
    private static void DropScratchDatabase(string dbName)
    {
        if (!DatabaseFixture.IsSafeTestDbName(dbName))
            throw new InvalidOperationException($"refusing to drop '{dbName}': outside the test-only pattern.");

        var csb = new SqlConnectionStringBuilder(DatabaseFixture.ConnectionString) { InitialCatalog = "master" };
        using var cn = new SqlConnection(csb.ConnectionString);
        cn.Open();
        using (var check = cn.CreateCommand())
        {
            check.CommandText = "SELECT name FROM sys.databases WHERE name = @name";
            check.Parameters.AddWithValue("@name", dbName);
            if (check.ExecuteScalar() is null)
                return;
        }
        using var cmd = cn.CreateCommand();
        cmd.CommandText = $"ALTER DATABASE [{dbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{dbName}];";
        cmd.ExecuteNonQuery();
    }

    // ═══ 4) التغليف: سكربت Upgrade_24 في حزمة المثبّت (نمط حقيقة Upgrade_23) ═══

    [Fact]
    public async Task Installer_Includes_Upgrade24_Migration()
    {
        string repoRoot = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..");
        string ps1 = await File.ReadAllTextAsync(Path.Combine(repoRoot, "installer", "build-installer.ps1"));
        string iss = await File.ReadAllTextAsync(Path.Combine(repoRoot, "installer", "setup.iss"));

        Assert.Contains("Upgrade_24_BarcodeUnitIntegrity.sql", ps1);
        Assert.Contains("Upgrade_24_BarcodeUnitIntegrity.sql", iss);
    }
}
