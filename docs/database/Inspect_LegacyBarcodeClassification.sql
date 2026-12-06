/* ============================================================
   Inspect_LegacyBarcodeClassification.sql
   فحص تدقيقي للقراءة فقط (SELECT فقط — لا UPDATE/INSERT/DELETE
   ولا DDL) لتصنيف صفوف dbo.ProductBarcodes القديمة قبل/بعد Upgrade_25.
   لا يُشحن في المثبّت ولا يُشغَّل تلقائيًا — أداة تحقيق يدوية.

   المولّد القديم (تاريخيًا): S + yyMMdd + 5 أرقام = 12 خانة،
   بتاريخ المتجر المحلي الصالح دائمًا.
   المعيار الصارم الحالي (Upgrade_25 preflight/backfill):
     12 خانة + S كبيرة + 11 رقمًا ASCII فقط (تحت Latin1_General_BIN2)
     + تاريخ yyMMdd صالح ('20' + الخانات 2..7 بصيغة 112).

   التصنيف لكل صف:
     KEEP            = IsGenerated = 1 (موسوم مسبقًا) — التصنيف المخزَّن
                       سلطة، ولا يُمسّ ولا يُعاد تصنيفه.
     AMBIGUOUS       = غير موسوم، الشكل الصارم يطابق، والتاريخ صالح:
                       مرشَّح إرثي قوي لكن الشكل وحده لا يُثبت المصدر
                       (رمز خارجي قد يصادف الشكل) → قرار بشري.
     IMPOSSIBLE-DATE = غير موسوم، الشكل يطابق لكن yyMMdd مستحيل:
                       المولّد القديم لم يكتب تاريخًا مستحيلًا → الأرجح خارجي.
     LIKELY-EXTERNAL = لا يطابق الشكل الصارم (s صغيرة، أرقام علوية،
                       طول مختلف، بادئة أخرى...) → لا يُصنَّف داخليًا.

   عمودا StrictAsciiShape / ValidYyMmDdDate هما نفس فحصَي SQL في
   Upgrade_25 (والفحص النقي المقابل في clsInternalBarcodePolicy.IsLegacyInternalCode).
   SameValueRows يكشف التكرار الذي قد يُفشل الفهرس الفريد (مقارنة العمود
   غير حساسة لحالة الأحرف) — والصفوف المتساوية بترتيب القاعدة لا ثنائيًا
   هي التي تُجهض Upgrade_25 بـ51025 أو تُفشل إعادة التشغيل بـ2601.
   ============================================================ */

SET NOCOUNT ON;

IF OBJECT_ID(N'dbo.ProductBarcodes', N'U') IS NULL
BEGIN
    RAISERROR(N'Inspect_LegacyBarcodeClassification: dbo.ProductBarcodes غير موجودة على هذه القاعدة (طبّق Upgrade_23 أولًا).', 16, 1);
END;
ELSE
BEGIN
    ;WITH Classified AS (
        SELECT
            b.ProductBarcodeId,
            b.Barcode,
            LEN(b.Barcode) AS BarcodeLength,
            b.IsGenerated,
            b.IsActive,
            b.CreatedAt,
            b.ProductId,
            b.ProductUnitId,
            s.StrictAsciiShape,
            d.ParsedLegacyDate
        FROM dbo.ProductBarcodes b
        CROSS APPLY (
            SELECT CAST(CASE WHEN LEN(b.Barcode) = 12
                    AND b.Barcode COLLATE Latin1_General_BIN2 LIKE N'S[0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9]'
                 THEN 1 ELSE 0 END AS bit) AS StrictAsciiShape
        ) s
        CROSS APPLY (
            SELECT CASE WHEN s.StrictAsciiShape = 1
                        THEN TRY_CONVERT(date, N'20' + SUBSTRING(b.Barcode, 2, 6), 112)
                   END AS ParsedLegacyDate
        ) d
    )
    SELECT
        c.ProductBarcodeId,
        c.Barcode,
        c.BarcodeLength,
        c.IsGenerated,
        c.IsActive,
        c.CreatedAt,
        c.ProductId,
        p.Name AS ProductName,
        p.IsActive AS ProductIsActive,
        c.ProductUnitId,
        pu.Name AS UnitName,
        pu.IsBase AS UnitIsBase,
        c.StrictAsciiShape,
        CASE WHEN c.ParsedLegacyDate IS NULL THEN 0 ELSE 1 END AS ValidYyMmDdDate,
        c.ParsedLegacyDate,
        (SELECT COUNT(*) FROM dbo.ProductBarcodes x
          WHERE x.Barcode = c.Barcode) AS SameValueRows,
        (SELECT COUNT(*) FROM dbo.ProductBarcodes o
          WHERE o.ProductId = c.ProductId
            AND o.ProductBarcodeId <> c.ProductBarcodeId) AS OtherBarcodesOnProduct,
        CASE
            WHEN c.IsGenerated = 1 THEN N'KEEP'
            WHEN c.StrictAsciiShape = 1 AND c.ParsedLegacyDate IS NOT NULL THEN N'AMBIGUOUS'
            WHEN c.StrictAsciiShape = 1 THEN N'IMPOSSIBLE-DATE'
            ELSE N'LIKELY-EXTERNAL'
        END AS Classification,
        CASE
            WHEN c.IsGenerated = 1 THEN
                N'موسوم مسبقًا: IsGenerated=1 سلطة مخزَّنة — لا يُعاد تصنيفه ولا يُمسّ'
            WHEN c.StrictAsciiShape = 1 AND c.ParsedLegacyDate IS NOT NULL THEN
                N'يطابق S+yyMMdd+D5 وتاريخه صالح — قد يكون إرثيًا أو خارجيًا مصادفًا؛ راجع المنتج والوحدة وتاريخ الإنشاء وتكرار القيمة قبل أي قرار'
            WHEN c.StrictAsciiShape = 1 THEN
                N'شكل S+أرقام لكن yyMMdd مستحيل — المولّد القديم كان يكتب تاريخ المتجر الصالح، فالأرجح رمز خارجي'
            ELSE
                N'لا يطابق الشكل الصارم (حالة أحرف/أرقام علوية/طول/بادئة) — لا يُصنَّف داخليًا'
        END AS EvidenceHint
    FROM Classified c
    LEFT JOIN dbo.Products p ON p.ProductId = c.ProductId
    LEFT JOIN dbo.ProductUnits pu ON pu.ProductUnitId = c.ProductUnitId
    ORDER BY
        CASE
            WHEN c.IsGenerated = 1 THEN 0
            WHEN c.StrictAsciiShape = 1 AND c.ParsedLegacyDate IS NOT NULL THEN 1
            WHEN c.StrictAsciiShape = 1 THEN 2
            ELSE 3
        END,
        c.ProductBarcodeId;
END;
