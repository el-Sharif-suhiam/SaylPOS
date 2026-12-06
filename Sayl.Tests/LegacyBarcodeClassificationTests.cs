using Microsoft.Data.SqlClient;
using Sayl.Core.Services;
using Xunit;

namespace Sayl.Tests;

/// <summary>
/// Finding 3 — التصنيف الصارم للباركود الإرثي: المولّد القديم كان
/// S + yyMMdd + 5 أرقام بتاريخ متجر صالح، لكن backfill Upgrade_25 كان
/// شكليًا (LIKE بترتيب غير حساس لحالة الأحرف) فيلتقط s الصغيرة والأرقام
/// العلوية ولا يتحقق من التاريخ. هنا يُثبت:
/// - القاعدة النقية IsLegacyInternalCode: ASCII فقط + تاريخ صالح.
/// - السكربت الحقيقي على قاعدة SQL Server مؤقتة: يوسم الصالح فقط،
///   ويحفظ الصفوف الغامضة/الخارجية والموسومة سلفًا بلا إعادة كتابة أي قيمة.
/// - preflight: لا يُجهض على شبيه خارجي مكرر، ويُجهض 51025 على تكرار
///   حقيقي (حتى بين صفين موسومين سلفًا — بدل فشل 2601 من الفهرس).
/// - التوأم التشغيلي EnsureProductBarcodesSchemaSql يحمل نفس المعيار.
/// السلامة: قاعدة مؤقتة باسم SaylCogsTest_{32hex} حصري، والإسقاط عبر
/// حاجز النمط + التحقق باراميتر قبل أي أمر إتلاف (نمط DatabaseFixture).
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

    /// <summary>مخطط legacy أدنى: ProductBarcodes وحدها تكفي Upgrade_25
    /// (عمود + preflight + backfill + فهرسان) — بلا بيانات منتجات.</summary>
    private const string MinimalPre25TableSql = @"
CREATE TABLE dbo.ProductBarcodes
(
    ProductBarcodeId INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ProductBarcodes PRIMARY KEY,
    Barcode NVARCHAR(50) NOT NULL,
    IsActive BIT NOT NULL CONSTRAINT DF_ProductBarcodes_IsActive DEFAULT (1),
    CreatedAt DATETIME2 NULL CONSTRAINT DF_ProductBarcodes_CreatedAt DEFAULT (SYSUTCDATETIME())
);";

    /// <summary>حالة «العمود أُضيف سابقًا والفهرس غائب» (تشغيل جزئي سابق):
    /// يختبر أن preflight لا يفشل بـ2601 على تكرار بين الموسومة سلفًا.</summary>
    private const string MinimalPre25TableWithFlagSql = @"
CREATE TABLE dbo.ProductBarcodes
(
    ProductBarcodeId INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ProductBarcodes PRIMARY KEY,
    Barcode NVARCHAR(50) NOT NULL,
    IsActive BIT NOT NULL CONSTRAINT DF_ProductBarcodes_IsActive DEFAULT (1),
    CreatedAt DATETIME2 NULL CONSTRAINT DF_ProductBarcodes_CreatedAt DEFAULT (SYSUTCDATETIME()),
    IsGenerated BIT NOT NULL CONSTRAINT DF_ProductBarcodes_IsGenerated DEFAULT (0)
);";

    /// <summary>مخطط أدنى للتوأم التشغيلي: Products/ProductUnits كي تمرّ
    /// Upgrade_23/24/26 المحيطة بالكتلة 25 في نفس الدفعة.</summary>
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
    -- العمود موجود والفهرس غائب: حالة ما بعد تشغيل جزئي. التوأم في دفعة
    -- واحدة لا يستطيع الإشارة لعمود يضيفه هو نفسه (سلوك SQL Server قائم).
    IsGenerated BIT NOT NULL CONSTRAINT DF_ProductBarcodes_IsGenerated DEFAULT (0)
);
INSERT INTO dbo.Products (Name, Unit) VALUES (N'legacy-p', N'قطعة');
INSERT INTO dbo.ProductUnits (ProductId, Name, IsBase) VALUES (1, N'قطعة', 1);
INSERT INTO dbo.ProductBarcodes (ProductId, ProductUnitId, Barcode, IsActive) VALUES
    (1, 1, N'S26010100001', 1),   -- صارم وتاريخ صالح → يُوسم
    (1, 1, N's26010199999', 0),   -- s صغيرة → لا
    (1, 1, N'S26023000001', 0),   -- 30 شباط → لا
    (1, 1, N'S2601010000¹', 0),   -- رقم علوي → لا
    (1, 1, N'6281002123450', 0);  -- خارجي → لا";

    // ═══ 1) القاعدة النقية: ASCII فقط + تاريخ yyMMdd صالح ═══

    [Theory]
    [InlineData("S26010100001", true)]  // إرثي فعلي
    [InlineData("S24022900001", true)]  // 29 شباط في سنة كبيسة
    [InlineData("S00022900001", true)]  // 2000 كبيسة
    [InlineData("S26130100001", false)] // شهر 13
    [InlineData("S26000100001", false)] // شهر 00
    [InlineData("S26023000001", false)] // 30 شباط
    [InlineData("S99022900001", false)] // 2099 غير كبيسة (وليس 1999)
    [InlineData("s26010100001", false)] // s صغيرة
    [InlineData("S2601010000¹", false)] // رقم علوي
    [InlineData("6281002123450", false)] // EAN مصنع
    [InlineData("S2601010000", false)]  // 11 خانة
    [InlineData("S260101000012", false)] // 13 خانة
    [InlineData("X26010100001", false)] // بادئة أخرى
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsLegacyInternalCode_RequiresAsciiAndValidDate(string? barcode, bool expected)
        => Assert.Equal(expected, clsInternalBarcodePolicy.IsLegacyInternalCode(barcode));

    // ═══ 2) السكربت: الصالح فقط يُوسم، والقيم لا تُعاد كتابتها، وإعادة التشغيل noop ═══

    [Fact]
    public void Script_ClassifiesOnlyStrictAsciiWithValidDate_AndNeverRewritesValues()
    {
        SafeDropScratchDatabase();
        try
        {
            CreateScratchDatabase();
            int valid = InsertRow("S26010100001");
            int feb30 = InsertRow("S26023000001");
            int month13 = InsertRow("S26130100001");
            int lowerS = InsertRow("s26010100001");
            int superscript = InsertRow("S2601010000¹");
            int external = InsertRow("6281002123450");
            int shortCode = InsertRow("S2601010000");
            int otherPrefix = InsertRow("X26010100001");

            ExecuteBatches(Upgrade25Script);

            Assert.Equal(1, GeneratedFlag(valid));
            foreach (int id in new[] { feb30, month13, lowerS, superscript, external, shortCode, otherPrefix })
                Assert.Equal(0, GeneratedFlag(id));

            // إعادة التشغيل: idempotent، ولا قيمة باركود تغيّرت
            ExecuteBatches(Upgrade25Script);

            Assert.Equal(1, CountGenerated());
            Assert.Equal("S26010100001", BarcodeOf(valid));
            Assert.Equal("S26023000001", BarcodeOf(feb30));
            Assert.Equal("S26130100001", BarcodeOf(month13));
            Assert.Equal("s26010100001", BarcodeOf(lowerS));
            Assert.Equal("S2601010000¹", BarcodeOf(superscript));
            Assert.Equal("6281002123450", BarcodeOf(external));
            Assert.Equal("S2601010000", BarcodeOf(shortCode));
            Assert.Equal("X26010100001", BarcodeOf(otherPrefix));
            Assert.Equal(0, GeneratedFlag(lowerS));
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    // ═══ 3) preflight: شبيه خارجي مكرر لا يُجهض (كان يُجهض قبل التقوية) ═══

    [Fact]
    public void Script_DoesNotAbort_OnDuplicateExternalLookalikes()
    {
        SafeDropScratchDatabase();
        try
        {
            CreateScratchDatabase();
            InsertRow("s26010100001");
            InsertRow("s26010100001"); // متطابقان بترتيب CI + كان LIKE الشكلي يلتقطهما
            InsertRow("S2601010000¹");
            InsertRow("S2601010000¹");
            InsertRow("6281002123450");
            InsertRow("6281002123450");

            ExecuteBatches(Upgrade25Script); // لا يرمي

            Assert.Equal(0, CountGenerated());
            Assert.Equal(6, CountRows());
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    // ═══ 4) preflight: تكرار إرثي حقيقي يُجهض 51025 ويسمّي القيمة والمعرفين ═══

    [Fact]
    public void Script_StillAborts_OnTrueDuplicateLegacyCodes()
    {
        SafeDropScratchDatabase();
        try
        {
            CreateScratchDatabase();
            int first = InsertRow("S26010100001");
            int second = InsertRow("S26010100001");

            var ex = Assert.Throws<SqlException>(() => ExecuteBatches(Upgrade25Script));

            Assert.Equal(51025, ex.Number);
            Assert.Contains("S26010100001", ex.Message);
            Assert.Contains("#" + first, ex.Message);
            Assert.Contains("#" + second, ex.Message);
            // preflight قبل الـbackfill: لا صف وُسم
            Assert.Equal(0, GeneratedFlag(first));
            Assert.Equal(0, GeneratedFlag(second));
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    // ═══ 5) الموسومة سلفًا تبقى كما هي (لا 1→0 ولا إعادة كتابة قيمة) ═══

    [Fact]
    public void Script_PreservesAlreadyGeneratedRows_OnRerun()
    {
        SafeDropScratchDatabase();
        try
        {
            CreateScratchDatabase(withIsGenerated: true);
            int taggedLegacy = InsertRow("S25010100001", isGenerated: true);
            int taggedExternal = InsertRow("X-EXTERNAL-1", isGenerated: true);
            int untaggedLegacy = InsertRow("S26010100001");

            ExecuteBatches(Upgrade25Script);
            ExecuteBatches(Upgrade25Script);

            Assert.Equal(1, GeneratedFlag(taggedLegacy));
            Assert.Equal(1, GeneratedFlag(taggedExternal));
            Assert.Equal(1, GeneratedFlag(untaggedLegacy));
            Assert.Equal("S25010100001", BarcodeOf(taggedLegacy));
            Assert.Equal("X-EXTERNAL-1", BarcodeOf(taggedExternal));
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    // ═══ 6) إعادة تشغيل فوق تكرار موسوم سلفًا: 51025 واضح بدل 2601 ═══

    [Fact]
    public void Script_AbortsLoudly_51025_OnDuplicateAlreadyGeneratedRows_InsteadOf2601()
    {
        SafeDropScratchDatabase();
        try
        {
            CreateScratchDatabase(withIsGenerated: true);
            InsertRow("S26010100001", isGenerated: true);
            InsertRow("S26010100001", isGenerated: true);

            var ex = Assert.Throws<SqlException>(() => ExecuteBatches(Upgrade25Script));

            Assert.Equal(51025, ex.Number); // وليس 2601 من CREATE UNIQUE INDEX
            Assert.Contains("S26010100001", ex.Message);
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    // ═══ 7) التوأم التشغيلي: نفس المعيار عبر EnsureProductBarcodesSchemaSql ═══

    [Fact]
    public void TwinEnsure_ClassifiesSameStrictSet_AndIgnoresLookalikes()
    {
        SafeDropScratchDatabase();
        try
        {
            ExecuteBatches($"CREATE DATABASE [{_scratchDbName}];", master: true);
            ExecuteBatches(MinimalTwinSchemaSql);

            using (var cn = new SqlConnection(ScratchConnectionString))
            {
                cn.Open();
                using var cmd = cn.CreateCommand();
                cmd.CommandText = clsProductService.EnsureProductBarcodesSchemaSql;
                cmd.CommandTimeout = 120;
                cmd.ExecuteNonQuery();
                cmd.ExecuteNonQuery(); // إعادة التشغيل noop
            }

            Assert.Equal(1, GeneratedFlagByBarcode("S26010100001"));
            Assert.Equal(0, GeneratedFlagByBarcode("s26010199999"));
            Assert.Equal(0, GeneratedFlagByBarcode("S26023000001"));
            Assert.Equal(0, GeneratedFlagByBarcode("S2601010000¹"));
            Assert.Equal(0, GeneratedFlagByBarcode("6281002123450"));
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    // ═══ 8) إعادة تشغيل بعد قيام الفهرس: لا 2601 ولا إعادة تصنيف لصف غير موسوم ═══

    [Fact]
    public void Script_Rerun_AfterIndexExists_DoesNotReclassifyUnmarkedDuplicate_No2601()
    {
        SafeDropScratchDatabase();
        try
        {
            CreateScratchDatabase();
            int generated = InsertRow("S26010100001");
            ExecuteBatches(Upgrade25Script); // أول تشغيل: وسم + إنشاء الفهرس

            // صف جديد غير موسوم بنفس القيمة: الفهرس المُرشَّح (WHERE IsGenerated = 1)
            // لا يراه فالإدراج مسموح — والـbackfill خارج الحارس كان سيوسمه
            // فينتهك الفهرس الفريد بـ2601 عند إعادة التشغيل.
            int duplicate = InsertRow("S26010100001");

            ExecuteBatches(Upgrade25Script); // إعادة التشغيل: يجب ألا ترمي

            Assert.Equal(1, GeneratedFlag(generated));
            Assert.Equal(0, GeneratedFlag(duplicate)); // لم يُعد تصنيفه
            Assert.Equal("S26010100001", BarcodeOf(generated));
            Assert.Equal("S26010100001", BarcodeOf(duplicate));
            Assert.Equal(1, CountGenerated());
        }
        finally
        {
            SafeDropScratchDatabase();
        }
    }

    // ═══ أدوات القاعدة المؤقتة (نمط Upgrade23MigrationTests) ═══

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
        // BIN2: التصنيف الصارم يميّز ¹ عن 1 بينما ترتيب القاعدة يساويهما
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

    /// <summary>نمط أسماء قواعد الاختبار الحصري — نفس بوابة الـfixture.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^SaylCogsTest(_[0-9a-fA-F]{32})?$")]
    private static partial System.Text.RegularExpressions.Regex Regex_SafeTestDbName();

    /// <summary>إسقاط القاعدة المؤقتة: حاجز النمط أولًا ثم التحقق من الوجود
    /// باراميتر قبل أي أمر إتلاف.</summary>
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
