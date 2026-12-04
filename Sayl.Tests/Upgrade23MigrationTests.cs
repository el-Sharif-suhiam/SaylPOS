using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Sayl.Core.Data;
using Sayl.Core.Services;
using Xunit;

namespace Sayl.Tests;

/// <summary>
/// Upgrade_23 — المسار الحقيقي لترحيل الباركودات: قاعدة إرثية مؤقتة تُبنى
/// بنمط الـfixture نفسه (SaylDB.sql باسم اختباري + Upgrade_11..22) ثم
/// بذر منتج عبر TestSeed (بلا باركود — الحالة الإرثية) وترحيل صف أساسه
/// عبر توأم الإقلاع EnsureProductUnitsSchemaAsync (ترتيب الإقلاع الحقيقي:
/// وحدات ثم باركودات). يُشغَّل سكربت الترقية من مستودع الشيفرة.
/// يُثبت: ترحيل الباركود الإرثي إلى صف أساس الوحدة (نشط، والأصفار البادئة
/// محفوظة)، منتجات بلا باركود بلا صفوف، إعادة التشغيل بلا تكرار، تكافؤ
/// التوأم على قاعدة مُرحَّلة (noop كامل)، حواجز التفرّد في المحرك (الفهرس
/// الفريد المُرشَّح + الفريد المركّب + إعفاء IsActive = 0)، وقيود CHECK.
/// السلامة: اسم القاعدة عشوائي بنمط SaylCogsTest_{32hex} الحصري، والإسقاط
/// عبر حاجز النمط + التحقق باراميتر — نمط DatabaseFixture دون لمس قواعده.
/// </summary>
public partial class Upgrade23MigrationTests
{
    private readonly string _scratchDbName = $"SaylCogsTest_{Guid.NewGuid():N}";

    private string ScratchConnectionString =>
        $@"Server=(localdb)\MSSQLLocalDB;Database={_scratchDbName};Trusted_Connection=True;TrustServerCertificate=True";

    private static string RepoRoot =>
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..");

    private static string LoadScript(string fileName) =>
        File.ReadAllText(Path.Combine(RepoRoot, fileName));

    /// <summary>نمط أسماء قواعد الاختبار الحصري — نفس بوابة الـfixture.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^SaylCogsTest(_[0-9a-fA-F]{32})?$")]
    private static partial System.Text.RegularExpressions.Regex Regex_SafeTestDbName();

    /// <summary>تنفيذ سكربت مقسّمًا على GO — نفس نمط DatabaseFixture.ExecuteBatches.</summary>
    private void ExecuteBatches(string script, bool master = false)
    {
        string cs = master
            ? new SqlConnectionStringBuilder(ScratchConnectionString) { InitialCatalog = "master" }.ConnectionString
            : ScratchConnectionString;
        using var cn = new SqlConnection(cs);
        cn.Open();

        foreach (var batch in SplitOnGo(script))
        {
            if (string.IsNullOrWhiteSpace(batch))
                continue;
            using var cmd = cn.CreateCommand();
            cmd.CommandText = batch;
            cmd.CommandTimeout = 120;
            cmd.ExecuteNonQuery();
        }
    }

    private static IEnumerable<string> SplitOnGo(string script)
    {
        var batches = new List<string>();
        var current = new System.Text.StringBuilder();
        foreach (var line in script.Split('\n'))
        {
            if (line.Trim().Equals("GO", StringComparison.OrdinalIgnoreCase))
            {
                batches.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(line).Append('\n');
            }
        }
        batches.Add(current.ToString());
        return batches;
    }

    /// <summary>إسقاط القاعدة المؤقتة — حاجزا الـfixture نفسهما: نمط الاسم
    /// الحصري أولًا ثم التحقق من الوجود باراميتر قبل أي أمر إتلاف.</summary>
    private void SafeDropScratchDatabase()
    {
        if (!Regex_SafeTestDbName().IsMatch(_scratchDbName))
            throw new InvalidOperationException($"[test] refusing to drop '{_scratchDbName}': outside the test-only name pattern.");

        var csb = new SqlConnectionStringBuilder(ScratchConnectionString) { InitialCatalog = "master" };
        using var cn = new SqlConnection(csb.ConnectionString);
        cn.Open();

        using (var check = cn.CreateCommand())
        {
            check.CommandText = "SELECT name FROM sys.databases WHERE name = @name";
            check.Parameters.AddWithValue("@name", _scratchDbName);
            if (check.ExecuteScalar() is null)
                return; // لا شيء يُسقط
        }

        using (var cmd = cn.CreateCommand())
        {
            cmd.CommandText = $"ALTER DATABASE [{_scratchDbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_scratchDbName}];";
            cmd.ExecuteNonQuery();
        }
    }

    private SaylDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<SaylDbContext>()
            .UseSqlServer(ScratchConnectionString)
            .Options;
        return new SaylDbContext(options);
    }

    /// <summary>بناء قاعدة إرثية حتى Upgrade_22 (قبل الباركودات) + بذر مرجعي،
    /// ثم توأم الإقلاع للوحدات — المنتج المبذور أُنشئ بعد سريان Upgrade_20
    /// فلا صف أساس له حتى يمرّ مسار الإقلاع الحقيقي (وحدات قبل باركودات) —
    /// هذا بالضبط ما يفعله Program.cs لأي قاعدة قائمة.</summary>
    private TestSeed BuildLegacyDatabase()
    {
        string script = File.ReadAllText(Path.Combine(RepoRoot, "SaylDB.sql"));
        script = script.Replace("SaylDB", _scratchDbName);
        script = System.Text.RegularExpressions.Regex.Replace(
            script, @"^\s*UnitCost DECIMAL\(10,2\) NULL.*$\r?\n?",
            string.Empty,
            System.Text.RegularExpressions.RegexOptions.Multiline);
        ExecuteBatches(script, master: true);
        ExecuteBatches(clsUsersService.EnsureSchemaSql);
        ExecuteBatches(LoadScript("Upgrade_11_BatchUnitCost.sql"));
        ExecuteBatches(LoadScript("Upgrade_12_StockCountCountedAt.sql"));
        ExecuteBatches(LoadScript("Upgrade_13_StockCountPostedMovementId.sql"));
        ExecuteBatches(LoadScript("Upgrade_14_SystemLogsUserIdNullable.sql"));
        ExecuteBatches(LoadScript("Upgrade_15_UtcDefaults.sql"));
        ExecuteBatches(LoadScript("Upgrade_16_DefaultCreditLimit.sql"));
        ExecuteBatches(LoadScript("Upgrade_17_CreditApprovals.sql"));
        ExecuteBatches(LoadScript("Upgrade_18_CreditApprovalGrantPolicy.sql"));
        ExecuteBatches(LoadScript("Upgrade_19_AnnualInvoiceNumbering.sql"));
        ExecuteBatches(LoadScript("Upgrade_20_ProductUnits.sql"));
        ExecuteBatches(LoadScript("Upgrade_21_TransactionUnitSnapshots.sql"));
        ExecuteBatches(LoadScript("Upgrade_22_QuantityColumnsDecimal.sql"));

        // بذر مرجعي عبر النموذج (منتج بلا باركود — الحالة الإرثية حرفيًا)
        using var db = CreateContext();
        var seed = TestSeed.SeedAsync(db, $"up23-{Guid.NewGuid():N}"[..12]).GetAwaiter().GetResult();

        // ترتيب الإقلاع الحقيقي: توأم الوحدات قبل توأم الباركودات —
        // يمنح المنتج المبذور صف أساسه (الترحيل في 20 سبق البذر)
        new clsProductService(db).EnsureProductUnitsSchemaAsync().GetAwaiter().GetResult();
        return seed;
    }

    /// <summary>منح منتج مبذور باركودًا إرثيًا بـUPDATE خام — قبل سكربت
    /// Upgrade_23 (نمط RevertQuantityColumnsToInt في معالجة الحالة).</summary>
    private void SetLegacyBarcode(int productId, string barcode)
    {
        using var cn = new SqlConnection(ScratchConnectionString);
        cn.Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = "UPDATE dbo.Products SET Barcode = @b WHERE ProductId = @p";
        cmd.Parameters.AddWithValue("@b", barcode);
        cmd.Parameters.AddWithValue("@p", productId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>ProductUnitId لصف أساس منتج (حارس الترحيل في 20/الإقلاع).</summary>
    private async Task<int> BaseUnitIdAsync(int productId)
    {
        await using var cn = new SqlConnection(ScratchConnectionString);
        await cn.OpenAsync();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = @"SELECT ProductUnitId FROM dbo.ProductUnits
                            WHERE ProductId = @p AND IsBase = 1";
        cmd.Parameters.AddWithValue("@p", productId);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    private async Task<int> ReadCountAsync(string sql)
    {
        await using var cn = new SqlConnection(ScratchConnectionString);
        await cn.OpenAsync();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        object? raw = await cmd.ExecuteScalarAsync();
        Assert.NotNull(raw);
        return Convert.ToInt32(raw);
    }

    // ═══ a) الترحيل: الباركود الإرثي يصبح صفًا نشطًا مرتبطًا بصف الأساس ═══

    [Fact]
    public async Task Migration_CopiesLegacyBarcode_ToBaseUnitRow_Active_LeadingZerosPreserved()
    {
        SafeDropScratchDatabase();
        try
        {
            TestSeed seed = BuildLegacyDatabase();
            // باركود بأصفار بادئة — NVARCHAR يجب أن يحفظه حرفيًا (INT يهدمه)
            SetLegacyBarcode(seed.ProductId, "0000UP23A");

            ExecuteBatches(LoadScript("Upgrade_23_ProductBarcodes.sql"));

            using var cn = new SqlConnection(ScratchConnectionString);
            await cn.OpenAsync();
            using var cmd = cn.CreateCommand();
            cmd.CommandText = @"
SELECT pb.Barcode, pb.IsActive, pu.ProductUnitId, pu.IsBase
FROM dbo.ProductBarcodes pb
JOIN dbo.ProductUnits pu ON pu.ProductUnitId = pb.ProductUnitId
WHERE pb.ProductId = @p";
            cmd.Parameters.AddWithValue("@p", seed.ProductId);
            using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync(), "الترحيل يجب أن يُنشئ صفًا للباركود الإرثي");
            Assert.Equal("0000UP23A", reader.GetString(0)); // الأصفار البادئة محفوظة
            Assert.True(reader.GetBoolean(1));               // IsActive = 1
            Assert.Equal(await BaseUnitIdAsync(seed.ProductId), reader.GetInt32(2));
            Assert.True(reader.GetBoolean(3));               // مرتبط بصف الأساس تحديدًا
            Assert.False(await reader.ReadAsync());          // صف واحد بالضبط

            // والمنتج التجريبي المبذور من SaylDB.sql نفسه: رمزه رُحِّل إلى أساسه 'قطعة'
            int demoRows = await ReadCountAsync(@"
SELECT COUNT(*) FROM dbo.ProductBarcodes pb
JOIN dbo.ProductUnits pu ON pu.ProductUnitId = pb.ProductUnitId AND pu.IsBase = 1
JOIN dbo.Products p ON p.ProductId = pb.ProductId
WHERE p.Barcode = N'6281002123450' AND pb.Barcode = N'6281002123450' AND pb.IsActive = 1");
            Assert.Equal(1, demoRows);
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    // ═══ b) منتج بلا باركود: لا صف يُختلق له ═══

    [Fact]
    public async Task Migration_NullBarcodeProduct_GetsNoRow()
    {
        SafeDropScratchDatabase();
        try
        {
            TestSeed seed = BuildLegacyDatabase(); // TestSeed يبذر بلا باركود
            Assert.Equal(1, await ReadCountAsync(
                "SELECT COUNT(*) FROM dbo.Products WHERE ProductId = " + seed.ProductId +
                " AND Barcode IS NULL"));

            ExecuteBatches(LoadScript("Upgrade_23_ProductBarcodes.sql"));

            Assert.Equal(0, await ReadCountAsync(
                "SELECT COUNT(*) FROM dbo.ProductBarcodes WHERE ProductId = " + seed.ProductId));
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    // ═══ c) Idempotency: إعادة التشغيل لا تكرر صفوف الترحيل ═══

    [Fact]
    public async Task Migration_IsIdempotent_RerunProducesNoDuplicates()
    {
        SafeDropScratchDatabase();
        try
        {
            TestSeed seed = BuildLegacyDatabase();
            SetLegacyBarcode(seed.ProductId, "0000UP23C");
            ExecuteBatches(LoadScript("Upgrade_23_ProductBarcodes.sql"));

            int rowsBefore = await ReadCountAsync("SELECT COUNT(*) FROM dbo.ProductBarcodes");
            int legacyRows = await ReadCountAsync(
                "SELECT COUNT(*) FROM dbo.ProductBarcodes WHERE ProductId = " + seed.ProductId);

            ExecuteBatches(LoadScript("Upgrade_23_ProductBarcodes.sql")); // إعادة التشغيل

            Assert.Equal(rowsBefore, await ReadCountAsync("SELECT COUNT(*) FROM dbo.ProductBarcodes"));
            Assert.Equal(legacyRows, await ReadCountAsync(
                "SELECT COUNT(*) FROM dbo.ProductBarcodes WHERE ProductId = " + seed.ProductId));
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    // ═══ d) توأم تعريفي: مسار الإقلاع على قاعدة مُرحَّلة = noop كامل ═══

    [Fact]
    public async Task TwinEnsure_OnMigratedDb_IsNoop_RowsAndCatalogUnchanged()
    {
        SafeDropScratchDatabase();
        try
        {
            TestSeed seed = BuildLegacyDatabase();
            SetLegacyBarcode(seed.ProductId, "0000UP23D");
            ExecuteBatches(LoadScript("Upgrade_23_ProductBarcodes.sql"));

            int rowsBefore = await ReadCountAsync("SELECT COUNT(*) FROM dbo.ProductBarcodes");
            int objectsBefore = await ReadCountAsync(@"
SELECT (SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.ProductBarcodes'))
     + (SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.ProductBarcodes') AND name IS NOT NULL)
     + (SELECT COUNT(*) FROM sys.objects o WHERE o.parent_object_id = OBJECT_ID(N'dbo.ProductBarcodes')
        AND o.type IN ('PK','UQ','C','F','D'))");

            // المسار الحقيقي للإقلاع: الخدمة بنفس طريقة Program.cs
            using (var db = CreateContext())
            {
                await new clsProductService(db).EnsureProductBarcodesSchemaAsync();
            }

            Assert.Equal(rowsBefore, await ReadCountAsync("SELECT COUNT(*) FROM dbo.ProductBarcodes"));
            Assert.Equal(objectsBefore, await ReadCountAsync(@"
SELECT (SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.ProductBarcodes'))
     + (SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.ProductBarcodes') AND name IS NOT NULL)
     + (SELECT COUNT(*) FROM sys.objects o WHERE o.parent_object_id = OBJECT_ID(N'dbo.ProductBarcodes')
        AND o.type IN ('PK','UQ','C','F','D'))"));
            // الفهرس الفريد المُرشَّح موجود بالضبط مرة واحدة (لم يُهدم ولم يُعاد)
            Assert.Equal(1, await ReadCountAsync(
                "SELECT COUNT(*) FROM sys.indexes WHERE name = N'UQ_ProductBarcodes_Barcode_Active' " +
                "AND object_id = OBJECT_ID(N'dbo.ProductBarcodes')"));
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    // ═══ e) حواجز التفرّد في المحرك ═══

    [Fact]
    public async Task UniquenessBarriers_FilteredUnique_CompositeUnique_InactiveExemption()
    {
        SafeDropScratchDatabase();
        try
        {
            TestSeed seed = BuildLegacyDatabase();
            SetLegacyBarcode(seed.ProductId, "0000UP23E");
            ExecuteBatches(LoadScript("Upgrade_23_ProductBarcodes.sql"));

            // منتج ثانٍ (بلا باركود) + صف أساسه عبر توأم الإقلاع
            int product2;
            using (var db = CreateContext())
            {
                await db.Database.ExecuteSqlRawAsync(@"
INSERT INTO dbo.Products (Name, Type, IsActive) VALUES (N'up23-p2', N'stock', 1)");
                product2 = await db.Products.OrderBy(p => p.ProductId).Select(p => p.ProductId).LastAsync();
                await new clsProductService(db).EnsureProductUnitsSchemaAsync();
            }
            int base2 = await BaseUnitIdAsync(product2);
            int base1 = await BaseUnitIdAsync(seed.ProductId);

            using var db2 = CreateContext();

            // 1) نفس الرمز على منتج مختلف بصف نشط → الفهرس الفريد المُرشَّح يرفض
            await Assert.ThrowsAnyAsync<SqlException>(() => db2.Database.ExecuteSqlRawAsync($@"
INSERT INTO dbo.ProductBarcodes (ProductId, ProductUnitId, Barcode, IsActive)
VALUES ({product2}, {base2}, N'0000UP23E', 1)"));

            // 2) نفس الرمز على نفس المنتج (حتى بصف وحدة آخر) → الفريد المركّب يرفض
            await Assert.ThrowsAnyAsync<SqlException>(() => db2.Database.ExecuteSqlRawAsync($@"
INSERT INTO dbo.ProductBarcodes (ProductId, ProductUnitId, Barcode, IsActive)
VALUES ({seed.ProductId}, {base1}, N'0000UP23E', 1)"));

            // 3) نفس الرمز على منتج مختلف بصف مُعطَّل (IsActive = 0) → مُعفى (ينجح)
            await db2.Database.ExecuteSqlRawAsync($@"
INSERT INTO dbo.ProductBarcodes (ProductId, ProductUnitId, Barcode, IsActive)
VALUES ({product2}, {base2}, N'0000UP23E', 0)");
            Assert.Equal(1, await ReadCountAsync(
                "SELECT COUNT(*) FROM dbo.ProductBarcodes WHERE ProductId = " + product2 +
                " AND Barcode = N'0000UP23E' AND IsActive = 0"));
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    // ═══ f) قيود CHECK: الفراغ والمقصوصية تُرفضان عند الباب ═══

    [Fact]
    public async Task CheckConstraints_RejectEmpty_AndUntrimmedBarcode()
    {
        SafeDropScratchDatabase();
        try
        {
            TestSeed seed = BuildLegacyDatabase();
            ExecuteBatches(LoadScript("Upgrade_23_ProductBarcodes.sql"));
            int base1 = await BaseUnitIdAsync(seed.ProductId);

            using var db = CreateContext();

            // النص الفارغ مرفوض (CK_ProductBarcodes_Barcode)
            await Assert.ThrowsAnyAsync<SqlException>(() => db.Database.ExecuteSqlRawAsync($@"
INSERT INTO dbo.ProductBarcodes (ProductId, ProductUnitId, Barcode, IsActive)
VALUES ({seed.ProductId}, {base1}, N'', 1)"));

            // الأطراف غير المقصوصة مرفوضة (CK_ProductBarcodes_BarcodeTrim)
            await Assert.ThrowsAnyAsync<SqlException>(() => db.Database.ExecuteSqlRawAsync($@"
INSERT INTO dbo.ProductBarcodes (ProductId, ProductUnitId, Barcode, IsActive)
VALUES ({seed.ProductId}, {base1}, N' 0000UP23F ', 1)"));
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    // ═══ g) التطبيع عند الترحيل: القيم الملوثة بالمسافات تشفى ذاتيًا ═══

    [Fact]
    public async Task Migration_TrimsWhitespacePollutedLegacyBarcode_WhitespaceOnlyGetsNoRow()
    {
        SafeDropScratchDatabase();
        try
        {
            TestSeed seed = BuildLegacyDatabase();

            // منتج ثانٍ بصف أساس كامل — بارهود الإرثي فراغي بحت (مثل N' ')
            int wsProduct;
            using (var db = CreateContext())
            {
                await db.Database.ExecuteSqlRawAsync(@"
INSERT INTO dbo.Products (Name, Type, IsActive) VALUES (N'up23-ws', N'stock', 1)");
                wsProduct = await db.Products.OrderBy(p => p.ProductId).Select(p => p.ProductId).LastAsync();
                await new clsProductService(db).EnsureProductUnitsSchemaAsync();
            }

            // قيمة إرثية ملوثة بالمسافات على المنتج المبذور، وفراغية بحتة على الثاني
            SetLegacyBarcode(seed.ProductId, " 00628100 ");
            using (var cn = new SqlConnection(ScratchConnectionString))
            {
                cn.Open();
                using var cmd = cn.CreateCommand();
                cmd.CommandText = "UPDATE dbo.Products SET Barcode = @b WHERE ProductId = @p";
                cmd.Parameters.AddWithValue("@b", "   ");
                cmd.Parameters.AddWithValue("@p", wsProduct);
                cmd.ExecuteNonQuery();
            }

            ExecuteBatches(LoadScript("Upgrade_23_ProductBarcodes.sql"));

            // الملوث بالمسافات شُفي ذاتيًا: صف مقصوص '00628100' نشطًا على أساسه
            Assert.Equal(1, await ReadCountAsync(
                "SELECT COUNT(*) FROM dbo.ProductBarcodes WHERE ProductId = " + seed.ProductId +
                " AND Barcode = N'00628100' AND IsActive = 1"));

            // لم يُدخَل النص المبطَّن حرفيًا أبدًا (قيود CHECK كانت ستمنعه أصلًا)
            Assert.Equal(0, await ReadCountAsync(
                "SELECT COUNT(*) FROM dbo.ProductBarcodes WHERE Barcode = N' 00628100 '"));

            // الفراغي البحت لا صف له (الحارس LTRIM(RTRIM) <> N'' — لا إجهاض إقلاع)
            Assert.Equal(0, await ReadCountAsync(
                "SELECT COUNT(*) FROM dbo.ProductBarcodes WHERE ProductId = " + wsProduct));

            // إعادة التشغيل لا تكرر: المقارنة ضد القيمة المقصوصة نفسها المُدخلة
            ExecuteBatches(LoadScript("Upgrade_23_ProductBarcodes.sql"));
            Assert.Equal(1, await ReadCountAsync(
                "SELECT COUNT(*) FROM dbo.ProductBarcodes WHERE ProductId = " + seed.ProductId +
                " AND Barcode = N'00628100' AND IsActive = 1"));
            Assert.Equal(1, await ReadCountAsync(
                "SELECT COUNT(*) FROM dbo.ProductBarcodes WHERE Barcode = N'00628100'"));
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    // ═══ h) المسار الحقيقي للإنشاء: إسقاط الجدول ثم السكربت pre-23 → 23 ═══

    [Fact]
    public async Task Script_CreatesTableIndexes_FromDroppedTable_AndMigratesLegacy()
    {
        SafeDropScratchDatabase();
        try
        {
            TestSeed seed = BuildLegacyDatabase();
            SetLegacyBarcode(seed.ProductId, "0000UP23H");
            ExecuteBatches(LoadScript("Upgrade_23_ProductBarcodes.sql")); // قاعدة مُرحَّلة كاملة أولًا

            // إسقاط الجدول بالكامل — السكربت التالي يمرّ بالانتقال الحقيقي
            // pre-23 → 23 (CREATE TABLE + الفهارس + الترحيل) لا noop
            using (var cn = new SqlConnection(ScratchConnectionString))
            {
                cn.Open();
                using var cmd = cn.CreateCommand();
                cmd.CommandText = "DROP TABLE dbo.ProductBarcodes;";
                cmd.ExecuteNonQuery();
            }

            ExecuteBatches(LoadScript("Upgrade_23_ProductBarcodes.sql"));

            // الجدول أُعيد إنشاؤه والفهرسان حاضران بالاسمين تحديدًا
            Assert.Equal(1, await ReadCountAsync(
                "SELECT COUNT(*) FROM sys.tables WHERE name = N'ProductBarcodes'"));
            Assert.Equal(1, await ReadCountAsync(
                "SELECT COUNT(*) FROM sys.indexes WHERE name = N'UQ_ProductBarcodes_Barcode_Active' " +
                "AND object_id = OBJECT_ID(N'dbo.ProductBarcodes')"));
            Assert.Equal(1, await ReadCountAsync(
                "SELECT COUNT(*) FROM sys.indexes WHERE name = N'IX_ProductBarcodes_Product' " +
                "AND object_id = OBJECT_ID(N'dbo.ProductBarcodes')"));

            // والترحيل أعاد صف الإرثي (نشطًا على أساس المنتج) بعد الإسقاط
            Assert.Equal(1, await ReadCountAsync(
                "SELECT COUNT(*) FROM dbo.ProductBarcodes WHERE ProductId = " + seed.ProductId +
                " AND Barcode = N'0000UP23H' AND IsActive = 1"));
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    // ═══ i) Preflight الاصطدام: قيمتان إرثيتان تتطابقان بعد التطبيع = إجهاض صاخب ═══

    /// <summary>العيب المُصلَّح: ' 123456' و'123456' يتطابقان بعد LTRIM(RTRIM)
    /// — وكانت الدفعة الثانية تنتهك UQ_ProductBarcodes_Barcode_Active بعد قيام
    /// الجدول والفهارس (حالة مقطوعة). الآن: preflight يرمي قبل أي DDL برسالة
    /// تسمّي القيم والمعرفات، والمعاملة تضمن لا جدول ولا صفوف جزئية، وصفوف
    /// Products بلا مساس (لا فقد بيانات ولا إصلاح صامت).</summary>
    [Fact]
    public async Task PreflightCollision_ScriptFailsLoudly_NamesValues_AndRollsBack()
    {
        SafeDropScratchDatabase();
        try
        {
            TestSeed seed = BuildLegacyDatabase();
            // منتج ثانٍ بصف أساس كامل — ثم قيمتان إرثيتان تتطابقان بعد القصّ
            int product2;
            using (var db = CreateContext())
            {
                await db.Database.ExecuteSqlRawAsync(@"
INSERT INTO dbo.Products (Name, Type, IsActive) VALUES (N'up23-c2', N'stock', 1)");
                product2 = await db.Products.OrderBy(p => p.ProductId).Select(p => p.ProductId).LastAsync();
                await new clsProductService(db).EnsureProductUnitsSchemaAsync();
            }
            SetLegacyBarcode(seed.ProductId, " 123456");
            SetLegacyBarcode(product2, "123456");
            int productsBefore = await ReadCountAsync("SELECT COUNT(*) FROM dbo.Products");

            // الانتقال الحقيقي pre-23 → 23: إسقاط الجدول أولًا كي يُثبت أن
            // preflight يسبق أي DDL (لا جدول يُترك خلف الإجهاض)
            using (var cn = new SqlConnection(ScratchConnectionString))
            {
                cn.Open();
                using var cmd = cn.CreateCommand();
                cmd.CommandText = "IF OBJECT_ID(N'dbo.ProductBarcodes', N'U') IS NOT NULL DROP TABLE dbo.ProductBarcodes;";
                cmd.ExecuteNonQuery();
            }

            var ex = Assert.Throws<SqlException>(() =>
                ExecuteBatches(LoadScript("Upgrade_23_ProductBarcodes.sql")));

            // الرسالة صاخبة وقابلة للتصرف: القيمتان والمعرفان في النص
            Assert.Contains("123456", ex.Message);
            Assert.Contains("ProductId=" + seed.ProductId, ex.Message);
            Assert.Contains("ProductId=" + product2, ex.Message);

            // لا حالة مقطوعة: لا جدول ولا صفوف جزئية، وProducts بلا مساس
            Assert.Equal(0, await ReadCountAsync(
                "SELECT COUNT(*) FROM sys.tables WHERE name = N'ProductBarcodes'"));
            Assert.Equal(productsBefore, await ReadCountAsync("SELECT COUNT(*) FROM dbo.Products"));
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    /// <summary>نفس القاعدة بعد إصلاح القيم (تمييزها): السكربت ينجح — جدول
    /// بقيمته الصحيحة، كل منتج صفه المُقصوص نشطًا على أساسه.</summary>
    [Fact]
    public async Task PreflightCollision_AfterFixingValues_ScriptSucceeds()
    {
        SafeDropScratchDatabase();
        try
        {
            TestSeed seed = BuildLegacyDatabase();
            int product2;
            using (var db = CreateContext())
            {
                await db.Database.ExecuteSqlRawAsync(@"
INSERT INTO dbo.Products (Name, Type, IsActive) VALUES (N'up23-c3', N'stock', 1)");
                product2 = await db.Products.OrderBy(p => p.ProductId).Select(p => p.ProductId).LastAsync();
                await new clsProductService(db).EnsureProductUnitsSchemaAsync();
            }
            SetLegacyBarcode(seed.ProductId, " 123456");
            SetLegacyBarcode(product2, "123456");
            using (var cn = new SqlConnection(ScratchConnectionString))
            {
                cn.Open();
                using var cmd = cn.CreateCommand();
                cmd.CommandText = "IF OBJECT_ID(N'dbo.ProductBarcodes', N'U') IS NOT NULL DROP TABLE dbo.ProductBarcodes;";
                cmd.ExecuteNonQuery();
            }
            Assert.Throws<SqlException>(() => ExecuteBatches(LoadScript("Upgrade_23_ProductBarcodes.sql")));

            // الإصلاح: تمييز القيمتين الإرثيتين ثم إعادة التشغيل — نجاح كامل
            SetLegacyBarcode(product2, "123457");
            ExecuteBatches(LoadScript("Upgrade_23_ProductBarcodes.sql"));

            Assert.Equal(1, await ReadCountAsync(
                "SELECT COUNT(*) FROM sys.tables WHERE name = N'ProductBarcodes'"));
            Assert.Equal(1, await ReadCountAsync(
                "SELECT COUNT(*) FROM dbo.ProductBarcodes WHERE ProductId = " + seed.ProductId +
                " AND Barcode = N'123456' AND IsActive = 1"));
            Assert.Equal(1, await ReadCountAsync(
                "SELECT COUNT(*) FROM dbo.ProductBarcodes WHERE ProductId = " + product2 +
                " AND Barcode = N'123457' AND IsActive = 1"));
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    // ═══ j) مسار الإقلاع: توأم الـensure يفشل صاخبًا ويعيد المحاولة بلا ابتلاع ═══

    /// <summary>EnsureProductBarcodesSchemaAsync على قاعدة اصطدام: يرمي برسالة
    /// تسمّي القيم والمعرفات (preflight داخل المعاملة → تراجع كليًا)، والنداء
    /// الثاني يعيد المحاولة ويرمي من جديد (لا حالة مبتلَعة ولا «مُعلَّم
    /// مُطبَّقًا») — فشل الإقلاع فوق هذا هو ما يرفضه Program.cs الإقلاع به.</summary>
    [Fact]
    public async Task BootEnsure_OnCollisionData_ThrowsNamingValues_AndReattempts()
    {
        SafeDropScratchDatabase();
        try
        {
            TestSeed seed = BuildLegacyDatabase();
            int product2;
            using (var db = CreateContext())
            {
                await db.Database.ExecuteSqlRawAsync(@"
INSERT INTO dbo.Products (Name, Type, IsActive) VALUES (N'up23-e2', N'stock', 1)");
                product2 = await db.Products.OrderBy(p => p.ProductId).Select(p => p.ProductId).LastAsync();
                await new clsProductService(db).EnsureProductUnitsSchemaAsync();
            }
            SetLegacyBarcode(seed.ProductId, " 987654");
            SetLegacyBarcode(product2, "987654");
            using (var cn = new SqlConnection(ScratchConnectionString))
            {
                cn.Open();
                using var cmd = cn.CreateCommand();
                cmd.CommandText = "IF OBJECT_ID(N'dbo.ProductBarcodes', N'U') IS NOT NULL DROP TABLE dbo.ProductBarcodes;";
                cmd.ExecuteNonQuery();
            }
            int productsBefore = await ReadCountAsync("SELECT COUNT(*) FROM dbo.Products");

            // النداء الأول: يرمي برسالة صاخبة تسمّي القيم والمعرفات
            var ex1 = await Assert.ThrowsAsync<SqlException>(async () =>
            {
                using var db = CreateContext();
                await new clsProductService(db).EnsureProductBarcodesSchemaAsync();
            });
            Assert.Contains("987654", ex1.Message);
            Assert.Contains("ProductId=" + seed.ProductId, ex1.Message);
            Assert.Contains("ProductId=" + product2, ex1.Message);

            // لا حالة مقطوعة بعد التراجع: لا جدول، وProducts بلا مساس
            Assert.Equal(0, await ReadCountAsync(
                "SELECT COUNT(*) FROM sys.tables WHERE name = N'ProductBarcodes'"));
            Assert.Equal(productsBefore, await ReadCountAsync("SELECT COUNT(*) FROM dbo.Products"));

            // النداء الثاني: يعيد المحاولة فعلًا (يرمي من جديد — لا ابتلاع)
            var ex2 = await Assert.ThrowsAsync<SqlException>(async () =>
            {
                using var db = CreateContext();
                await new clsProductService(db).EnsureProductBarcodesSchemaAsync();
            });
            Assert.Contains("987654", ex2.Message);
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    // ═══ التغليف: سكربت Upgrade_23 يجب أن يُنسخ إلى حزمة المثبّت ═══
    // (نمط Installer_Includes_Upgrade11_Migration في BatchUnitCostUpgradeTests)

    /// <summary>التغليف: سكربت Upgrade_23 يجب أن يُنسخ إلى حزمة المثبّت
    /// (قائمة المصادر في build-installer.ps1 وقسم [Files] في setup.iss) —
    /// غيابه يُثبّت قاعدة بلا جدول باركودات ولا مرآة إرثية مُرحَّلة.</summary>
    [Fact]
    public async Task Installer_Includes_Upgrade23_Migration()
    {
        string repoRoot = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..");
        string ps1 = await File.ReadAllTextAsync(Path.Combine(repoRoot, "installer", "build-installer.ps1"));
        string iss = await File.ReadAllTextAsync(Path.Combine(repoRoot, "installer", "setup.iss"));

        Assert.Contains("Upgrade_23_ProductBarcodes.sql", ps1);
        Assert.Contains("Upgrade_23_ProductBarcodes.sql", iss);
    }
}
