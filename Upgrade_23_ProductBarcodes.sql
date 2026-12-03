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

   Idempotent - إعادة تشغيله بلا ضرر (حوارا OBJECT_ID/sys.indexes
   على مستوى الكائن — لكل فهرس حارس مستقل خارج كتلة الجدول فالفهرس
   المفقود يُرمَّم حتى لو كان الجدول قائمًا — وNOT EXISTS على مستوى
   صفوف الترحيل). الترحيل يقصّ أطراف القيمة الإرثية LTRIM(RTRIM) —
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
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UQ_ProductBarcodes_Barcode_Active'
               AND object_id = OBJECT_ID(N'dbo.ProductBarcodes'))
    CREATE UNIQUE INDEX UQ_ProductBarcodes_Barcode_Active ON dbo.ProductBarcodes(Barcode) WHERE IsActive = 1;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ProductBarcodes_Product'
               AND object_id = OBJECT_ID(N'dbo.ProductBarcodes'))
    CREATE INDEX IX_ProductBarcodes_Product ON dbo.ProductBarcodes(ProductId);
GO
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
GO
