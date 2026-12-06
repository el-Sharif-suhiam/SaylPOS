using Microsoft.Data.SqlClient;
using Sayl.Core.Services;
using Xunit;

namespace Sayl.Tests;

/// <summary>
/// Conservative legacy-barcode classification policy (Upgrade_25 / runtime twin).
/// Business-rule change: the migration/runtime schema ensure must NEVER auto-classify
/// previously-unclassified rows by barcode appearance. A value that merely matches the
/// historical internal shape (S + yyMMdd + 5 digits) may be an external supplier code
/// that coincidentally matches, so shape+valid-date is only a human-review candidate
/// signal, not proof of internal provenance.
///
/// Policy under test:
/// - Preserve every barcode value exactly as stored (byte-for-byte) — no rewrites.
/// - Preserve existing IsGenerated metadata: never flip 1 -> 0, never auto-tag 0 -> 1.
/// - Unclassified legacy values remain IsGenerated = 0 and stay usable.
/// - Preflight considers ONLY rows already IsGenerated = 1 (the set that enters the
///   filtered unique index) and throws 51025 naming both ids on true duplicates.
/// - Duplicate/ambiguous unclassified lookalikes do NOT abort migration and stay 0.
/// - Re-run is a no-op for classification and never fails 2601.
/// - Reconciliation is a separate manual, explicit-id-only script (human decision).
///
/// Safety: isolated scratch DB (SaylCogsTest_{guid}), dropped after each test.
/// </summary>
public partial class LegacyBarcodeClassificationTests
{
    private readonly string _scratchDbName = $"SaylCogsTest_{Guid.NewGuid():N}";

    private string ScratchConnectionString =>
        $@"Server=(localdb)\MSSQLLocalDB;Database={_scratchDbName};Trusted_Connection=True;TrustServerCertificate=True";

    private static string RepoRoot =>
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..");

    private static string Upgrade25Script =>
        File.ReadAllText(Path.Combine(RepoRoot, "Upgrade_25_InternalBarcodePolicy.sql"));

    private static string ReconcileScriptTemplate =>
        File.ReadAllText(Path.Combine(RepoRoot, "docs", "database", "Reconcile_LegacyBarcodeClassification.sql"));

    private const string MinimalPre25TableSql = @"
CREATE TABLE dbo.ProductBarcodes
(
    ProductBarcodeId INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ProductBarcodes PRIMARY KEY,
    Barcode NVARCHAR(50) NOT NULL,
    IsActive BIT NOT NULL CONSTRAINT DF_ProductBarcodes_IsActive DEFAULT (1),
    CreatedAt DATETIME2 NULL CONSTRAINT DF_ProductBarcodes_CreatedAt DEFAULT (SYSUTCDATETIME())
);";

    private const string MinimalPre25TableWithFlagSql = @"
CREATE TABLE dbo.ProductBarcodes
(
    ProductBarcodeId INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ProductBarcodes PRIMARY KEY,
    Barcode NVARCHAR(50) NOT NULL,
    IsActive BIT NOT NULL CONSTRAINT DF_ProductBarcodes_IsActive DEFAULT (1),
    CreatedAt DATETIME2 NULL CONSTRAINT DF_ProductBarcodes_CreatedAt DEFAULT (SYSUTCDATETIME()),
    IsGenerated BIT NOT NULL CONSTRAINT DF_ProductBarcodes_IsGenerated DEFAULT (0)
);";

    private const string MinimalTwinSchemaSql = @"
CREATE TABLE dbo.Products
(
    ProductId INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Products PRIMARY KEY,
    Name NVARCHAR(100) NOT NULL,
    Barcode NVARCHAR(50) NULL,
    Unit NVARCHAR(20) NULL
);
CREATE TABLE dbo.ProductUnits
(
    ProductUnitId INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ProductUnits PRIMARY KEY,
    ProductId INT NOT NULL,
    Name NVARCHAR(20) NOT NULL,
    IsBase BIT NOT NULL
);
CREATE TABLE dbo.ProductBarcodes
(
    ProductBarcodeId INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ProductBarcodes PRIMARY KEY,
    ProductId INT NOT NULL,
    ProductUnitId INT NOT NULL,
    Barcode NVARCHAR(50) NOT NULL,
    IsActive BIT NOT NULL CONSTRAINT DF_ProductBarcodes_IsActive DEFAULT (1),
    CreatedAt DATETIME2 NULL CONSTRAINT DF_ProductBarcodes_CreatedAt DEFAULT (SYSUTCDATETIME()),
    IsGenerated BIT NOT NULL CONSTRAINT DF_ProductBarcodes_IsGenerated DEFAULT (0)
);
INSERT INTO dbo.Products (Name, Unit) VALUES (N'legacy-p', N'piece');
INSERT INTO dbo.ProductUnits (ProductId, Name, IsBase) VALUES (1, N'piece', 1);
INSERT INTO dbo.ProductBarcodes (ProductId, ProductUnitId, Barcode, IsActive) VALUES
    (1, 1, N'S26010100001', 1),   -- strict legacy shape+valid date, but UNCLASSIFIED -> must stay 0
    (1, 1, N's26010199999', 0),   -- lowercase s -> not strict
    (1, 1, N'S26023000001', 0),   -- impossible date -> not strict
    (1, 1, N'S2601010000¹', 0),  -- non-ASCII digit -> not strict
    (1, 1, N'6281002123450', 0);  -- external -> not strict";

    // --- 1) Predicate: strict ASCII shape + valid yyMMdd (candidate signal only) ---

    [Theory]
    [InlineData("S26010100001", true)]  // valid strict candidate
    [InlineData("S24022900001", true)]  // leap day
    [InlineData("S00022900001", true)]  // 2000 leap day
    [InlineData("S26130100001", false)] // month 13
    [InlineData("S26000100001", false)] // month 00
    [InlineData("S26023000001", false)] // Feb 30
    [InlineData("S99022900001", false)] // 2099 not leap year (and outside 2000..2099 leap rule as written? actually 2099 not leap)
    [InlineData("s26010100001", false)] // lowercase s
    [InlineData("S2601010000¹", false)] // non-ASCII digit (superscript)
    [InlineData("6281002123450", false)] // EAN
    [InlineData("S2601010000", false)]  // 11 chars
    [InlineData("S260101000012", false)] // 13 chars
    [InlineData("X26010100001", false)] // wrong prefix
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsLegacyInternalCode_RequiresAsciiAndValidDate(string? barcode, bool expected)
        => Assert.Equal(expected, clsInternalBarcodePolicy.IsLegacyInternalCode(barcode));

    // --- 2) Migration: NO auto-classification; values preserved; rerun no-op ---

    [Fact]
    public void Script_DoesNotAutoClassify_StrictLookalikes_AndNeverRewritesValues()
    {
        SafeDropScratchDatabase();
        try
        {
            CreateScratchDatabase();
            int validLooking = InsertRow("S26010100001"); // strict shape+valid date, but UNCLASSIFIED
            int feb30 = InsertRow("S26023000001");
            int month13 = InsertRow("S26130100001");
            int lowerS = InsertRow("s26010100001");
            int superscript = InsertRow("S2601010000¹");
            int external = InsertRow("6281002123450");
            int shortCode = InsertRow("S2601010000");
            int otherPrefix = InsertRow("X26010100001");

            ExecuteBatches(Upgrade25Script);
            ExecuteBatches(Upgrade25Script); // rerun: must be a no-op, no 2601

            foreach (int id in new[] { validLooking, feb30, month13, lowerS, superscript, external, shortCode, otherPrefix })
                Assert.Equal(0, GeneratedFlag(id));

            Assert.Equal(0, CountGenerated());
            Assert.Equal("S26010100001", BarcodeOf(validLooking));
            Assert.Equal("S26023000001", BarcodeOf(feb30));
            Assert.Equal("S26130100001", BarcodeOf(month13));
            Assert.Equal("s26010100001", BarcodeOf(lowerS));
            Assert.Equal("S2601010000¹", BarcodeOf(superscript));
            Assert.Equal("6281002123450", BarcodeOf(external));
            Assert.Equal("S2601010000", BarcodeOf(shortCode));
            Assert.Equal("X26010100001", BarcodeOf(otherPrefix));
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    [Fact]
    public void Script_DoesNotAbort_OnDuplicateUnclassifiedLookalikes_StrictAndNonStrict()
    {
        SafeDropScratchDatabase();
        try
        {
            CreateScratchDatabase();
            int strictA = InsertRow("S26010100001"); // strict shape+valid date, unclassified duplicate
            int strictB = InsertRow("S26010100001");
            InsertRow("s26010100001");
            InsertRow("s26010100001");
            InsertRow("S2601010000A1");
            InsertRow("S2601010000A1");
            InsertRow("6281002123450");
            InsertRow("6281002123450");

            ExecuteBatches(Upgrade25Script); // must NOT abort

            Assert.Equal(0, CountGenerated());
            Assert.Equal(0, GeneratedFlag(strictA));
            Assert.Equal(0, GeneratedFlag(strictB));
            Assert.Equal(8, CountRows());
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    [Fact]
    public void Script_Aborts_51025_OnDuplicateAlreadyGeneratedValues_NamingIds()
    {
        SafeDropScratchDatabase();
        try
        {
            CreateScratchDatabase(withIsGenerated: true);
            int first = InsertRow("S26010100001", isGenerated: true);
            int second = InsertRow("S26010100001", isGenerated: true);

            var ex = Assert.Throws<SqlException>(() => ExecuteBatches(Upgrade25Script));

            Assert.Equal(51025, ex.Number);
            Assert.Contains("S26010100001", ex.Message);
            Assert.Contains("#" + first, ex.Message);
            Assert.Contains("#" + second, ex.Message);
            // preflight happens before index creation; existing metadata unchanged
            Assert.Equal(1, GeneratedFlag(first));
            Assert.Equal(1, GeneratedFlag(second));
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    [Fact]
    public void Script_PreservesAlreadyGeneratedRows_NeverFlipsToZero_OnRerun()
    {
        SafeDropScratchDatabase();
        try
        {
            CreateScratchDatabase(withIsGenerated: true);
            int taggedLegacy = InsertRow("S25010100001", isGenerated: true);
            int taggedExternal = InsertRow("X-EXTERNAL-1", isGenerated: true);
            int untaggedLegacy = InsertRow("S26010100001"); // strict lookalike but unclassified

            ExecuteBatches(Upgrade25Script);
            ExecuteBatches(Upgrade25Script);

            Assert.Equal(1, GeneratedFlag(taggedLegacy));
            Assert.Equal(1, GeneratedFlag(taggedExternal));
            Assert.Equal(0, GeneratedFlag(untaggedLegacy)); // no auto-classification
            Assert.Equal("S25010100001", BarcodeOf(taggedLegacy));
            Assert.Equal("X-EXTERNAL-1", BarcodeOf(taggedExternal));
            Assert.Equal("S26010100001", BarcodeOf(untaggedLegacy));
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    [Fact]
    public void Script_Rerun_AfterIndexExists_DoesNotReclassifyAndDoesNotFail2601()
    {
        SafeDropScratchDatabase();
        try
        {
            CreateScratchDatabase(withIsGenerated: true);
            int generated = InsertRow("S26010100001", isGenerated: true);
            ExecuteBatches(Upgrade25Script); // creates index

            int duplicateUnclassified = InsertRow("S26010100001", isGenerated: false); // would conflict only if misclassified

            ExecuteBatches(Upgrade25Script); // rerun must not reclassify, must not 2601
            ExecuteBatches(Upgrade25Script);

            Assert.Equal(1, GeneratedFlag(generated));
            Assert.Equal(0, GeneratedFlag(duplicateUnclassified));
            Assert.Equal("S26010100001", BarcodeOf(generated));
            Assert.Equal("S26010100001", BarcodeOf(duplicateUnclassified));
            Assert.Equal(1, CountGenerated());
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    [Fact]
    public void TwinEnsure_Conservative_NoAutoTag_PreservesExplicitTag_CreatesIndex()
    {
        SafeDropScratchDatabase();
        try
        {
            ExecuteBatches($"CREATE DATABASE [{_scratchDbName}];", master: true);
            ExecuteBatches(MinimalTwinSchemaSql);
            // Add an explicitly-tagged row to prove preservation.
            ExecuteBatches("INSERT INTO dbo.ProductBarcodes (ProductId, ProductUnitId, Barcode, IsActive, IsGenerated) VALUES (1, 1, N'S25010100999', 1, 1);");

            using (var cn = new SqlConnection(ScratchConnectionString))
            {
                cn.Open();
                using var cmd = cn.CreateCommand();
                cmd.CommandText = clsProductService.EnsureProductBarcodesSchemaSql;
                cmd.CommandTimeout = 120;
                cmd.ExecuteNonQuery();
                cmd.ExecuteNonQuery(); // idempotent
            }

            Assert.Equal(0, GeneratedFlagByBarcode("S26010100001")); // strict lookalike, unclassified -> stays 0
            Assert.Equal(0, GeneratedFlagByBarcode("s26010199999"));
            Assert.Equal(0, GeneratedFlagByBarcode("S26023000001"));
            Assert.Equal(0, GeneratedFlagByBarcode("S2601010000¹"));
            Assert.Equal(0, GeneratedFlagByBarcode("6281002123450"));
            Assert.Equal(1, GeneratedFlagByBarcode("S25010100999")); // explicit tag preserved

            // index exists
            using var cn2 = new SqlConnection(ScratchConnectionString);
            cn2.Open();
            using var cmd2 = cn2.CreateCommand();
            cmd2.CommandText = "SELECT COUNT(*) FROM sys.indexes WHERE name = N'UQ_ProductBarcodes_Barcode_Generated' AND object_id = OBJECT_ID(N'dbo.ProductBarcodes')";
            Assert.Equal(1, Convert.ToInt32(cmd2.ExecuteScalar()));
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    [Fact]
    public void ReconcileScript_OnlyExplicitId_BecomesGenerated_AndRejectsUnsafeCases()
    {
        SafeDropScratchDatabase();
        try
        {
            CreateScratchDatabase(withIsGenerated: true);
            int candidateA = InsertRow("S26010100001", isGenerated: false); // strict valid candidate
            int candidateB = InsertRow("S26010100002", isGenerated: false); // another candidate, must stay 0
            int alreadyTagged = InsertRow("S26010100003", isGenerated: true);
            int nonStrict = InsertRow("S26023000001", isGenerated: false); // invalid date
            int colliding = InsertRow("S26010100999", isGenerated: false);
            int existingGenerated = InsertRow("S26010100999", isGenerated: true); // collides with colliding

            // Successful explicit reconcile of candidateA only.
            ExecuteBatches(ReconcileScriptWithId(candidateA));
            Assert.Equal(1, GeneratedFlag(candidateA));
            Assert.Equal(0, GeneratedFlag(candidateB));
            Assert.Equal(1, GeneratedFlag(alreadyTagged));
            Assert.Equal(0, GeneratedFlag(nonStrict));
            Assert.Equal(0, GeneratedFlag(colliding));
            Assert.Equal(1, GeneratedFlag(existingGenerated));

            // Refuse already-tagged.
            var exTagged = Assert.Throws<SqlException>(() => ExecuteBatches(ReconcileScriptWithId(alreadyTagged)));
            Assert.Contains("already IsGenerated=1", exTagged.Message);

            // Refuse non-strict.
            var exNonStrict = Assert.Throws<SqlException>(() => ExecuteBatches(ReconcileScriptWithId(nonStrict)));
            Assert.Contains("not a strict legacy candidate", exNonStrict.Message);

            // Refuse colliding with existing generated row.
            var exCollision = Assert.Throws<SqlException>(() => ExecuteBatches(ReconcileScriptWithId(colliding)));
            Assert.Contains("collides with an existing IsGenerated=1 row", exCollision.Message);

            // Refuse missing id / null guard (script default NULL).
            var exNull = Assert.Throws<SqlException>(() => ExecuteBatches(ReconcileScriptTemplate));
            Assert.Contains("must set @ProductBarcodeId", exNull.Message);

            // Values unchanged.
            Assert.Equal("S26010100001", BarcodeOf(candidateA));
            Assert.Equal("S26010100002", BarcodeOf(candidateB));
            Assert.Equal("S26023000001", BarcodeOf(nonStrict));
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    private string ReconcileScriptWithId(int id)
        => ReconcileScriptTemplate.Replace(
            "DECLARE @ProductBarcodeId int = NULL; -- e.g. 12345",
            $"DECLARE @ProductBarcodeId int = {id}; -- explicit test id");

    // --- helpers (isolated scratch DB only) ---

    private void CreateScratchDatabase(bool withIsGenerated = false)
    {
        ExecuteBatches($"CREATE DATABASE [{_scratchDbName}];", master: true);
        ExecuteBatches(withIsGenerated ? MinimalPre25TableWithFlagSql : MinimalPre25TableSql);
    }

    private int InsertRow(string barcode, bool isActive = true, bool? isGenerated = null)
    {
        using var cn = new SqlConnection(ScratchConnectionString);
        cn.Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = isGenerated.HasValue
            ? @"INSERT INTO dbo.ProductBarcodes (Barcode, IsActive, IsGenerated)
                VALUES (@b, @a, @g); SELECT CAST(SCOPE_IDENTITY() AS int);"
            : @"INSERT INTO dbo.ProductBarcodes (Barcode, IsActive)
                VALUES (@b, @a); SELECT CAST(SCOPE_IDENTITY() AS int);";
        cmd.Parameters.AddWithValue("@b", barcode);
        cmd.Parameters.AddWithValue("@a", isActive);
        if (isGenerated.HasValue)
            cmd.Parameters.AddWithValue("@g", isGenerated.Value);
        return (int)cmd.ExecuteScalar()!;
    }

    private int GeneratedFlag(int productBarcodeId) =>
        ReadInt("SELECT IsGenerated FROM dbo.ProductBarcodes WHERE ProductBarcodeId = @id",
            ("@id", productBarcodeId));

    private int GeneratedFlagByBarcode(string barcode) =>
        ReadInt("SELECT IsGenerated FROM dbo.ProductBarcodes WHERE Barcode COLLATE Latin1_General_BIN2 = @b",
            ("@b", barcode));

    private string BarcodeOf(int productBarcodeId) =>
        ReadString("SELECT Barcode FROM dbo.ProductBarcodes WHERE ProductBarcodeId = @id",
            ("@id", productBarcodeId));

    private int CountGenerated() => ReadInt("SELECT COUNT(*) FROM dbo.ProductBarcodes WHERE IsGenerated = 1");

    private int CountRows() => ReadInt("SELECT COUNT(*) FROM dbo.ProductBarcodes");

    private int ReadInt(string sql, params (string Name, object Value)[] parameters)
        => Convert.ToInt32(ReadScalar(sql, parameters));

    private string ReadString(string sql, params (string Name, object Value)[] parameters)
        => (string)ReadScalar(sql, parameters);

    private object ReadScalar(string sql, params (string Name, object Value)[] parameters)
    {
        using var cn = new SqlConnection(ScratchConnectionString);
        cn.Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        return cmd.ExecuteScalar()!;
    }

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

    [System.Text.RegularExpressions.GeneratedRegex(@"^SaylCogsTest(_[0-9a-fA-F]{32})?$")]
    private static partial System.Text.RegularExpressions.Regex Regex_SafeTestDbName();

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
                return;
        }

        using (var cmd = cn.CreateCommand())
        {
            cmd.CommandText = $"ALTER DATABASE [{_scratchDbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_scratchDbName}];";
            cmd.ExecuteNonQuery();
        }
    }
}
