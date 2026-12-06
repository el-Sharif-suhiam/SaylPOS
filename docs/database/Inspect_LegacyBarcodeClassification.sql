/* ============================================================
   Inspect_LegacyBarcodeClassification.sql
   Read-only (SELECT only — no UPDATE/INSERT/DELETE/DDL) report for
   reviewing dbo.ProductBarcodes rows against the conservative internal-
   barcode reservation policy.

   Policy (conservative):
   - IsGenerated is authoritative stored metadata. Upgrade_25 NEVER
     auto-classifies rows by barcode appearance.
   - Historical generator shape was S + yyMMdd + 5 digits (12 chars,
     store-local date). Shape + valid date is only a CANDIDATE signal
     for human review; it does NOT prove internal provenance (an
     external supplier code can coincide).
   - Only an explicit human reconciliation decision (by ProductBarcodeId,
     using docs/database/Reconcile_LegacyBarcodeClassification.sql)
     may set IsGenerated = 1 for an unclassified candidate.

   Classification buckets:
     KEEP            = IsGenerated = 1 (already reserved). Migration
                       preserves it; never flipped to 0, never re-tagged.
     AMBIGUOUS       = IsGenerated = 0 but strict shape matches AND
                       yyMMdd is a valid date. Human decision required:
                       may be a real legacy internal code or an external
                       lookalike. Do NOT auto-tag.
     IMPOSSIBLE-DATE = IsGenerated = 0, strict shape matches but yyMMdd
                       is not a valid date. Not a valid legacy internal
                       code under the historical generator.
     LIKELY-EXTERNAL = Does not match the strict legacy shape
                       (lowercase s, non-ASCII digit, wrong length/prefix,
                       etc.). Not a candidate.

   Strict predicate (matches IsLegacyInternalCode / the old generator shape):
     12 chars + uppercase ASCII S + 11 ASCII digits (Latin1_General_BIN2)
     + valid yyMMdd date (TRY_CONVERT date, '20' + chars 2..7, style 112).

   SameValueRows counts rows sharing the same barcode value (column
   collation) — useful to see collisions. Duplicate already-generated
   (KEEP) rows are a real conflict (Upgrade_25 preflight throws 51025).
   ============================================================ */

SET NOCOUNT ON;

IF OBJECT_ID(N'dbo.ProductBarcodes', N'U') IS NULL
BEGIN
    RAISERROR(N'Inspect_LegacyBarcodeClassification: dbo.ProductBarcodes does not exist (apply Upgrade_23+ first).', 16, 1);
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
                N'Already reserved (IsGenerated=1). Preserved; never auto-flipped or re-tagged.'
            WHEN c.StrictAsciiShape = 1 AND c.ParsedLegacyDate IS NOT NULL THEN
                N'Ambiguous candidate (S+yyMMdd+D5, valid date) but NOT classified. Human business decision required; reconcile only by explicit ProductBarcodeId if truly internal.'
            WHEN c.StrictAsciiShape = 1 THEN
                N'Strict shape but invalid yyMMdd date. Not a valid legacy internal code; do not classify.'
            ELSE
                N'Does not match strict legacy shape (case/digit/length/prefix differs). Not a candidate.'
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
