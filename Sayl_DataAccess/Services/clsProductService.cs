using Common.DTOs;
using Common.Results;
using Common.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Sayl.Core.Data;
using Sayl.Core.Models;

namespace Sayl.Core.Services
{
    public class clsProductService
    {
        private readonly SaylDbContext _dbContext;
        private readonly clsStoreClockService _storeClock;

        public clsProductService(SaylDbContext dbContext, clsStoreClockService? storeClock = null)
        {
            _dbContext = dbContext;
            // ساعة المتجر (Task 2): مُمرَّرة عبر DI أو نسخة على السياق نفسه في
            // التركيب اليدوي/الاختبارات — اللحظة دائمًا من SQL Server لا ساعة الجهاز.
            _storeClock = storeClock ?? new clsStoreClockService(dbContext);
        }

        private async Task<int> GetUserRoleValueAsync(int userId)
        {
            if (userId <= 0)
                return -1;

            return await _dbContext.Users
                .Where(u => u.UserId == userId && u.IsActive && u.Role.IsActive)
                .Select(u => (int?)u.Role.RoleValue)
                .FirstOrDefaultAsync() ?? -1;
        }

        private static readonly string[] ValidTypes = { "stock", "service", "manufactured" };

        /// <summary>تطبيع الباركود (المرحلة 7): قصّ الأطراف فقط — لا طيّ حالة
        /// (ترتيب القاعدة CI يجعل abc/ABC متطابقَين كما هو اليوم مع ==)، ولا
        /// دمج فراغات داخلية، والأصفار البادئة محفوظة (نص لا رقم). الإدخال
        /// الفارغ/الفراغي = null (لا باركود). كل مسار عام يستقبل نص باركود
        /// يجب أن يمرّ من هنا أولًا (حلّ/إضافة/تعديل/إدارة/فحص تكرار).</summary>
        internal static string? NormalizeBarcode(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var s = raw.Trim();
            return s.Length == 0 ? null : s;
        }

        // ═══ ترقية مخطط وحدات المنتج (المرحلة 3 — idempotent، مخطط خامل) ═══
        // جدول ProductUnits: صف أساس واحد لكل منتج (IsBase = 1, FactorToBase = 1)
        // هو المرآة القانونية لـ Product.Unit — لا سلوك جديد في هذه المرحلة.
        // نفس DDL لسكربت Upgrade_20_ProductUnits.sql (المصدران يُثبَّتان متطابقَين
        // باختبار تكافؤ الترقية). لاحظ: دفعة واحدة بلا GO — CREATE TABLE ثم
        // INSERT يعمل بحل الأسماء المؤجَّل (نمط EnsureReservationSchemaSql).
        public const string EnsureProductUnitsSchemaSql = @"
IF OBJECT_ID(N'dbo.ProductUnits', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ProductUnits
    (
        ProductUnitId INT IDENTITY(1,1) NOT NULL
            CONSTRAINT PK_ProductUnits PRIMARY KEY,
        ProductId INT NOT NULL,
        Name NVARCHAR(20) NOT NULL,
        FactorToBase DECIMAL(18,6) NOT NULL,
        IsBase BIT NOT NULL CONSTRAINT DF_ProductUnits_IsBase DEFAULT (0),
        PricePerUnit DECIMAL(10,2) NULL,
        IsActive BIT NOT NULL CONSTRAINT DF_ProductUnits_IsActive DEFAULT (1),
        CreatedAt DATETIME2 NULL CONSTRAINT DF_ProductUnits_CreatedAt DEFAULT (SYSUTCDATETIME()),

        CONSTRAINT FK_ProductUnits_Product FOREIGN KEY (ProductId) REFERENCES dbo.Products(ProductId),
        CONSTRAINT CK_ProductUnits_Factor CHECK (FactorToBase > 0),
        CONSTRAINT CK_ProductUnits_BaseFactor CHECK (IsBase = 0 OR FactorToBase = 1),
        CONSTRAINT UQ_ProductUnits_Product_Name UNIQUE (ProductId, Name)
    );

    CREATE UNIQUE INDEX UQ_ProductUnits_Base ON dbo.ProductUnits(ProductId) WHERE IsBase = 1;
    CREATE INDEX IX_ProductUnits_Product ON dbo.ProductUnits(ProductId);
END

/* ترحيل التكوين (لا اختراع تاريخ): لكل منتج بلا صف أساس — صف أساس واحد
   باسم وحدته الحالية (أو 'وحدة' إن كانت فارغة). الحارس الثاني يمنع
   اصطدام UQ_ProductUnits_Product_Name إن كان الاسم محجوزًا لصف آخر. */
INSERT INTO dbo.ProductUnits (ProductId, Name, FactorToBase, IsBase, IsActive)
SELECT p.ProductId,
       ISNULL(NULLIF(LTRIM(RTRIM(p.Unit)), N''), N'وحدة'),
       1, 1, 1
FROM dbo.Products p
WHERE NOT EXISTS (
    SELECT 1 FROM dbo.ProductUnits pu
    WHERE pu.ProductId = p.ProductId AND pu.IsBase = 1)
  AND NOT EXISTS (
    SELECT 1 FROM dbo.ProductUnits pu
    WHERE pu.ProductId = p.ProductId
      AND pu.Name = ISNULL(NULLIF(LTRIM(RTRIM(p.Unit)), N''), N'وحدة'))";

        /// <summary>يضمن جدول وحدات المنتج + صفوف الأساس على أي قاعدة (قديمة أو جديدة) — يُنادى عند الإقلاع.</summary>
        public async Task EnsureProductUnitsSchemaAsync()
            => await _dbContext.Database.ExecuteSqlRawAsync(EnsureProductUnitsSchemaSql);

        // ═══ ترقية باركودات المنتج (المرحلة 5 — idempotent) ═══
        // جدول ProductBarcodes: كل رمز مرتبط بصف ProductUnits — الوحدة التي
        // يحلّ إليها المسح (التراثي = صف الأساس)، والنص NVARCHAR يحفظ الأصفار
        // البادئة. نفس DDL لسكربت Upgrade_23_ProductBarcodes.sql — النسختان
        // توأمان تعريفيان يجب أن يبقيا متطابقَين حرفيًا (الأعمدة السبعة نفسها،
        // القيود والفهارس الثلاثة بذات الأسماء، وترحيل Products.Barcode نفسه
        // بذات الحارس) — تعديل أحدهما يُطبَّق على الآخر فورًا.
        // دفعة واحدة بلا GO: CREATE TABLE ثم الفهارس ثم INSERT يعمل بحل
        // الأسماء المؤجَّل (نمط EnsureProductUnitsSchemaSql). حوارا الحماية:
        // OBJECT_ID على إنشاء الجدول، ولكل فهرس حارس sys.indexes مستقل خارج
        // كتلة الجدول (مطابق لبنية السكربت — فهرس مفقود يُرمَّم حتى لو كان
        // الجدول قائمًا)، وNOT EXISTS على مستوى صفوف الترحيل — إعادة التشغيل
        // لا تلمس شيئًا ولا تكرر صفًا إرثيًا.
        // يشترط وجود dbo.ProductUnits (المرحلة 3) — يُنادى بعد
        // EnsureProductUnitsSchemaAsync في مسار الإقلاع (اعتماد FK).
        // Products.Barcode وفهرساه يبقيان: مرآة كتابة-عبر للرمز النشط صاحب
        // أدنى ProductBarcodeId (نفس نمط Product.Unit المرآة لصف الأساس).
        public const string EnsureProductBarcodesSchemaSql = @"
-- ═══ Preflight قبل أي DDL (توأم Upgrade_23 — نفس الفرعان حرفيًا) ═══
-- اصطدام التطبيع (قيمتان إرثيتان تتطابقان بعد LTRIM/RTRIM، أو مرشَّح
-- يطابق رمزًا نشطًا على منتج آخر) يُكشف قبل إنشاء أي كائن ويُجهض
-- THROW رسالته تسمّي القيم والمعرفات — لا اختيار صامت ولا حالة مقطوعة.
-- فرعان لأن الاستعلام الذي يشير إلى جدول مفقود يفشل 208 عند تنفيذه
-- (حل الأسماء المؤجَّل): بلا جدول يكفي فحص مرشَّح-بمرشَّح، ومع الجدول
-- يُضاف حارس NOT EXISTS للمرشَّحين وفحص الرمز النشط القائم.
-- Preflight لا يُنفَّذ إلا على صفوف مرشَّحة للترحيل فعلًا — القاعدة
-- المُرحَّلة كاملةً تمرّ بلا فحص ولا إجهاض (idempotency).
IF OBJECT_ID(N'dbo.ProductBarcodes', N'U') IS NULL
   AND OBJECT_ID(N'dbo.ProductUnits', N'U') IS NOT NULL
BEGIN
    DECLARE @pbConflicts nvarchar(max) = N'';
    SELECT @pbConflicts = @pbConflicts
        + CASE WHEN @pbConflicts = N'' THEN N'' ELSE N'; ' END
        + N'''' + LTRIM(RTRIM(p.Barcode)) + N''': ProductId=' + CAST(p.ProductId AS nvarchar(20))
    FROM dbo.Products p
    JOIN dbo.ProductUnits base ON base.ProductId = p.ProductId AND base.IsBase = 1
    WHERE p.Barcode IS NOT NULL
      AND LTRIM(RTRIM(p.Barcode)) <> N''
      AND EXISTS (
          SELECT 1 FROM dbo.Products p2
          JOIN dbo.ProductUnits base2 ON base2.ProductId = p2.ProductId AND base2.IsBase = 1
          WHERE p2.ProductId <> p.ProductId
            AND p2.Barcode IS NOT NULL
            AND LTRIM(RTRIM(p2.Barcode)) <> N''
            AND LTRIM(RTRIM(p2.Barcode)) = LTRIM(RTRIM(p.Barcode)));

    IF @pbConflicts <> N''
    BEGIN
        DECLARE @msgA nvarchar(2048) =
            N'Upgrade_23: منتجان بباركودين إرثيين يتطابقان بعد قصّ الأطراف (LTRIM/RTRIM) — الترحيل الثاني كان سينتهك فهرس التفرّد بعد قيام الجدول (حالة مقطوعة). أصلح القيم الإرثية يدويًا (لا اختيار صامت): ' + @pbConflicts;
        THROW 51023, @msgA, 1;
    END;
END;
ELSE IF OBJECT_ID(N'dbo.ProductBarcodes', N'U') IS NOT NULL
     AND OBJECT_ID(N'dbo.ProductUnits', N'U') IS NOT NULL
BEGIN
    DECLARE @pbConflictsB nvarchar(max) = N'';
    SELECT @pbConflictsB = @pbConflictsB
        + CASE WHEN @pbConflictsB = N'' THEN N'' ELSE N'; ' END
        + N'''' + LTRIM(RTRIM(p.Barcode)) + N''': ProductId=' + CAST(p.ProductId AS nvarchar(20))
    FROM dbo.Products p
    JOIN dbo.ProductUnits base ON base.ProductId = p.ProductId AND base.IsBase = 1
    WHERE p.Barcode IS NOT NULL
      AND LTRIM(RTRIM(p.Barcode)) <> N''
      AND NOT EXISTS (SELECT 1 FROM dbo.ProductBarcodes b
                      WHERE b.ProductId = p.ProductId AND b.Barcode = LTRIM(RTRIM(p.Barcode)))
      AND (EXISTS (
              SELECT 1 FROM dbo.Products p2
              JOIN dbo.ProductUnits base2 ON base2.ProductId = p2.ProductId AND base2.IsBase = 1
              WHERE p2.ProductId <> p.ProductId
                AND p2.Barcode IS NOT NULL
                AND LTRIM(RTRIM(p2.Barcode)) <> N''
                AND LTRIM(RTRIM(p2.Barcode)) = LTRIM(RTRIM(p.Barcode))
                AND NOT EXISTS (SELECT 1 FROM dbo.ProductBarcodes b2
                                WHERE b2.ProductId = p2.ProductId
                                  AND b2.Barcode = LTRIM(RTRIM(p2.Barcode))))
        OR EXISTS (
              SELECT 1 FROM dbo.ProductBarcodes b3
              WHERE b3.Barcode = LTRIM(RTRIM(p.Barcode))
                AND b3.IsActive = 1
                AND b3.ProductId <> p.ProductId));

    IF @pbConflictsB <> N''
    BEGIN
        DECLARE @msgB nvarchar(2048) =
            N'Upgrade_23: باركود إرثي مرشَّح للترحيل يتطابق بعد قصّ الأطراف مع مرشَّح آخر أو مع رمز نشط قائم على منتج آخر — الترحيل كان سينتهك فهرس التفرّد (حالة مقطوعة). أصلح القيم الإرثية يدويًا (لا اختيار صامت): ' + @pbConflictsB;
        THROW 51023, @msgB, 1;
    END;
END;

IF OBJECT_ID(N'dbo.ProductBarcodes', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ProductBarcodes
    (
        ProductBarcodeId INT IDENTITY(1,1) NOT NULL
            CONSTRAINT PK_ProductBarcodes PRIMARY KEY,
        ProductId INT NOT NULL,
        ProductUnitId INT NOT NULL,
        Barcode NVARCHAR(50) NOT NULL,
        IsActive BIT NOT NULL CONSTRAINT DF_ProductBarcodes_IsActive DEFAULT (1),
        CreatedAt DATETIME2 CONSTRAINT DF_ProductBarcodes_CreatedAt DEFAULT (SYSUTCDATETIME()),

        CONSTRAINT FK_ProductBarcodes_Product FOREIGN KEY (ProductId) REFERENCES dbo.Products(ProductId),
        CONSTRAINT FK_ProductBarcodes_ProductUnit FOREIGN KEY (ProductUnitId) REFERENCES dbo.ProductUnits(ProductUnitId),
        CONSTRAINT CK_ProductBarcodes_Barcode CHECK (Barcode <> N''),
        CONSTRAINT CK_ProductBarcodes_BarcodeTrim CHECK (Barcode = LTRIM(RTRIM(Barcode))),
        CONSTRAINT UQ_ProductBarcodes_Product_Barcode UNIQUE (ProductId, Barcode)
    );
END

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UQ_ProductBarcodes_Barcode_Active'
               AND object_id = OBJECT_ID(N'dbo.ProductBarcodes'))
    CREATE UNIQUE INDEX UQ_ProductBarcodes_Barcode_Active ON dbo.ProductBarcodes(Barcode) WHERE IsActive = 1;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ProductBarcodes_Product'
               AND object_id = OBJECT_ID(N'dbo.ProductBarcodes'))
    CREATE INDEX IX_ProductBarcodes_Product ON dbo.ProductBarcodes(ProductId);

/* ═══ Upgrade_24: سلامة ربط الباركود بوحدة منتجِه (توأم السكربت حرفيًا) ═══
   كان المفتاحان الأجنحيان مستقلَّين فيُمكن لصف باركود على المنتج (أ)
   أن يشير إلى وحدة منتج (ب). العلاج بنيوي على مستوى المحرك:
   1) المرشّح المركّب UQ_ProductUnits_Product_UnitId (ProductId,
      ProductUnitId) على ProductUnits — PK يغطي ProductUnitId وحده
      وهذا يضيف زوج (منتج، وحدة منتجِه) مرشّحًا تُقيد عليه سلامة.
   2) استبدال المفتاح الأحادي بمركّب FK_ProductBarcodes_Product_Unit
      → المحرك يرفض (547) أي صف يشير إلى وحدة ليست من وحدات منتجِه.
   NO ACTION (لا CASCADE إطلاقًا): تاريخ الباركود محاسبي — لا حذف
   تسلسلي عبر الوحدات (نمط FK_ProductBarcodes_Product).
   كل خطوة بحارس مستوى كائن مستقل — إعادة التشغيل لا تسقط ولا تعيد
   قيدًا قائمًا. على قاعدة مُرقَّاة بالسكربت كلاهما موجود = صفر DDL. */
IF NOT EXISTS (SELECT 1 FROM sys.key_constraints
               WHERE name = N'UQ_ProductUnits_Product_UnitId'
                 AND parent_object_id = OBJECT_ID(N'dbo.ProductUnits'))
    ALTER TABLE dbo.ProductUnits
        ADD CONSTRAINT UQ_ProductUnits_Product_UnitId UNIQUE (ProductId, ProductUnitId);

IF EXISTS (SELECT 1 FROM sys.foreign_keys
           WHERE name = N'FK_ProductBarcodes_ProductUnit'
             AND parent_object_id = OBJECT_ID(N'dbo.ProductBarcodes'))
    ALTER TABLE dbo.ProductBarcodes DROP CONSTRAINT FK_ProductBarcodes_ProductUnit;

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys
               WHERE name = N'FK_ProductBarcodes_Product_Unit'
                 AND parent_object_id = OBJECT_ID(N'dbo.ProductBarcodes'))
    ALTER TABLE dbo.ProductBarcodes
        ADD CONSTRAINT FK_ProductBarcodes_Product_Unit
        FOREIGN KEY (ProductId, ProductUnitId)
        REFERENCES dbo.ProductUnits (ProductId, ProductUnitId);
        -- NO ACTION افتراضيًا: تاريخ الباركود لا يُحذف تسلسليًا عبر الوحدات

/* ترحيل الباركود الإرثي: كل Products.Barcode غير NULL يصبح صفًا نشطًا
   مرتبطًا بصف أساس الوحدة. قصّ الأطراف LTRIM(RTRIM) هو التطبيع الموثَّق
   (نفس قاعدة NormalizeBarcode في الخدمة) — القيم الإرثية الملوثة
   بالمسافات تشفى ذاتيًا بدل أن تُجهر الفهرس الفريد المُرشَّح/قيود CHECK
   وتُجهض كل إقلاع، والباركود الفارغ فراغيًا (مثل N' ') لا صف له.
   الحارس على مستوى الصف يمنع التكرار عند إعادة التشغيل (مقابل القيمة
   المُقصوصة نفسها التي أُدخلت)، ومنتجات بلا صف أساس لا صف لها
   (unreachable عبر ترتيب الإقلاع: المرحلة 3 تُكمل صف الأساس لكل منتج أولًا). */
INSERT INTO dbo.ProductBarcodes (ProductId, ProductUnitId, Barcode, IsActive)
SELECT p.ProductId, base.ProductUnitId, LTRIM(RTRIM(p.Barcode)) AS Barcode, 1
FROM dbo.Products p
JOIN dbo.ProductUnits base ON base.ProductId = p.ProductId AND base.IsBase = 1
WHERE p.Barcode IS NOT NULL
  AND LTRIM(RTRIM(p.Barcode)) <> N''
  AND NOT EXISTS (SELECT 1 FROM dbo.ProductBarcodes b
                  WHERE b.ProductId = p.ProductId AND b.Barcode = LTRIM(RTRIM(p.Barcode)))

/* ═══ Upgrade_25: عمود IsGenerated + الفهرس المُرشَّح (سياسة محافظة) ═══
   يضيف العمود IsGenerated (0 افتراضي) ويُنشئ الفهرس الفريد المُرشَّح
   (WHERE IsGenerated = 1، بلا شرط الحالة: المعطَّل محجوز أيضًا) وفهرس
   البحث. لا يُصنّف أي صف قديم تلقائيًا — القيم غير المصنَّفة تبقى
   IsGenerated=0 ويجب أن تبقى قابلة للحل/الاستخدام كما هي.
   preflight يُفحص فقط على الصفوف الموسومة أصلًا IsGenerated=1 (تكرار
   حقيقي داخل نطاق الفهرس) ويُجهض صاخبًا بتسمية المعرّفين؛ لا يُجهض على
   تكرار/التباس شبهات غير مصنَّفة. كل خطوة بحارس مستقل — إعادة التشغيل
   no-op آمن (لا فشل 2601، لا إعادة تصنيف، لا 1->0). */
IF OBJECT_ID(N'dbo.ProductBarcodes', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.columns
                   WHERE object_id = OBJECT_ID(N'dbo.ProductBarcodes')
                     AND name = N'IsGenerated')
    ALTER TABLE dbo.ProductBarcodes
        ADD IsGenerated BIT NOT NULL
            CONSTRAINT DF_ProductBarcodes_IsGenerated DEFAULT (0);

-- UPGRADE_25_BATCH_SPLIT: the block below references IsGenerated and must run in a separate batch
-- so SQL Server compiles it after the column-add above (upgrade path: table exists, column missing).

-- Preflight + generated unique index (only when the index is missing).
-- Preflight considers ONLY rows already IsGenerated = 1 (the rows that will
-- enter the filtered unique index). Unclassified lookalikes (IsGenerated = 0)
-- are intentionally ignored here: they are not indexed and must not block
-- migration.
IF OBJECT_ID(N'dbo.ProductBarcodes', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes
                   WHERE name = N'UQ_ProductBarcodes_Barcode_Generated'
                     AND object_id = OBJECT_ID(N'dbo.ProductBarcodes'))
BEGIN
    DECLARE @dupConflicts nvarchar(max) = N'';
    ;WITH GeneratedSet AS (
        SELECT b.ProductBarcodeId, b.Barcode
        FROM dbo.ProductBarcodes b
        WHERE b.IsGenerated = 1
    )
    SELECT @dupConflicts = @dupConflicts
        + CASE WHEN @dupConflicts = N'' THEN N'' ELSE N'; ' END
        + N'''' + g.Barcode + N''': #' + CAST(g.ProductBarcodeId AS nvarchar(20))
        + N' = #' + CAST(g2.ProductBarcodeId AS nvarchar(20))
    FROM GeneratedSet g
    JOIN GeneratedSet g2
        ON g2.Barcode = g.Barcode -- column collation = index collation
       AND g2.ProductBarcodeId > g.ProductBarcodeId; -- report each pair once
    IF @dupConflicts <> N''
    BEGIN
        DECLARE @dupMsg nvarchar(2048) =
            N'Upgrade_25: duplicate already-generated (IsGenerated=1) barcode values would violate UQ_ProductBarcodes_Barcode_Generated. Resolve the conflict manually (no automatic reclassification/deletion). Conflicting ids: ' + @dupConflicts;
        THROW 51025, @dupMsg, 1;
    END;

    -- No automatic backfill/classification. Existing IsGenerated values are
    -- authoritative; unclassified rows remain IsGenerated = 0.

    CREATE UNIQUE INDEX UQ_ProductBarcodes_Barcode_Generated
        ON dbo.ProductBarcodes(Barcode)
        WHERE IsGenerated = 1;
END;

-- Non-unique lookup index for occupancy/search (seek, not scan).
IF OBJECT_ID(N'dbo.ProductBarcodes', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes
                   WHERE name = N'IX_ProductBarcodes_Barcode'
                     AND object_id = OBJECT_ID(N'dbo.ProductBarcodes'))
    CREATE INDEX IX_ProductBarcodes_Barcode
        ON dbo.ProductBarcodes(Barcode);

/* ═══ Upgrade_26: عدّاد التسلسل الشهري YYYYMMNNNNNN (توأم السكربت حرفيًا) ═══
   صف عدّاد لكل شهر (Period CHAR(6) مفتاح أساسي) — العدّاد في القاعدة لا في
   ذاكرة التطبيق فتتشاركه كل الطرفيات. فحص الصيغة والسقف قيود محرك (6 أرقام،
   شهر 01..12، سنة 2000..2099، LastNumber 0..999999). الترقية إضافية خالصة:
   لا backfill ولا مسّ لأي صف باركود قائم — الإرثي والمولَّد واليدوي تبقى
   بقيمها وتصنيفها (IsGenerated المخزَّن هو التصنيف لا شكل الرمز). */
IF OBJECT_ID(N'dbo.BarcodeNumberCounters', N'U') IS NULL
    CREATE TABLE dbo.BarcodeNumberCounters
    (
        Period CHAR(6) NOT NULL
            CONSTRAINT PK_BarcodeNumberCounters PRIMARY KEY,
        LastNumber INT NOT NULL
            CONSTRAINT DF_BarcodeNumberCounters_LastNumber DEFAULT (0)
            CONSTRAINT CK_BarcodeNumberCounters_Number
                CHECK (LastNumber BETWEEN 0 AND 999999),
        LastUpdatedAtUtc DATETIME2(3) NOT NULL
            CONSTRAINT DF_BarcodeNumberCounters_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT CK_BarcodeNumberCounters_Period
            CHECK (Period LIKE '[0-9][0-9][0-9][0-9][0-9][0-9]'
                   AND SUBSTRING(Period, 5, 2) BETWEEN '01' AND '12'
                   AND SUBSTRING(Period, 1, 4) BETWEEN '2000' AND '2099')
    );";

        /// <summary>يضمن جدول باركودات المنتج + ترحيل الباركود الإرثي على أي قاعدة — يُنادى عند الإقلاع بعد EnsureProductUnitsSchemaAsync.</summary>
        /// <remarks>الترحيل داخل معاملة صريحة + قفل تطبيقي مسمّى (نمط
        /// EnsureQuantityColumnsDecimalAsync): كل طرفية تنادى هذه عند إقلاعها —
        /// sp_getapplock Exclusive بمالك المعاملة يُتسلسل الطرفيات المتوازية
        /// على قاعدة مشتركة، وpreflight الاصطدام + كل DDL/DML يتراجع كليًا عند
        /// أي فشل (لا جدول ولا صفوف جزئية) ثم يُرمى الخطأ — فشل الترقية يمنع
        /// الإقلاع الصامت فوق مخطط مقطوع (Program.cs يرفض الإقلاع عند رميه).</remarks>
        public async Task EnsureProductBarcodesSchemaAsync()
        {
            // التزامن: قفل تطبيقي مسمّى بمالك المعاملة داخل BeginTransaction على
            // اتصال السياق نفسه — ينطلق تلقائيًا عند الالتزام/التراجع حتى مع سقوط
            // الاتصال (لا تسريب)، وDDL الترقية كله يتراجع كليًا عند أي فشل.
            await using var transaction = await _dbContext.Database.BeginTransactionAsync();

            var lockConn = (Microsoft.Data.SqlClient.SqlConnection)_dbContext.Database.GetDbConnection();
            int lockResult;
            using (var cmd = lockConn.CreateCommand())
            {
                cmd.Transaction = (Microsoft.Data.SqlClient.SqlTransaction)_dbContext.Database.CurrentTransaction!.GetDbTransaction();
                cmd.CommandText = "DECLARE @r int; EXEC @r = sys.sp_getapplock @Resource = N'Upgrade23ProductBarcodes', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 60000; SELECT @r";
                lockResult = (int)(await cmd.ExecuteScalarAsync())!;
            }

            if (lockResult < 0)
            {
                // مهلة القفل (60 ثانية): فشل يُعاد للمستدعي — حلقة الإقلاع تعيد
                // المحاولة، والفائز بالقفل يكون أتمّ الترقية فتعيد المحاولة
                // الحواجز المستوفاة (لا-عملية).
                await transaction.RollbackAsync();
                throw new InvalidOperationException(
                    "Upgrade_23: تعذّر قسط قفل ترقية باركودات المنتج (طرفية أخرى قيد الترحيل) — أعد المحاولة.");
            }

            try
            {
                // preflight الاصطدام والحواجز داخل الدفعة تُجرى بعد القسط على القفل —
                // لا سباق ترحيل مزدوج بين طرفيتين متوازيتين على قاعدة مشتركة.
                // Split on marker: the Upgrade_25 index/preflight block references IsGenerated and
                // must compile after the column-add batch (real upgrade path: table exists, column missing).
                const string splitMarker = "-- UPGRADE_25_BATCH_SPLIT:";
                int splitAt = EnsureProductBarcodesSchemaSql.IndexOf(splitMarker, StringComparison.Ordinal);
                if (splitAt < 0)
                {
                    await _dbContext.Database.ExecuteSqlRawAsync(EnsureProductBarcodesSchemaSql);
                }
                else
                {
                    string part1 = EnsureProductBarcodesSchemaSql.Substring(0, splitAt);
                    string part2 = EnsureProductBarcodesSchemaSql.Substring(splitAt);
                    await _dbContext.Database.ExecuteSqlRawAsync(part1);
                    await _dbContext.Database.ExecuteSqlRawAsync(part2);
                }
                await transaction.CommitAsync();
            }
            catch
            {
                await transaction.RollbackAsync();
                throw; // فشل ترقية حقيقي (اصطدام preflight/قيد) يتراجع كليًا ثم يُرمى
            }
        }

        // ═══ ترقية لقطات وحدة الإدخال على InvoiceItems (المرحلة 3 — idempotent) ═══
        // أعمدة NULL فقط: الصفوف الإرثية تبقى NULL ولا تُختلق لها وحدة (لا backfill).
        // نفس DDL لسكربت Upgrade_21_TransactionUnitSnapshots.sql. الفهرس المُرشَّح
        // يُنشأ عبر EXEC كي تُرى الأعمدة المضافة في نفس الدفعة (نمط EnsureCountSchemaSql).
        // يشترط وجود dbo.ProductUnits — يُنادى بعده في مسار الإقلاع.
        public const string EnsureInvoiceItemSnapshotSchemaSql = @"
IF OBJECT_ID(N'dbo.InvoiceItems', N'U') IS NOT NULL
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns
        WHERE object_id = OBJECT_ID(N'dbo.InvoiceItems') AND name = N'UnitName'
    )
    BEGIN
        ALTER TABLE dbo.InvoiceItems ADD UnitName NVARCHAR(20) NULL;
    END;

    IF NOT EXISTS (
        SELECT 1 FROM sys.columns
        WHERE object_id = OBJECT_ID(N'dbo.InvoiceItems') AND name = N'UnitFactorToBase'
    )
    BEGIN
        ALTER TABLE dbo.InvoiceItems ADD UnitFactorToBase DECIMAL(18,6) NULL;
    END;

    IF NOT EXISTS (
        SELECT 1 FROM sys.columns
        WHERE object_id = OBJECT_ID(N'dbo.InvoiceItems') AND name = N'EnteredQuantity'
    )
    BEGIN
        ALTER TABLE dbo.InvoiceItems ADD EnteredQuantity DECIMAL(10,3) NULL;
    END;

    IF NOT EXISTS (
        SELECT 1 FROM sys.columns
        WHERE object_id = OBJECT_ID(N'dbo.InvoiceItems') AND name = N'ProductUnitId'
    )
    BEGIN
        ALTER TABLE dbo.InvoiceItems ADD ProductUnitId INT NULL
            CONSTRAINT FK_ProductUnits_ProductUnitId REFERENCES dbo.ProductUnits(ProductUnitId);
    END;

    IF NOT EXISTS (
        SELECT 1 FROM sys.indexes
        WHERE object_id = OBJECT_ID(N'dbo.InvoiceItems')
          AND name = N'IX_InvoiceItems_ProductUnitId'
    )
    BEGIN
        EXEC(N'CREATE NONCLUSTERED INDEX IX_InvoiceItems_ProductUnitId ON dbo.InvoiceItems(ProductUnitId) WHERE ProductUnitId IS NOT NULL');
    END;
END";

        /// <summary>يضمن أعمدة لقطات الوحدة على بنود الفواتير — يُنادى عند الإقلاع بعد EnsureProductUnitsSchemaAsync.</summary>
        public async Task EnsureInvoiceItemSnapshotSchemaAsync()
            => await _dbContext.Database.ExecuteSqlRawAsync(EnsureInvoiceItemSnapshotSchemaSql);

        // ═══ ترقية الكميات الكسرية (المرحلة 4 — idempotent، دفعة واحدة بلا GO) ═══
        // الترقية المقابلة للسكربت Upgrade_22_QuantityColumnsDecimal.sql — التعريفان
        // توأمان يجب أن يبقيا متطابقَين (الأعمدة العشرة نفسها، نفس حواجز INT،
        // وآلية إسقاط/إعادة الافتراضيات والفهرس وCK بذات الأسماء والتعريفات).
        // ALTER COLUMN لا يجري على عمود مرتبط بـ DEFAULT أو فهرس أو CHECK —
        // فتُسقَط حول التحويل وتُعاد بنفس تعريفها (المُلتقَط من sys).
        // الإسقاط مشروط بالتحويل نفسه: الفهرس يُسقَط فقط إن كان أحد عمودي
        // Inventory ما زال INT، والCK فقط إن كان StockReservations.Quantity
        // INT — على قاعدة decimal كاملة الترقية صفر DDL (حواجز SELECT فقط)،
        // فلا هدم/بناء فهرس وقيد في كل إقلاع طرفية على قاعدة مشتركة.
        // الحارس لكل عمود: system_type_id = TYPE_ID(N'int') — يُحوَّل INT فقط،
        // فإعادة التشغيل وقاعدة التركيب الجديد (decimal أصلًا) لا تُلمَس،
        // والقاعدة المقطوعة الترحيل (أعمدة منها decimal) تكتمل على الإقلاع التالي.
        // الدفعة الواحدة: أسماء متغيرات فريدة لكل جدول، وديناميكيات EXEC كي
        // تُصرَّف بعد سريان ALTER COLUMN (نمط EnsureCountSchemaSql).
        public const string EnsureQuantityColumnsDecimalSql = @"
IF OBJECT_ID(N'dbo.Products', N'U') IS NOT NULL
   AND EXISTS (SELECT 1 FROM sys.columns
               WHERE object_id = OBJECT_ID(N'dbo.Products') AND name = N'ReorderLevel'
                 AND system_type_id = TYPE_ID(N'int'))
BEGIN
    DECLARE @df sysname, @dfdef nvarchar(max);
    SELECT @df = dc.name, @dfdef = dc.definition
    FROM sys.default_constraints dc
    JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
    WHERE dc.parent_object_id = OBJECT_ID(N'dbo.Products') AND c.name = N'ReorderLevel';
    IF @df IS NOT NULL EXEC(N'ALTER TABLE dbo.Products DROP CONSTRAINT ' + @df + N';');
    ALTER TABLE dbo.Products ALTER COLUMN ReorderLevel DECIMAL(10,3) NULL;
    IF @df IS NOT NULL EXEC(N'ALTER TABLE dbo.Products ADD CONSTRAINT ' + @df + N' DEFAULT ' + @dfdef + N' FOR ReorderLevel;');
END;

IF OBJECT_ID(N'dbo.Batches', N'U') IS NOT NULL
   AND EXISTS (SELECT 1 FROM sys.columns
               WHERE object_id = OBJECT_ID(N'dbo.Batches') AND name = N'BatchQuantity'
                 AND system_type_id = TYPE_ID(N'int'))
BEGIN
    ALTER TABLE dbo.Batches ALTER COLUMN BatchQuantity DECIMAL(10,3) NOT NULL;
END;

IF OBJECT_ID(N'dbo.Inventory', N'U') IS NOT NULL
BEGIN
    -- الفهرس يُسقَط فقط إن كان أحد العمودين ما زال INT (ALTER COLUMN لا يجري
    -- على عمود مفهرس) — على قاعدة decimal كاملة لا يُمس الفهرس إطلاقًا
    -- (صفر DDL: حواجز SELECT فقط)، فلا هدم/بناء فهرس في كل إقلاع طرفية.
    IF EXISTS (SELECT 1 FROM sys.columns
               WHERE object_id = OBJECT_ID(N'dbo.Inventory') AND name = N'QuantityAvailable'
                 AND system_type_id = TYPE_ID(N'int'))
       OR EXISTS (SELECT 1 FROM sys.columns
               WHERE object_id = OBJECT_ID(N'dbo.Inventory') AND name = N'QuantityReserved'
                 AND system_type_id = TYPE_ID(N'int'))
    BEGIN
        IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Inventory_QuantityAvailable'
                   AND object_id = OBJECT_ID(N'dbo.Inventory'))
            DROP INDEX IX_Inventory_QuantityAvailable ON dbo.Inventory;
    END;

    IF EXISTS (SELECT 1 FROM sys.columns
               WHERE object_id = OBJECT_ID(N'dbo.Inventory') AND name = N'QuantityAvailable'
                 AND system_type_id = TYPE_ID(N'int'))
    BEGIN
        DECLARE @dfqa sysname, @dfqadef nvarchar(max);
        SELECT @dfqa = dc.name, @dfqadef = dc.definition
        FROM sys.default_constraints dc
        JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
        WHERE dc.parent_object_id = OBJECT_ID(N'dbo.Inventory') AND c.name = N'QuantityAvailable';
        IF @dfqa IS NOT NULL EXEC(N'ALTER TABLE dbo.Inventory DROP CONSTRAINT ' + @dfqa + N';');
        ALTER TABLE dbo.Inventory ALTER COLUMN QuantityAvailable DECIMAL(10,3) NULL;
        IF @dfqa IS NOT NULL EXEC(N'ALTER TABLE dbo.Inventory ADD CONSTRAINT ' + @dfqa + N' DEFAULT ' + @dfqadef + N' FOR QuantityAvailable;');
    END;

    IF EXISTS (SELECT 1 FROM sys.columns
               WHERE object_id = OBJECT_ID(N'dbo.Inventory') AND name = N'QuantityReserved'
                 AND system_type_id = TYPE_ID(N'int'))
    BEGIN
        DECLARE @dfqr sysname, @dfqrdef nvarchar(max);
        SELECT @dfqr = dc.name, @dfqrdef = dc.definition
        FROM sys.default_constraints dc
        JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
        WHERE dc.parent_object_id = OBJECT_ID(N'dbo.Inventory') AND c.name = N'QuantityReserved';
        IF @dfqr IS NOT NULL EXEC(N'ALTER TABLE dbo.Inventory DROP CONSTRAINT ' + @dfqr + N';');
        ALTER TABLE dbo.Inventory ALTER COLUMN QuantityReserved DECIMAL(10,3) NULL;
        IF @dfqr IS NOT NULL EXEC(N'ALTER TABLE dbo.Inventory ADD CONSTRAINT ' + @dfqr + N' DEFAULT ' + @dfqrdef + N' FOR QuantityReserved;');
    END;

    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Inventory_QuantityAvailable'
                   AND object_id = OBJECT_ID(N'dbo.Inventory'))
        EXEC(N'CREATE INDEX IX_Inventory_QuantityAvailable ON dbo.Inventory(QuantityAvailable)');
END;

IF OBJECT_ID(N'dbo.InvoiceItems', N'U') IS NOT NULL
   AND EXISTS (SELECT 1 FROM sys.columns
               WHERE object_id = OBJECT_ID(N'dbo.InvoiceItems') AND name = N'Quantity'
                 AND system_type_id = TYPE_ID(N'int'))
BEGIN
    DECLARE @dfii sysname, @dfiidef nvarchar(max);
    SELECT @dfii = dc.name, @dfiidef = dc.definition
    FROM sys.default_constraints dc
    JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
    WHERE dc.parent_object_id = OBJECT_ID(N'dbo.InvoiceItems') AND c.name = N'Quantity';
    IF @dfii IS NOT NULL EXEC(N'ALTER TABLE dbo.InvoiceItems DROP CONSTRAINT ' + @dfii + N';');
    ALTER TABLE dbo.InvoiceItems ALTER COLUMN Quantity DECIMAL(10,3) NOT NULL;
    IF @dfii IS NOT NULL EXEC(N'ALTER TABLE dbo.InvoiceItems ADD CONSTRAINT ' + @dfii + N' DEFAULT ' + @dfiidef + N' FOR Quantity;');
END;

IF OBJECT_ID(N'dbo.StockReservations', N'U') IS NOT NULL
BEGIN
    IF EXISTS (SELECT 1 FROM sys.columns
               WHERE object_id = OBJECT_ID(N'dbo.StockReservations') AND name = N'Quantity'
                 AND system_type_id = TYPE_ID(N'int'))
    BEGIN
        -- القيد يُسقَط داخل فرع التحويل فقط (ALTER COLUMN لا يجري مع CHECK على
        -- العمود) — على قاعدة decimal لا يُمس القيد إطلاقًا، فلا إسقاط/إعادة
        -- قيد في كل إقلاع (الإعادة أسفلها بحارس IF NOT EXISTS كما كان).
        IF EXISTS (SELECT 1 FROM sys.check_constraints
                   WHERE object_id = OBJECT_ID(N'dbo.CK_StockReservations_Quantity', N'C'))
            ALTER TABLE dbo.StockReservations DROP CONSTRAINT CK_StockReservations_Quantity;

        DECLARE @dfsr sysname, @dfsrdef nvarchar(max);
        SELECT @dfsr = dc.name, @dfsrdef = dc.definition
        FROM sys.default_constraints dc
        JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
        WHERE dc.parent_object_id = OBJECT_ID(N'dbo.StockReservations') AND c.name = N'Quantity';
        IF @dfsr IS NOT NULL EXEC(N'ALTER TABLE dbo.StockReservations DROP CONSTRAINT ' + @dfsr + N';');
        ALTER TABLE dbo.StockReservations ALTER COLUMN Quantity DECIMAL(10,3) NOT NULL;
        IF @dfsr IS NOT NULL EXEC(N'ALTER TABLE dbo.StockReservations ADD CONSTRAINT ' + @dfsr + N' DEFAULT ' + @dfsrdef + N' FOR Quantity;');
    END;

    IF NOT EXISTS (SELECT 1 FROM sys.check_constraints
                   WHERE object_id = OBJECT_ID(N'dbo.CK_StockReservations_Quantity', N'C'))
        EXEC(N'ALTER TABLE dbo.StockReservations ADD CONSTRAINT CK_StockReservations_Quantity CHECK (Quantity > 0)');
END;

IF OBJECT_ID(N'dbo.StockMovements', N'U') IS NOT NULL
   AND EXISTS (SELECT 1 FROM sys.columns
               WHERE object_id = OBJECT_ID(N'dbo.StockMovements') AND name = N'Quantity'
                 AND system_type_id = TYPE_ID(N'int'))
BEGIN
    ALTER TABLE dbo.StockMovements ALTER COLUMN Quantity DECIMAL(10,3) NOT NULL;
END;

IF OBJECT_ID(N'dbo.StockCounts', N'U') IS NOT NULL
BEGIN
    IF EXISTS (SELECT 1 FROM sys.columns
               WHERE object_id = OBJECT_ID(N'dbo.StockCounts') AND name = N'BookQuantity'
                 AND system_type_id = TYPE_ID(N'int'))
    BEGIN
        ALTER TABLE dbo.StockCounts ALTER COLUMN BookQuantity DECIMAL(10,3) NOT NULL;
    END;

    IF EXISTS (SELECT 1 FROM sys.columns
               WHERE object_id = OBJECT_ID(N'dbo.StockCounts') AND name = N'CountedQuantity'
                 AND system_type_id = TYPE_ID(N'int'))
    BEGIN
        ALTER TABLE dbo.StockCounts ALTER COLUMN CountedQuantity DECIMAL(10,3) NULL;
    END;

    IF EXISTS (SELECT 1 FROM sys.columns
               WHERE object_id = OBJECT_ID(N'dbo.StockCounts') AND name = N'BookQuantityAtCount'
                 AND system_type_id = TYPE_ID(N'int'))
    BEGIN
        ALTER TABLE dbo.StockCounts ALTER COLUMN BookQuantityAtCount DECIMAL(10,3) NULL;
    END;
END";

        /// <summary>يضمن تحويل أعمدة الكميات العشرة إلى DECIMAL(10,3) على أي قاعدة قائمة
        /// (إرثية INT أو مقطوعة الترحيل) — يُنادى عند الإقلاع بعد EnsureInvoiceItemSnapshotSchemaAsync
        /// وقبل أي شيفرة أعمال تلمس الكميات. التوأم التنفيذي لسكربت Upgrade_22.</summary>
        public async Task EnsureQuantityColumnsDecimalAsync()
        {
            // التزامن: كل طرفية على الشبكة تنادى هذه عند إقلاعها — قفل تطبيقي مسمّى
            // (sp_getapplock Exclusive، نمط clsPayrollService) بمالك المعاملة داخل
            // BeginTransaction على اتصال السياق نفسه: مالك-معاملة لا جلسة لأن القفل
            // ينطلق تلقائيًا عند الالتزام/التراجع حتى مع سقوط الاتصال (لا تسريب)،
            // وDDL الترقية كلها يتراجع كليًا عند أي فشل (لا مخطط مقطوع). الطرفية
            // الثانية تنتظر القفل ثم تجري الدفعة فتجد الحواجز مستوفاة (لا-عملية).
            await using var transaction = await _dbContext.Database.BeginTransactionAsync();

            var lockConn = (Microsoft.Data.SqlClient.SqlConnection)_dbContext.Database.GetDbConnection();
            int lockResult;
            using (var cmd = lockConn.CreateCommand())
            {
                cmd.Transaction = (Microsoft.Data.SqlClient.SqlTransaction)_dbContext.Database.CurrentTransaction!.GetDbTransaction();
                cmd.CommandText = "DECLARE @r int; EXEC @r = sys.sp_getapplock @Resource = N'Upgrade22QuantityColumns', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 60000; SELECT @r";
                lockResult = (int)(await cmd.ExecuteScalarAsync())!;
            }

            if (lockResult < 0)
            {
                // مهلة القفل (60 ثانية كافية لتحويل طاولة كبيرة على طرفية واحدة):
                // فشل يُعاد للمستدعي — حلقة الإقلاع تعيد المحاولة، والفائز بالقفل
                // يكون أتمّ التحويل فتعيد المحاولة الحواجز المستوفاة (لا-عملية).
                await transaction.RollbackAsync();
                throw new InvalidOperationException(
                    "Upgrade_22: تعذّر قسط قفل ترقية أعمدة الكميات (طرفية أخرى قيد التحويل) — أعد المحاولة.");
            }

            try
            {
                // حواجز الوجود/النوع داخل الدفعة تُجرى بعد القسط على القفل — لا سباق
                // تحويل مزدوج بين طرفيتين متوازيتين على قاعدة مشتركة.
                await _dbContext.Database.ExecuteSqlRawAsync(EnsureQuantityColumnsDecimalSql);
                await transaction.CommitAsync();
            }
            catch
            {
                await transaction.RollbackAsync();
                throw; // فشل ترقية حقيقي يتراجع كليًا ثم يُرمى — لا إقلاع فوق مخطط مقطوع
            }
        }


        public async Task<List<DtoProduct>> GetProductsListAsync(string search = "", string? type = null, bool includeInactive = false, int take = 0)
        {
            var query = _dbContext.Products.AsQueryable();

            if (!includeInactive)
                query = query.Where(p => p.IsActive);

            if (!string.IsNullOrWhiteSpace(type))
                query = query.Where(p => p.Type == type.ToLower());

            if (!string.IsNullOrWhiteSpace(search))
            {
                // VULN-28: أحرف البدل % و _ تُهرَّب قبل Contains — كانت تقلب
                // البحث إلى LIKE '%\%%' فتطابق كل الكتالوج (DoS بحث الكاشير
                // مع استعلامات النقل الكامل أدناه).
                string like = search.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
                // المرحلة 7: البحث يمتد لباركودات المنتج النشطة (EXISTS عبر EF)
                // — الرمز على أي وحدة يُظهر المنتج، والمرآة الإرثية كما كانت
                query = query.Where(p => p.Name.Contains(like)
                    || (p.Barcode != null && p.Barcode.Contains(like))
                    || p.Barcodes.Any(b => b.IsActive && b.Barcode.Contains(like)));
            }

            // VULN-38: حد اختياري على مستوى SQL — كان الاستدعاء الحي في POS
            // يجلب الكتالوج كاملًا ثم Take(8) في الذاكرة (نقل كامل عبر السلك
            // كل 250ms من الكتابة الحية). الاستدعاءات الأخرى بلا حد = سلوكها كما كان.
            if (take > 0)
                query = query.Take(take);

            return await query
                .OrderBy(p => p.Name)
                .Select(p => new DtoProduct
                {
                    ProductId = p.ProductId,
                    Name = p.Name,
                    Barcode = p.Barcode,
                    Unit = p.Unit,
                    Type = p.Type,
                    BasePrice = p.BasePrice,
                    CostPrice = p.CostPrice,
                    ReorderLevel = p.ReorderLevel,
                    IsActive = p.IsActive,
                    CreatedAt = p.CreatedAt
                })
                .ToListAsync();
        }

        /// <summary>
        /// صفحة من المنتجات (الترقيم على مستوى SQL): نفس فلاتر
        /// GetProductsListAsync + عدّ كامل + Skip/Take — عمود قوائم الشاشات.
        /// </summary>
        public async Task<PagedResult<DtoProduct>> GetProductsPagedAsync(
            string search = "", bool includeInactive = false, int page = 1, int pageSize = 20)
        {
            page = Math.Max(1, page);
            pageSize = Math.Max(1, pageSize);

            var query = _dbContext.Products.AsQueryable();

            if (!includeInactive)
                query = query.Where(p => p.IsActive);

            if (!string.IsNullOrWhiteSpace(search))
            {
                string like = search.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
                // المرحلة 7: البحث يمتد لباركودات المنتج النشطة (EXISTS عبر EF)
                // — الرمز على أي وحدة يُظهر المنتج، والمرآة الإرثية كما كانت
                query = query.Where(p => p.Name.Contains(like)
                    || (p.Barcode != null && p.Barcode.Contains(like))
                    || p.Barcodes.Any(b => b.IsActive && b.Barcode.Contains(like)));
            }

            int total = await query.CountAsync();
            var items = await query
                .OrderBy(p => p.Name)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .Select(p => new DtoProduct
                {
                    ProductId = p.ProductId,
                    Name = p.Name,
                    Barcode = p.Barcode,
                    Unit = p.Unit,
                    Type = p.Type,
                    BasePrice = p.BasePrice,
                    CostPrice = p.CostPrice,
                    ReorderLevel = p.ReorderLevel,
                    IsActive = p.IsActive,
                    CreatedAt = p.CreatedAt
                })
                .ToListAsync();

            return new PagedResult<DtoProduct> { Items = items, TotalCount = total, Page = page, PageSize = pageSize };
        }

        public async Task<Result<DtoProduct>> GetProductByIdAsync(int productId)
        {
            var product = await _dbContext.Products.FindAsync(productId);
            if (product == null)
                return Result<DtoProduct>.Fail("المنتج غير موجود.");

            return Result<DtoProduct>.Ok(new DtoProduct
            {
                ProductId = product.ProductId,
                Name = product.Name,
                Barcode = product.Barcode,
                Unit = product.Unit,
                Type = product.Type,
                BasePrice = product.BasePrice,
                CostPrice = product.CostPrice,
                ReorderLevel = product.ReorderLevel,
                IsActive = product.IsActive,
                CreatedAt = product.CreatedAt
            });
        }

        // ═══ المرحلة 7: مسار حلّ الباركود الوحيد + إدارة باركودات المنتج ═══
        // كل رمز صف في ProductBarcodes مرتبط بصف ProductUnits (الوحدة التي
        // يحلّ إليها المسح)، وProducts.Barcode مرآة كتابة-عبر للرمز النشط
        // صاحب أدنى ProductBarcodeId (RefreshBarcodeMirrorAsync). المسح الحقيقي
        // يقرأ ProductBarcodes حصرًا — المرآة للعرض/التوافق الإرثي فقط.

        /// <summary>المسار الوحيد لحلّ الباركود (نقطة البيع والماسح): استعلام
        /// بلا تتبّع يجلب صفوف الرمز مع منتجاتها ووحداتها، والحالات غير
        /// الصالحة تُرفض برسائل عربية مميزة بالترتيب: مجهول ← معطَّل ← منتج
        /// معطَّل ← وحدة معطَّلة، والصالح فقط يُنشر DtoBarcodeResolution.
        /// الإدخال يُطبَّع أولًا (قصّ الأطراف — الأصفار البادئة محفوظة).</summary>
        public async Task<Result<DtoBarcodeResolution>> ResolveBarcodeAsync(string? barcode)
        {
            string? code = NormalizeBarcode(barcode);
            if (code == null)
                return Result<DtoBarcodeResolution>.Fail("الباركود مطلوب.");

            // الاختيار المُرتَّب إلزامي لا ترف: الصفوف المعطَّلة على منتجات أخرى
            // معفاة من الفهرس الفريد المُرشَّح فالرمز نفسه قد يملك صفًّا معطَّلًا
            // (منتج قديم) وصفًّا نشطًا (منتج حالي) معًا — FirstOrDefault بلا
            // ترتيب قد يمسك المعطَّل فيرفض مسحًا صالحًا برسالة «الباركود
            // معطَّل.» الطلب: النشط أولًا (يفوز حتمًا إن وُجد) ثم الأقدم معرفًا
            // بين الأنداد — قاطعة ودون تقدير عشوائي للمحرك.
            var rows = await _dbContext.ProductBarcodes
                .Include(b => b.Product)
                .Include(b => b.ProductUnit)
                .AsNoTracking()
                .Where(b => b.Barcode == code)
                .OrderByDescending(b => b.IsActive)
                .ThenBy(b => b.ProductBarcodeId)
                .ToListAsync();
            var row = rows.FirstOrDefault();

            if (row == null)
                return Result<DtoBarcodeResolution>.Fail("لا يوجد منتج بهذا الباركود.");

            if (!row.IsActive)
                return Result<DtoBarcodeResolution>.Fail("الباركود معطَّل.");

            if (!row.Product.IsActive)
                return Result<DtoBarcodeResolution>.Fail("المنتج غير نشط.");

            if (!row.ProductUnit.IsActive)
                return Result<DtoBarcodeResolution>.Fail("وحدة الباركود معطَّلة.");

            return Result<DtoBarcodeResolution>.Ok(new DtoBarcodeResolution
            {
                ProductId = row.Product.ProductId,
                ProductName = row.Product.Name,
                ProductType = row.Product.Type,
                ProductIsActive = row.Product.IsActive,
                BasePrice = row.Product.BasePrice,
                Unit = row.Product.Unit,
                ProductBarcodeId = row.ProductBarcodeId,
                Barcode = row.Barcode,
                BarcodeIsActive = row.IsActive,
                ProductUnitId = row.ProductUnitId,
                UnitName = row.ProductUnit.Name,
                UnitIsBase = row.ProductUnit.IsBase,
                UnitFactorToBase = row.ProductUnit.FactorToBase,
                // المرحلة 7: السعر المعروض للماسح مشتق دائمًا من سعر الأساس
                // (النقطة البيع تحسب الإجمالي (UnitPrice ?? BasePrice) × كمية
                // الأساس) — القيمة المخزنة PricePerUnit إرثية لا تُقرأ هنا
                // كي يرى الكاشير ما تعتمده دورة البيع فعلًا
                UnitPrice = row.Product.BasePrice > 0m && row.ProductUnit.FactorToBase > 0m
                    ? Math.Round(row.Product.BasePrice * row.ProductUnit.FactorToBase, 2, MidpointRounding.AwayFromZero)
                    : (decimal?)null,
                UnitIsActive = row.ProductUnit.IsActive
            });
        }

        /// <summary>الغلاف الإرثي لمسح الباركود — يمرّ من المسار الوحيد
        /// ResolveBarcodeAsync ويحوّل الحالة الصالحة إلى DtoProduct. الإدخال
        /// الفارغ يُبقي رسالته الأصلية «الباركود مطلوب.» (كما كان قبل المسار
        /// الجديد)، وبقية الحالات الفاشلة (مجهول/معطَّل/منتج معطَّل/وحدة
        /// معطَّلة) تُطوى كلها في الرسالة الإرثية «لا يوجد منتج نشط بهذا
        /// الباركود.» — المستدعون الإرثيون يفرّقون النجاح/الفشل فقط.
        /// حقل Barcode في الـDTO = النص المخزن حرفيًا (مرآة الصف النشط).</summary>
        public async Task<Result<DtoProduct>> GetProductByBarcodeAsync(string barcode)
        {
            // رسالة الفراغ الأصلية تُحفظ هنا لا في الحلّ — الغلاف يطوي كل فشل
            // آخر في رسالة عدم الوجود، والفراغ ليس «عدم وجود» بل «لا إدخال»
            if (string.IsNullOrWhiteSpace(barcode))
                return Result<DtoProduct>.Fail("الباركود مطلوب.");

            var resolution = await ResolveBarcodeAsync(barcode);
            if (!resolution.IsSuccess || resolution.Data == null)
                return Result<DtoProduct>.Fail("لا يوجد منتج نشط بهذا الباركود.");

            var row = resolution.Data;

            // CostPrice/ReorderLevel/CreatedAt محذوفة عمدًا: لا مستدعٍ لهذا
            // الغلاف (PosForm.AddToCartAsync + consol app) يقرأها — مسح
            // الباركود يحتاج الاسم/النوع/الوحدة/السعر/الحالة حصرًا
            return Result<DtoProduct>.Ok(new DtoProduct
            {
                ProductId = row.ProductId,
                Name = row.ProductName,
                Barcode = row.Barcode,
                Unit = row.Unit,
                Type = row.ProductType,
                BasePrice = row.BasePrice,
                IsActive = row.ProductIsActive
            });
        }

        /// <summary>كل صفوف باركود منتج (النشطة والمعطلة) لشاشة المنتج —
        /// النشط أولًا ثم برقم الصف، والوحدة المحلَّمة محمَّلة بالاسم/المعامل/
        /// هل هي الأساس كي لا تعيد الواجهة الاستعلام عن الوحدات منفصلًا.
        /// مسار قراءة بلا بوابة صلاحيات — نفس GetProductUnitsAsync.</summary>
        public async Task<Result<List<DtoProductBarcode>>> GetProductBarcodesAsync(int productId)
        {
            if (productId <= 0)
                return Result<List<DtoProductBarcode>>.Fail("معرف المنتج غير صالح.");

            bool productExists = await _dbContext.Products
                .AsNoTracking()
                .AnyAsync(p => p.ProductId == productId);
            if (!productExists)
                return Result<List<DtoProductBarcode>>.Fail("المنتج غير موجود.");

            var rows = await _dbContext.ProductBarcodes
                .AsNoTracking()
                .Where(b => b.ProductId == productId)
                .OrderByDescending(b => b.IsActive)
                .ThenBy(b => b.ProductBarcodeId)
                .Join(_dbContext.ProductUnits.AsNoTracking(),
                    b => b.ProductUnitId,
                    u => u.ProductUnitId,
                    (b, u) => new DtoProductBarcode
                    {
                        ProductBarcodeId = b.ProductBarcodeId,
                        ProductId = b.ProductId,
                        ProductUnitId = b.ProductUnitId,
                        Barcode = b.Barcode,
                        IsActive = b.IsActive,
                        UnitName = u.Name,
                        UnitIsBase = u.IsBase,
                        UnitFactorToBase = u.FactorToBase,
                        // المرحلة 6: حالة الوحدة المحلَّمة تُرفع مع الصف — الواجهة
                        // تعرض «الوحدة معطَّلة» على الصف النشط فوق وحدة ميتة بدل
                        // «نشط» المضلِّل (حالة الصف وحالة وحدته شيئان منفصلان)
                        UnitIsActive = u.IsActive,
                        // الترقية 26: التصنيف المخزَّن يُرفع مع الصف — الواجهة
                        // تعرض النوع (مولَّد/يدوي) وتمنع «تعديل» المولَّد
                        IsGenerated = b.IsGenerated
                    })
                .ToListAsync();

            return Result<List<DtoProductBarcode>>.Ok(rows);
        }

        /// <summary>هل الاستثناء نتيجة انتهاك فهرس/قيد فريد متعلق بالباركود؟
        /// (2601 = فهرس فريد، 2627 = قيد فريد) — الفهرس هو السلطة النهائية
        /// ضد السباقات: الفحص المسبق وحده لا يغلق طرفيتين متوازيتين.
        /// F2: يُفحص الرقم (Number) والنص (Message) وكل أخطاء Errors (SqlErrorCollection)،
        /// ولا يُعدّ تكرارًا إلا إن طابق قيد/فهرس باركود معروفًا — الانتهاكات
        /// الفريدة غير المتعلقة بالباركود (SystemLogs، ProductUnits، Products
        /// غير الباركودية...) لا تُصنَّف تكرار باركود ولا تُطلق إعادة محاولة.
        /// القيود المطابقة: UQ_ProductBarcodes_Barcode_Generated،
        /// UQ_ProductBarcodes_Barcode_Active، UQ_ProductBarcodes_Product_Barcode،
        /// UQ_Products_Barcode، أو ProductBarcodes + Barcode. يقبل استثناءً
        /// خامًا (SqlException) أو ملفوفًا (DbUpdateException).</summary>
        private static bool IsBarcodeUniqueViolation(Exception ex)
        {
            for (Exception? e = ex; e != null; e = e.InnerException)
            {
                if (e is Microsoft.Data.SqlClient.SqlException sql
                    && (sql.Number == 2601 || sql.Number == 2627)
                    && IsBarcodeRelatedUniqueViolation(sql))
                    return true;
            }
            return false;
        }

        // أسماء القيود/الفهارس الفريدة المتعلقة بالباركود (لا قائمة شاملة
        // للقيود الفريدة — فقط ما يمثّل تعارض باركود فعليًا)
        private static readonly string[] BarcodeUniqueConstraintNames =
        {
            "UQ_ProductBarcodes_Barcode_Generated",
            "UQ_ProductBarcodes_Barcode_Active",
            "UQ_ProductBarcodes_Product_Barcode",
            "UQ_Products_Barcode",
        };

        /// <summary>هل رسالة انتهاك التفرّد (الرئيسية + كل SqlErrors) تشير
        /// إلى قيد/فهرس باركود؟ المطابقة غير حساسة لحالة الحروف.</summary>
        private static bool IsBarcodeRelatedUniqueViolation(Microsoft.Data.SqlClient.SqlException sql)
        {
            if (BarcodeUniqueConstraintMatches(sql.Message))
                return true;

            foreach (Microsoft.Data.SqlClient.SqlError err in sql.Errors)
            {
                if (err != null && BarcodeUniqueConstraintMatches(err.Message))
                    return true;
            }

            return false;

            static bool BarcodeUniqueConstraintMatches(string? message)
            {
                if (string.IsNullOrEmpty(message))
                    return false;

                foreach (string name in BarcodeUniqueConstraintNames)
                {
                    if (message.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                }

                // ProductBarcodes + Barcode: قيد/فهرس فريد على عمود Barcode
                // في ProductBarcodes باسم غير معروف مسبقًا — الاسم يحوي
                // ProductBarcodes وBarcode معًا (ولا يكفي ProductBarcodes وحدها:
                // «Barcodes» في اسم الجدول ليست عمودًا/فهرسًا على Barcode).
                return message.IndexOf("ProductBarcodes", StringComparison.OrdinalIgnoreCase) >= 0
                    && System.Text.RegularExpressions.Regex.IsMatch(
                        message, "Barcode(?!s)",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase
                        | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            }
        }

        /// <summary>تراجع معاملة بأمان (F1/F4): no-op إن كانت مُتراجَعًا عنها
        /// مسبقًا أو المعاملة ميتة (XACT_STATE==0) أو الاتصال مقطوع — لا يُلقى
        /// أبدًا ولا يُخفي النتيجة الأصلية. لا تُنادى بعد CommitAsync ناجح.</summary>
        private static async Task SafeRollbackAsync(IDbContextTransaction? transaction)
        {
            if (transaction == null)
                return;
            try
            {
                await transaction.RollbackAsync();
            }
            catch
            {
                // no-op: already rolled back / XACT_STATE==0 / broken connection
            }
        }

        // ═══ التزامن: قفل تطبيقي مسمّى لكل قيمة باركود (مسار المولَّد + المسارات اليدوية) ═══
        // مسار التوليد الداخلي كان يقفل فترة الشهر وحدها، والمسارات اليدوية
        // (إضافة/تنشيط/تعديل/إنشاء منتج) لا تقفل شيئًا على القيمة نفسها — فبين
        // فحص المولّد لتسلسل حر وإدراجه يمكن لطرفية يدوية أن تُدخل القيمة نفسها
        // (ثم تُعطّلها) فينجو الإدراج المولَّد من فهرسي التفرّد المُرشَّحين
        // (UQ_Active يرى النشط، UQ_Generated يرى المولَّد) ويبقى للقيمة صفان.
        // المورد الواحد 'BarcodeValue:' + القيمة يجمعهما: نمط
        // clsProductBaseUnitLock (sp_getapplock بمالك المعاملة، ينطلق تلقائيًا
        // عند الالتزام/التراجع حتى مع سقوط الاتصال).
        // ترتيب الأقفال ضد التعادل: المولّد يقفل الشهر أولًا ثم القيمة، والمسار
        // اليدوي يقفل القيمة (ثم قفل وحدة الأساس حيث كان قائمًا في التسمية).
        private const int BarcodeValueLockTimeoutMs = 60000;

        // مهلة أمر ADO يجب أن تتجاوز مهلة القفل: CommandTimeout الافتراضي 30 ثانية
        // كان يُبطل الأمر قبل أن تنضج مهلة sp_getapplock (60 ثانية) فتخرج رسالة
        // فشل عامة بدل رسالة الازدحام الصريحة المبنية على lockResult < 0.
        // القيمة 65 تترك للقفل 60 ثانية كاملة ثم هامشًا للمعالجة.
        private const int BarcodeLockCommandTimeoutSeconds = 65;

        /// <summary>مورد القفل الموحَّد لقيمة الباركود. عمود Barcode يُقارن بترتيب
        /// القاعدة (غير حساس لحالة الأحرف في التركيب القياسي) بينما sp_getapplock
        /// يقارن المورد ثنائيًا — يُوحَّد النص كبيرًا كي يكون abc/ABC قفلًا واحدًا.
        /// الزيادة في القفل آمنة دائمًا: تُسلسل ما قد تتساوى عليه القاعدة.</summary>
        private static string BarcodeValueLockResource(string barcode)
            => "BarcodeValue:" + barcode.ToUpperInvariant();

        /// <summary>قسط قفل المعاملة على قيمة باركود (Exclusive). يُنادى بعد
        /// BeginTransaction حصرًا؛ يعيد رمز sp_getapplock (>= 0 نجاح، -3 ضحية
        /// تعادل، -1 مهلة...). المستدعي يقرر: المسار اليدوي يرفض، والمولّد يعيد
        /// المحاولة على -3 ضمن maxAttempts.</summary>
        private async Task<int> AcquireBarcodeValueLockAsync(string barcode)
        {
            var conn = (Microsoft.Data.SqlClient.SqlConnection)_dbContext.Database.GetDbConnection();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = (Microsoft.Data.SqlClient.SqlTransaction)_dbContext.Database.CurrentTransaction!.GetDbTransaction();
            // أطول من مهلة القفل كي يحكم sp_getapplock النتيجة (lockResult < 0)
            // برسالة الازدحام، لا CommandTimeout برسالة عامة.
            cmd.CommandTimeout = BarcodeLockCommandTimeoutSeconds;
            cmd.CommandText = "DECLARE @r int; EXEC @r = sys.sp_getapplock @Resource = @res, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = "
                + BarcodeValueLockTimeoutMs + "; SELECT @r";
            cmd.Parameters.Add("@res", System.Data.SqlDbType.NVarChar, 255).Value = BarcodeValueLockResource(barcode);
            return (int)(await cmd.ExecuteScalarAsync())!;
        }

        /// <summary>كل صفوف القيمة بأي حالة/منتج/وحدة (الإشغال التاريخي) مقروءة من
        /// القاعدة داخل معاملة القفل. AsNoTracking: الحقيقة المخزَّنة لا حالة
        /// متتبِّع قديمة التُقطت قبل القفل.</summary>
        private async Task<List<ProductBarcode>> GetBarcodeOccupancyAsync(string barcode)
            => await _dbContext.ProductBarcodes
                .AsNoTracking()
                .Where(b => b.Barcode == barcode)
                .OrderBy(b => b.ProductBarcodeId)
                .ToListAsync();

        /// <summary>هل الاستثناء قتل تعادل SQL (1205)؟ قد يقع بين جيلين متوازيين
        /// لنفس المنتج (كلاهما يدرج ثم يقرأ مدى صفوف المنتج لتحديث المرآة) —
        /// الضحية تعيد محاولتها كاملة بعد التراجع بدل فشل كاذب أمام المستخدم.</summary>
        private static bool IsSqlDeadlock(DbUpdateException ex)
        {
            for (Exception? e = ex; e != null; e = e.InnerException)
            {
                if (e is Microsoft.Data.SqlClient.SqlException sql && sql.Number == 1205)
                    return true;
            }
            return false;
        }

        /// <summary>المرحلة 7: إضافة باركود لمنتج مرتبطًا بوحدة حلّ من وحداته.
        /// التحقق: نص مطبَّع غير فارغ، بحد 50 (عرض العمود)، منتج قائم، ووحدة
        /// تنتمي للمنتج نفسه (لا ثقة بمعرفات وحدات عبر المنتجات).
        /// التكرار: صف نشط بالرمز على أي منتج يمنع (الفهرس الفريد المُرشَّح)،
        /// وصف بالرمز على نفس المنتج (نشط أو معطَّل) يمنع (الفريد المركّب) —
        /// أما الصفوف المعطَّلة على منتجات أخرى فتاريخ صافٍ لا يعترض الإضافة
        /// (إعفاء الفهرس المُرشَّح نفسه). الفحص المسبق ثم الإدراج داخل معاملة
        /// قصيرة والانتهاك الفريد من المحرك (2601/2627) يُحوَّل لنفس الرسالة —
        /// الفهرس السلطة النهائية (F2: قيود الباركود فقط). المرآة (أدنى صف نشط) تُحدَّث بنفس الحفظ.</summary>
        public async Task<Result<int>> AddProductBarcodeAsync(int productId, int productUnitId,
            string? barcode, int actorUserId)
        {
            int actorRole = await GetUserRoleValueAsync(actorUserId);
            if (actorRole < 0 || !AppPermissions.Has(actorRole, AppPermissions.Products))
            {
                await clsAudit.LogRejectedAsync(_dbContext, actorUserId, "ProductOpDenied",
                    $"إضافة باركود للمنتج #{productId} مرفوضة: تتطلب صلاحية شاشة المنتجات.");
                return Result<int>.Fail("إدارة باركودات المنتجات تتطلب صلاحية شاشة المنتجات.");
            }

            string? code = NormalizeBarcode(barcode);
            if (code == null)
                return Result<int>.Fail("الباركود مطلوب.");

            if (code.Length > 50)
                return Result<int>.Fail("الباركود أطول من الحد المسموح (50).");

            // المرحلة 5: بوابة المحارف عند الحفظ — ما يُحفظ هو ما يُطبع ويُمسح،
            // ومحرف تحكم أو غير ASCII يتسرب إلى الطباعة فحقن أوامر طابعة
            // أو رمز لا يقرؤه ماسح Code128. المسار الحلّي متسامح عمدًا.
            if (!clsBarcodeCharset.IsValidPrintableAscii(code))
                return Result<int>.Fail("الباركود يحتوي محارف غير مدعومة — " + clsBarcodeCharset.RequirementDescription);

            bool productExists = await _dbContext.Products
                .AsNoTracking()
                .AnyAsync(p => p.ProductId == productId);
            if (!productExists)
                return Result<int>.Fail("المنتج غير موجود.");

            bool unitBelongs = await _dbContext.ProductUnits
                .AsNoTracking()
                .AnyAsync(u => u.ProductUnitId == productUnitId && u.ProductId == productId);
            if (!unitBelongs)
                return Result<int>.Fail("الوحدة لا تنتمي لهذا المنتج.");

            // المرحلة 6: لا باركود نشط فوق وحدة معطَّلة — صفٌّ يولد نشطًا على
            // وحدة ميتة يعرضه الUI «نشطًا» والمسح يرفضه برسالة الوحدة المعطَّلة
            // فكذبٌ في العرض بلا نفع. رسالة نفس بوابة التوليد والحلّ والتنشيط.
            bool unitActive = await _dbContext.ProductUnits
                .AsNoTracking()
                .AnyAsync(u => u.ProductUnitId == productUnitId && u.IsActive);
            if (!unitActive)
                return Result<int>.Fail("وحدة الباركود معطَّلة.");

            // التكرار: صف نشط بالرمز على أي منتج يمنع، وصف بالرمز على نفس
            // المنتج (نشط أو معطَّل) يمنع — أما الصفوف المعطَّلة على منتجات
            // أخرى فتاريخ صافٍ لا يعترض (مطابق لإعفاء الفهرس الفريد المُرشَّح)
            bool duplicate = await _dbContext.ProductBarcodes
                .AsNoTracking()
                .AnyAsync(b => b.Barcode == code
                            && (b.IsActive || b.ProductId == productId));
            if (duplicate)
                return Result<int>.Fail("الباركود مستخدم لمنتج آخر.");

            await using var transaction = await _dbContext.Database.BeginTransactionAsync();
            try
            {
                // القفل على القيمة ثم إعادة الفحص الموثوقة داخل المعاملة: الفحص
                // المسبق أعلاه خارجها استشاري فقط (سباق بينه وبين الإدراج).
                int valueLock = await AcquireBarcodeValueLockAsync(code);
                if (valueLock < 0)
                {
                    await SafeRollbackAsync(transaction);
                    return Result<int>.Fail("ازدحام في العمليات على الباركود نفسه — أعد المحاولة بعد لحظات.");
                }

                // الإشغال التاريخي بأي حالة/منتج/وحدة: المولَّد محجوز دائمًا
                // (حتى المعطَّل)، والنشط على أي منتج ممنوع، وأي صف على المنتج
                // نفسه ممنوع (الفريد المركّب). اليدوي المعطَّل على منتج آخر وحده
                // يبقى تاريخًا مسموحًا.
                var occupancy = await GetBarcodeOccupancyAsync(code);
                if (occupancy.Any(b => b.IsGenerated)
                    || occupancy.Any(b => b.IsActive)
                    || occupancy.Any(b => b.ProductId == productId))
                {
                    await SafeRollbackAsync(transaction);
                    return Result<int>.Fail("الباركود مستخدم لمنتج آخر.");
                }

                var row = new ProductBarcode
                {
                    ProductId = productId,
                    ProductUnitId = productUnitId,
                    Barcode = code,
                    IsActive = true,
                    CreatedAt = await _storeClock.GetUtcNowAsync(_dbContext)
                };
                _dbContext.ProductBarcodes.Add(row);
                await _dbContext.SaveChangesAsync();

                // تدقيق النجاح يُكتب على سياق العملية نفسه (نمط DeactivateProductUnitAsync)
                // فيُلتزم مع المعاملة — تراجعها يمسحه، فلا نجاح بلا أثر ولا سجل بلا نجاح
                clsAudit.Log(_dbContext, actorUserId, "AddProductBarcode",
                    $"إضافة باركود '{code}' (#{row.ProductBarcodeId}) للمنتج رقم {productId} على الوحدة #{productUnitId}");

                // المرآة تُحسب بعد سريان الإدراج (داخل المعاملة) وتُحفظ بنفسها
                await RefreshBarcodeMirrorAsync(productId);
                await _dbContext.SaveChangesAsync();

                await transaction.CommitAsync();
                return Result<int>.Ok(row.ProductBarcodeId, "تمت إضافة الباركود بنجاح.");
            }
            catch (DbUpdateException ex) when (IsBarcodeUniqueViolation(ex))
            {
                await transaction.RollbackAsync();
                _dbContext.ChangeTracker.Clear();
                return Result<int>.Fail("الباركود مستخدم لمنتج آخر.");
            }
            catch
            {
                await transaction.RollbackAsync();
                _dbContext.ChangeTracker.Clear();
                return Result<int>.Fail("فشلت عملية إضافة الباركود.");
            }
        }

        /// <summary>المرحلة 7: تعطيل باركود — مسموح دائمًا حتى لو كان آخر باركود
        /// نشط للمنتج (منتج بلا باركودات حالة صالحة؛ الإرثي كان NULL أصلًا).
        /// Idempotent: صف معطَّل مسبقًا = نجاح بلا عمل. إن كان الصف المعطَّل
        /// مصدر المرآة (أدنى نشط) تُحدَّث المرآة بنفس المعاملة.</summary>
        public async Task<Result> DeactivateProductBarcodeAsync(int productBarcodeId, int actorUserId)
        {
            int actorRole = await GetUserRoleValueAsync(actorUserId);
            if (actorRole < 0 || !AppPermissions.Has(actorRole, AppPermissions.Products))
            {
                await clsAudit.LogRejectedAsync(_dbContext, actorUserId, "ProductOpDenied",
                    $"تعطيل باركود #{productBarcodeId} مرفوض: يتطلب صلاحية شاشة المنتجات.");
                return Result.Fail("إدارة باركودات المنتجات تتطلب صلاحية شاشة المنتجات.");
            }

            var row = await _dbContext.ProductBarcodes
                .FirstOrDefaultAsync(b => b.ProductBarcodeId == productBarcodeId);
            if (row == null)
                return Result.Fail("الباركود غير موجود.");

            if (!row.IsActive)
                return Result.Ok("الباركود معطَّل مسبقًا."); // idempotent

            await using var transaction = await _dbContext.Database.BeginTransactionAsync();
            try
            {
                row.IsActive = false;

                // تدقيق النجاح (نمط DeactivateProductUnitAsync) — يُلتزم مع المعاملة
                clsAudit.Log(_dbContext, actorUserId, "DeactivateProductBarcode",
                    $"تعطيل باركود '{row.Barcode}' (#{row.ProductBarcodeId}) للمنتج رقم {row.ProductId}");

                await _dbContext.SaveChangesAsync();

                await RefreshBarcodeMirrorAsync(row.ProductId);
                await _dbContext.SaveChangesAsync();

                await transaction.CommitAsync();
                return Result.Ok("تم تعطيل الباركود بنجاح — لن يحلّ إليه المسح بعد الآن.");
            }
            catch
            {
                await transaction.RollbackAsync();
                _dbContext.ChangeTracker.Clear();
                return Result.Fail("فشلت عملية تعطيل الباركود.");
            }
        }

        /// <summary>المرحلة 7: حذف صارم لصف باركود معطَّل حصرًا — صفوف باركود
        /// معطلة تاريخ صافٍ لا يشير إليه شيء، فالحذف آمن. الصف النشط يجب
        /// تعطيله أولًا (دورة الحياة: لا حذف من تحت قدم المسح).</summary>
        public async Task<Result> DeleteProductBarcodeAsync(int productBarcodeId, int actorUserId)
        {
            int actorRole = await GetUserRoleValueAsync(actorUserId);
            if (actorRole < 0 || !AppPermissions.Has(actorRole, AppPermissions.Products))
            {
                await clsAudit.LogRejectedAsync(_dbContext, actorUserId, "ProductOpDenied",
                    $"حذف باركود #{productBarcodeId} مرفوض: يتطلب صلاحية شاشة المنتجات.");
                return Result.Fail("إدارة باركودات المنتجات تتطلب صلاحية شاشة المنتجات.");
            }

            var row = await _dbContext.ProductBarcodes
                .FirstOrDefaultAsync(b => b.ProductBarcodeId == productBarcodeId);
            if (row == null)
                return Result.Fail("الباركود غير موجود.");

            if (row.IsActive)
                return Result.Fail("عطِّل الباركود قبل حذفه.");

            // Upgrade_25: الرمز المولَّد آليًا لا يُحذف إطلاقًا (حتى المعطَّل) —
            // حجزه دائم كي لا يعود إلى مساحة التوليد فتُعاد خانته لرمز لاحق
            // (تعطيله مسموح: يبقى محجوزًا معطَّلًا عبر الفهرس المُرشَّح)
            if (row.IsGenerated)
                return Result.Fail("الرمز الداخلي مولَّد آليًا ولا يُحذف — عطِّله فقط؛ حجزه دائم كي لا يُعاد استخدامه.");

            await using var transaction = await _dbContext.Database.BeginTransactionAsync();
            try
            {
                _dbContext.ProductBarcodes.Remove(row);

                // تدقيق النجاح (نمط DeactivateProductUnitAsync) — يُلتزم مع المعاملة
                clsAudit.Log(_dbContext, actorUserId, "DeleteProductBarcode",
                    $"حذف باركود '{row.Barcode}' (#{row.ProductBarcodeId}) للمنتج رقم {row.ProductId}");

                await _dbContext.SaveChangesAsync();

                // الصف المحذوف معطَّل فلا يكون مصدر مرآة أبدًا — التحديث هنا
                // أمر بالفعل (noop) ويردّ المرآة إن اختلفت لأي سبب
                await RefreshBarcodeMirrorAsync(row.ProductId);
                await _dbContext.SaveChangesAsync();

                await transaction.CommitAsync();
                return Result.Ok("تم حذف الباركود بنجاح.");
            }
            catch
            {
                await transaction.RollbackAsync();
                _dbContext.ChangeTracker.Clear();
                return Result.Fail("فشلت عملية حذف الباركود.");
            }
        }

        /// <summary>المرحلة 7: إعادة تنشيط باركود معطَّل (أو تعطيله عبر
        /// isActive = false). التنشيط يمرّ بفحص التكرار نفسه الذي تمرّ به
        /// الإضافة: رمز حيَزته صف آخر (نشط أو معطَّل) على منتج آخر يُرفض —
        /// والانتهاك الفريد من المحرك داخل المعاملة يُحوَّل لنفس الرسالة.</summary>
        public async Task<Result> SetProductBarcodeActiveAsync(int productBarcodeId, bool isActive,
            int actorUserId)
        {
            int actorRole = await GetUserRoleValueAsync(actorUserId);
            if (actorRole < 0 || !AppPermissions.Has(actorRole, AppPermissions.Products))
            {
                await clsAudit.LogRejectedAsync(_dbContext, actorUserId, "ProductOpDenied",
                    $"تغيير حالة باركود #{productBarcodeId} مرفوض: يتطلب صلاحية شاشة المنتجات.");
                return Result.Fail("إدارة باركودات المنتجات تتطلب صلاحية شاشة المنتجات.");
            }

            var row = await _dbContext.ProductBarcodes
                .FirstOrDefaultAsync(b => b.ProductBarcodeId == productBarcodeId);
            if (row == null)
                return Result.Fail("الباركود غير موجود.");

            if (row.IsActive == isActive)
                return Result.Ok(isActive ? "الباركود نشط مسبقًا." : "الباركود معطَّل مسبقًا."); // idempotent

            if (isActive)
            {
                // المرحلة 6: تنشيط باركود فوق وحدة معطَّلة مرفوض — صف نشط فوق
                // وحدة ميتة لا يحلّ إليه المسح أصلًا (بوابة الوحدة عند الحلّ)
                // فإحياؤه كذبٌ في العرض؛ يُرفض برسالة الوحدة المعطَّلة نفسها
                // التي يرفض بها الحلّ والتوليد. التعطيل يبقى مسموحًا دائمًا.
                bool unitActive = await _dbContext.ProductUnits
                    .AsNoTracking()
                    .AnyAsync(u => u.ProductUnitId == row.ProductUnitId && u.IsActive);
                if (!unitActive)
                    return Result.Fail("وحدة الباركود معطَّلة.");

                // فحص التكرار نفسه: صف نشط بالرمز على أي منتج، أو أي صف آخر
                // لنفس المنتج (المركّب الفريد) — الصفوف المعطَّلة على منتجات
                // أخرى معفاة (سماحها مصدَّق به من الفهرس المُرشَّح في المحرك)
                bool duplicate = await _dbContext.ProductBarcodes
                    .AsNoTracking()
                    .AnyAsync(b => b.Barcode == row.Barcode
                                && b.ProductBarcodeId != row.ProductBarcodeId
                                && (b.IsActive || b.ProductId == row.ProductId));
                if (duplicate)
                    return Result.Fail("الباركود مستخدم لمنتج آخر.");
            }

            await using var transaction = await _dbContext.Database.BeginTransactionAsync();
            try
            {
                if (isActive)
                {
                    // التنشيط وحده يكتب القيمة: القفل ثم إعادة الفحص الموثوقة
                    // (الفحص المسبق أعلاه خارج المعاملة استشاري فقط).
                    int valueLock = await AcquireBarcodeValueLockAsync(row.Barcode);
                    if (valueLock < 0)
                    {
                        await SafeRollbackAsync(transaction);
                        return Result.Fail("ازدحام في العمليات على الباركود نفسه — أعد المحاولة بعد لحظات.");
                    }

                    // أي صف آخر للقيمة: مولَّد (بأي حالة — محجوز دائمًا)، أو نشط
                    // على أي منتج، أو على المنتج نفسه (بأي حالة). اليدوي المعطَّل
                    // على منتج آخر يبقى مسموحًا كما كان.
                    var occupancy = await GetBarcodeOccupancyAsync(row.Barcode);
                    if (occupancy.Any(b => b.ProductBarcodeId != row.ProductBarcodeId
                                           && (b.IsGenerated || b.IsActive || b.ProductId == row.ProductId)))
                    {
                        await SafeRollbackAsync(transaction);
                        return Result.Fail("الباركود مستخدم لمنتج آخر.");
                    }
                }

                row.IsActive = isActive;

                // تدقيق النجاح (نمط DeactivateProductUnitAsync) — يُلتزم مع المعاملة
                clsAudit.Log(_dbContext, actorUserId,
                    isActive ? "ActivateProductBarcode" : "DeactivateProductBarcode",
                    $"{(isActive ? "تنشيط" : "تعطيل")} باركود '{row.Barcode}' (#{row.ProductBarcodeId}) للمنتج رقم {row.ProductId}");

                await _dbContext.SaveChangesAsync();

                await RefreshBarcodeMirrorAsync(row.ProductId);
                await _dbContext.SaveChangesAsync();

                await transaction.CommitAsync();
                return Result.Ok(isActive
                    ? "تم تنشيط الباركود بنجاح — المسح يحلّ إليه من الآن."
                    : "تم تعطيل الباركود بنجاح — لن يحلّ إليه المسح بعد الآن.");
            }
            catch (DbUpdateException ex) when (IsBarcodeUniqueViolation(ex))
            {
                await transaction.RollbackAsync();
                _dbContext.ChangeTracker.Clear();
                return Result.Fail("الباركود مستخدم لمنتج آخر.");
            }
            catch
            {
                await transaction.RollbackAsync();
                _dbContext.ChangeTracker.Clear();
                return Result.Fail("فشلت عملية تغيير حالة الباركود.");
            }
        }

        /// <summary>صيانة المرآة (المرحلة 7): Products.Barcode = نص الصف النشط
        /// صاحب أدنى ProductBarcodeId (ترتيب الإنشاء) — أو NULL إن لا نشط.
        /// تُنادى بعد سريان تغيير الباركودات داخل معاملة المتدٍّع فترى الحالة
        /// الجديدة، ثم تُحفظ بنفس المعاملة (كتابة-عبر معًا لا منفصلة).
        /// القراءة من القاعدة داخل المعاملة تعكس تغييرات EF المحفوظة فعلًا
        /// — لهذا تُنفَّذ الحفظة الأولى قبل النداء لا بعده.</summary>
        private async Task RefreshBarcodeMirrorAsync(int productId)
        {
            var product = await _dbContext.Products
                .FirstAsync(p => p.ProductId == productId);

            product.Barcode = await _dbContext.ProductBarcodes
                .Where(b => b.ProductId == productId && b.IsActive)
                .OrderBy(b => b.ProductBarcodeId)
                .Select(b => (string?)b.Barcode)
                .FirstOrDefaultAsync();
        }

        /// <summary>الترقية 26: توليد باركود داخلي بالتسلسل الشهري YYYYMMNNNNNN
        /// — لمنتج على وحدة من وحداته. بوابة الصلاحية والتحقق مطابقان لمسار
        /// AddProductBarcodeAsync ما عدا بوابة الوحدة المعطَّلة المضافة عمدًا
        /// (وحدة ميتة لا يُولَّد لها رمز).
        /// 📖 التخصيص عملية ذرية واحدة على القاعدة كلها:
        ///  1) تاريخ الفترة من ساعة المتجر المركزية (توقيت المتجر المحلي لا UTC
        ///     — قاعدة المنزل) عبر GetStoreToday على لقطة SQL الملتقطة.
        ///  2) معاملة واحدة تجمع كل شيء: قفل تطبيقي مسمّى 'BarcodeNumber:YYYYMM'
        ///     بمالك المعاملة (كل الطرفيات المشاركة للقاعدة تُتسلسل عليه)، ثم
        ///     دفعة SQL واحدة تقرأ عدّاد الشهر (dbo.BarcodeNumberCounters —
        ///     صف لكل شهر، إدراجه الأول آمن تحت القفل) وتبحث أول تسلسل حر
        ///     (الرموز القائمة بأي حالة تُحجب — اليدوي المطبوع لا يُساق عليه
        ///     رمز مولَّد) وتُحدِّث العدّاد إلى الرقم المخصَّص.
        ///  3) إدراج صف الباركود IsGenerated = 1 في المعاملة نفسها — تراجع
        ///     الإدراج (تصادم فريد/تعادل/فشل) يتراجع معه العدّاد: لا رقم
        ///     يُستهلك لفشل، والالتزام يجعل الرقم مستهلكًا نهائيًا (التعطيل
        ///     والحذف لا يُعيدانه — الفهرس الفريد المُرشَّح سلطة المحرك).
        ///  4) النفاد عند تسلسل 999999 = خطأ عمل صريح — لا التفاف ولا رمز
        ///     13 خانة أبدًا (clsInternalBarcodePolicy سياسة الصيغة الوحيدة).
        /// لا يكتب فوق أي رمز قائم أبدًا ولا يعطِّله ولا يُعيد توجيه مرآته.
        /// الحقن الاختباري: periodDate (فترة بديلة لاختبار تحوّل الشهر) —
        /// الإنتاج يمرر null فيأخذ تاريخ المتجر الحقيقي.</summary>
        public async Task<Result<int>> GenerateInternalBarcodeAsync(
            int productId, int productUnitId, int actorUserId,
            int maxAttempts = 3, DateOnly? periodDate = null)
        {
            int actorRole = await GetUserRoleValueAsync(actorUserId);
            if (actorRole < 0 || !AppPermissions.Has(actorRole, AppPermissions.Products))
            {
                await clsAudit.LogRejectedAsync(_dbContext, actorUserId, "ProductOpDenied",
                    $"توليد باركود داخلي للمنتج #{productId} مرفوض: يتطلب صلاحية شاشة المنتجات.");
                return Result<int>.Fail("إدارة باركودات المنتجات تتطلب صلاحية شاشة المنتجات.");
            }

            bool productExists = await _dbContext.Products
                .AsNoTracking()
                .AnyAsync(p => p.ProductId == productId);
            if (!productExists)
                return Result<int>.Fail("المنتج غير موجود.");

            bool unitBelongs = await _dbContext.ProductUnits
                .AsNoTracking()
                .AnyAsync(u => u.ProductUnitId == productUnitId && u.ProductId == productId);
            if (!unitBelongs)
                return Result<int>.Fail("الوحدة لا تنتمي لهذا المنتج.");

            // وحدة معطَّلة لا يُولَّد لها رمز جديد — التوليد للوحدات الحية حصرًا
            bool unitActive = await _dbContext.ProductUnits
                .AsNoTracking()
                .AnyAsync(u => u.ProductUnitId == productUnitId && u.IsActive);
            if (!unitActive)
                return Result<int>.Fail("وحدة الباركود معطَّلة.");

            // اللحظة (CreatedAt) من ساعة SQL لا ساعة الجهاز (قاعدة المنزل)،
            // وفترة الشهر (YYYYMM) من توقيت المتجر المحلي (لا UTC) — قاعدة
            // العدّاد الشهري: سنة وشهر معنى المتجر هم ما يعرفه المستخدم
            DateTime createdAtUtc = await _storeClock.GetUtcNowAsync(_dbContext);
            DateOnly storeDate = periodDate ?? _storeClock.GetStoreToday(createdAtUtc);
            string period = clsInternalBarcodePolicy.FormatPeriod(storeDate.Year, storeDate.Month);

            var allocConn = (Microsoft.Data.SqlClient.SqlConnection)_dbContext.Database.GetDbConnection();

            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                // كل محاولة تخصيص: معاملة جديدة + قسط القفل عليها — القفل بمالك
                // المعاملة يموت مع التراجع (تصادم فريد أو تعادل 1205)، فالمحاولة
                // التالية تقسط معاملة وقفلًا جديدين ولا تسير بلا حماية أبدًا.
                // await using: إغلاق المعاملة دائمًا؛ لا Rollback بعد Commit ناجح.
                await using var transaction = await _dbContext.Database.BeginTransactionAsync();
                bool committed = false; // لا Rollback بعد Commit ناجح
                try
                {
                    // ── قفل فترة الشهر الخام (sp_getapplock) داخل try ──
                    // F1: الأمر الخام داخل try؛ تعادل 1205 خام (SqlException) أو
                    // ملفوفًا يُعالَج كمحاولة تالية (تراجع آمن + مسح + إعادة)، لا ينتشر.
                    // كل طرفية تشارك القاعدة تنتظر دورها على شهرها (أشهر مختلفة قد تتوازى).
                    int lockResult;
                    using (var cmd = allocConn.CreateCommand())
                    {
                        cmd.Transaction = (Microsoft.Data.SqlClient.SqlTransaction)_dbContext.Database.CurrentTransaction!.GetDbTransaction();
                        // أطول من مهلة القفل (60 ثانية) كي يحكم sp_getapplock النتيجة
                        // (lockResult < 0) برسالة الازدحام، لا CommandTimeout برسالة عامة.
                        cmd.CommandTimeout = BarcodeLockCommandTimeoutSeconds;
                        cmd.CommandText = "DECLARE @r int; EXEC @r = sys.sp_getapplock @Resource = @res, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 60000; SELECT @r";
                        cmd.Parameters.Add("@res", System.Data.SqlDbType.NVarChar, 64).Value = "BarcodeNumber:" + period;
                        lockResult = (int)(await cmd.ExecuteScalarAsync())!;
                    }

                    // sp_getapplock return codes (SQL Server):
                    //   >= 0 نجح (0 = فورًا، 1 = بعد انتظار)؛
                    //   -1 = انتهاء المهلة (@LockTimeout=60000)؛ -2 = أُلغي الطلب؛
                    //   -3 = المتصل ضحية تعادل (deadlock victim)؛ -999 = خطأ معاملة.
                    // اختيار آمن بسيط (F1): -3 تعادل => تراجع + ChangeTracker.Clear() +
                    // محاولة جديدة (معاملة وقفل جديدان) ضمن maxAttempts؛ أما -1 انتهاء
                    // المهلة / -2 الإلغاء / -999 الخطأ فرفض صريح Result.Fail بلا حلقة
                    // لانهائية (maxAttempts يحدّ الإعادات أصلًا). التعادل 1205 الخام من
                    // ExecuteScalarAsync/CommitAsync مُعالَج كما تُعالَج -3 في catch أدناه.
                    if (lockResult == -3)
                    {
                        await SafeRollbackAsync(transaction);
                        _dbContext.ChangeTracker.Clear();
                        continue;
                    }
                    if (lockResult < 0)
                    {
                        // انتهاء مهلة القفل (60 ثانية) / إلغاء / خطأ: طرفية أخرى قيد
                        // التخصيص أو قفل تعذّر — رفض صريح يُعاد للمستدعي لا انتظار صامت
                        await SafeRollbackAsync(transaction);
                        _dbContext.ChangeTracker.Clear();
                        await clsAudit.LogRejectedAsync(_dbContext, actorUserId, "GenerateInternalBarcodeLocked",
                            $"توليد باركود داخلي للمنتج رقم {productId}: تعذّر قسط قفل تخصيص الفترة {period} (طرفية أخرى قيد التخصيص).");
                        return Result<int>.Fail("تعذر قسط قفل تخصيص الباركود (طرفية أخرى قيد التوليد) — أعد المحاولة.");
                    }

                    // ── التخصيص: دفعة واحدة تحت القفل — عدّاد الشهر + أول تسلسل حر ──
                    // العدّاد صف dbo.BarcodeNumberCounters لفترة @period (إدراجه
                    // الأول تحت القفل فلا سباق بين طرفيتين على أول رمز في الشهر).
                    // البحث عن أول تسلسل حر: seek عبر IX_ProductBarcodes_Barcode —
                    // «مشغول» يشمل اليدوي والمعطَّل والإرثي بأي حالة (رمز قائم
                    // يحجب مرشَّحه). العدّاد لا يُحدَّث إلا لالرقم المخصَّص فعليًا،
                    // داخل المعاملة نفسها (تراجع الإدراج يتراجع معه).
                    // F1: الدفعة الخام داخل try؛ تعادل 1205 خام/ملفوف => محاولة تالية؛
                    // القفل الداخلي @lock<0 => seq==-1 رفض صريح (لا رقم ولا عدّاد مُلمَس).
                    long seq;
                    using (var cmd = allocConn.CreateCommand())
                    {
                        cmd.Transaction = (Microsoft.Data.SqlClient.SqlTransaction)_dbContext.Database.CurrentTransaction!.GetDbTransaction();
                        // نفس السبب: مهلة القفل الداخلي 60 ثانية يجب أن تسبق مهلة الأمر.
                        cmd.CommandTimeout = BarcodeLockCommandTimeoutSeconds;
                        cmd.CommandText = @"
DECLARE @lock int;
EXEC @lock = sys.sp_getapplock @Resource = @resource, @LockMode = 'Exclusive',
     @LockOwner = 'Transaction', @LockTimeout = 60000;
IF @lock < 0 BEGIN SELECT CAST(-1 AS bigint) AS Value; RETURN; END
DECLARE @cur int;
SELECT @cur = LastNumber FROM dbo.BarcodeNumberCounters WHERE Period = @period;
IF @cur IS NULL
BEGIN
    INSERT INTO dbo.BarcodeNumberCounters (Period, LastNumber) VALUES (@period, 0);
    SET @cur = 0;
END

-- @cur وصل لأقصى قيمة ممكنة فعليًا: بلوك الـ while = منتهي، لا يوجد رقم متاح.
IF @cur >= 999999
BEGIN
    SELECT CAST(-2 AS bigint) AS Value;
    RETURN;
END
DECLARE @seq int = @cur;
WHILE @seq < 999999
BEGIN
    SET @seq = @seq + 1;
    IF NOT EXISTS (SELECT 1 FROM dbo.ProductBarcodes
                   WHERE Barcode = @period + RIGHT('000000' + CAST(@seq AS nvarchar(6)), 6))
        BREAK;
END
IF @seq >= 999999 AND EXISTS (SELECT 1 FROM dbo.ProductBarcodes
                   WHERE Barcode = @period + RIGHT('000000' + CAST(@seq AS nvarchar(6)), 6))
BEGIN
    SELECT CAST(-2 AS bigint) AS Value;
    RETURN;
END
UPDATE dbo.BarcodeNumberCounters
    SET LastNumber = @seq, LastUpdatedAtUtc = SYSUTCDATETIME()
    WHERE Period = @period;
SELECT CAST(@seq AS bigint) AS Value;";
                        cmd.Parameters.Add("@resource", System.Data.SqlDbType.NVarChar, 64).Value = "BarcodeNumber:" + period;
                        cmd.Parameters.Add("@period", System.Data.SqlDbType.Char, 6).Value = period;
                        object? scalar = await cmd.ExecuteScalarAsync();
                        seq = (long)scalar!;
                    }

                    if (seq == -1)
                    {
                        // مهلة القفل داخل الدفعة (@lock<0 => seq==-1) — لا رقم ولا عدّاد مُلمَس
                        await SafeRollbackAsync(transaction);
                        _dbContext.ChangeTracker.Clear();
                        await clsAudit.LogRejectedAsync(_dbContext, actorUserId, "GenerateInternalBarcodeLocked",
                            $"توليد باركود داخلي للمنتج رقم {productId}: ازدحام قفل فترة {period}.");
                        return Result<int>.Fail("تعذر قسط قفل تخصيص الباركود (طرفية أخرى قيد التوليد) — أعد المحاولة.");
                    }
                    if (seq == -2)
                    {
                        // الشهر ممتلئ تمامًا (999999 كلها محجوزة) — خطأ عمل صريح:
                        // لا التفاف إلى 000001 ولا رمز 13 خانة، والعدّاد كما هو
                        await SafeRollbackAsync(transaction);
                        _dbContext.ChangeTracker.Clear();
                        await clsAudit.LogRejectedAsync(_dbContext, actorUserId, "GenerateInternalBarcodeMonthExhausted",
                            $"نفاد تسلسلات شهر {period} (سقف 999999) عند توليد رمز للمنتج رقم {productId}.");
                        return Result<int>.Fail($"نُفدت تسلسلات شهر {period[..4]}-{period[4..]} للتوليد الداخلي (سقف 999999 رمزًا) — راجع المدير.");
                    }

                    string code = clsInternalBarcodePolicy.BuildBarcode(period, seq);

                    // شبكة أمان: رمز السياسة أرقام 12 خانة = ASCII مطبوع بحكم
                    // البناء — الصرمة تُفشل بصوت عالٍ إن انحرفت السياسة يومًا
                    // (لا إدراج صامت برمز غير مقروء)
                    if (!clsBarcodeCharset.IsValidPrintableAscii(code))
                    {
                        await SafeRollbackAsync(transaction);
                        _dbContext.ChangeTracker.Clear();
                        return Result<int>.Fail("الباركود يحتوي محارف غير مدعومة — " + clsBarcodeCharset.RequirementDescription);
                    }

                    // ── قفل القيمة: بعد قفل الشهر وقبل الإدراج ──
                    // المسارات اليدوية تقسط المورد نفسه، فلا يمكن أن تُدخل القيمة
                    // المختارة بين مسح دفعة العدّاد أعلاه وإدراجنا.
                    int valueLock = await AcquireBarcodeValueLockAsync(code);
                    if (valueLock == -3)
                    {
                        await SafeRollbackAsync(transaction);
                        _dbContext.ChangeTracker.Clear();
                        continue; // ضحية تعادل — معاملة وقفل جديدان
                    }
                    if (valueLock < 0)
                    {
                        await SafeRollbackAsync(transaction);
                        _dbContext.ChangeTracker.Clear();
                        await clsAudit.LogRejectedAsync(_dbContext, actorUserId, "GenerateInternalBarcodeLocked",
                            $"توليد باركود داخلي للمنتج رقم {productId}: تعذّر قسط قفل القيمة '{code}'.");
                        return Result<int>.Fail("تعذر قسط قفل تخصيص الباركود (طرفية أخرى قيد التوليد) — أعد المحاولة.");
                    }

                    // إعادة فحص الإشغال التاريخي تحت قفل القيمة: مسار يدوي (أو
                    // كتابة خام قديمة) قد يكون أدرج القيمة بعد مسح دفعة العدّاد.
                    bool occupied = await _dbContext.ProductBarcodes
                        .AsNoTracking()
                        .AnyAsync(b => b.Barcode == code);
                    if (occupied)
                    {
                        // القيمة استُهلكت في نافذة السباق: تُهجر المحاولة كاملة
                        // (العدّاد يتراجع معها) والتالية تختار تسلسلًا غيرها.
                        await SafeRollbackAsync(transaction);
                        _dbContext.ChangeTracker.Clear();
                        continue;
                    }

                    var row = new ProductBarcode
                    {
                        ProductId = productId,
                        ProductUnitId = productUnitId,
                        Barcode = code,
                        IsActive = true,
                        IsGenerated = true, // حجز دائم: لا حذف صفه ولا إعادة رمزه
                        CreatedAt = createdAtUtc
                    };
                    _dbContext.ProductBarcodes.Add(row);
                    await _dbContext.SaveChangesAsync();

                    // تدقيق النجاح يُكتب على سياق العملية نفسه فيُلتزم مع المعاملة
                    clsAudit.Log(_dbContext, actorUserId, "GenerateInternalBarcode",
                        $"توليد باركود داخلي شهري '{code}' (#{row.ProductBarcodeId}) للمنتج رقم {productId} على الوحدة #{productUnitId}");

                    // المرآة تُحسب بعد سريان الإدراج (داخل المعاملة) وتُحفظ بنفسها
                    await RefreshBarcodeMirrorAsync(productId);
                    await _dbContext.SaveChangesAsync();

                    // F1: CommitAsync داخل try؛ SqlException 1205 من الالتزام
                    // (مثل الخام من ExecuteScalarAsync) محاولة تالية بعد تراجع آمن.
                    await transaction.CommitAsync();
                    committed = true;
                    return Result<int>.Ok(row.ProductBarcodeId, $"تم توليد الباركود الداخلي: {code}");
                }
                catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number == 1205)
                {
                    // تعادل 1205 (deadlock victim) خام (raw SqlException) أو من
                    // CommitAsync: المعاملة قُتلت في المحرك — تراجع كليًا آمن
                    // (يقتل القفل بمالكها معها) + ChangeTracker.Clear() والمحاولة
                    // التالية تقسط معاملة وقفلًا جديدين. لا Result.Fail ولا انتشار.
                    await SafeRollbackAsync(transaction);
                    _dbContext.ChangeTracker.Clear();
                }
                catch (DbUpdateException ex) when (IsSqlDeadlock(ex))
                {
                    // قتل تعادل 1205 ملفوفًا في DbUpdateException (EF SaveChanges
                    // أو CommitAsync): تراجع كليًا + مسح + المحاولة التالية.
                    await SafeRollbackAsync(transaction);
                    _dbContext.ChangeTracker.Clear();
                }
                catch (Microsoft.Data.SqlClient.SqlException ex) when (IsBarcodeUniqueViolation(ex))
                {
                    // تصادم فريد باركود خام (2601/2627 على قيد باركود — F2) من
                    // ExecuteScalarAsync أو CommitAsync: تراجع + مسح + إعادة.
                    await SafeRollbackAsync(transaction);
                    _dbContext.ChangeTracker.Clear();
                }
                catch (DbUpdateException ex) when (IsBarcodeUniqueViolation(ex))
                {
                    // تصادم فريد أثناء الإدراج (سباق إضافة يدوية متوازية خارج
                    // القفل — الفهرس المُرشَّح سلطة التفرّد): خطأ على مستوى
                    // العبارة لا يقتل المعاملة في المحرك، لكن المحاولة تُهجر
                    // كليًا — التراجع يعيد العدّاد أيضًا (لا رقم يُستهلك لفشل)،
                    // والمحاولة التالية تجد القيمة المتصادمة مشغولة فتتخطاها.
                    // F2: قيود الباركود فقط؛ انتهاك فريد غير باركودي لا يُعاد محاولته.
                    await SafeRollbackAsync(transaction);
                    _dbContext.ChangeTracker.Clear();
                }
                catch
                {
                    // أي خطأ آخر (بما فيه SqlException غير 1205/باركود): تراجع آمن + مسح + فشل
                    await SafeRollbackAsync(transaction);
                    _dbContext.ChangeTracker.Clear();
                    return Result<int>.Fail("فشل توليد الباركود الداخلي.");
                }
                // retry paths (deadlock 1205 / lock -3 / unique barcode) fall through to next attempt
                finally
                {
                    // شبكة أمان: تراجع آمن إن لم تُلتزم (no-op إن تُراجِع/XACT_STATE==0)؛
                    // لا Rollback بعد CommitAsync ناجح؛ await using يغلق المعاملة.
                    if (!committed)
                        await SafeRollbackAsync(transaction);
                }
            }

            // نُفدت المحاولات بلا رمز فريد — رفض صريح مع تدقيق على اتصال مستقل
            await clsAudit.LogRejectedAsync(_dbContext, actorUserId, "GenerateInternalBarcodeExhausted",
                $"تعذر توليد باركود فريد للمنتج رقم {productId} بعد {maxAttempts} محاولات.");
            return Result<int>.Fail("GenerateInternalBarcodeExhausted — تعذر توليد باركود فريد بعد عدة محاولات — أعد المحاولة.");
        }

        /// <summary>المتاح الفعلي للبيع من قاعدة البيانات لحظيًا:
        /// (مجموع الدفعات الصالحة) − (QuantityReserved) — الصالح = غير منتهي
        /// الصلاحية وغير محجوب (حجر)، فلا يعرض الكاشير مخزونًا لا يمكن بيعه.
        /// المحجوز للمعلّقات يخصم من السقف، وغير سالب دائمًا.
        /// المنتج غير المخزّن = غير محدود (بلا دفعات ولا مخزون = 0).</summary>
        public async Task<decimal> GetNetAvailableQuantityAsync(int productId)
        {
            // اليوم بمعنى المتجر من ساعة SQL (Task 2) — FEFO والصلاحية بمعنى المحل
            DateOnly today = await _storeClock.GetStoreTodayAsync(_dbContext);

            decimal reserved = await _dbContext.Inventories
                .Where(i => i.ProductId == productId)
                .Select(i => (decimal?)(i.QuantityReserved ?? 0))
                .FirstOrDefaultAsync() ?? 0;

            decimal sellable = await _dbContext.Batches
                .Where(b => b.ProductId == productId && b.BatchQuantity > 0
                         && !b.IsQuarantined
                         && (b.ExpiryDate == null || b.ExpiryDate >= today))
                .SumAsync(b => (decimal?)b.BatchQuantity) ?? 0;

            return Math.Max(0m, sellable - reserved);
        }

        /// <summary>المتاح الفعلي للبيع لعدة منتجات دفعة واحدة — نفس قواعد
        /// GetNetAvailableQuantityAsync حرفيًا: (مجموع الدفعات الصالحة) −
        /// (QuantityReserved) وغير سالب، والصالح = غير منتهي الصلاحية وغير
        /// محجوب (حجر). موجّه للتقارير الجماعية (لوحة التحكم/حالة المخزون)
        /// حتى لا تُعاد كتابة القاعدة بمعادلة منفصلة في خدمة التقارير —
        /// استعلامان اثنان مهما كان عدد المنتجات (لا استعلام لكل منتج).</summary>
        public async Task<Dictionary<int, decimal>> GetNetAvailableQuantitiesAsync(IEnumerable<int>? productIds = null)
        {
            // اليوم بمعنى المتجر من ساعة SQL (Task 2) — FEFO والصلاحية بمعنى المحل
            DateOnly today = await _storeClock.GetStoreTodayAsync(_dbContext);

            var sellableQuery = _dbContext.Batches
                .Where(b => b.BatchQuantity > 0
                         && !b.IsQuarantined
                         && (b.ExpiryDate == null || b.ExpiryDate >= today));

            if (productIds != null)
            {
                int[] ids = productIds.Distinct().ToArray();
                if (ids.Length == 0)
                    return new Dictionary<int, decimal>();
                sellableQuery = sellableQuery.Where(b => ids.Contains(b.ProductId));
            }

            // مجموع الدفعات الصالحة لكل منتج
            Dictionary<int, decimal> sellableByProduct = await sellableQuery
                .GroupBy(b => b.ProductId)
                .Select(g => new { ProductId = g.Key, Qty = g.Sum(b => b.BatchQuantity) })
                .ToDictionaryAsync(x => x.ProductId, x => x.Qty);

            // المحجوز لكل منتج
            var reservedQuery = _dbContext.Inventories.Select(i => new { i.ProductId, Reserved = i.QuantityReserved ?? 0 });
            if (productIds != null)
            {
                int[] ids = productIds.Distinct().ToArray();
                reservedQuery = reservedQuery.Where(i => ids.Contains(i.ProductId));
            }

            Dictionary<int, decimal> reservedByProduct = await reservedQuery
                .ToDictionaryAsync(x => x.ProductId, x => x.Reserved);

            // المتاح الصافي = غير سالب دائمًا (نفس معادلة النسخة الأحادية)
            var result = new Dictionary<int, decimal>();
            foreach (int productId in sellableByProduct.Keys.Union(reservedByProduct.Keys))
            {
                sellableByProduct.TryGetValue(productId, out decimal sellable);
                reservedByProduct.TryGetValue(productId, out decimal reserved);
                result[productId] = Math.Max(0m, sellable - reserved);
            }
            return result;
        }

        public async Task<List<DtoBatch>> GetProductBatchesAsync(int productId)
        {
            return await _dbContext.Batches
                .Where(b => b.ProductId == productId && b.BatchQuantity > 0)
                .OrderBy(b => b.ExpiryDate.HasValue ? b.ExpiryDate.Value : DateOnly.MaxValue)
                .ThenBy(b => b.CreatedAt)
                .Select(b => new DtoBatch
                {
                    BatchId = b.BatchId,
                    ProductId = b.ProductId,
                    BatchNumber = b.BatchNumber,
                    ExpiryDate = b.ExpiryDate,
                    BatchQuantity = b.BatchQuantity,
                    IsQuarantined = b.IsQuarantined,
                    CreatedAt = b.CreatedAt
                })
                .ToListAsync();
        }

        /// <summary>المرحلة 5: وحدات المنتج للاختيار في الواجهات —
        /// الوحدة الأساس أولًا (IsBase = 1) ثم الباقية بالاسم. المنتج غير الموجود = قائمة فارغة
        /// (الواجهة تُسقط عمود الوحدات إلى الأساس).
        /// المرحلة 6: includeInactive (لتحرير وحدات المنتج) يجلب المعطلة
        /// أيضًا.
        /// المرحلة 7 — القاعدة الموثَّقة: «الحقيقة المخزنة تبقى سعر الأساس
        /// على المنتج» وسعر الوحدة البديلة مشتق منها (الأساس × المعامل،
        /// مقرَّبًا لخانتين AwayFromZero). الاشتقاق في الوضعين معًا (عرض
        /// وتحرير): الشبكة تعرض ما تعتمده دورة البيع فعلًا —
        /// الإجمالي = (UnitPrice ?? BasePrice) × كمية الأساس — فلا يظهر
        /// سعر مخزَّن قديم تعترضه دورة البيع. القيم المخزنة PricePerUnit
        /// الإرثية تبقى في القاعدة بلا كتابة (لا فقد تاريخ) ولا تُقرأ.</summary>
        public async Task<List<DtoProductUnit>> GetProductUnitsAsync(int productId, bool includeInactive = false)
        {
            var product = await _dbContext.Products
                .AsNoTracking()
                .Where(p => p.ProductId == productId)
                .Select(p => new { p.BasePrice })
                .FirstOrDefaultAsync();

            if (product == null)
                return new List<DtoProductUnit>();

            var query = _dbContext.ProductUnits
                .AsNoTracking()
                .Where(u => u.ProductId == productId);

            if (!includeInactive)
                query = query.Where(u => u.IsActive);

            var units = await query
                .OrderByDescending(u => u.IsBase)
                .ThenBy(u => u.Name)
                .Select(u => new DtoProductUnit
                {
                    ProductUnitId = u.ProductUnitId,
                    Name = u.Name,
                    FactorToBase = u.FactorToBase,
                    IsBase = u.IsBase,
                    PricePerUnit = u.PricePerUnit,
                    IsActive = u.IsActive
                })
                .ToListAsync();

            // سعر وحدة الإدخال للعرض فقط — يُشتق من سعر الأساس المخزن على
            // المنتج في الوضعين معًا (لا استثناء وضع التحرير): الحقيقة المخزنة
            // هي سعر الأساس والواجهة تعرض ما تعتمده دورة البيع فعلًا
            foreach (var unit in units)
            {
                if (product.BasePrice > 0m && unit.FactorToBase > 0m)
                    unit.PricePerUnit = Math.Round(product.BasePrice * unit.FactorToBase, 2, MidpointRounding.AwayFromZero);
            }

            return units;
        }

        // ═══ المرحلة 6: إدارة وحدات المنتج (الأساس + البدائل) من محرر المنتج ═══
        // سياسة التاريخ (المرحلة 5): كل سطر فاتورة يحمل لقطته النصية
        // (UnitName/UnitFactorToBase/EnteredQuantity) تُقرأ ولا تُعاد كتابتها
        // أبدًا — إعادة تسمية وحدة آمنة لأن الصفوف القديمة تُبقي نصها القديم،
        // أما تغيير المعامل فيُرفض للوحدة المستخدمة لأنه يُغيّر معنى الكميات
        // المسجلة، والحذف يُرفض ما دامت فواتير تشير للوحدة (التعطيل هو دورة
        // الحياة الآمنة: ResolveUnitAsync يحجب المعطلة في المعاملات الجديدة).

        /// <summary>تحقق مشترك لحقول وحدة المنتج — يُعيد رسالة الرفض أو null.
        /// الاسم: غير فارغ بعد القص وبحد 20 حرفًا (عرض العمود NVARCHAR(20)).
        /// المعامل: أكبر من صفر وبخانات لا تتجاوز 6 (DECIMAL(18,6)) — خانات
        /// أكثر = دقة مفرطة تُرفض لا تُقرَّب. (المرحلة 7: بلا معامل سعر —
        /// سعر الوحدة مشتق من سعر الأساس ولا يُدخل ولا يُتحقق منه هنا.)</summary>
        private static string? ValidateUnitFields(string? name, decimal factorToBase)
        {
            if (string.IsNullOrWhiteSpace(name))
                return "اسم الوحدة مطلوب.";

            if (name.Trim().Length > 20)
                return "اسم الوحدة يجب ألا يتجاوز 20 حرفًا.";

            if (factorToBase <= 0m)
                return "معامل التحويل يجب أن يكون أكبر من صفر.";

            // دقة مفرطة: تقريب إلى 6 خانات يُغيّر القيمة ⇒ كان بها أكثر من 6
            if (Math.Round(factorToBase, 6) != factorToBase)
                return "معامل التحويل يتجاوز 6 منازل عشرية — دقة مفرطة غير مسموحة.";

            return null;
        }

        /// <summary>هل استُخدمت الوحدة في لقطة فاتورة؟ المرجع بالمفتاح
        /// (ProductUnitId) إن وُجد أو بمطابقة الاسم الحالي على سطور نفس
        /// المنتج — مسار المعاملات الحالي (المرحلة 5) يكتب اللقطة النصية
        /// ويترك المفتاح التيسيري NULL، فالمطابقة النصية هي الحقيقة العاملة.
        /// ملاحظة التصميم: إعادة التسمية تفصل الصفوف القديمة عن هذا الصف
        /// بالاسم، لكن معناها يبقى مجمّدًا في نصها القديم (سياسة اللقطة)
        /// فلا يُفسد التاريخ بذلك الفصل.</summary>
        private async Task<bool> IsProductUnitUsedAsync(int productUnitId, int productId, string name)
        {
            return await _dbContext.InvoiceItems
                .AsNoTracking()
                .AnyAsync(ii => ii.ProductUnitId == productUnitId
                             || (ii.ProductId == productId && ii.UnitName == name));
        }

        /// <summary>المرحلة 6: إضافة وحدة بديلة لمنتج — نشطة فورًا وغير أساس.
        /// الاسم فريد لكل منتج بمطابقة قيد الفردية في القاعدة (UQ_ProductUnits_Product_Name
        /// عبر تساوي EF الذي يُترجم لمقارنة العمود نفسها — يتضمن اسم صف الأساس).
        /// المرحلة 7: بلا معامل سعر — سعر الوحدة مشتق من سعر الأساس على المنتج
        /// (القاعدة الموثَّقة: الحقيقة المخزنة تبقى سعر الأساس) فلا يُدخل سعر
        /// تتجاهله دورة البيع؛ العمود PricePerUnit يبقى في القاعدة للتاريخ
        /// ولا تلمسه مسارات الإضافة/التعديل (قيمه الإرثية كما هي).</summary>
        public async Task<Result<int>> AddProductUnitAsync(int productId, string name,
            decimal factorToBase, int actorUserId = 0)
        {
            int actorRole = await GetUserRoleValueAsync(actorUserId);
            if (actorRole < 0 || !AppPermissions.Has(actorRole, AppPermissions.Products))
            {
                await clsAudit.LogRejectedAsync(_dbContext, actorUserId, "ProductOpDenied",
                    $"إضافة وحدة للمنتج #{productId} مرفوضة: تتطلب صلاحية شاشة المنتجات.");
                return Result<int>.Fail("إدارة وحدات المنتجات تتطلب صلاحية شاشة المنتجات.");
            }

            if (productId <= 0)
                return Result<int>.Fail("معرف المنتج غير صالح.");

            bool productExists = await _dbContext.Products.AnyAsync(p => p.ProductId == productId);
            if (!productExists)
                return Result<int>.Fail("المنتج غير موجود.");

            string? validationError = ValidateUnitFields(name, factorToBase);
            if (validationError != null)
                return Result<int>.Fail(validationError);

            string trimmed = name.Trim();

            bool duplicate = await _dbContext.ProductUnits
                .AnyAsync(u => u.ProductId == productId && u.Name == trimmed);
            if (duplicate)
                return Result<int>.Fail($"اسم الوحدة «{trimmed}» مستخدم لهذا المنتج — اختر اسمًا آخر.");

            var unit = new ProductUnit
            {
                ProductId = productId,
                Name = trimmed,
                FactorToBase = factorToBase,
                IsBase = false,
                // المرحلة 7: PricePerUnit لا يُكتب هنا — سعر الوحدة مشتق من
                // سعر الأساس على القراءة (العمود يبقى للتاريخ فقط)
                IsActive = true,
                CreatedAt = await _storeClock.GetUtcNowAsync(_dbContext)
            };

            _dbContext.ProductUnits.Add(unit);
            await _dbContext.SaveChangesAsync();
            return Result<int>.Ok(unit.ProductUnitId, "تمت إضافة الوحدة بنجاح.");
        }

        /// <summary>المرحلة 6: تعديل وحدة بديلة. إعادة التسمية مسموحة دائمًا —
        /// اللقطات النصية على الفواتير القديمة تُبقي نصها القديم فلا يتغير
        /// معناها (سياسة اللقطة). تغيير المعامل يُرفض للوحدة المستخدمة في أي
        /// فاتورة سابقة: الكميات المسجلة حُسبت بالمعامل القديم وتغييره يُعيد
        /// كتابة معنى التاريخ. الوحدة الأساس لا
        /// تُعدل من هنا (عاملها 1 بقيد CK_ProductUnits_BaseFactor وتُدار من
        /// حقل وحدة الأساس على المنتج).
        /// المرحلة 7: بلا معامل سعر — سعر الوحدة مشتق من سعر الأساس على القراءة؛
        /// القيمة المخزنة PricePerUnit إرثية لا تُمسّ هنا (لا تُصفَّر ولا تُعاد
        /// كتابة — إيقاف الإسناد كليًا يفصل مسار التعديل عن عمود التاريخ).</summary>
        public async Task<Result> UpdateProductUnitAsync(int productUnitId, string name,
            decimal factorToBase, int actorUserId = 0)
        {
            int actorRole = await GetUserRoleValueAsync(actorUserId);
            if (actorRole < 0 || !AppPermissions.Has(actorRole, AppPermissions.Products))
            {
                await clsAudit.LogRejectedAsync(_dbContext, actorUserId, "ProductOpDenied",
                    $"تعديل وحدة منتج #{productUnitId} مرفوض: يتطلب صلاحية شاشة المنتجات.");
                return Result.Fail("إدارة وحدات المنتجات تتطلب صلاحية شاشة المنتجات.");
            }

            var unit = await _dbContext.ProductUnits
                .FirstOrDefaultAsync(u => u.ProductUnitId == productUnitId);
            if (unit == null)
                return Result.Fail("وحدة المنتج غير موجودة.");

            if (unit.IsBase)
                return Result.Fail("الوحدة الأساس تُدار من حقل وحدة الأساس في شاشة المنتج.");

            string? validationError = ValidateUnitFields(name, factorToBase);
            if (validationError != null)
                return Result.Fail(validationError);

            string trimmed = name.Trim();

            bool duplicate = await _dbContext.ProductUnits
                .AnyAsync(u => u.ProductId == unit.ProductId
                            && u.ProductUnitId != unit.ProductUnitId
                            && u.Name == trimmed);
            if (duplicate)
                return Result.Fail($"اسم الوحدة «{trimmed}» مستخدم لوحدة أخرى لنفس المنتج.");

            // حماية التاريخ: المعامل ثابت للوحدة المستخدمة — المقارنة دقيقة
            // (المدخل مُتحقق منه بـ 6 خانات والمخزن DECIMAL(18,6))
            if (unit.FactorToBase != factorToBase)
            {
                bool used = await IsProductUnitUsedAsync(unit.ProductUnitId, unit.ProductId, unit.Name);
                if (used)
                {
                    await clsAudit.LogRejectedAsync(_dbContext, actorUserId, "ProductUnitFactorChangeDenied",
                        $"تغيير معامل الوحدة '{unit.Name}' (#{unit.ProductUnitId}) مرفوض: استُخدمت في فواتير سابقة.");
                    return Result.Fail(
                        $"لا يمكن تغيير معامل الوحدة «{unit.Name}» لأنها استُخدمت في فواتير سابقة — " +
                        "تغيير المعامل يُغيّر معنى الكميات المسجلة تاريخيًا. يمكنك إعادة تسميتها أو تعطيلها وإنشاء وحدة جديدة بالمعامل الصحيح.");
                }
            }

            unit.Name = trimmed;
            unit.FactorToBase = factorToBase;
            // المرحلة 7: PricePerUnit لا يُسند هنا — تعديل الوحدة لا يصفّر
            // ولا يعيد كتابة القيمة المخزنة الإرثية (التاريخ بلا مساس)

            await _dbContext.SaveChangesAsync();
            return Result.Ok("تم تحديث الوحدة بنجاح.");
        }

        /// <summary>المرحلة 6: تعطيل وحدة بديلة — دورة الحياة الآمنة: تعمل للوحدات
        /// المستخدمة وغير المستخدمة، والفواتير القديمة تُبقي لقطتها النصية،
        /// وResolveUnitAsync يحجب المعطلة في المعاملات الجديدة. الوحدة الأساس
        /// لا تُعطَّل (هي المرآة القانونية لـ Product.Unit).</summary>
        public async Task<Result> DeactivateProductUnitAsync(int productUnitId, int actorUserId)
        {
            int actorRole = await GetUserRoleValueAsync(actorUserId);
            if (actorRole < 0 || !AppPermissions.Has(actorRole, AppPermissions.Products))
            {
                await clsAudit.LogRejectedAsync(_dbContext, actorUserId, "ProductOpDenied",
                    $"تعطيل وحدة منتج #{productUnitId} مرفوض: يتطلب صلاحية شاشة المنتجات.");
                return Result.Fail("إدارة وحدات المنتجات تتطلب صلاحية شاشة المنتجات.");
            }

            var unit = await _dbContext.ProductUnits
                .FirstOrDefaultAsync(u => u.ProductUnitId == productUnitId);
            if (unit == null)
                return Result.Fail("وحدة المنتج غير موجودة.");

            if (unit.IsBase)
                return Result.Fail("لا يمكن تعطيل الوحدة الأساس — هي المرآة القانونية لوحدة المنتج.");

            unit.IsActive = false;

            clsAudit.Log(_dbContext, actorUserId, "DeactivateProductUnit",
                $"تعطيل وحدة المنتج '{unit.Name}' (#{unit.ProductUnitId}) للمنتج رقم {unit.ProductId}");
            await _dbContext.SaveChangesAsync();
            return Result.Ok("تم تعطيل الوحدة بنجاح — لن تُقبل في المعاملات الجديدة، والفواتير القديمة تحفظ لقطتها.");
        }

        /// <summary>المرحلة 6: حذف صارم لوحدة بديلة لا تشير إليها أي فاتورة
        /// (بالمفتاح أو بمطابقة الاسم). ما استُخدم في فواتير يُرفض حذفه —
        /// التعطيل هو المسار الآمن لأنه يُبقي الصف مرجعًا ساكنًا للتاريخ.</summary>
        public async Task<Result> DeleteProductUnitAsync(int productUnitId, int actorUserId)
        {
            int actorRole = await GetUserRoleValueAsync(actorUserId);
            if (actorRole < 0 || !AppPermissions.Has(actorRole, AppPermissions.Products))
            {
                await clsAudit.LogRejectedAsync(_dbContext, actorUserId, "ProductOpDenied",
                    $"حذف وحدة منتج #{productUnitId} مرفوض: يتطلب صلاحية شاشة المنتجات.");
                return Result.Fail("إدارة وحدات المنتجات تتطلب صلاحية شاشة المنتجات.");
            }

            var unit = await _dbContext.ProductUnits
                .FirstOrDefaultAsync(u => u.ProductUnitId == productUnitId);
            if (unit == null)
                return Result.Fail("وحدة المنتج غير موجودة.");

            if (unit.IsBase)
                return Result.Fail("لا يمكن حذف الوحدة الأساس — كل منتج يحتاج وحدة أساس واحدة.");

            bool used = await IsProductUnitUsedAsync(unit.ProductUnitId, unit.ProductId, unit.Name);
            if (used)
            {
                await clsAudit.LogRejectedAsync(_dbContext, actorUserId, "ProductUnitDeleteDenied",
                    $"حذف الوحدة '{unit.Name}' (#{unit.ProductUnitId}) مرفوض: فواتير سابقة تشير إليها.");
                return Result.Fail(
                    $"لا يمكن حذف الوحدة «{unit.Name}» لأن فواتير سابقة تشير إليها — عطّلها بدلًا من الحذف.");
            }

            _dbContext.ProductUnits.Remove(unit);

            clsAudit.Log(_dbContext, actorUserId, "DeleteProductUnit",
                $"حذف وحدة المنتج '{unit.Name}' (#{unit.ProductUnitId}) من المنتج رقم {unit.ProductId}");
            await _dbContext.SaveChangesAsync();
            return Result.Ok("تم حذف الوحدة بنجاح.");
        }

        public async Task<Result<int>> AddNewProductAsync(DtoProduct dtoProduct, int actorUserId = 0)
        {
            int actorRole = await GetUserRoleValueAsync(actorUserId);
            if (actorRole < 0 || !AppPermissions.Has(actorRole, AppPermissions.Products))
            {
                await clsAudit.LogRejectedAsync(_dbContext, actorUserId, "ProductOpDenied",
                    "إضافة منتج مرفوضة: تتطلب صلاحية شاشة المنتجات.");
                return Result<int>.Fail("إضافة المنتجات تتطلب صلاحية شاشة المنتجات.");
            }

            if (string.IsNullOrWhiteSpace(dtoProduct.Name))
                return Result<int>.Fail("اسم المنتج مطلوب.");

            if (string.IsNullOrWhiteSpace(dtoProduct.Type) || !ValidTypes.Contains(dtoProduct.Type.ToLower()))
                return Result<int>.Fail("نوع المنتج غير صالح. الأنواع المسموحة: stock, service, manufactured.");

            if (dtoProduct.BasePrice < 0)
                return Result<int>.Fail("سعر البيع يجب أن يكون صفراً أو أكثر.");

            if (dtoProduct.CostPrice < 0)
                return Result<int>.Fail("سعر التكلفة يجب أن يكون صفراً أو أكثر.");

            // المرحلة 6: منع تكوين وحدة أساس فارغ للمنتجات المخزنية — صف الأساس
            // (ProductUnits) يحمل اسمًا NOT NULL وكل حساب المخزون يُشتق منه؛
            // منتج مخزني بلا وحدة = تكوين غير صالح يُرفض عند الحد. الأنواع
            // الأخرى (service/manufactured) تبقى حرة النص كما كانت.
            if (dtoProduct.Type.ToLower() == "stock" && string.IsNullOrWhiteSpace(dtoProduct.Unit))
                return Result<int>.Fail("وحدة الأساس مطلوبة للمنتجات المخزنية.");

            // المرحلة 7: التكرار يُفحص على ProductBarcodes (نشط أو معطَّل على أي
            // منتج) بالنص المطبَّع — العمود الإرثي Products.Barcode مجرد مرآة
            // للصف النشط الأدنى فلم يعد مرجع التفرّد.
            string? newBarcode = NormalizeBarcode(dtoProduct.Barcode);
            if (newBarcode != null)
            {
                if (newBarcode.Length > 50)
                    return Result<int>.Fail("الباركود أطول من الحد المسموح (50).");

                // المرحلة 5: بوابة المحارف — نفس قاعدة إضافة باركود (الحفظ يحرس
                // ما يُطبع ويُمسح؛ المسار الحلّي متسامح عمدًا لرموز موجودة)
                if (!clsBarcodeCharset.IsValidPrintableAscii(newBarcode))
                    return Result<int>.Fail("الباركود يحتوي محارف غير مدعومة — " + clsBarcodeCharset.RequirementDescription);

                bool barcodeExists = await _dbContext.ProductBarcodes
                    .AnyAsync(b => b.Barcode == newBarcode);
                if (barcodeExists)
                    return Result<int>.Fail("الباركود مستخدم لمنتج آخر.");
            }

            using var transaction = await _dbContext.Database.BeginTransactionAsync();
            try
            {
                // القفل على القيمة ثم إعادة الفحص الموثوقة داخل المعاملة: الفحص
                // المسبق أعلاه خارجها استشاري فقط (سباق بينه وبين الإدراج).
                if (newBarcode != null)
                {
                    int valueLock = await AcquireBarcodeValueLockAsync(newBarcode);
                    if (valueLock < 0)
                    {
                        await SafeRollbackAsync(transaction);
                        return Result<int>.Fail("ازدحام في العمليات على الباركود نفسه — أعد المحاولة بعد لحظات.");
                    }

                    bool occupied = await _dbContext.ProductBarcodes
                        .AsNoTracking()
                        .AnyAsync(b => b.Barcode == newBarcode);
                    if (occupied)
                    {
                        await SafeRollbackAsync(transaction);
                        return Result<int>.Fail("الباركود مستخدم لمنتج آخر.");
                    }
                }

                // لقطة SQL واحدة للعملية (Task 2): المنتج والمخزون الابتدائي لحظة واحدة
                DateTime nowUtc = await _storeClock.GetUtcNowAsync(_dbContext);

                var product = new Product
                {
                    Name = clsValidation.ValidateString(dtoProduct.Name, "Name", 100),
                    Barcode = string.IsNullOrWhiteSpace(dtoProduct.Barcode) ? null : dtoProduct.Barcode.Trim(),
                    Unit = string.IsNullOrWhiteSpace(dtoProduct.Unit) ? null : dtoProduct.Unit,
                    Type = dtoProduct.Type.ToLower(),
                    BasePrice = dtoProduct.BasePrice,
                    CostPrice = dtoProduct.CostPrice,
                    ReorderLevel = dtoProduct.ReorderLevel,
                    IsActive = true,
                    CreatedAt = nowUtc
                };

                _dbContext.Products.Add(product);
                await _dbContext.SaveChangesAsync();

                if (product.Type == "stock")
                {
                    _dbContext.Inventories.Add(new Inventory
                    {
                        ProductId = product.ProductId,
                        QuantityAvailable = 0,
                        QuantityReserved = 0,
                        UpdatedAt = nowUtc
                    });
                    await _dbContext.SaveChangesAsync();
                }

                // المرحلة 3 (تكوين فقط): صف الأساس الوحيد — المرآة القانونية لـ
                // Product.Unit (عامل 1). وحدة فارغة تأخذ الافتراضي مثل الترحيل.
                var baseUnit = new ProductUnit
                {
                    ProductId = product.ProductId,
                    Name = string.IsNullOrWhiteSpace(product.Unit) ? "وحدة" : product.Unit,
                    FactorToBase = 1m,
                    IsBase = true,
                    IsActive = true,
                    CreatedAt = nowUtc
                };
                _dbContext.ProductUnits.Add(baseUnit);
                await _dbContext.SaveChangesAsync();

                // المرحلة 7: الباركود المُدخل عند الإنشاء يصير صف ProductBarcodes
                // مرتبطًا بصف الأساس (الوحدة التي يحلّ إليه المسح) — والتعيين
                // أعلاه على product.Barcode هو كتابة المرآة نفسها: الصف الجديد
                // هو الوحيد النشط للمنتج فالمرآة = رمزه حتميًا.
                if (newBarcode != null)
                {
                    _dbContext.ProductBarcodes.Add(new ProductBarcode
                    {
                        ProductId = product.ProductId,
                        ProductUnitId = baseUnit.ProductUnitId,
                        Barcode = newBarcode,
                        IsActive = true,
                        CreatedAt = nowUtc
                    });
                    await _dbContext.SaveChangesAsync();
                }

                await transaction.CommitAsync();
                return Result<int>.Ok(product.ProductId, "تمت إضافة المنتج بنجاح.");
            }
            catch (DbUpdateException ex) when (IsBarcodeUniqueViolation(ex))
            {
                // سباق باركود: إدراج متزامن لنفس الرمز (من طرفية أخرى) بين الفحص
                // المسبق والالتزام — الفهرس الفريد المُرشَّح هو السلطة النهائية
                // فنحوّل انتهاكه للرسالة الودّية نفسها بدل استثناء خام
                await transaction.RollbackAsync();
                return Result<int>.Fail("الباركود مستخدم لمنتج آخر.");
            }
            catch
            {
                await transaction.RollbackAsync();
                return Result<int>.Fail("فشلت عملية إضافة المنتج.");
            }
        }

        /// <summary>تغييرات فرع الباركود المعلقة في المتتبع (صف أُعيد تنشيطه
        /// وحالته الأصلية، وصف أُضيف) — يسترجعها المتدعي بدقة عند أي فشل لاحق
        /// بدل مسح متتبع السياق كله فيُفقد عمل غيره المعلق.</summary>
        private sealed class BarcodeUpdateState
        {
            public ProductBarcode? ReactivatedRow { get; set; }
            public bool ReactivatedRowWasActive { get; set; }
            public ProductBarcode? AddedRow { get; set; }
        }

        /// <summary>فرع الباركود في UpdateProductAsync: يُنادى داخل معاملة تحمل
        /// قفل القيمة حصرًا، فيفحص الإشغال التاريخي الموثوق ثم يجهّز الصف
        /// (إدراج جديد أو إعادة تنشيط) والمرآة في المتتبع؛ الحفظة الأخيرة في
        /// المتدٍّع تلتزم الكل ذريًّا. يعيد رسالة الرفض أو null عند النجاح.
        /// أي صف آخر للقيمة يمنع (سلوك الفرع القائم: صف على منتج آخر يمنع ولو
        /// كان معطَّلًا) — والصف المعطَّل للمنتج نفسه يُعاد تنشيطه بوحدته المحفوظة.
        /// كل تعديل في المتتبع يُسجَّل في state كي يُسترجع عند فشل لاحق.</summary>
        private async Task<string?> ApplyBarcodeUpdateAsync(Product product, string updateBarcode, BarcodeUpdateState state)
        {
            var sameCodeRow = await _dbContext.ProductBarcodes
                .FirstOrDefaultAsync(b => b.ProductId == product.ProductId
                                       && b.Barcode == updateBarcode);

            var occupancy = await GetBarcodeOccupancyAsync(updateBarcode);
            if (occupancy.Any(b => b.ProductBarcodeId != sameCodeRow?.ProductBarcodeId))
                return "الباركود مستخدم لمنتج آخر.";

            if (sameCodeRow == null)
            {
                // لا صف بهذا الرمز للمنتج: يُربط بوحدة الأساس الحالية —
                // لا وحدات تُختلق (غياب صف الأساس خلل تكوين يُرفض)
                var baseRow = await _dbContext.ProductUnits
                    .FirstOrDefaultAsync(u => u.ProductId == product.ProductId && u.IsBase);
                if (baseRow == null)
                    return "وحدة الأساس مطلوبة للمنتجات المخزنية.";

                var addedRow = new ProductBarcode
                {
                    ProductId = product.ProductId,
                    ProductUnitId = baseRow.ProductUnitId,
                    Barcode = updateBarcode,
                    IsActive = true,
                    CreatedAt = await _storeClock.GetUtcNowAsync(_dbContext)
                };
                _dbContext.ProductBarcodes.Add(addedRow);
                state.AddedRow = addedRow;
            }
            else
            {
                // نشط: لا عمل (الرمز نفسه) — معطَّل: يُعاد تنشيطه بوحدته المحفوظة
                state.ReactivatedRow = sameCodeRow;
                state.ReactivatedRowWasActive = sameCodeRow.IsActive;
                sameCodeRow.IsActive = true;
            }

            // المرآة: أدنى صف نشط (ترتيب الإنشاء) معتبرًا تغييرات هذا التحديث
            // المعلقة في المتتبع — إعادة التنشيط لم تصل القاعدة بعد فالاستعلام
            // وحده يخطئها، والصف المُضاف أعلى الهويات فلا يكون مصدر المرآة
            // إلا إن خلا المنتج من أي صف نشط.
            var activeRows = await _dbContext.ProductBarcodes
                .Where(b => b.ProductId == product.ProductId && b.IsActive)
                .OrderBy(b => b.ProductBarcodeId)
                .Select(b => new { b.ProductBarcodeId, b.Barcode })
                .ToListAsync();
            int bestId = int.MaxValue;
            string? mirror = null;
            if (activeRows.Count > 0)
            {
                bestId = activeRows[0].ProductBarcodeId; // مرتبة تصاعديًا — الأول هو الأدنى
                mirror = activeRows[0].Barcode;
            }
            if (sameCodeRow != null && sameCodeRow.IsActive && sameCodeRow.ProductBarcodeId < bestId)
            {
                bestId = sameCodeRow.ProductBarcodeId;
                mirror = sameCodeRow.Barcode;
            }
            if (mirror == null)
                mirror = updateBarcode; // الصف المُضاف هو الوحيد النشط للمنتج
            product.Barcode = mirror;
            return null;
        }

        public async Task<Result> UpdateProductAsync(DtoProduct dtoProduct, int actorUserId = 0)
        {
            int actorRole = await GetUserRoleValueAsync(actorUserId);
            if (actorRole < 0 || !AppPermissions.Has(actorRole, AppPermissions.Products))
            {
                await clsAudit.LogRejectedAsync(_dbContext, actorUserId, "ProductOpDenied",
                    $"تعديل منتج #{dtoProduct.ProductId} مرفوض: يتطلب صلاحية شاشة المنتجات.");
                return Result.Fail("تعديل المنتجات يتطلب صلاحية شاشة المنتجات.");
            }

            if (dtoProduct.ProductId <= 0)
                return Result.Fail("معرف المنتج غير صالح.");

            var product = await _dbContext.Products.FindAsync(dtoProduct.ProductId);
            if (product == null)
                return Result.Fail("المنتج غير موجود.");

            // المرحلة 6: منع تكوين وحدة أساس فارغ للمنتجات المخزنية عند التعديل —
            // إرسال وحدة فارغة لمنتج مخزني بلا وحدة أصلًا يُرفض. منتج له وحدة
            // يُبقي وحدته عند إرسال نص فارغ (السلوك القائم: الوحدة لا تُمسح).
            string effectiveType = !string.IsNullOrWhiteSpace(dtoProduct.Type)
                ? dtoProduct.Type.ToLower() : product.Type;
            if (effectiveType == "stock"
                && string.IsNullOrWhiteSpace(dtoProduct.Unit)
                && string.IsNullOrWhiteSpace(product.Unit))
                return Result.Fail("وحدة الأساس مطلوبة للمنتجات المخزنية.");

            // الاسم يُتحقق منه الآن ويُطبَّق مع بقية الحقول قبل الحفظة الأخيرة فقط:
            // لا كيان متتبَّع يتغيّر قبل اجتياز بوابات الرفض (طول/محارف الباركود،
            // النوع، المخزون) فلا تترك مسارات الفشل تعديلًا معلقًا يُحفظ لاحقًا.
            string? newName = null;
            if (!string.IsNullOrWhiteSpace(dtoProduct.Name))
                newName = clsValidation.ValidateString(dtoProduct.Name, "Name", 100);

            // المرحلة 7: فرع الباركود على الجدول الجديد (التفصيل داخل المعاملة
            // تحت قفل القيمة أدناه): النص المطبَّع يُقارن بصفوف ProductBarcodes:
            // نشط = لا عمل على الجدول (المرآة تُكتب وقد تساوي الحالية)، معطَّل =
            // يُعاد تنشيطه كما هو (وحدته المحفوظة لا تُنكَّر بصمت)، غير موجود =
            // صف جديد مرتبط بوحدة الأساس الحالية. الفحص الموثوق والتنشيط والإدراج
            // وحساب المرآة كلها تحت قفل القيمة في المعاملة نفسها التي تحفظها،
            // والفهرس الفريد في القاعدة يبقى السلطة النهائية ضد السباق.
            string? updateBarcode = NormalizeBarcode(dtoProduct.Barcode);
            if (updateBarcode != null)
            {
                if (updateBarcode.Length > 50)
                    return Result.Fail("الباركود أطول من الحد المسموح (50).");

                // المرحلة 5: بوابة المحارف — نفس قاعدة الإضافة (الحفظ يحرس
                // ما يُطبع ويُمسح؛ المسار الحلّي متسامح عمدًا لرموز موجودة)
                if (!clsBarcodeCharset.IsValidPrintableAscii(updateBarcode))
                    return Result.Fail("الباركود يحتوي محارف غير مدعومة — " + clsBarcodeCharset.RequirementDescription);
            }

            // ── F4: التحقق من النوع/المخزون قبل فتح المعاملة والقفل ──
            // (ValidTypes انتهاك النوع + تغيير النوع مع بيانات مخزون يُرفضان
            //  قبل BeginTransactionAsync/sp_getapplock؛ وأي عودة بعد الفتح
            //  تُتراجع عن renameTransaction أولًا في finally.)
            string? newType = null;
            bool typeChanged = false;
            if (!string.IsNullOrWhiteSpace(dtoProduct.Type))
            {
                if (!ValidTypes.Contains(dtoProduct.Type.ToLower()))
                    return Result.Fail("نوع المنتج غير صالح.");

                newType = dtoProduct.Type.ToLower();
                typeChanged = newType != product.Type;
                if (typeChanged)
                {
                    bool hasStockData = await _dbContext.Inventories.AnyAsync(i => i.ProductId == product.ProductId);
                    bool hasBatches = await _dbContext.Batches.AnyAsync(b => b.ProductId == product.ProductId);
                    if (hasStockData || hasBatches)
                        return Result.Fail("لا يمكن تغيير نوع المنتج لأنه مرتبط ببيانات مخزون.");
                }
            }

            // التزامن (إكملة المرحلة 6): معاملة التسمية تُفتح لفرع تغيير الوحدة حصرًا
            // وتُلزم حتى الحفظ الأخير — فبقية التحديثات (السعر/التكلفة/الاسم) تبقى
            // بمعاملة واحدة كما كانت ولا جزئية تُرتكب.
            // F4: renameTransaction دائمًا مُتراجَعًا عنها + مُغلقة على كل مسار
            // غير ملتزم (await using/try-finally + SafeRollbackAsync)؛ الملتزم فقط
            // يتخطى التراجع. التغييرات غير المحفوظة (product.Unit/baseUnit.Name
            // والاسم والمرآة وصف الباركود) مُسترجَعة عند التراجع بلا مسح المتتبع.
            IDbContextTransaction? renameTransaction = null;
            bool renameCommitted = false;
            bool succeeded = false;
            // لقطات الاسترجاع: كل ما قد تعدّله هذه العملية في المتتبع قبل الحفظة
            // الأخيرة (اسم/مرآة/نوع/أسعار/وحدة/صف باركود) يُسترجع عند أي فشل
            // بدل مسح المتتبع كله فيُفقد تغيير مشروع آخر معلق.
            string originalName = product.Name;
            string? originalProductBarcode = product.Barcode;
            string originalType = product.Type;
            decimal originalBasePrice = product.BasePrice;
            decimal originalCostPrice = product.CostPrice;
            decimal? originalReorderLevel = product.ReorderLevel;
            string? originalUnit = product.Unit;
            string? originalBaseUnitName = null;
            ProductUnit? renameBaseUnit = null;
            var barcodeState = new BarcodeUpdateState();
            bool unitRenameNeeded = !string.IsNullOrWhiteSpace(dtoProduct.Unit)
                && product.Unit != dtoProduct.Unit.Trim();
            try
            {
                // المعاملة الواحدة تحمل قفل القيمة (فرع الباركود) وقفل وحدة
                // الأساس (فرع التسمية) وتُلزم حتى الحفظ الأخير: Serializable عند
                // التسمية (سلوكها القائم) وReadCommitted لفرع الباركود وحده
                // (قفله التطبيقي هو الحارس). ترتيب الأقفال: القيمة ثم وحدة
                // الأساس (الباركود كان قبل التسمية) فلا دورة مع المولّد
                // (الشهر ثم القيمة).
                if (updateBarcode != null || unitRenameNeeded)
                {
                    renameTransaction = await _dbContext.Database.BeginTransactionAsync(
                        unitRenameNeeded ? System.Data.IsolationLevel.Serializable
                                         : System.Data.IsolationLevel.ReadCommitted);
                }

                if (updateBarcode != null)
                {
                    int valueLock = await AcquireBarcodeValueLockAsync(updateBarcode);
                    if (valueLock < 0)
                    {
                        await SafeRollbackAsync(renameTransaction);
                        return Result.Fail("ازدحام في العمليات على الباركود نفسه — أعد المحاولة بعد لحظات.");
                    }

                    string? barcodeError = await ApplyBarcodeUpdateAsync(product, updateBarcode, barcodeState);
                    if (barcodeError != null)
                    {
                        await SafeRollbackAsync(renameTransaction);
                        return Result.Fail(barcodeError);
                    }
                }

                if (!string.IsNullOrWhiteSpace(dtoProduct.Unit))
                {
                    string newUnitName = dtoProduct.Unit.Trim();
                    bool nameChanged = product.Unit != newUnitName;

                    if (nameChanged)
                    {
                        // الالتزام الذري لفحص-التسمية: Serializable + قفل تطبيقي لكل منتج (sp_getapplock Exclusive بمالك المعاملة، نمط clsPayrollService) — نطاقات Serializable وحدها لا تُغلق «لا صفوف» فيدرج كاتب حركات صفًا بوحدة الأساس القديمة بين الفحص والالتزام، والقفل المسمّى المشترك على جهة الكاتب (نمط clsProductBaseUnitLock) يمنع ذلك دون تجميع منتجات غير مرتبطة.
                        // (المعاملة مفتوحة أعلاه بـSerializable لهذا الفرع.)
                        string? lockError = await clsProductBaseUnitLock.AcquireExclusiveAsync(_dbContext, product.ProductId);
                        if (lockError != null)
                        {
                            await SafeRollbackAsync(renameTransaction);
                            return Result.Fail(lockError);
                        }

                        // حماية التاريخ (تكملة المرحلة 6): إعادة تسمية وحدة الأساس بعد
                        // وجود فواتير/مخزون لهذا المنتج تُعيد كتابة معنى الكميات المخزنة
                        // وعرضها (InvoiceItems بوحدة الأساس لا تحمل لقطة — DisplayUnitName
                        // يُشتق من Product.Unit الحالي) فيُرفض التغيير. منتج بلا تاريخ
                        // وبلا مخزون يبقى حرّ التسمية (المرآة تُدار هنا حصرًا).
                        // فحص التاريخ كله داخل المعاملة بعد القفل (check-then-act تحت القفل نفسه).
                        bool hasHistoryOrStock =
                            await _dbContext.InvoiceItems.AnyAsync(ii => ii.ProductId == product.ProductId)
                            || await _dbContext.Batches.AnyAsync(b => b.ProductId == product.ProductId)
                            || await _dbContext.StockMovements.AnyAsync(sm => sm.ProductId == product.ProductId)
                            || await _dbContext.StockCounts.AnyAsync(sc => sc.ProductId == product.ProductId)
                            || await _dbContext.StockReservations.AnyAsync(sr => sr.ProductId == product.ProductId)
                            || await _dbContext.Inventories.AnyAsync(i => i.ProductId == product.ProductId
                                && ((i.QuantityAvailable ?? 0m) != 0m || (i.QuantityReserved ?? 0m) != 0m));
                        if (hasHistoryOrStock)
                        {
                            await SafeRollbackAsync(renameTransaction);
                            return Result.Fail(
                                $"لا يمكن تغيير وحدة الأساس من «{product.Unit}» إلى «{newUnitName}» — " +
                                "هذا المنتج له فواتير أو مخزون مسجَّل بوحدة الأساس، وإعادة التسمية تُغيّر معنى " +
                                "الكميات المخزنة وعرضها التاريخي. يمكنك إضافة وحدة بديلة بالاسم الجديد أو إنشاء منتج جديد.");
                        }

                        // المرحلة 3 (تكوين فقط): صف الأساس مرآة لـ Unit — إعادة تسمية الصف
                        // القائم فقط، لا إنشاء بديل (التكوين تُدار عند الإضافة/الترحيل).
                        renameBaseUnit = await _dbContext.ProductUnits
                            .FirstOrDefaultAsync(u => u.ProductId == product.ProductId && u.IsBase);
                        originalBaseUnitName = renameBaseUnit?.Name;
                        if (renameBaseUnit != null && renameBaseUnit.Name != newUnitName)
                        {
                            // تفرّد (المنتج، الاسم) شامل الصفوف غير النشطة — تعارض الاسم
                            // مع وحدة بديلة (حتى المعطلة) يُرفض برسالة ودّية لا استثناء
                            bool nameTaken = await _dbContext.ProductUnits
                                .AnyAsync(u => u.ProductId == product.ProductId
                                            && u.ProductUnitId != renameBaseUnit.ProductUnitId
                                            && u.Name == newUnitName);
                            if (nameTaken)
                            {
                                await SafeRollbackAsync(renameTransaction);
                                return Result.Fail($"لا يمكن تسمية وحدة الأساس «{newUnitName}» — الاسم مستخدم بوحدة أخرى لهذا المنتج.");
                            }

                            renameBaseUnit.Name = newUnitName;
                        }

                        product.Unit = newUnitName;
                    }
                }

                if (typeChanged && newType != null)
                    product.Type = newType;

                if (dtoProduct.BasePrice > 0)
                    product.BasePrice = dtoProduct.BasePrice;

                if (dtoProduct.CostPrice > 0)
                    product.CostPrice = dtoProduct.CostPrice;

                if (dtoProduct.ReorderLevel.HasValue)
                    product.ReorderLevel = dtoProduct.ReorderLevel.Value;

                // الاسم آخرًا مع بقية الحقول: كل بوابات الرفض اجتُيزت ولا معاملة
                // تُرتكب جزئيًا (الفشل هنا يسترجع اللقطات في finally).
                if (newName != null)
                    product.Name = newName;

                await _dbContext.SaveChangesAsync();

                // ربط التسمية: الحفظ أعلاه يشمل الوحدة والمرآة وبقية الحقول معًا
                // — الالتزام هنا يجعل فحص-التسمية-والحفظ ذرية تحت القفل.
                // F4: الملتزم الناجح وحده يتخطى التراجع؛ لا Rollback بعد CommitAsync.
                if (renameTransaction != null)
                {
                    await renameTransaction.CommitAsync();
                    renameCommitted = true;
                }

                succeeded = true;
                return Result.Ok("تم تحديث المنتج بنجاح.");
            }
            catch (DbUpdateException ex) when (IsBarcodeUniqueViolation(ex))
            {
                // سباق باركود: إدراج متزامن لنفس الرمز (من طرفية أخرى) بين الفحص
                // المسبق والالتزام — الفهرس الفريد المُرشَّح هو السلطة النهائية (F2).
                // بلا هذا القنط يستثمر الاستثناء الخام من معالج الواجهة (async
                // void) فيسقط التطبيق؛ نتراجع عن المعاملة المفتوحة (إن كانت
                // معاملة التسمية قائمة) ونُرجع رسالة التكرار الودّية نفسها.
                // الاسترجاع الدقيق في finally (لا مسح للمتتبع كله).
                await SafeRollbackAsync(renameTransaction);
                return Result.Fail("الباركود مستخدم لمنتج آخر.");
            }
            finally
            {
                // Finding 2 + F4: كل مسار غير ملتزم يُسترجع فيه ما عدّلته هذه
                // العملية فقط (اسم/مرآة/نوع/أسعار/وحدة/صف باركود) بدل مسح
                // المتتبع كله: لا يُحفظ مرفوض لاحقًا، ولا يُفقد تغيير مشروع آخر
                // معلق في السياق نفسه.
                if (!succeeded)
                {
                    product.Name = originalName;
                    product.Barcode = originalProductBarcode;
                    product.Type = originalType;
                    product.BasePrice = originalBasePrice;
                    product.CostPrice = originalCostPrice;
                    product.ReorderLevel = originalReorderLevel;
                    product.Unit = originalUnit;
                    if (renameBaseUnit != null)
                        renameBaseUnit.Name = originalBaseUnitName;
                    if (barcodeState.ReactivatedRow != null)
                        barcodeState.ReactivatedRow.IsActive = barcodeState.ReactivatedRowWasActive;
                    if (barcodeState.AddedRow != null)
                        _dbContext.Entry(barcodeState.AddedRow).State = EntityState.Detached;
                }

                // لا Rollback بعد Commit ناجح
                if (renameTransaction != null)
                {
                    if (!renameCommitted)
                        await SafeRollbackAsync(renameTransaction);
                    await renameTransaction.DisposeAsync();
                }
            }
        }

        /// <summary>
        /// تعطيل منتج. المنتجات المخزنية التي تحمل مخزونًا فعليًا (دفعات أو مخزون
        /// متاح) لا يمكن تعطيلها لأن التعطيل يُخفيها من كل شاشات المخزون والفواتير
        /// فتبقى الكميات عالقة بلا مسار استخراج. الكميات المحجوزة (لأقساط معلقة)
        /// تمنع التعطيل أيضًا. المنتجات غير المخزنية ليس لها مخزون فيُسمح بالتعطيل.
        /// </summary>
        public async Task<Result> DeactivateProductAsync(int productId, int actorUserId)
        {
            var actor = await _dbContext.Users.Include(u => u.Role).FirstOrDefaultAsync(u => u.UserId == actorUserId);
            if (actor == null || !AppPermissions.Has(actor.Role.RoleValue, AppPermissions.Products))
            {
                await clsAudit.LogRejectedAsync(_dbContext, actorUserId, "ProductOpDenied",
                    $"تعطيل منتج #{productId} مرفوض: يتطلب صلاحية شاشة المنتجات.");
                return Result.Fail("تعطيل المنتجات يتطلب صلاحية شاشة المنتجات.");
            }

            var product = await _dbContext.Products.FindAsync(productId);
            if (product == null)
                return Result.Fail("المنتج غير موجود.");

            // الكميات المحجوزة (فسخ فاتورة معلقة): تمنع التعطيل
            var inventory = await _dbContext.Inventories.FindAsync(productId);
            if (inventory != null && (inventory.QuantityReserved ?? 0m) > 0m)
                return Result.Fail("لا يمكن تعطيل المنتج لوجود كميات محجوزة.");

            // المنتجات المخزنية: المخزون الفعلي (دفعات) يجب أن يكون صفرًا —
            // التعطيل يخفي المنتج من منتقيات الفواتير فيصعب تحرير المخزون يدويًا.
            if (product.Type == "stock")
            {
                if (inventory != null && (inventory.QuantityAvailable ?? 0m) > 0m)
                    return Result.Fail($"لا يمكن تعطيل المنتج — عليه مخزون متاح ({inventory.QuantityAvailable} وحدة). أفرغ المخزون أولًا.");

                bool hasBatchStock = await _dbContext.Batches.AnyAsync(b => b.ProductId == productId && b.BatchQuantity > 0);
                if (hasBatchStock)
                    return Result.Fail("لا يمكن تعطيل المنتج — عليه دفعات بكمية. أفرغ الدفعات أولًا.");
            }

            product.IsActive = false;

            clsAudit.Log(_dbContext, actorUserId, "DeactivateProduct", $"تعطيل المنتج '{product.Name}' (رقم {productId})");
            await _dbContext.SaveChangesAsync();
            return Result.Ok("تم تعطيل المنتج بنجاح.");
        }

        /// <summary>إعادة تفعيل منتج — يتطلب صلاحية شاشة المنتجات.</summary>
        public async Task<Result> ActivateProductAsync(int productId, int actorUserId)
        {
            var actor = await _dbContext.Users.Include(u => u.Role).FirstOrDefaultAsync(u => u.UserId == actorUserId);
            if (actor == null || !AppPermissions.Has(actor.Role.RoleValue, AppPermissions.Products))
            {
                await clsAudit.LogRejectedAsync(_dbContext, actorUserId, "ProductOpDenied",
                    $"إعادة تفعيل منتج #{productId} مرفوضة: تتطلب صلاحية شاشة المنتجات.");
                return Result.Fail("إعادة تفعيل المنتجات تتطلب صلاحية شاشة المنتجات.");
            }

            var product = await _dbContext.Products.FindAsync(productId);
            if (product == null)
                return Result.Fail("المنتج غير موجود.");

            product.IsActive = true;
            await _dbContext.SaveChangesAsync();
            return Result.Ok("تم تفعيل المنتج بنجاح.");
        }
    }
}
