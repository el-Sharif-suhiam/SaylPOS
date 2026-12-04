/* ============================================================
   Upgrade_25 - سياسة التوليد الداخلي للباركودات: 4→8 أرقام
   ------------------------------------------------------------
   لماذا: المولّد القديم (S + تاريخ المتجر + 5 أرقام عشوائية) يولّد
   رموزًا بطول 12 خانة دائمًا — يدخلها الكاشير يدويًا عند فشل الماسح
   وكل خانة زائدة تأخير وخطأ. السياسة الجديدة: أقصر طبقة رقمية امتلاؤها
   دون 60% (4 خانات = 10,000 رمزًا → 5 → 6 → 7 → 8 = 100,000,000)،
   والصعود أحادي الاتجاه لا رجوع فيه، والنفاد على 8 خانات خطأ صريح
   لا رمز 9 خانات صامت.

   ضمانات المحرك:
   - IsGenerated BIT: علم الحجز الدائم — صف الرمز المولَّد لا يُحذف
     (تطبيقًا: DeleteProductBarcodeAsync يرفض) ولا يُعاد رمزه حتى لو
     عُطِّل الباركود أو منتجه؛ فمساحة الأكواد الداخلية تنكمش أحاديًا.
   - UQ_ProductBarcodes_Barcode_Generated: فهرس فريد مُرشَّح
     (WHERE IsGenerated = 1) بلا شرط IsActive — الرمز الداخلي المعطَّل
     أيضًا محجوز: لا صفان مولَّدان برمز واحد مطلقًا حتى مع تعطيل الأحدهما
     (المحرك سلطة التفرّد النهائية خلف قفل التخصيص التطبيقي).
   - IX_ProductBarcodes_Barcode: فهرس بحث عادي — فحص «هل الرمز محجوز؟»
     في حلقة التخصيص seek لا scan (لا مسح جدول كامل لكل رمز مولَّد).

   Backfill الإرث: القاعدة الدقيقة ^S\d{11}$ (12 خانة تبدأ بـ S) —
   هذا وحده نمط المولّد القديم؛ رموز المصانع (EAN-8/EAN-13 أرقام
   خالصة) لا تُمَسّ إطلاقًا ولا يُصنَّف أي رمز آخر داخليًا بالخطأ.

   Idempotent - حوارا sys.columns/sys.indexes على مستوى الكائن:
   إعادة التشغيل بلا ضرر (العمود مرة واحدة، الفهارس مرة واحدة،
   والbackfill بشرط IsGenerated = 0 فيحدّث الإرثية فقط).
   ============================================================ */

SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

-- ═══ العمود: علم الحجز الدائم (افتراضي 0 = رمز بشري المُدخل) ═══
IF OBJECT_ID(N'dbo.ProductBarcodes', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.columns
                   WHERE object_id = OBJECT_ID(N'dbo.ProductBarcodes')
                     AND name = N'IsGenerated')
    ALTER TABLE dbo.ProductBarcodes
        ADD IsGenerated BIT NOT NULL
            CONSTRAINT DF_ProductBarcodes_IsGenerated DEFAULT (0);
GO

-- ═══ Preflight: رمزان إرثيان متطابقان على منتجين (واحد منهما معطَّل) ═══
-- المولّد القديم كان يمنع تكرار الرمز النشط فقط (فهرس مُرشَّح WHERE
-- IsActive = 1) — فيمكن نظريًا صفان بنفس رمز S على منتجين أحدهما معطَّل.
-- الفهرس الفريد الجديد (WHERE IsGenerated = 1 بلا شرط الحالة) كان سيفشل
-- بـ«مفتاح مكرر» بعد موسمة الصفين — الكشف قبل أي تغيير برسالة تسمّي
-- القيم المتصادمة ومعرفاتها (لا إصلاح صامت ولا اختيار صف).
IF OBJECT_ID(N'dbo.ProductBarcodes', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes
                   WHERE name = N'UQ_ProductBarcodes_Barcode_Generated'
                     AND object_id = OBJECT_ID(N'dbo.ProductBarcodes'))
BEGIN
    DECLARE @dupConflicts nvarchar(max) = N'';
    SELECT @dupConflicts = @dupConflicts
        + CASE WHEN @dupConflicts = N'' THEN N'' ELSE N'; ' END
        + N'''' + b.Barcode + N''': #' + CAST(b.ProductBarcodeId AS nvarchar(20))
    FROM dbo.ProductBarcodes b
    WHERE b.IsGenerated = 0
      AND LEN(b.Barcode) = 12
      AND b.Barcode LIKE N'S[0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9]'
      AND EXISTS (
          SELECT 1 FROM dbo.ProductBarcodes b2
          WHERE b2.Barcode = b.Barcode
            AND b2.ProductBarcodeId <> b.ProductBarcodeId
            AND b2.ProductBarcodeId > b.ProductBarcodeId -- كل زوج مرة واحدة
            AND (b2.IsGenerated = 1
                 OR (LEN(b2.Barcode) = 12
                     AND b2.Barcode LIKE N'S[0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9]')));
    IF @dupConflicts <> N''
    BEGIN
        DECLARE @dupMsg nvarchar(2048) =
            N'Upgrade_25: صفان إرثيان بنفس رمز S الداخلي (واحد منهما معطَّل على الأرجح) — الفهرس الفريد الجديد للرموز الداخلية كان سيفشل بمفتاح مكرر. حسم الصف الصحيح قرار يدوي (لا اختيار صامت): ' + @dupConflicts;
        THROW 51025, @dupMsg, 1;
    END;
END;
GO

-- ═══ Backfill الإرث: نمط المولّد القديم حصرًا (S + 11 رقمًا = 12 خانة) ═══
-- (الشرط IsGenerated = 0 يجعل إعادة التشغيل noop على الموسومة سلفًا)
IF OBJECT_ID(N'dbo.ProductBarcodes', N'U') IS NOT NULL
    UPDATE dbo.ProductBarcodes
    SET IsGenerated = 1
    WHERE IsGenerated = 0
      AND LEN(Barcode) = 12
      AND Barcode LIKE N'S[0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9]';
GO

-- ═══ فهرس التفرّد المُرشَّح: الرمز الداخلي واحد بلا شرط IsActive ═══
-- (المعطَّل محجوز أيضًا — الحجز دائم، والمحرك سلطة التفرّد النهائية)
IF OBJECT_ID(N'dbo.ProductBarcodes', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes
                   WHERE name = N'UQ_ProductBarcodes_Barcode_Generated'
                     AND object_id = OBJECT_ID(N'dbo.ProductBarcodes'))
    CREATE UNIQUE INDEX UQ_ProductBarcodes_Barcode_Generated
        ON dbo.ProductBarcodes(Barcode)
        WHERE IsGenerated = 1;
GO

-- ═══ فهرس البحث: فحص «هل الرمز مشغول؟» seek لا scan ═══
IF OBJECT_ID(N'dbo.ProductBarcodes', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes
                   WHERE name = N'IX_ProductBarcodes_Barcode'
                     AND object_id = OBJECT_ID(N'dbo.ProductBarcodes'))
    CREATE INDEX IX_ProductBarcodes_Barcode
        ON dbo.ProductBarcodes(Barcode);
GO
