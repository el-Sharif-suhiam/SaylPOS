/* ============================================================
   Reconcile_LegacyBarcodeClassification.sql
   MANUAL, HUMAN-RUN reconciliation script — NOT shipped in installer.
   ------------------------------------------------------------
   Purpose:
   Reclassify exactly ONE explicitly chosen legacy barcode row as
   IsGenerated = 1 (permanent internal reservation) AFTER a human has
   reviewed the read-only report in Inspect_LegacyBarcodeClassification.sql
   and confirmed the row is a real legacy internally-generated code.

   This is a BUSINESS DECISION, not a technical auto-fix:
   - Setting IsGenerated = 1 means the barcode becomes a permanent
     reservation: it can no longer be deleted by manual flows and the
     value can never be reissued (enforced by
     UQ_ProductBarcodes_Barcode_Generated WHERE IsGenerated = 1).
   - Upgrade_25 NEVER auto-classifies by appearance because shape/date
     does not prove internal provenance.

   Safety / guardrails (enforced by this script):
   - NO mutation unless @ProductBarcodeId is explicitly supplied.
   - NO "all rows" / bulk mode. Exactly one row by explicit id.
   - Row must exist.
   - Row must currently be IsGenerated = 0 (refuses already-tagged rows).
   - Row must match the strict legacy candidate predicate:
       12 chars + uppercase ASCII 'S' + 11 ASCII digits
       (Latin1_General_BIN2) + valid yyMMdd date (TRY_CONVERT 112).
   - Row must NOT collide (column-collation equality) with any other
     row that is already IsGenerated = 1.
   - Update runs in an explicit transaction and updates ONLY that id.

   How to use:
   1. Run Inspect_LegacyBarcodeClassification.sql and review AMBIGUOUS rows.
   2. Confirm (business evidence) that the specific row is a real legacy
      internal barcode, not an external supplier code.
   3. Set @ProductBarcodeId below to that single ProductBarcodeId.
   4. Run this script in SSMS/sqlcmd against the target database.
   5. Re-run Inspect_LegacyBarcodeClassification.sql to confirm the row is KEEP.

   Do NOT run this automatically. Do NOT set a default id. Do NOT widen to
   multiple rows.
   ============================================================ */

SET XACT_ABORT ON;
SET NOCOUNT ON;

-- >>> HUMAN ACTION REQUIRED: set the single explicit ProductBarcodeId to reconcile.
DECLARE @ProductBarcodeId int = NULL; -- e.g. 12345

IF @ProductBarcodeId IS NULL OR @ProductBarcodeId <= 0
BEGIN
    RAISERROR(N'Reconcile_LegacyBarcodeClassification: REFUSED. You must set @ProductBarcodeId to one explicit ProductBarcodeId (no default, no bulk mode).', 16, 1);
    RETURN;
END;

IF OBJECT_ID(N'dbo.ProductBarcodes', N'U') IS NULL
BEGIN
    RAISERROR(N'Reconcile_LegacyBarcodeClassification: dbo.ProductBarcodes does not exist.', 16, 1);
    RETURN;
END;

BEGIN TRY
    BEGIN TRANSACTION;

    DECLARE @Barcode nvarchar(50);
    DECLARE @IsGenerated bit;
    DECLARE @StrictAsciiShape bit;
    DECLARE @ValidDate bit;

    SELECT
        @Barcode = b.Barcode,
        @IsGenerated = b.IsGenerated,
        @StrictAsciiShape = CASE WHEN LEN(b.Barcode) = 12
                AND b.Barcode COLLATE Latin1_General_BIN2 LIKE N'S[0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9]'
             THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END,
        @ValidDate = CASE WHEN LEN(b.Barcode) = 12
                AND b.Barcode COLLATE Latin1_General_BIN2 LIKE N'S[0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9]'
                AND TRY_CONVERT(date, N'20' + SUBSTRING(b.Barcode, 2, 6), 112) IS NOT NULL
             THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END
    FROM dbo.ProductBarcodes b WITH (UPDLOCK, HOLDLOCK)
    WHERE b.ProductBarcodeId = @ProductBarcodeId;

    IF @Barcode IS NULL
    BEGIN
        RAISERROR(N'Reconcile_LegacyBarcodeClassification: REFUSED. ProductBarcodeId not found.', 16, 1);
        ROLLBACK TRANSACTION;
        RETURN;
    END;

    IF @IsGenerated = 1
    BEGIN
        RAISERROR(N'Reconcile_LegacyBarcodeClassification: REFUSED. Row is already IsGenerated=1 (already reserved). No change made.', 16, 1);
        ROLLBACK TRANSACTION;
        RETURN;
    END;

    IF @StrictAsciiShape <> 1 OR @ValidDate <> 1
    BEGIN
        RAISERROR(N'Reconcile_LegacyBarcodeClassification: REFUSED. Row is not a strict legacy candidate (requires ASCII S + 11 digits + valid yyMMdd). No change made.', 16, 1);
        ROLLBACK TRANSACTION;
        RETURN;
    END;

    IF EXISTS (
        SELECT 1
        FROM dbo.ProductBarcodes other WITH (UPDLOCK, HOLDLOCK)
        WHERE other.IsGenerated = 1
          AND other.Barcode = @Barcode -- column collation = index collation
          AND other.ProductBarcodeId <> @ProductBarcodeId)
    BEGIN
        RAISERROR(N'Reconcile_LegacyBarcodeClassification: REFUSED. Barcode value collides with an existing IsGenerated=1 row. Resolve conflict manually; no change made.', 16, 1);
        ROLLBACK TRANSACTION;
        RETURN;
    END;

    UPDATE dbo.ProductBarcodes
    SET IsGenerated = 1
    WHERE ProductBarcodeId = @ProductBarcodeId
      AND IsGenerated = 0; -- defensive: only the explicit id, only if still unclassified

    IF @@ROWCOUNT <> 1
    BEGIN
        RAISERROR(N'Reconcile_LegacyBarcodeClassification: REFUSED. Expected to update exactly 1 row; no change committed.', 16, 1);
        ROLLBACK TRANSACTION;
        RETURN;
    END;

    COMMIT TRANSACTION;

    SELECT
        @ProductBarcodeId AS ReconciledProductBarcodeId,
        @Barcode AS Barcode,
        CAST(1 AS bit) AS IsGenerated,
        N'Reconciled: this single explicit row is now marked as a permanent internal reservation (IsGenerated=1). This was a human business decision.' AS Result;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0
        ROLLBACK TRANSACTION;
    THROW; -- preserve original error number/message for the caller
END CATCH;
