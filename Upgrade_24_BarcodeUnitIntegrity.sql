/* ============================================================
   Upgrade_24 - سلامة ربط الباركود بوحدة منتجِه: مفتاح مركّب
   ------------------------------------------------------------
   لماذا: ProductBarcodes كان مرتبطًا بمفتاحَين أجنحيَين مستقلَّين —
   FK_ProductBarcodes_Product (ProductId→Products) و
   FK_ProductBarcodes_ProductUnit (ProductUnitId→ProductUnits) —
   فلا شيء في المحرك يمنع صف باركود على المنتج (أ) يشير إلى وحدة
   منتج (ب): مسح الرمز كان سيحلّ إلى وحدة منتج آخر (سعر وعامل
   ومخزون غريب). العلاج بنيوي على مستوى المحرك:
   1) مفتاح مرشّح مركّب UQ_ProductUnits_Product_UnitId
      (ProductId, ProductUnitId) على ProductUnits — المفتاح
      PK_ProductUnits يغطي ProductUnitId وحده، وهذا يضيف المرشّح
      المركّب الذي تُقيد عليه سلامة (منتج، وحدة منتجِه).
   2) استبدال المفتاح الأجنحي الأحادي بمركّب
      FK_ProductBarcodes_Product_Unit (ProductId, ProductUnitId)
      → ProductUnits(ProductId, ProductUnitId) — المحرك يرفض
      (خطأ 547) أي صف باركود يشير إلى وحدة ليست من وحدات منتجِه.
   NO ACTION (لا CASCADE إطلاقًا): تاريخ الباركودات محاسبي —
   لا حذف تسلسلي عبر الوحدات أبدًا (نمط FK_ProductBarcodes_Product).

   Preflight قبل أي قيد: أي صف ProductBarcodes زوجُه
   (ProductId, ProductUnitId) بلا مقابل في ProductUnits كان سيمنع
   المفتاح المركّب — الصفوف كتبها التطبيق فقط فالانحراف مستحيل
   عمليًا، لكن إن وُجد يُجهض السكربت برسالة تسمّي المعرفات المخالفة
   (لا إصلاح صامت ولا هدم).

   Idempotent - إعادة تشغيله بلا ضرر: كل جملة بحارس مستوى كائن
   (sys.key_constraints / sys.foreign_keys)، ودفعة واحدة بلا GO —
   DDL داخل معاملة صريحة: أي فشل يتراجع كليًا (لا نصف مخطط).
   شغّله: sqlcmd -d <قاعدتك> -i Upgrade_24_BarcodeUnitIntegrity.sql

   ⚠ توأم تعريفي: هذا السكربت والتعريف داخل الشيفرة
   clsProductService.EnsureProductBarcodesSchemaSql نسختان من
   الترقية نفسها (السكربت للمُثبِّت/DBA، والشيفرة لمسار الإقلاع)
   — أي تعديل في أحدهما يجب أن يُطبَّق على الآخر حرفيًا:
   UQ_ProductUnits_Product_UnitId وFK_ProductBarcodes_Product_Unit
   بذاتي الاسم والتعريف في المسارين.
   ============================================================ */

SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

-- ═══ دفعة واحدة بمعاملة صريحة: preflight ثم DDL — أي فشل يتراجع كليًا ═══
BEGIN TRY
BEGIN TRANSACTION;

-- Preflight: صفوف باركود زوجُها (منتج، وحدة) بلا مقابل في ProductUnits
-- تمنع المفتاح المركّب — تُكتشف قبل أي قيد ويُجهض برسالة تسمّي المعرفات
-- (لا إصلاح صامت: التاريخ المحاسبي لا يُلمَس إلا بقرار بشري واعٍ).
IF OBJECT_ID(N'dbo.ProductBarcodes', N'U') IS NOT NULL
   AND OBJECT_ID(N'dbo.ProductUnits', N'U') IS NOT NULL
BEGIN
    IF EXISTS (
        SELECT 1
        FROM dbo.ProductBarcodes pb
        WHERE NOT EXISTS (
            SELECT 1 FROM dbo.ProductUnits pu
            WHERE pu.ProductId = pb.ProductId
              AND pu.ProductUnitId = pb.ProductUnitId))
    BEGIN
        DECLARE @orphans nvarchar(max) = N'';
        SELECT @orphans = @orphans
            + CASE WHEN @orphans = N'' THEN N'' ELSE N'; ' END
            + N'ProductBarcodeId=' + CAST(pb.ProductBarcodeId AS nvarchar(20))
            + N' ProductId=' + CAST(pb.ProductId AS nvarchar(20))
            + N' ProductUnitId=' + CAST(pb.ProductUnitId AS nvarchar(20))
        FROM dbo.ProductBarcodes pb
        WHERE NOT EXISTS (
            SELECT 1 FROM dbo.ProductUnits pu
            WHERE pu.ProductId = pb.ProductId
              AND pu.ProductUnitId = pb.ProductUnitId);

        DECLARE @msg24 nvarchar(2048) =
            N'Upgrade_24: صفوف باركود تشير إلى وحدات ليست من وحدات منتجِها — المفتاح المركّب سيمنعها. أصلح الصفوف يدويًا (لا إصلاح صامت): '
            + ISNULL(@orphans, N'?');
        THROW 51024, @msg24, 1;
    END;
END;

-- 1) المرشّح المركّب على ProductUnits: (ProductId, ProductUnitId) —
--    PK يغطي ProductUnitId وحده وهذا يضيف زوج (منتج، وحدة) مرشّحًا.
IF NOT EXISTS (SELECT 1 FROM sys.key_constraints
               WHERE name = N'UQ_ProductUnits_Product_UnitId'
                 AND parent_object_id = OBJECT_ID(N'dbo.ProductUnits'))
    ALTER TABLE dbo.ProductUnits
        ADD CONSTRAINT UQ_ProductUnits_Product_UnitId UNIQUE (ProductId, ProductUnitId);

-- 2) استبدال المفتاح الأجنحي الأحادي بمركّب — كل خطوة بحارسها المستقل
--    (إعادة التشغيل لا تسقط ولا تعيد قيدًا قائمًا).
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

COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW; -- الخطأ الأصلي (preflight أو قيد) يُرمى كما هو — لا ابتلاع
END CATCH;
