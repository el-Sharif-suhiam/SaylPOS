using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Sayl.Core.Data;
using Sayl.Core.Services;
using Xunit;

namespace Sayl.Tests;

/// <summary>
/// Upgrade_22 — مسار النشر الفعلي: قاعدة إرثية مؤقتة تُبنى بنمط
/// Upgrade22MigrationTests نفسه (SaylDB.sql باسم اختباري + Upgrade_11..21 + 23)
/// ثم يُرجَع الزمن إلى أعمدة INT — ويُنادى التوأم داخل الشيفرة
/// clsProductService.EnsureQuantityColumnsDecimalAsync بنفس طريقة Program.cs
/// (عبر الخدمة لا بتنفيذ ملف .sql مباشرة). يُثبت: الأعمدة العشرة
/// DECIMAL(10,3) بنفس Nullability، القيم محفوظة (5 إلى 5.000)، الافتراضيات
/// قائمة وتسري، الفهرس يعود، القيد يعود ويمنع 0، والحالة المقطوعة
/// (ترحيل جزئي) تكتمل، وقاعدة التركيب الجديد بلا أي أثر بنيوي.
/// السلامة: اسم القاعدة عشوائي بنمط SaylCogsTest_{32hex} الحصري —
/// نمط DatabaseFixture دون لمس قواعده.
/// </summary>
public partial class QuantityColumnsDeploymentTests
{
    private static readonly string ScratchDbName = $"SaylCogsTest_{Guid.NewGuid():N}";

    private static string ScratchConnectionString =>
        $@"Server=(localdb)\MSSQLLocalDB;Database={ScratchDbName};Trusted_Connection=True;TrustServerCertificate=True";

    private static string RepoRoot =>
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..");

    private static string LoadScript(string fileName) =>
        File.ReadAllText(Path.Combine(RepoRoot, fileName));

    /// <summary>نمط أسماء قواعد الاختبار الحصري — نفس بوابة الـfixture.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^SaylCogsTest(_[0-9a-fA-F]{32})?$")]
    private static partial System.Text.RegularExpressions.Regex Regex_SafeTestDbName();

    /// <summary>تنفيذ سكربت مقسّمًا على GO — نفس نمط DatabaseFixture.ExecuteBatches.</summary>
    private static void ExecuteBatches(string script, bool master = false)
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
    private static void SafeDropScratchDatabase()
    {
        if (!Regex_SafeTestDbName().IsMatch(ScratchDbName))
            throw new InvalidOperationException($"[test] refusing to drop '{ScratchDbName}': outside the test-only name pattern.");

        var csb = new SqlConnectionStringBuilder(ScratchConnectionString) { InitialCatalog = "master" };
        using var cn = new SqlConnection(csb.ConnectionString);
        cn.Open();

        using (var check = cn.CreateCommand())
        {
            check.CommandText = "SELECT name FROM sys.databases WHERE name = @name";
            check.Parameters.AddWithValue("@name", ScratchDbName);
            if (check.ExecuteScalar() is null)
                return; // لا شيء يُسقط
        }

        using (var cmd = cn.CreateCommand())
        {
            cmd.CommandText = $"ALTER DATABASE [{ScratchDbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{ScratchDbName}];";
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>المسار الحقيقي للنشر: الخدمة بنفس طريقة Program.cs — سياق على
    /// قاعدة الاختبار ثم clsProductService.EnsureQuantityColumnsDecimalAsync.</summary>
    private static async Task RunBootEnsureAsync()
    {
        var options = new DbContextOptionsBuilder<SaylDbContext>()
            .UseSqlServer(ScratchConnectionString)
            .Options;
        await using var db = new SaylDbContext(options);
        await new clsProductService(db).EnsureQuantityColumnsDecimalAsync();
    }

    /// <summary>بناء قاعدة إرثية: مخطط كامل حتى Upgrade_21 (قبل الكسري) —
    /// بنمط الـfixture: SaylDB.sql باسم اختباري وبلا عمود UnitCost ثم
    /// EnsureSchema ثم سكربتات الترقية من مستودع الشيفرة.</summary>
    private static TestSeed BuildLegacyDatabase()
    {
        string script = File.ReadAllText(Path.Combine(RepoRoot, "SaylDB.sql"));
        script = script.Replace("SaylDB", ScratchDbName);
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
        ExecuteBatches(LoadScript("Upgrade_23_ProductBarcodes.sql"));

        var options = new DbContextOptionsBuilder<SaylDbContext>()
            .UseSqlServer(ScratchConnectionString)
            .Options;
        using var db = new SaylDbContext(options);
        return TestSeed.SeedAsync(db, $"qcdep-{Guid.NewGuid():N}"[..12]).GetAwaiter().GetResult();
    }

    /// <summary>إرجاع الزمن: القيد يُسقَط والأعمدة العشرة تُحوَّل إلى INT —
    /// حالة قاعدة ما قبل Upgrade_22 حرفيًا (الافتراضيات على أعمدة INT).</summary>
    private static void RevertQuantityColumnsToInt()
    {
        ExecuteBatches(@"
IF OBJECT_ID(N'dbo.CK_StockReservations_Quantity', N'C') IS NOT NULL
    ALTER TABLE dbo.StockReservations DROP CONSTRAINT CK_StockReservations_Quantity;

DECLARE @df sysname, @dfdef nvarchar(max), @tbl sysname, @col sysname;
DECLARE df_cur CURSOR LOCAL FAST_FORWARD FOR
    SELECT dc.name, dc.definition, OBJECT_NAME(dc.parent_object_id), COL_NAME(dc.parent_object_id, dc.parent_column_id)
    FROM sys.default_constraints dc
    WHERE dc.parent_object_id IN (OBJECT_ID(N'dbo.Products'), OBJECT_ID(N'dbo.Inventory'),
                                  OBJECT_ID(N'dbo.InvoiceItems'), OBJECT_ID(N'dbo.StockReservations'))
      AND COL_NAME(dc.parent_object_id, dc.parent_column_id) IN
          (N'ReorderLevel', N'QuantityAvailable', N'QuantityReserved', N'Quantity');
OPEN df_cur;
FETCH NEXT FROM df_cur INTO @df, @dfdef, @tbl, @col;
WHILE @@FETCH_STATUS = 0
BEGIN
    EXEC(N'ALTER TABLE dbo.' + @tbl + N' DROP CONSTRAINT ' + @df + N';');
    FETCH NEXT FROM df_cur INTO @df, @dfdef, @tbl, @col;
END
CLOSE df_cur; DEALLOCATE df_cur;

IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Inventory_QuantityAvailable'
           AND object_id = OBJECT_ID(N'dbo.Inventory'))
    DROP INDEX IX_Inventory_QuantityAvailable ON dbo.Inventory;

ALTER TABLE dbo.Products ALTER COLUMN ReorderLevel INT NULL;
ALTER TABLE dbo.Batches ALTER COLUMN BatchQuantity INT NOT NULL;
ALTER TABLE dbo.Inventory ALTER COLUMN QuantityAvailable INT NULL;
ALTER TABLE dbo.Inventory ALTER COLUMN QuantityReserved INT NULL;
ALTER TABLE dbo.InvoiceItems ALTER COLUMN Quantity INT NOT NULL;
ALTER TABLE dbo.StockReservations ALTER COLUMN Quantity INT NOT NULL;
ALTER TABLE dbo.StockMovements ALTER COLUMN Quantity INT NOT NULL;
ALTER TABLE dbo.StockCounts ALTER COLUMN BookQuantity INT NOT NULL;
ALTER TABLE dbo.StockCounts ALTER COLUMN CountedQuantity INT NULL;
ALTER TABLE dbo.StockCounts ALTER COLUMN BookQuantityAtCount INT NULL;

ALTER TABLE dbo.Products ADD CONSTRAINT DF_Products_ReorderLevel DEFAULT (0) FOR ReorderLevel;
ALTER TABLE dbo.Inventory ADD CONSTRAINT DF_Inventory_QuantityAvailable DEFAULT (0) FOR QuantityAvailable;
ALTER TABLE dbo.Inventory ADD CONSTRAINT DF_Inventory_QuantityReserved DEFAULT (0) FOR QuantityReserved;
ALTER TABLE dbo.InvoiceItems ADD CONSTRAINT DF_InvoiceItems_Quantity DEFAULT (1) FOR Quantity;
ALTER TABLE dbo.StockReservations ADD CONSTRAINT DF_StockReservations_Quantity DEFAULT (1) FOR Quantity;

CREATE INDEX IX_Inventory_QuantityAvailable ON dbo.Inventory(QuantityAvailable);");
    }

    /// <summary>محاكاة رَن مقطوع: الأعمدة بلا عوائق فقط تحوّلت (ReorderLevel
    /// بأسقاط/إعادة افتراضيها، وBatchQuantity، وأعمدة StockCounts الثلاثة) —
    /// والباقي ما زال INT بفهرسه وافتراضياته وCK. الإقلاع التالي يجب أن يكمل.</summary>
    private static void ConvertSomeColumnsToDecimalOnly()
    {
        ExecuteBatches(@"
DECLARE @df sysname, @dfdef nvarchar(max);
SELECT @df = dc.name, @dfdef = dc.definition
FROM sys.default_constraints dc
JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
WHERE dc.parent_object_id = OBJECT_ID(N'dbo.Products') AND c.name = N'ReorderLevel';
IF @df IS NOT NULL EXEC(N'ALTER TABLE dbo.Products DROP CONSTRAINT ' + @df + N';');
ALTER TABLE dbo.Products ALTER COLUMN ReorderLevel DECIMAL(10,3) NULL;
IF @df IS NOT NULL EXEC(N'ALTER TABLE dbo.Products ADD CONSTRAINT ' + @df + N' DEFAULT ' + @dfdef + N' FOR ReorderLevel;');

ALTER TABLE dbo.Batches ALTER COLUMN BatchQuantity DECIMAL(10,3) NOT NULL;
ALTER TABLE dbo.StockCounts ALTER COLUMN BookQuantity DECIMAL(10,3) NOT NULL;
ALTER TABLE dbo.StockCounts ALTER COLUMN CountedQuantity DECIMAL(10,3) NULL;
ALTER TABLE dbo.StockCounts ALTER COLUMN BookQuantityAtCount DECIMAL(10,3) NULL;");
    }

    /// <summary>صفوف معروفة بأعداد صحيحة على كل عمود من العشرة — تحفظ قيمتها
    /// بعد التحويل (5 إلى 5.000 دلاليًا).</summary>
    private static void InsertKnownLegacyRows(TestSeed seed)
    {
        ExecuteBatches($@"
UPDATE dbo.Products SET ReorderLevel = 5 WHERE ProductId = {seed.ProductId};
IF NOT EXISTS (SELECT 1 FROM dbo.Inventory WHERE ProductId = {seed.ProductId})
    INSERT INTO dbo.Inventory (ProductId, QuantityAvailable, QuantityReserved) VALUES ({seed.ProductId}, 0, 0);
UPDATE dbo.Inventory SET QuantityAvailable = 12, QuantityReserved = 2 WHERE ProductId = {seed.ProductId};

INSERT INTO dbo.Batches (ProductId, BatchNumber, BatchQuantity, CreatedAt)
VALUES ({seed.ProductId}, N'B-DEP22', 7, GETUTCDATE());
DECLARE @bid INT = SCOPE_IDENTITY();

INSERT INTO dbo.Invoices (Type, Status, PaymentStatus, PartyType, PartyId, UserId, TotalAmount, DiscountAmount, TaxAmount, NetAmount, InvoiceNumber, CreatedAt)
VALUES (N'purchase', N'completed', N'paid', N'S', {seed.SupplierId}, {seed.UserId}, 50, 0, 0, 50, N'{TestSeed.NewInvoiceNumber()}', GETUTCDATE());
DECLARE @iid INT = SCOPE_IDENTITY();

INSERT INTO dbo.InvoiceItems (InvoiceId, ProductId, Quantity, BatchId, ItemPrice, ItemCost)
VALUES (@iid, {seed.ProductId}, 5, @bid, 10, 10);
INSERT INTO dbo.StockReservations (InvoiceId, ProductId, Quantity)
VALUES (@iid, {seed.ProductId}, 5);
INSERT INTO dbo.StockMovements (ProductId, MovementType, Quantity, SourceType)
VALUES ({seed.ProductId}, N'purchase', -3, N'ManualAdjustment');
INSERT INTO dbo.StockCounts (CountSessionId, ProductId, ProductName, BookQuantity, CountedQuantity, CountedBy, BookQuantityAtCount)
VALUES (999002, {seed.ProductId}, N'DEP22', 10, 9, {seed.UserId}, 10);");
    }

    /// <summary>عدد أعمدة الكميات العشرة التي هي DECIMAL(10,3) فعلًا —
    /// دقة 10 وسلّم 3 من sys.columns.</summary>
    private static async Task<int> DecimalColumnCountAsync()
    {
        await using var cn = new SqlConnection(ScratchConnectionString);
        await cn.OpenAsync();
        using var cmd = cn.CreateCommand();
        cmd.CommandText =
            "SELECT COUNT(*) FROM sys.columns c " +
            "JOIN sys.types t ON t.user_type_id = c.user_type_id " +
            "WHERE t.name = N'decimal' AND c.precision = 10 AND c.scale = 3 AND (" +
            string.Join(" OR ", KnownColumns.Select(k =>
                $"(c.object_id = OBJECT_ID(N'dbo.{k.Table}') AND c.name = N'{k.Column}')")) + ")";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    // بذرة معروفة لأعمدة العشرة (جدول.عمود) — للفحص النوعي والقيمي
    private static readonly (string Table, string Column, decimal Expected)[] KnownColumns =
    {
        ("Products", "ReorderLevel", 5m),
        ("Batches", "BatchQuantity", 7m),
        ("Inventory", "QuantityAvailable", 12m),
        ("Inventory", "QuantityReserved", 2m),
        ("InvoiceItems", "Quantity", 5m),
        ("StockReservations", "Quantity", 5m),
        ("StockMovements", "Quantity", -3m),
        ("StockCounts", "BookQuantity", 10m),
        ("StockCounts", "CountedQuantity", 9m),
        ("StockCounts", "BookQuantityAtCount", 10m),
    };

    /// <summary>Nullability المتوقعة لكل عمود من العشرة (true = قابل للـ NULL)
    /// — تُقارَن حرفيًا مع sys.columns بعد التحويل.</summary>
    private static readonly (string Table, string Column, bool Nullable)[] ExpectedNullability =
    {
        ("Products", "ReorderLevel", true),
        ("Batches", "BatchQuantity", false),
        ("Inventory", "QuantityAvailable", true),
        ("Inventory", "QuantityReserved", true),
        ("InvoiceItems", "Quantity", false),
        ("StockReservations", "Quantity", false),
        ("StockMovements", "Quantity", false),
        ("StockCounts", "BookQuantity", false),
        ("StockCounts", "CountedQuantity", true),
        ("StockCounts", "BookQuantityAtCount", true),
    };

    /// <summary>خريطة (جدول.عمود -> Nullability الحالية) من sys.columns.</summary>
    private static async Task<Dictionary<string, bool>> ReadNullabilityAsync()
    {
        await using var cn = new SqlConnection(ScratchConnectionString);
        await cn.OpenAsync();
        using var cmd = cn.CreateCommand();
        cmd.CommandText =
            "SELECT OBJECT_NAME(object_id) + N'.' + name, is_nullable FROM sys.columns WHERE " +
            string.Join(" OR ", KnownColumns.Select(k =>
                $"(object_id = OBJECT_ID(N'dbo.{k.Table}') AND name = N'{k.Column}')"));
        var map = new Dictionary<string, bool>();
        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            map[reader.GetString(0)] = reader.GetBoolean(1);
        return map;
    }

    private static async Task<decimal> ReadScalarAsync(string sql)
    {
        await using var cn = new SqlConnection(ScratchConnectionString);
        await cn.OpenAsync();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        object? raw = await cmd.ExecuteScalarAsync();
        Assert.NotNull(raw);
        return Convert.ToDecimal(raw);
    }

    private static async Task<int> ReadCountAsync(string sql)
    {
        await using var cn = new SqlConnection(ScratchConnectionString);
        await cn.OpenAsync();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        object? raw = await cmd.ExecuteScalarAsync();
        Assert.NotNull(raw);
        return Convert.ToInt32(raw);
    }

    private static async Task<string> ReadStringAsync(string sql)
    {
        await using var cn = new SqlConnection(ScratchConnectionString);
        await cn.OpenAsync();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        object? raw = await cmd.ExecuteScalarAsync();
        Assert.NotNull(raw);
        return Convert.ToString(raw)!;
    }

    /// <summary>مرشّح الصف المزروع المعروف لكل جدول — قيم seed أعداد صحيحة
    /// (معرّفات) فالاقتباس الآمن.</summary>
    private static string RowFilter(string table, TestSeed seed) => table switch
    {
        "Products" => $"ProductId = {seed.ProductId}",
        "Batches" => "BatchNumber = N'B-DEP22'",
        "Inventory" => $"ProductId = {seed.ProductId}",
        "InvoiceItems" => "InvoiceId = (SELECT MIN(InvoiceId) FROM dbo.Invoices WHERE Type = N'purchase')",
        "StockReservations" => "InvoiceId = (SELECT MIN(InvoiceId) FROM dbo.Invoices WHERE Type = N'purchase') " +
                               $"AND ProductId = {seed.ProductId}",
        "StockMovements" => $"ProductId = {seed.ProductId} AND MovementType = N'purchase' AND SourceType = N'ManualAdjustment'",
        "StockCounts" => "CountSessionId = 999002",
        _ => throw new ArgumentOutOfRangeException(nameof(table)),
    };

    /// <summary>البنية المحيطة بالكميات: فهرس الكمية المتاحة + القيود الخمسة
    /// + CK الحجز — يجب أن تُحفَظ أو تُعاد بأسمائها بعد كل تحويل.</summary>
    private static async Task<(int Indexes, int Defaults, int Checks)> ReadStructureCountsAsync()
    {
        int indexes = await ReadCountAsync(
            "SELECT COUNT(*) AS Value FROM sys.indexes WHERE name = N'IX_Inventory_QuantityAvailable' " +
            "AND object_id = OBJECT_ID(N'dbo.Inventory')");
        int defaults = await ReadCountAsync(
            "SELECT COUNT(*) AS Value FROM sys.default_constraints dc " +
            "JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id " +
            "WHERE (dc.parent_object_id = OBJECT_ID(N'dbo.Products') AND c.name = N'ReorderLevel') " +
            "OR (dc.parent_object_id = OBJECT_ID(N'dbo.Inventory') AND c.name IN (N'QuantityAvailable', N'QuantityReserved')) " +
            "OR (dc.parent_object_id = OBJECT_ID(N'dbo.InvoiceItems') AND c.name = N'Quantity') " +
            "OR (dc.parent_object_id = OBJECT_ID(N'dbo.StockReservations') AND c.name = N'Quantity')");
        int checks = await ReadCountAsync(
            "SELECT COUNT(*) AS Value FROM sys.check_constraints " +
            "WHERE object_id = OBJECT_ID(N'dbo.CK_StockReservations_Quantity', N'C')");
        return (indexes, defaults, checks);
    }

    /// <summary>بصمة بنيوية كاملة للترقية: الأعمدة العشرة (نوع/دقة/سلّم/nullable)
    /// + القيود الخمسة + الفهرس + CK — **بمعرّفات sys object_id**. الإسقاط/إعادة
    /// أي قيد أو فهرس يُولِّد object_id جديدًا فتختلف البصمة: تطابق البصمة قبل/بعد
    /// الإقلاع يثبت صفر DDL حرفيًا لا مجرد تطابق النتيجة النهائية.</summary>
    private static async Task<List<string>> ReadSchemaFingerprintAsync()
    {
        await using var cn = new SqlConnection(ScratchConnectionString);
        await cn.OpenAsync();
        using var cmd = cn.CreateCommand();
        cmd.CommandText =
            "SELECT N'col|' + OBJECT_NAME(object_id) + N'.' + name + N'|' + " +
            "CAST(system_type_id AS NVARCHAR(10)) + N'|' + CAST(precision AS NVARCHAR(3)) + N'|' + " +
            "CAST(scale AS NVARCHAR(3)) + N'|' + CAST(is_nullable AS NVARCHAR(1)) " +
            "FROM sys.columns WHERE " +
            string.Join(" OR ", KnownColumns.Select(k =>
                $"(object_id = OBJECT_ID(N'dbo.{k.Table}') AND name = N'{k.Column}')")) + " " +
            "UNION ALL " +
            "SELECT N'df|' + dc.name + N'|' + OBJECT_NAME(dc.parent_object_id) + N'.' + " +
            "COL_NAME(dc.parent_object_id, dc.parent_column_id) + N'|' + CAST(dc.object_id AS NVARCHAR(20)) " +
            "FROM sys.default_constraints dc " +
            "JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id " +
            "WHERE (dc.parent_object_id = OBJECT_ID(N'dbo.Products') AND c.name = N'ReorderLevel') " +
            "OR (dc.parent_object_id = OBJECT_ID(N'dbo.Inventory') AND c.name IN (N'QuantityAvailable', N'QuantityReserved')) " +
            "OR (dc.parent_object_id = OBJECT_ID(N'dbo.InvoiceItems') AND c.name = N'Quantity') " +
            "OR (dc.parent_object_id = OBJECT_ID(N'dbo.StockReservations') AND c.name = N'Quantity') " +
            "UNION ALL " +
            "SELECT N'ix|' + name + N'|' + CAST(object_id AS NVARCHAR(20)) " +
            "FROM sys.indexes WHERE name = N'IX_Inventory_QuantityAvailable' " +
            "AND object_id = OBJECT_ID(N'dbo.Inventory') " +
            "UNION ALL " +
            "SELECT N'ck|' + name + N'|' + CAST(object_id AS NVARCHAR(20)) " +
            "FROM sys.check_constraints " +
            "WHERE object_id = OBJECT_ID(N'dbo.CK_StockReservations_Quantity', N'C')";
        var rows = new List<string>();
        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add(reader.GetString(0));
        rows.Sort();
        return rows;
    }

    /// <summary>إدراج حجز بكمية محددة على فاتورة شراء جديدة — لعزل رفض القيد
    /// عن فهرس التفرّد (فاتورة جديدة = لا صف حجز سابق لها).</summary>
    private static async Task InsertReservationWithQuantityAsync(TestSeed seed, decimal quantity)
    {
        await using var cn = new SqlConnection(ScratchConnectionString);
        await cn.OpenAsync();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = $@"
INSERT INTO dbo.Invoices (Type, Status, PaymentStatus, PartyType, PartyId, UserId, TotalAmount, DiscountAmount, TaxAmount, NetAmount, InvoiceNumber, CreatedAt)
VALUES (N'purchase', N'completed', N'paid', N'S', {seed.SupplierId}, {seed.UserId}, 0, 0, 0, 0, N'{TestSeed.NewInvoiceNumber()}', GETUTCDATE());
DECLARE @iid INT = SCOPE_IDENTITY();
INSERT INTO dbo.StockReservations (InvoiceId, ProductId, Quantity)
VALUES (@iid, {seed.ProductId}, {quantity.ToString(System.Globalization.CultureInfo.InvariantCulture)});";
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>إدراج حجز بلا كمية إطلاقًا — الافتراضي (1) يجب أن يسري.</summary>
    private static async Task InsertReservationDefaultQuantityAsync(TestSeed seed)
    {
        await using var cn = new SqlConnection(ScratchConnectionString);
        await cn.OpenAsync();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = $@"
INSERT INTO dbo.Invoices (Type, Status, PaymentStatus, PartyType, PartyId, UserId, TotalAmount, DiscountAmount, TaxAmount, NetAmount, InvoiceNumber, CreatedAt)
VALUES (N'purchase', N'completed', N'paid', N'S', {seed.SupplierId}, {seed.UserId}, 0, 0, 0, 0, N'{TestSeed.NewInvoiceNumber()}', GETUTCDATE());
DECLARE @iid INT = SCOPE_IDENTITY();
INSERT INTO dbo.StockReservations (InvoiceId, ProductId) VALUES (@iid, {seed.ProductId});";
        await cmd.ExecuteNonQueryAsync();
    }

    // ═══ 1) القاعدة الإرثية: مسار الإقلاع الفعلي يحوّل العشرة ويحفظ كل شيء ═══

    [Fact]
    public async Task LegacyIntDb_BootEnsureMethod_ConvertsAllTenColumns_PreservesValuesNullabilityDefaultsIndexAndCheck()
    {
        SafeDropScratchDatabase();
        try
        {
            // ── الحالة الإرثية: أعمدة INT بلا قيد الحجز ثم صفوف معروفة ──
            TestSeed seed = BuildLegacyDatabase();
            RevertQuantityColumnsToInt();
            InsertKnownLegacyRows(seed);

            // تحقق شرطي: التحويل العكسي واقع فعلًا (StockReservations.Quantity كان INT)
            Assert.Equal("int", await ReadStringAsync(
                "SELECT TYPE_NAME(system_type_id) AS Value FROM sys.columns " +
                "WHERE object_id = OBJECT_ID(N'dbo.StockReservations') AND name = N'Quantity'"));

            // ── المسار الحقيقي: الخدمة بنفس طريقة Program.cs ──
            await RunBootEnsureAsync();

            // 1) الأعمدة العشرة كلها DECIMAL(10,3) — دقة 10 وسلّم 3
            Assert.Equal(10, await DecimalColumnCountAsync());

            // 2) Nullability محفوظة حرفيًا لكل عمود من العشرة
            var nullability = await ReadNullabilityAsync();
            Assert.Equal(10, nullability.Count);
            foreach (var (table, column, nullable) in ExpectedNullability)
                Assert.True(nullability[$"{table}.{column}"] == nullable,
                    $"{table}.{column} nullability changed");

            // 3) القيم المعروفة محفوظة حرفيًا (5 -> 5.000)
            foreach (var (table, column, expected) in KnownColumns)
            {
                decimal actual = await ReadScalarAsync(
                    $"SELECT CAST({column} AS DECIMAL(10,3)) AS Value FROM dbo.{table} " +
                    $"WHERE {RowFilter(table, seed)}");
                Assert.Equal(expected, actual);
            }

            // 4) الفهرس عاد (بالاسم) — وقيود الافتراضيات الخمسة كلها موجودة بأعمدتها
            Assert.Equal(1, await ReadCountAsync(
                "SELECT COUNT(*) AS Value FROM sys.indexes WHERE name = N'IX_Inventory_QuantityAvailable' " +
                "AND object_id = OBJECT_ID(N'dbo.Inventory')"));
            Assert.Equal(5, await ReadCountAsync(
                "SELECT COUNT(*) AS Value FROM sys.default_constraints dc " +
                "JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id " +
                "WHERE (dc.parent_object_id = OBJECT_ID(N'dbo.Products') AND c.name = N'ReorderLevel') " +
                "OR (dc.parent_object_id = OBJECT_ID(N'dbo.Inventory') AND c.name IN (N'QuantityAvailable', N'QuantityReserved')) " +
                "OR (dc.parent_object_id = OBJECT_ID(N'dbo.InvoiceItems') AND c.name = N'Quantity') " +
                "OR (dc.parent_object_id = OBJECT_ID(N'dbo.StockReservations') AND c.name = N'Quantity')"));

            // 5) الافتراضي وظيفي: إدراج بلا كمية -> 1.000
            await InsertReservationDefaultQuantityAsync(seed);
            Assert.Equal(1.000m, await ReadScalarAsync(
                "SELECT CAST(Quantity AS DECIMAL(10,3)) AS Value FROM dbo.StockReservations " +
                "WHERE ReservationId = (SELECT MAX(ReservationId) FROM dbo.StockReservations)"));

            // 6) القيد عاد (بالاسم) ويمنع الصفر وظيفيًا (إدراج 0 -> رفض)
            Assert.Equal(1, await ReadCountAsync(
                "SELECT COUNT(*) AS Value FROM sys.check_constraints " +
                "WHERE object_id = OBJECT_ID(N'dbo.CK_StockReservations_Quantity', N'C')"));
            await Assert.ThrowsAnyAsync<SqlException>(() => InsertReservationWithQuantityAsync(seed, 0m));

            // 7) إعادة الإقلاع: بلا أخطاء وبلا أثر (idempotent)
            await RunBootEnsureAsync();
            Assert.Equal(10, await DecimalColumnCountAsync());
            Assert.Equal(5.000m, await ReadScalarAsync(
                $"SELECT CAST(Quantity AS DECIMAL(10,3)) AS Value FROM dbo.StockReservations WHERE {RowFilter("StockReservations", seed)}"));
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    // ═══ 2) الحالة المقطوعة (ترحيل جزئي): الإقلاع التالي يكمل الباقي ═══

    [Fact]
    public async Task PartialMigrationState_BootEnsureMethod_CompletesRemainingColumns()
    {
        SafeDropScratchDatabase();
        try
        {
            TestSeed seed = BuildLegacyDatabase();
            RevertQuantityColumnsToInt();
            InsertKnownLegacyRows(seed);

            // رَن مقطوع: 5 أعمدة فقط تحوّلت (بلا فهرس/CK/افتراضيات عوائقها) والباقي INT
            ConvertSomeColumnsToDecimalOnly();
            Assert.Equal(5, await DecimalColumnCountAsync());
            Assert.Equal("int", await ReadStringAsync(
                "SELECT TYPE_NAME(system_type_id) AS Value FROM sys.columns " +
                "WHERE object_id = OBJECT_ID(N'dbo.StockReservations') AND name = N'Quantity'"));

            // الإقلاع التالي يكمل الأعمدة الخمسة المتبقية بكل محيطها
            await RunBootEnsureAsync();

            Assert.Equal(10, await DecimalColumnCountAsync());

            var nullability = await ReadNullabilityAsync();
            Assert.Equal(10, nullability.Count);
            foreach (var (table, column, nullable) in ExpectedNullability)
                Assert.True(nullability[$"{table}.{column}"] == nullable,
                    $"{table}.{column} nullability changed");

            foreach (var (table, column, expected) in KnownColumns)
            {
                decimal actual = await ReadScalarAsync(
                    $"SELECT CAST({column} AS DECIMAL(10,3)) AS Value FROM dbo.{table} " +
                    $"WHERE {RowFilter(table, seed)}");
                Assert.Equal(expected, actual);
            }

            var (indexes, defaults, checks) = await ReadStructureCountsAsync();
            Assert.Equal(1, indexes);  // IX_Inventory_QuantityAvailable عاد
            Assert.Equal(5, defaults); // الافتراضيات الخمسة قائمة
            Assert.Equal(1, checks);   // CK_StockReservations_Quantity عاد
            await Assert.ThrowsAnyAsync<SqlException>(() => InsertReservationWithQuantityAsync(seed, 0m));
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    // ═══ 3) قاعدة التركيب الجديد (decimal أصلًا): الإقلاع أثره صفري بنيويًا ═══

    [Fact]
    public async Task FreshDecimalDb_BootEnsureMethod_IsStructuralNoOp()
    {
        SafeDropScratchDatabase();
        try
            {
            // تركيب جديد كامل (SaylDB.sql الحالية: الكميات decimal أصلًا) + صفوف معروفة
            TestSeed seed = BuildLegacyDatabase();
            InsertKnownLegacyRows(seed);

            // لقطة قبل الإقلاع: الأنواع والفهرس والافتراضيات وCK وقيمة معروفة
            Assert.Equal(10, await DecimalColumnCountAsync());
            var nullabilityBefore = await ReadNullabilityAsync();
            var (indexesBefore, defaultsBefore, checksBefore) = await ReadStructureCountsAsync();
            decimal reorderBefore = await ReadScalarAsync(
                $"SELECT CAST(ReorderLevel AS DECIMAL(10,3)) AS Value FROM dbo.Products WHERE {RowFilter("Products", seed)}");

            await RunBootEnsureAsync();

            // لقطة بعد الإقلاع: مطابقة تمامًا — لا تغيير نوعي ولا بنيوي
            Assert.Equal(10, await DecimalColumnCountAsync());
            var nullabilityAfter = await ReadNullabilityAsync();
            Assert.Equal(nullabilityBefore.Count, nullabilityAfter.Count);
            foreach (var (table, column, nullable) in ExpectedNullability)
                Assert.True(nullabilityAfter[$"{table}.{column}"] == nullable,
                    $"{table}.{column} nullability changed");
            var (indexesAfter, defaultsAfter, checksAfter) = await ReadStructureCountsAsync();
            Assert.Equal(indexesBefore, indexesAfter);
            Assert.Equal(defaultsBefore, defaultsAfter);
            Assert.Equal(checksBefore, checksAfter);
            Assert.Equal(1, indexesAfter);  // بلا تكرار
            Assert.Equal(1, checksAfter);   // بلا تكرار
            Assert.Equal(reorderBefore, await ReadScalarAsync(
                $"SELECT CAST(ReorderLevel AS DECIMAL(10,3)) AS Value FROM dbo.Products WHERE {RowFilter("Products", seed)}"));
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    // ═══ 4) قاعدة decimal بلا أي churn: الإقلاع صفر DDL حرفيًا (object_id ثابتة) ═══

    [Fact]
    public async Task AlreadyUpgradedDb_NoDdlExecuted()
    {
        SafeDropScratchDatabase();
        try
        {
            TestSeed seed = BuildLegacyDatabase();
            InsertKnownLegacyRows(seed);
            Assert.Equal(10, await DecimalColumnCountAsync());

            // بصمة قبل الإقلاع: 10 أعمدة + 5 افتراضيات + الفهرس + CK بمعرّفاتها
            var before = await ReadSchemaFingerprintAsync();
            Assert.Equal(10, before.Count(s => s.StartsWith("col|", StringComparison.Ordinal)));
            Assert.Equal(5, before.Count(s => s.StartsWith("df|", StringComparison.Ordinal)));
            Assert.Equal(1, before.Count(s => s.StartsWith("ix|", StringComparison.Ordinal)));
            Assert.Equal(1, before.Count(s => s.StartsWith("ck|", StringComparison.Ordinal)));

            await RunBootEnsureAsync();

            // تطابق البصمة حرفيًا: object_id واحد للفهرس/القيود = لم تُسقَط ولا
            // أُعيد بناؤها — صفر DDL (الإسقاط/الإعادة كانا يتولدان معرّفات جديدة).
            var after = await ReadSchemaFingerprintAsync();
            Assert.Equal(before, after);

            // الافتراضي والقيد ما زالا وظيفيين (واقيان لا مجرد موجودين)
            await InsertReservationDefaultQuantityAsync(seed);
            Assert.Equal(1.000m, await ReadScalarAsync(
                "SELECT CAST(Quantity AS DECIMAL(10,3)) AS Value FROM dbo.StockReservations " +
                "WHERE ReservationId = (SELECT MAX(ReservationId) FROM dbo.StockReservations)"));
            await Assert.ThrowsAnyAsync<SqlException>(() => InsertReservationWithQuantityAsync(seed, 0m));
            _ = seed;
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    // ═══ 5) طرفيات متوازية على قاعدة مشتركة: القفل يُسلسِل وكلها تنجح ═══

    [Fact]
    public async Task ConcurrentMigration_MultipleTerminals_AllSucceed_NoDuplicateWork()
    {
        SafeDropScratchDatabase();
        try
        {
            TestSeed seed = BuildLegacyDatabase();
            RevertQuantityColumnsToInt();
            InsertKnownLegacyRows(seed);

            // ثلاث طرفيات متوازية، سياق مستقل لكل واحدة على القاعدة الإرثية نفسها —
            // نمط إقلاع شبكة حقيقي: الأولى تحوّل، والباقيان ينتظران القفل ثم يجريان
            // الحواجز فيجدانها مستوفاة (لا-عملية، لا أخطاء، لا تحويل مزدوج).
            var errors = new string?[3];
            var tasks = Enumerable.Range(0, 3).Select(async i =>
            {
                try
                {
                    var options = new DbContextOptionsBuilder<SaylDbContext>()
                        .UseSqlServer(ScratchConnectionString)
                        .Options;
                    await using var db = new SaylDbContext(options);
                    await new clsProductService(db).EnsureQuantityColumnsDecimalAsync();
                }
                catch (Exception ex)
                {
                    errors[i] = $"{ex.GetType().Name}: {ex.Message}";
                }
            }).ToArray();
            await Task.WhenAll(tasks);
            Assert.All(errors, e => Assert.Null(e));

            // النتيجة النهائية: تحويل فعّال واحد — كل شيء decimal والمحيط قائم
            Assert.Equal(10, await DecimalColumnCountAsync());
            var (indexes, defaults, checks) = await ReadStructureCountsAsync();
            Assert.Equal(1, indexes);
            Assert.Equal(5, defaults);
            Assert.Equal(1, checks);

            // البيانات محفوظة والقيد وظيفي بعد التسلسل
            foreach (var (table, column, expected) in KnownColumns)
            {
                decimal actual = await ReadScalarAsync(
                    $"SELECT CAST({column} AS DECIMAL(10,3)) AS Value FROM dbo.{table} " +
                    $"WHERE {RowFilter(table, seed)}");
                Assert.Equal(expected, actual);
            }
            await Assert.ThrowsAnyAsync<SqlException>(() => InsertReservationWithQuantityAsync(seed, 0m));
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    // ═══ 6) فشل حقيقي: يُرمى (فالإقلاع يُجهض سياسةً)، يتراجع كليًا، ويُعاد أمنًا ═══
    // سياسة الإقلاع (فشل الترقية ⇒ لا بدء) تنفذ في Program.cs المقترنة بـWinForms —
    // غير قابلة لاختبار وحدة. جذرها قرار واحد: EnsureQuantityColumnsDecimalAsync
    // يرمي ⇒ إجهض. هنا يُثبت جذر القرار على مستوى الخدمة: فشل التحويل يُرمى بصوت
    // عالٍ، يتراجع كليًا (لا مخطط مقطوع)، ويُعاد بنجاح بعد إزالة العائق (retry-safe).

    [Fact]
    public async Task MigrationFailure_ThrowsRollsBackAtomically_AndRecoversAfterObstructionRemoved()
    {
        SafeDropScratchDatabase();
        try
        {
            TestSeed seed = BuildLegacyDatabase();
            RevertQuantityColumnsToInt();
            InsertKnownLegacyRows(seed);

            // عائق حقيقي: عرض SCHEMABINDING على عمود العرضة يحجب ALTER COLUMN
            // (Msg 5074: «العنصر معتمد على العمود») — فشل ترحيل حقيقي لا مُصطنَع
            ExecuteBatches(@"
CREATE VIEW dbo.v_QCFailObstruction WITH SCHEMABINDING
AS SELECT QuantityAvailable FROM dbo.Inventory;");

            // الفشل يُرمى (سياسة الإقلاع الجديدة تعتبره فادحًا وتُجهض) — لا صمت
            await Assert.ThrowsAnyAsync<SqlException>(() => RunBootEnsureAsync());

            // التراجع كليًا: ما تحوّل قبل الجدول الفاشل (Products/Batches) عاد INT —
            // لا مخطط مقطوع يُهجَر البرنامج فوقه
            Assert.Equal(0, await DecimalColumnCountAsync());

            // retry-safe: بعد إزالة العائق يعيد المحاولة فيكتمل كاملًا
            ExecuteBatches("DROP VIEW dbo.v_QCFailObstruction;");
            await RunBootEnsureAsync();
            Assert.Equal(10, await DecimalColumnCountAsync());
            var (indexes, defaults, checks) = await ReadStructureCountsAsync();
            Assert.Equal(1, indexes);
            Assert.Equal(5, defaults);
            Assert.Equal(1, checks);
            Assert.Equal(5m, await ReadScalarAsync(
                $"SELECT CAST(Quantity AS DECIMAL(10,3)) AS Value FROM dbo.StockReservations WHERE {RowFilter("StockReservations", seed)}"));
            _ = seed;
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }
}
