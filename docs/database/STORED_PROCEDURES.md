# Stored Procedures — SaylDB

## Status: There Are None

**SaylDB contains no stored procedures, no user-defined functions, no triggers, and
no views.** A search across `SaylDB.sql`, every `Upgrade_*.sql` script, `DataSeed.sql`
and the application code confirms that no `CREATE PROCEDURE` (or `CREATE VIEW`,
`CREATE FUNCTION`, `CREATE TRIGGER`) exists anywhere in the repository. All data
logic lives in the C# service layer.

## Where Data-Level Logic Actually Lives

Although the database exposes only tables, indexes and CHECK constraints, some
operations execute raw SQL from the services. This is the complete inventory of
data-level logic outside EF Core LINQ:

### 1. Atomic in-place updates (`ExecuteSqlInterpolatedAsync`)

| Operation | Statement pattern | Service |
|---|---|---|
| Batch quantity increase | `UPDATE Batches SET BatchQuantity = BatchQuantity + @q WHERE BatchId = @id` | `clsStockService`, `clsPurchaseService` |
| Batch quantity decrease (guarded) | `UPDATE Batches SET BatchQuantity = BatchQuantity - @q WHERE BatchId = @id AND BatchQuantity >= @q` | `clsStockService.TransferBatchAsync` |
| Weighted-average cost merge | `UPDATE Batches SET UnitCost = CASE ... END` (quantity-weighted average, null-preserving) | `clsStockService`, `clsPurchaseService` |
| Inventory increase / decrease | `UPDATE Inventory SET QuantityAvailable = QuantityAvailable + @q, UpdatedAt = SYSUTCDATETIME() ...` (or `UpdatedAt = <UTC-now parameter>`; legacy raw-SQL uses `GETUTCDATE()`, same UTC clock; never `GETDATE()`) | `clsStockService`, `clsPurchaseService` |
| Supplier balance increase | `UPDATE Suppliers SET Balance = Balance + @delta` | `clsPurchaseService` |
| Customer/supplier balance decrease | `ExecuteUpdateAsync` with a floor at zero | `clsPaymentService` |
| State-transition claims (CAS) | `UPDATE Invoices SET Status = ... WHERE ... AND Status = 'suspended'`; `UPDATE POSSessions SET Status = 'closed' WHERE ... AND Status = 'open'`; fiscal-year `UPDATE Settings ... WHERE SettingValue = @expected` | `clsCheckoutService`, `clsPosSessionService`, `clsFiscalYearService` |

**Time-function consistency.** UTC timestamps everywhere; never `GETDATE()`
(local time). Server-captured UTC uses **`SYSUTCDATETIME()`** (schema `DEFAULT`s,
`clsStoreClockService.GetUtcNowAsync`, Upgrade_15, `BarcodeNumberCounters.LastUpdatedAtUtc`,
`InvoiceNumberCounters.LastUpdatedAtUtc`, `Inventory.UpdatedAt`, `ProductBarcodes.CreatedAt`, …).
**`GETUTCDATE()`** returns the *same UTC clock*; a few legacy raw-SQL sites use it
(`clsCheckoutService`, `clsUsersService` `SystemLogs`, etc.) — harmless, but
**new raw SQL should use `SYSUTCDATETIME()`** for consistency. Historical audit
references to `GETUTCDATE()` remain accurate. Business `DATE`/`DATETIME` columns
that carry store-local meaning are not UTC timestamps by design.

### 2. Application locks (`sp_getapplock`)

SaylDB has **no stored procedures**; `sp_getapplock` is the built-in SQL Server
application-lock procedure invoked from raw SQL inside transactions. Current
named locks (verified against code):

| Resource | Mode | Owner | Timeout | Purpose |
|---|---|---|---|---|
| `StockCountSession` | Exclusive | Transaction | 10000 | Serializes count-session opening (`clsStockCountService.StartSessionAsync`) |
| `StockCountPost` | Exclusive | Session | 10000 | Serializes count posting; prevents editing count lines during a post (`clsStockCountService.TryAcquirePostLockAsync`) |
| `BarcodeNumber:YYYYMM` | Exclusive | Transaction | 60000 | Monthly internal-barcode allocation (`clsProductService.GenerateInternalBarcodeAsync`, Upgrade_26). `YYYYMM` = **store-local** period; acquired in C# **and** re-taken inside the single SQL allocation batch; per-month counter update + `IsGenerated=1` insert in one transaction; two terminals can never win the same monthly number; rollback rolls back the counter. Backed by `UQ_ProductBarcodes_Barcode_Generated`. **Distinct** from `Upgrade23ProductBarcodes` |
| `BarcodeValue:<UPPER value>` | Exclusive | Transaction | 60000 (command timeout 65000 ms) | Per-value serialization for **every** barcode writer (`clsProductService.AcquireBarcodeValueLockAsync`): internal generator, manual add/reactivate/update, product create/update. Resource = `"BarcodeValue:" + barcode.ToUpperInvariant()` because `sp_getapplock` compares resources binary while the `Barcode` column is case-insensitive. Held until transaction end; `@LockTimeout=60000` with `CommandTimeout=65 s` so the lock (not ADO) decides the outcome. **Lock order:** `BarcodeNumber:YYYYMM` → `BarcodeValue:` → `ProductBaseUnitRename:{productId}` |
| `Upgrade23ProductBarcodes` | Exclusive | Transaction | 60000 | Separate **startup schema** lock for `clsProductService.EnsureProductBarcodesSchemaAsync` / `Upgrade_23_ProductBarcodes.sql` (barcode migration + Upgrade_24/25/26 ensures); **not** barcode allocation |
| `Upgrade22QuantityColumns` | Exclusive | Transaction | 60000 | `clsProductService.EnsureQuantityColumnsDecimalAsync` (Upgrade_22 quantity INT→DECIMAL(10,3)); one transaction; fatal on failure |
| `Upgrade18GrantPolicy` | Exclusive | Transaction | 10000 | `clsUsersService` / `Upgrade_18_CreditApprovalGrantPolicy.sql` (`Upgrade_18`): burn + audit + `CK_CreditApprovals_GrantPolicy`, one transaction, re-check after lock; lock timeout non-fatal at startup |
| `Upgrade19InvoiceNumbering` | Exclusive | Transaction | 10000 | `clsUsersService` / `Upgrade_19_AnnualInvoiceNumbering.sql` (`Upgrade_19`); re-check after lock |
| `InvoiceNumber:YYYY` | Exclusive | Transaction | 10000 | `clsInvoiceNumberGenerator` (`Upgrade_19`): shared annual `INV-YYYY-NNNNNN` sequence; `InvoiceNumberCounters`; must be inside an active transaction |
| `PayrollGenerate` | Exclusive | Transaction | 10000 | `clsPayrollService` payroll generation (idempotent per period; `UQ_PayrollRecords_Employee_Period`) |
| `ProductBaseUnitRename:{productId}` | Exclusive (rename) / Shared (writers) | Transaction | 10000 | `clsProductBaseUnitLock` (`clsProductService` base-unit rename, `ProductBaseUnitRename`): serializes base-unit rename with invoice/batch/movement/count/reservation writers for a product; per-product; ascending id order to avoid deadlock; `@LockTimeout=10000` |

### 3. Idempotent schema upgrades (executed at startup)

| Method | SQL script | Purpose |
|---|---|---|
| `clsUsersService.EnsureSchemaUpgradesAsync` | `EnsureSchemaSql` | Brings older databases up to current columns/constraints |
| `clsCheckoutService.EnsureReservationSchemaAsync` | `EnsureReservationSchemaSql` | Creates `StockReservations` and migrates existing suspended-invoice reservations |
| `clsStockCountService.EnsureCountSchemaAsync` | `EnsureCountSchemaSql` | Adds `CountedAt`, `BookQuantityAtCount`, `PostedMovementId`, and the open-count unique index |
| `clsProductService.EnsureProductUnitsSchemaAsync` | (inline SQL) | Creates `ProductUnits` + base rows; runs before unit-dependent ensures |
| `clsProductService.EnsureInvoiceItemSnapshotSchemaAsync` | (inline SQL) | Adds invoice/purchase/count-line unit snapshot columns (Upgrade_21); requires `ProductUnits` |
| `clsProductService.EnsureQuantityColumnsDecimalAsync` | `EnsureQuantityColumnsDecimalSql` | Quantity columns INT→DECIMAL(10,3) (Upgrade_22); `sp_getapplock` `Upgrade22QuantityColumns`; one transaction; **fatal** on failure; runs before any quantity-touching business code |
| `clsProductService.EnsureProductBarcodesSchemaAsync` | (inline SQL) | `ProductBarcodes` + legacy `Products.Barcode` migration (`Upgrade_23`, `sp_getapplock` `Upgrade23ProductBarcodes`, `@LockTimeout=60000`, one transaction, collision preflight) + `Upgrade_24` composite FK + `Upgrade_25` `IsGenerated`/`UQ_ProductBarcodes_Barcode_Generated`/`IX_ProductBarcodes_Barcode` + `Upgrade_26` `BarcodeNumberCounters`; **fatal** on failure |

Full startup list (`Sayl.UI/Program.cs` `EnsureOwnerSetup`, in order):
`clsUsersService.EnsureSchemaUpgradesAsync` (includes `Settings` creation +
`Upgrade_14`, `Upgrade_16`, `Upgrade_18`, `Upgrade_19` embedded),
`clsCheckoutService.EnsureReservationSchemaAsync` (`StockReservations` creation +
migration),
`clsStockCountService.EnsureCountSchemaAsync`,
`clsProductService.EnsureProductUnitsSchemaAsync`,
`clsProductService.EnsureInvoiceItemSnapshotSchemaAsync`,
`clsProductService.EnsureQuantityColumnsDecimalAsync`,
`clsProductService.EnsureProductBarcodesSchemaAsync`,
then `clsStoreClockService.InitializeAsync`. (`Upgrade_22`/`Upgrade_23` fatal;
retried; no `SaylDB.sql` re-run.)

These are `IF NOT EXISTS`-guarded DDL batches — running them repeatedly is safe.

### 4. Server administration (raw ADO.NET / `ExecuteSqlRawAsync`)

- `BACKUP DATABASE [db] TO DISK = @path WITH INIT, NAME = @name`
  (`clsBackupService.BackupAsync` and the pre-restore copy).
- `RESTORE DATABASE [db] FROM DISK = @path WITH REPLACE, RECOVERY, MOVE ...`
  after `ALTER DATABASE ... SET SINGLE_USER WITH ROLLBACK IMMEDIATE`, always
  followed by `SET MULTI_USER`.
- `SELECT service_account FROM sys.dm_server_services ...` to grant the SQL service
  account write access to the backup folder via `icacls`.
- Test-only helpers in `Sayl.Tests` (database creation/drop for isolated fixtures).

### 5. Lock hints

`WITH (UPDLOCK)` on customer/supplier balance reads inside payment-collection
transactions (`clsPaymentService`), so parallel collectors wait instead of reading a
stale balance.

## Why No Stored Procedures

The application follows a deliberate single-layer service design (see
[SYSTEM_ARCHITECTURE.md](../architecture/SYSTEM_ARCHITECTURE.md)): business rules,
validation and SQL all live in `Sayl.Core.Services`, keeping one language and one
deployable artifact (`Sayl.UI.exe`) responsible for behavior. The schema script
remains a pure table/index/constraint definition, which simplifies fresh installs and
the idempotent upgrade path. There is no documented plan to introduce stored
procedures; the concurrency-critical paths rely on transaction isolation, app locks,
CAS updates and filtered unique indexes instead.


