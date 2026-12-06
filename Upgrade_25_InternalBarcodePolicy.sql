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

   Backfill الإرث: المولّد القديم كان S + yyMMdd + 5 أرقام (تاريخ
   المتجر المحلي الصالح دائمًا). التصنيف الآن صارم لا شكلي: 12 خانة،
   S كبيرة، و11 رقمًا ASCII فقط تحت Latin1_General_BIN2 (لا s صغيرة
   ولا أرقام علوية)، وتاريخ yyMMdd صالح (TRY_CONVERT 112 على
   '20' + الخانات 2..7) — فالتاريخ المستحيل ليس من المولّد القديم.
   رموز المصانع (EAN-8/EAN-13 أرقام خالصة) لا تُمَسّ إطلاقًا،
   والشبيهات الخارجية (s صغيرة/تاريخ مستحيل) لا تُصنَّف داخليًا بالخطأ.

   Preflight التكرار: يفحص مجموعة «سيصير مولَّدًا» كاملة (الموسومة
   IsGenerated = 1 + غير الموسومة المطابقة للمعيار الصارم) بمقارنة
   ترتيب العمود نفسه الذي يستخدمه الفهرس الفريد المُرشَّح (غير حساس
   لحالة الأحرف غالبًا) — فيُجهض بصوت عالٍ بدل فشل 2601 نصف طريق،
   ولا يُجهض على شبيه خارجي غير موسوم لن يدخل الفهرس أصلًا.

   حدّ معروف: السكربت دفعات منفصلة (GO) لا معاملة واحدة حولها كلها؛
   إجهاض الـpreflight يترك عمود IsGenerated مضافًا فقط (لا صف وُسم)،
   وإعادة التشغيل بعد حسم التكرار آمنة (كل خطوة بحارسها). التوأم
   التشغيلي في clsProductService يعمل داخل معاملة واحدة فيتراجع كليًا.

   Idempotent - حوارا sys.columns/sys.indexes على مستوى الكائن:
   إعادة التشغيل بلا ضرر (العمود مرة واحدة، والفهرس مرة واحدة،
   والbackfill داخل حارس الفهرس نفسه فلا يعيد تصنيف شيء بعده).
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

-- ═══ كتلة واحدة محروسة بغياب الفهرس: preflight ← backfill ← إنشاء الفهرس ═══
-- (نفس بنية التوأم التشغيلي في clsProductService)
-- المولّد القديم كان يمنع تكرار الرمز النشط فقط (فهرس مُرشَّح WHERE
-- IsActive = 1) — فيمكن نظريًا صفان بنفس رمز S على منتجين أحدهما معطَّل.
-- الفهرس الفريد الجديد (WHERE IsGenerated = 1 بلا شرط الحالة) يقارن بترتيب
-- العمود (غير حساس لحالة الأحرف في التركيب القياسي) لا ثنائيًا: صفان
-- «مختلفان ثنائيًا لكن متساويان في الترتيب» (S/s مثلًا) كانا يُفشلان
-- CREATE UNIQUE INDEX بـ2601 نصف طريق. الكشف قبل أي تغيير برسالة تسمّي
-- القيم المتصادمة ومعرفاتها (لا إصلاح صامت ولا اختيار صف).
-- مجموعة الفحص = الموسومة IsGenerated = 1 (ستدخل الفهرس حتمًا) + غير
-- الموسومة المطابقة للمعيار الصارم (ستُوسم في الـbackfill أدناه):
--   12 خانة، S كبيرة، 11 رقمًا ASCII فقط تحت BIN2، وتاريخ yyMMdd صالح.
-- المقارنة بين الصفوف تبقى بترتيب العمود (نفس ترتيب الفهرس) فتُلتقط كل
-- التصادمات الفعلية، بينما لا يُجهَض الترقية على شبيه خارجي غير موسوم
-- (s صغيرة/تاريخ مستحيل/بادئة أخرى) لأنه لن يدخل الفهرس أصلًا.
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
           OR (b.IsGenerated = 0
               AND LEN(b.Barcode) = 12
               AND b.Barcode COLLATE Latin1_General_BIN2 LIKE N'S[0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9]'
               AND TRY_CONVERT(date, N'20' + SUBSTRING(b.Barcode, 2, 6), 112) IS NOT NULL)
    )
    SELECT @dupConflicts = @dupConflicts
        + CASE WHEN @dupConflicts = N'' THEN N'' ELSE N'; ' END
        + N'''' + g.Barcode + N''': #' + CAST(g.ProductBarcodeId AS nvarchar(20))
        + N' = #' + CAST(g2.ProductBarcodeId AS nvarchar(20))
    FROM GeneratedSet g
    JOIN GeneratedSet g2
        ON g2.Barcode = g.Barcode -- ترتيب العمود = ترتيب الفهرس الفريد
       AND g2.ProductBarcodeId > g.ProductBarcodeId; -- كل زوج مرة واحدة
    IF @dupConflicts <> N''
    BEGIN
        DECLARE @dupMsg nvarchar(2048) =
            N'Upgrade_25: صفان داخل مجموعة الرموز المولَّدة (موسومة أو مرشَّحة للوسم) بنفس الرمز — الفهرس الفريد الجديد يقارن بترتيب القاعدة غير الحساس لحالة الأحرف وكان سيفشل بمفتاح مكرر. حسم الصف الصحيح قرار يدوي (لا اختيار صامت): ' + @dupConflicts;
        THROW 51025, @dupMsg, 1;
    END;

    -- ═══ Backfill الإرث: نمط المولّد القديم حصرًا ═══
    -- S كبيرة + 11 رقمًا ASCII (BIN2) + تاريخ yyMMdd صالح = 12 خانة.
    -- (الشرط IsGenerated = 0 يجعل إعادة التشغيل noop على الموسومة سلفًا)
    -- داخل حارس الفهرس نفسه (نمط التوأم التشغيلي): بعد قيام الفهرس لا
    -- يُعاد تصنيف أي صف جديد ولو حمل قيمة مولَّدة سلفًا غير موسومة — وإلا
    -- لانتهك الـUPDATE الفهرس الفريد بـ2601. التصنيف المخزَّن سلطة بعد الترقية.
    UPDATE dbo.ProductBarcodes
    SET IsGenerated = 1
    WHERE IsGenerated = 0
      AND LEN(Barcode) = 12
      AND Barcode COLLATE Latin1_General_BIN2 LIKE N'S[0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9]'
      AND TRY_CONVERT(date, N'20' + SUBSTRING(Barcode, 2, 6), 112) IS NOT NULL;

    -- ═══ فهرس التفرّد المُرشَّح: الرمز الداخلي واحد بلا شرط IsActive ═══
    -- (المعطَّل محجوز أيضًا — الحجز دائم، والمحرك سلطة التفرّد النهائية)
    CREATE UNIQUE INDEX UQ_ProductBarcodes_Barcode_Generated
        ON dbo.ProductBarcodes(Barcode)
        WHERE IsGenerated = 1;
END;
GO

-- ═══ فهرس البحث: فحص «هل الرمز مشغول؟» seek لا scan ═══
IF OBJECT_ID(N'dbo.ProductBarcodes', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes
                   WHERE name = N'IX_ProductBarcodes_Barcode'
                     AND object_id = OBJECT_ID(N'dbo.ProductBarcodes'))
    CREATE INDEX IX_ProductBarcodes_Barcode
        ON dbo.ProductBarcodes(Barcode);
GO
