/* ============================================================
   Upgrade_25 - Internal barcode reservation policy (IsGenerated)
   ------------------------------------------------------------
   Purpose:
   - Mark internally-generated barcodes as permanent reservations
     (IsGenerated = 1) so they cannot be reused/deleted by manual
     flows, and so uniqueness is enforced at the DB level.
   - Do NOT auto-classify legacy rows by barcode appearance.
     A barcode that merely looks like a historical internal code
     (S + yyMMdd + 5 digits) may be an external supplier code that
     coincidentally matches the shape. Classification is a business
     decision, not something the migration can prove from shape alone.

   Conservative policy (this script):
   - Adds IsGenerated BIT NOT NULL DEFAULT(0) when missing.
   - Preserves every barcode value exactly as stored (no Barcode
     updates, no deactivation, no deletion, no reassignment).
   - Preserves existing IsGenerated metadata: never flips 1 -> 0 and
     never auto-tags any row as generated. Rows already IsGenerated=1
     are authoritative and remain 1. Unclassified legacy values remain
     IsGenerated=0 (ordinary manual barcode records) and stay usable.
   - Creates the filtered unique index
       UQ_ProductBarcodes_Barcode_Generated(Barcode) WHERE IsGenerated = 1
     so generated/reserved codes are globally unique regardless of
     IsActive. Manual (non-generated) barcodes keep using
     UQ_ProductBarcodes_Barcode_Active (WHERE IsActive = 1).
   - Creates a non-unique IX_ProductBarcodes_Barcode for occupancy
     lookups (seek, not scan).

   Preflight (only when the generated unique index does not exist yet):
   - Considers ONLY rows already IsGenerated = 1 (the exact set that
     will enter the filtered unique index). Comparison uses the column
     collation (same as the index).
   - If two already-generated rows share the same barcode value, throws
     51025 naming both ProductBarcodeIds. This is a real data conflict
     that would otherwise fail as a raw 2601 during index creation.
   - Does NOT abort on duplicate/ambiguous unclassified lookalike rows
     (IsGenerated = 0), even if they match the legacy S+yyMMdd+D5 shape.
     Those rows remain 0 and are not indexed by the filtered index.

   Known limitation (partial DDL on preflight abort):
   - This script is executed in batches (GO). Batches committed before
     the preflight THROW (notably the IsGenerated column ADD) remain
     committed. Re-running after resolving the conflict is safe: the
     column-add is guarded, and the index/index-guarded block will
     complete. The runtime twin in clsProductService applies the same
     schema in an explicit transaction per invocation.

   Historical note:
   - Legacy generator shape was: S + yyMMdd + 5 digits (12 chars),
     store-local date, ASCII. This is only a candidate signal for human
     inspection; it does NOT prove internal provenance. Use
     docs/database/Inspect_LegacyBarcodeClassification.sql (read-only)
     to review candidates, and reconcile only by explicit ProductBarcodeId
     using docs/database/Reconcile_LegacyBarcodeClassification.sql.

   Idempotent - guarded by sys.columns/sys.indexes:
   - Re-running is a no-op for classification, does not fail with 2601,
     and does not reclassify any row.
   ============================================================ */

SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

-- Column: internal-generation marker (0 = not classified as internal/reserved).
IF OBJECT_ID(N'dbo.ProductBarcodes', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.columns
                   WHERE object_id = OBJECT_ID(N'dbo.ProductBarcodes')
                     AND name = N'IsGenerated')
    ALTER TABLE dbo.ProductBarcodes
        ADD IsGenerated BIT NOT NULL
            CONSTRAINT DF_ProductBarcodes_IsGenerated DEFAULT (0);
GO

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
GO

-- Non-unique lookup index for occupancy/search (seek, not scan).
IF OBJECT_ID(N'dbo.ProductBarcodes', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes
                   WHERE name = N'IX_ProductBarcodes_Barcode'
                     AND object_id = OBJECT_ID(N'dbo.ProductBarcodes'))
    CREATE INDEX IX_ProductBarcodes_Barcode
        ON dbo.ProductBarcodes(Barcode);
GO
