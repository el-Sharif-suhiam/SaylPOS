/* ============================================================
   Upgrade_23 - باركودات متعددة لكل منتج: جدول ProductBarcodes
   ------------------------------------------------------------
   لماذا: المنتج الواحد قد يحمل أكثر من باركود (رمز المصنع، رمز
   وحدة الكرتون، رمز المورّد المحلي)، وكل رمز يجب أن يحلّ إلى وحدة
   مختلفة: مسح كرتون = بيع 12 حبة أساس. العمود الإرثي
   Products.Barcode يحمل رمزًا واحدًا فقط ولا يعرف الوحدة —
   فجدول ProductBarcodes يخزّن كل رمز مرتبطًا بصف ProductUnits
   (الوحدة التي يحلّ إليها المسح)، وصفوف الباركود الإرثية تُربط
   بصف الأساس (IsBase = 1) كي يبقى السلوك الحالي محفوظًا حرفيًا.

   النص يحفظ الأصفار البادئة (NVARCHAR لا INT): باركود يبدأ بصفر
   رمز فعلًا لا رقم، وتحويله لعدد يهدمه.

   حواجز المحرك (لا فحص تطبيقي):
   - UQ_ProductBarcodes_Product_Barcode: نفس الرمز لا يتكرر على
     المنتج الواحد (فريد مركّب — الرمز نفسه مسموح لمنتجَين مختلفَين
     إن كان أحد الصفين IsActive = 0).
   - UQ_ProductBarcodes_Barcode_Active: فهرس فريد مُرشَّح
     (WHERE IsActive = 1) — الرمز النشط لا يظهر على منتجَين اثنين
     مطلقًا؛ صفوف IsActive = 0 معفاة (تاريخ مُعطَّل لا يعترض إعادة
     استخدام الرمز). نمط UQ_ProductUnits_Base.
   - CK_Barcode/CK_BarcodeTrim: الرمز ليس فراغًا ومقصوص الأطراف
     (إدخال ملوّث بالمسافات يُرفض عند الباب لا يُنقَّح بصمت).

   Products.Barcode وفهرساه يبقيان كما هما (مرآة كتابة-عبر للرمز
   النشط صاحب أدنى ProductBarcodeId — نفس نمط Product.Unit
   المرآة لصف الأساس). لا DDL هدّام إطلاقًا.

   الترتيب: الترحيل يُنفَّذ بعد إنشاء الجدول والفهرس الفريد المُرشَّح
   في السكربت نفسه — الفهرس يجب أن يكون قائمًا كي لا يُدخِل الترحيل
   قيمة إرثية مكرّرة مرتين.

   ⚠ Preflight قبل أي DDL (لا حالة مقطوعة أبدًا): الترحيل يقصّ أطراف
   القيم LTRIM(RTRIM) فقيمتان إرثيتان مختلفتان بالمسافات فقط قد
   تتطابقا بعد التطبيع — والمرة الثانية تنتهك UQ_ProductBarcodes_Barcode_Active
   بعد قيام الجدول والفهارس = نصف مخطط بلا تراجع. العلاج: كشف الاصطدام
   قبل أي إنشاء (قيمتا منتجَين تتطابقان بعد التطبيع، أو قيمة مُرشَّحة
   تطابق رمزًا نشطًا قائمًا على منتج آخر) — يُجهض THROW رسالته تسمّي
   القيم والمعرفات المتصادمة (لا إسقاط ولا اختيار صامت لصف واحد)،
   ثم الجدول والفهارس والترحيل كلها داخل معاملة صريحة واحدة: أي فشل
   يتراجع كليًا (لا جدول ولا فهرس ولا صفوف جزئية)، وإعادة التشغيل
   تعيد المحاولة من الصفر بعد إصلاح البيانات.

   Idempotent - إعادة تشغيله بلا ضرر (حوارا OBJECT_ID/sys.indexes
   على مستوى الكائن — لكل فهرس حارس مستقل خارج كتلة الجدول فالفهرس
   المفقود يُرمَّم حتى لو كان الجدول قائمًا — وNOT EXISTS على مستوى
   صفوف الترحيل). Preflight الاصطدام لا يُنفَّذ إلا على صفوف مرشَّحة
   للترحيل فعلًا — القاعدة المُرحَّلة كاملةً تمرّ بلا فحص ولا إجهاض.
   الترحيل يقصّ أطراف القيمة الإرثية LTRIM(RTRIM) —
   التطبيع الموثَّق نفسه لـNormalizeBarcode في الخدمة: القيم الملوثة
   بالمسافات تشفى ذاتيًا والباركود الفراغي لا صف له، بدل إجهاض كل
   إقلاع بانتهاك الفهرس أو قيود CHECK.
   شغّله: sqlcmd -d <قاعدتك> -i Upgrade_23_ProductBarcodes.sql

   ⚠ توأم تعريفي: هذا السكربت والتعريف داخل الشيفرة
   clsProductService.EnsureProductBarcodesSchemaSql نسختان من
   الترقية نفسها (السكربت للمُثبِّت/DBA، والشيفرة لمسار الإقلاع
   EnsureProductBarcodesSchemaAsync) — أي تعديل في أحدهما يجب أن
   يُطبَّق على الآخر حرفيًا: الأعمدة السبعة نفسها، القيود والفهارس
   الثلاثة بذات الأسماء، وترحيل Products.Barcode نفسه بذات الحارس.
   ============================================================ */

SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

-- ═══ Preflight قبل أي DDL: اصطدام التطبيع يُكشف قبل إنشاء أي كائن ═══
-- فرعان لا مرجع للجدول قبل وجوده (حل الأسماء المؤجَّل يجعل استعلامًا
-- يشير إلى جدول مفقود يفشل 208 عند تنفيذه — الفحص بلا جدول يكفي
-- اصطدام مرشَّح-بمرشَّح): 
-- (أ) الجدول مفقود: المرشَّحون = كل منتج بباركود إرثي صالح — اصطدام
--     إن اشترك منتجان بقيمة مُقصوصة واحدة.
-- (ب) الجدول قائم: المرشَّحون بحارس NOT EXISTS (المُرحَّل يستثنى) —
--     اصطدام إن اشترك مرشَّحان بقيمة واحدة أو طابق مرشَّح رمزًا نشطًا
--     قائمًا على منتج آخر.
-- كلاهما بشرط وجود ProductUnits (مرشَّح بلا صف أساس لا يُرحَّل أصلًا —
-- ترتيب الإقلاع يكمل صفوف الأساس قبل هذه الترقية)؛ وغياب الوحدات
-- يُترك لفشل إنشاء الجدول بـFK الموجَّه (رسالة المحرك نفسها).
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
GO

-- ═══ الجدول والفهارس والترحيل داخل معاملة صريحة واحدة: أي فشل يتراجع كليًا ═══
-- (لا جدول ولا فهرس ولا صفوف جزئية — إعادة التشغيل بعد إصلاح البيانات
-- تجد قاعدة نظيفة وتعيد الانتقال من الصفر).
BEGIN TRY
BEGIN TRANSACTION;

IF OBJECT_ID(N'dbo.ProductBarcodes', N'U') IS NULL
BEGIN
CREATE TABLE dbo.ProductBarcodes
(
    ProductBarcodeId INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ProductBarcodes PRIMARY KEY,
    ProductId INT NOT NULL,
    ProductUnitId INT NOT NULL,              -- الوحدة التي يحلّ إليها الباركود؛ التراثي = صف الأساس
    Barcode NVARCHAR(50) NOT NULL,           -- نص يحفظ الأصفار البادئة
    IsActive BIT NOT NULL CONSTRAINT DF_ProductBarcodes_IsActive DEFAULT (1),
    CreatedAt DATETIME2 CONSTRAINT DF_ProductBarcodes_CreatedAt DEFAULT (SYSUTCDATETIME()),

    CONSTRAINT FK_ProductBarcodes_Product FOREIGN KEY (ProductId) REFERENCES Products(ProductId),
    CONSTRAINT FK_ProductBarcodes_ProductUnit FOREIGN KEY (ProductUnitId) REFERENCES ProductUnits(ProductUnitId),
    CONSTRAINT CK_ProductBarcodes_Barcode CHECK (Barcode <> N''),
    CONSTRAINT CK_ProductBarcodes_BarcodeTrim CHECK (Barcode = LTRIM(RTRIM(Barcode))),
    CONSTRAINT UQ_ProductBarcodes_Product_Barcode UNIQUE (ProductId, Barcode)
);
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UQ_ProductBarcodes_Barcode_Active'
               AND object_id = OBJECT_ID(N'dbo.ProductBarcodes'))
    CREATE UNIQUE INDEX UQ_ProductBarcodes_Barcode_Active ON dbo.ProductBarcodes(Barcode) WHERE IsActive = 1;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ProductBarcodes_Product'
               AND object_id = OBJECT_ID(N'dbo.ProductBarcodes'))
    CREATE INDEX IX_ProductBarcodes_Product ON dbo.ProductBarcodes(ProductId);
-- Legacy migration: copy Products.Barcode to the product's base unit row.
-- Edge-trim LTRIM(RTRIM) is the documented normalization (same rule as the
-- service's NormalizeBarcode) — whitespace-polluted legacy values self-heal
-- into a clean row instead of tripping the filtered unique index / CHECK
-- constraints and aborting every boot; whitespace-only barcodes (e.g. N' ')
-- get no row.
-- Idempotent (row-level NOT EXISTS against the same trimmed value that was
-- inserted); NULL barcodes get no row; products missing a base row are
-- skipped defensively (unreachable via boot ordering because Upgrade_20
-- backfills a base row for every product).
-- Products.Barcode and its two indexes stay (legal write-through mirror of
-- the active barcode with the lowest ProductBarcodeId — same pattern as
-- Product.Unit mirroring the ProductUnits base row). No destructive DDL.
INSERT INTO dbo.ProductBarcodes (ProductId, ProductUnitId, Barcode, IsActive)
SELECT p.ProductId, base.ProductUnitId, LTRIM(RTRIM(p.Barcode)) AS Barcode, 1
FROM dbo.Products p
JOIN dbo.ProductUnits base ON base.ProductId = p.ProductId AND base.IsBase = 1
WHERE p.Barcode IS NOT NULL
  AND LTRIM(RTRIM(p.Barcode)) <> N''
  AND NOT EXISTS (SELECT 1 FROM dbo.ProductBarcodes b
                  WHERE b.ProductId = p.ProductId AND b.Barcode = LTRIM(RTRIM(p.Barcode)));

COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW; -- الخطأ الأصلي (ترحيل أو قيد) يُرمى كما هو — لا ابتلاع ولا حالة مقطوعة
END CATCH;
GO
