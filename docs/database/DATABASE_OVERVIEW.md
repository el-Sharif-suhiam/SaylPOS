# Database Overview — SaylDB

Schema source of truth: [`SaylDB.sql`](../../SaylDB.sql) (fresh installs only — the
script aborts if any table already exists and contains no `DROP` statements), plus
the idempotent `Upgrade_09` … `Upgrade_26` scripts in the repository root.

- Engine: SQL Server (Express named instance `.\SAYL` in production installs;
  LocalDB for tests).
- Access: EF Core 10 (`SaylDbContext`) for application queries; raw SQL inside
  services for atomic updates, app locks and server administration.
- Stored procedures: **none** — see [STORED_PROCEDURES.md](STORED_PROCEDURES.md).

## 1. Time Policy (Program Clock)

All transactional timestamps are stored in UTC: stamps are captured from the SQL
Server clock (`SYSUTCDATETIME()`) via `clsStoreClockService.GetUtcNowAsync(db)` —
never from the terminal's wall clock. The "shop day" used by daily reports, FEFO
expiry checks, payment dates and fiscal boundaries is derived from the stored
store timezone (`StoreTimeZoneId`, written by the host at startup) via the store
clock service — no fixed +3 h fallback.
Column defaults are `SYSUTCDATETIME()` (Upgrade_15; see §7).

## 2. Table Catalog

29 tables.

| Table | Responsibility |
|---|---|
| `Parties` | Base entity for every customer and supplier. `PartyType` = `C` / `S` / `B` |
| `Customers` | Customer extension: `Balance`, `CreditLimit` (PK = FK → `Parties`) |
| `Suppliers` | Supplier extension: `Balance`, `Category` (PK = FK → `Parties`) |
| `Employees` | Staff records, salary type (hourly/daily/monthly), status |
| `Roles` | Role name + `RoleValue` permission bitmask. `RoleId` is `TINYINT IDENTITY` |
| `Users` | Login accounts, BCrypt `PasswordHash`, optional `EmployeeId` link, `MustChangePassword` |
| `Products` | Stock items, services, manufactured goods. `BasePrice` (sell), `CostPrice` (last-purchase reference) |
| `ProductUnits` | Multi-unit of measure: one base row per product (`IsBase = 1`, factor 1) plus alternative units with `FactorToBase`. Alternative-unit sell prices are **derived** at read time (base price × factor) — `PricePerUnit` is a legacy column kept for history, never written by current code |
| `ProductBarcodes` | Multiple barcodes per product, each bound to a product unit via a composite FK. `IsGenerated` marks internal codes as permanent reservations (deactivated ones are never reissued; **`IsGenerated` is authoritative**, not barcode shape). New generated codes follow the monthly sequence `YYYYMMNNNNNN` — store-local `YYYYMM` + 6-digit `NNNNNN`, 12 digits, `clsProductService.GenerateInternalBarcodeAsync` / `clsInternalBarcodePolicy`, `Upgrade_26` — allocated from the per-month `BarcodeNumberCounters` row under `sp_getapplock` `BarcodeNumber:YYYYMM` (Exclusive, transaction-owned, `@LockTimeout=60000`; counter update + `IsGenerated=1` insert in one transaction; guarded by `UQ_ProductBarcodes_Barcode_Generated`); capacity 999999/month. Legacy `S + yyMMdd + 5 digit` rows are historical-only; Upgrade_25 never auto-classifies them (shape+valid-date is only a candidate signal). `IsGenerated` metadata is authoritative; unclassified rows remain `IsGenerated=0`; existing `IsGenerated=1` rows are preserved. Manual reconciliation is explicit-id only; never reissued; `Upgrade_25`'s `4→8` policy is historical/superseded |
| `Batches` | Lot control: batch number, expiry, quantity, `UnitCost` (acquisition cost — COGS source), `IsQuarantined` |
| `Inventory` | Per-product stock summary: available, reserved, `LastCountedAt` |
| `StockReservations` | Reservation ownership per (suspended invoice, product) |
| `Invoices` | Unified header for `sale`, `purchase`, `customer_return`, `supplier_return`; status, payment status, amounts, session and original-invoice links |
| `InvoiceItems` | Line items with `BatchId`, `ItemPrice`, `ItemCost` (effective unit cost); unit snapshot columns (`UnitName`, `UnitFactorToBase`, `EnteredQuantity`, Upgrade_21) freeze the unit text each line was recorded with |
| `CreditApprovals` | One manager approval per over-limit credit sale; consumed exactly once via CAS inside the checkout transaction; `CK_CreditApprovals_GrantPolicy` (Upgrade_18) requires a granted row to represent a real overrun of a positive limit |
| `InvoiceNumberCounters` | Annual invoice numbering counters (Upgrade_19); keyed by `NumberYear` (program year); **one shared sequence across all four invoice types** `INV-YYYY-NNNNNN` (not per-type); `LastIssuedNumber`, `LastUpdatedAtUtc`; `sp_getapplock` `InvoiceNumber:YYYY`, `Upgrade19InvoiceNumbering` |
| `BarcodeNumberCounters` | Monthly internal barcode sequence counters — one row per store-local month (`Period CHAR(6) 'YYYYMM'` PK `PK_BarcodeNumberCounters`, year 2000–2099 / month 01–12 CHECK, period-format CHECK); `LastNumber` = **last allocated sequence number** (not a count of generated barcodes; `0` before first allocation; rolled back with the insert on rollback; never reused; `CK_BarcodeNumberCounters_Number` `0..999999`, cap 999999; capacity exhaustion is an explicit business error); `LastUpdatedAtUtc` = `SYSUTCDATETIME()` (Upgrade_26; no backfill) |
| `Payments` | `income`/`outcome` cash records linked to an invoice or a party; `SessionId` attributes the cash to a drawer |
| `StockMovements` | Immutable audit log of every stock change (`purchase`, `sale`, `customer_return`, `supplier_return`, `adjustment_in`, `adjustment_out`) with `SourceType`/`SourceId` provenance |
| `StockCounts` | Physical count lines: book snapshot, counted quantity, book-at-count snapshot, posting flags, `PostedMovementId` |
| `Expenses` | Operational costs; payroll payment creates a linked expense |
| `PayrollRecords` | Per-employee per-period payroll with a unique (employee, period) constraint |
| `Shifts`, `EmployeeShifts`, `OfficialHolidays` | Shift definitions, weekday-bitmask assignments, paid holidays |
| `POSSessions` | Cash drawer sessions: opening/closing/expected amounts |
| `CashMovements` | Paid-in/paid-out movements inside a session |
| `Settings` | Key/value configuration (store info, VAT, tax percent, default customer credit limit, fiscal-year start, backup path) |
| `SystemLogs` | Audit trail (login, logout, sensitive operations) |

## 3. Keys and Relationships

```mermaid
erDiagram
    PARTIES ||--o| CUSTOMERS : "PartyId (PK=FK)"
    PARTIES ||--o| SUPPLIERS : "PartyId (PK=FK)"
    PARTIES ||--o{ INVOICES : "PartyId, PartyType"
    PARTIES ||--o{ PAYMENTS : "PartyId, PartyType"
    EMPLOYEES ||--o| USERS : "one account per employee"
    ROLES ||--o{ USERS : "RoleId"
    PRODUCTS ||--o{ BATCHES : "ProductId"
    PRODUCTS ||--|| INVENTORY : "ProductId (PK=FK)"
    PRODUCTS ||--o{ INVOICEITEMS : "ProductId"
    PRODUCTS ||--o{ STOCKMOVEMENTS : "ProductId"
    PRODUCTS ||--o{ STOCKCOUNTS : "ProductId"
    PRODUCTS ||--o{ STOCKRESERVATIONS : "ProductId"
    BATCHES ||--o{ INVOICEITEMS : "BatchId"
    BATCHES ||--o{ STOCKMOVEMENTS : "BatchId"
    INVOICES ||--o{ INVOICEITEMS : "InvoiceId"
    INVOICES ||--o{ PAYMENTS : "InvoiceId"
    INVOICES ||--o{ STOCKRESERVATIONS : "InvoiceId"
    INVOICES |o--o| INVOICES : "OriginalInvoiceId (returns)"
    PRODUCTS ||--o{ PRODUCTUNITS : "ProductId (one base row)"
    PRODUCTUNITS ||--o{ PRODUCTBARCODES : "(ProductId, ProductUnitId)"
    PRODUCTS ||--o{ PRODUCTBARCODES : "ProductId"
    POSSESSIONS ||--o{ INVOICES : "SessionId"
    POSSESSIONS ||--o{ PAYMENTS : "SessionId"
    POSSESSIONS ||--o{ CASHMOVEMENTS : "SessionId"
    USERS ||--o{ INVOICES : "UserId"
    USERS ||--o{ EXPENSES : "UserId"
    USERS ||--o{ SYSTEMLOGS : "UserId"
    USERS ||--o{ POSSESSIONS : "UserId"
    EMPLOYEES ||--o{ EMPLOYEESHIFTS : "EmployeeId"
    SHIFTS ||--o{ EMPLOYEESHIFTS : "ShiftId"
    EMPLOYEES ||--o{ PAYROLLRECORDS : "EmployeeId"
    EXPENSES |o--o| PAYROLLRECORDS : "ExpenseId (payroll payment)"
```

Relationship notes:

- `Customers` / `Suppliers` share the `Parties` PK as their own PK (1:0..1).
- Return invoices are rows in `Invoices` with `Type` = `customer_return` /
  `supplier_return`, negative amounts by design, and `OriginalInvoiceId` pointing at
  the sale/purchase invoice they reverse.
- `Payments` is the single ledger for cash in/out, whether tied to an invoice
  (`InvoiceId`) or to a party balance (`InvoiceId = NULL`).
- `StockCounts.PostedMovementId` and `StockMovements.SourceId` form the stock-count
  idempotency pair; `PostedMovementId` has **no FK** (the movement may be written in
  a different transaction than the flag update).
- `ProductBarcodes` carries a **composite foreign key** `FK_ProductBarcodes_Product_Unit
  (ProductId, ProductUnitId)` → `UQ_ProductUnits_Product_UnitId` on `ProductUnits`
  (Upgrade_24): a barcode can only point at a unit of its own product. The plain
  `ProductId` FK and the composite FK coexist; neither cascades — barcode rows are
  deactivated, never silently deleted through a unit or product.

## 4. Unique Constraints and Important Indexes

### Concurrency guards (filtered unique indexes)

| Index | Table | Rule |
|---|---|---|
| `UX_POSSessions_OneOpenPerUser` | `POSSessions` | One open drawer per user (`WHERE Status = 'open'`) |
| `UQ_StockCounts_OpenProduct` | `StockCounts` | One open (unposted) count line per product (`WHERE IsPosted = 0`) |
| `UQ_StockReservations_Invoice_Product` | `StockReservations` | One reservation row per (invoice, product) |
| `UX_Users_OnePerEmployee` | `Users` | One account per employee (`WHERE EmployeeId IS NOT NULL`) |
| `parties_email_unique` | `Parties` | Unique email when present (`WHERE Email IS NOT NULL`) |
| `UQ_Products_Barcode` | `Products` | Unique barcode when present |
| `UQ_ProductBarcodes_Barcode_Active` | `ProductBarcodes` | One **active** row per barcode value (`WHERE IsActive = 1`) — a deactivated **manual (non-generated)** value may be reused; this guard does **not** protect generated codes, see `UQ_ProductBarcodes_Barcode_Generated`. (Manual-add path additionally blocks any active duplicate anywhere + any same-product row; `UQ_ProductBarcodes_Product_Barcode` enforces one row per product+value.) |
| `UQ_ProductBarcodes_Barcode_Generated` | `ProductBarcodes` | One generated row per barcode value **regardless of activity** (`WHERE IsGenerated = 1`, Upgrade_25; `IsGenerated` authoritative) — a deactivated internal code is a permanent reservation and is never reissued; distinct from `UQ_ProductBarcodes_Barcode_Active` (manual-only reuse) |

### Domain uniqueness

`UQ_Batches_Product_Batch` (ProductId + batch number), `UQ_Users_Username`,
`UQ_Roles_Name`, `UQ_Shifts_Name`, `UQ_EmployeeShifts_Active`
(employee, shift, effective-from), `UQ_PayrollRecords_Employee_Period`
(idempotent payroll generation), `UQ_ProductUnits_Product_Name` (ProductId + unit
name, Upgrade_20), `UQ_ProductUnits_Base` (one base unit per product,
`WHERE IsBase = 1`), `UQ_ProductUnits_Product_UnitId` (candidate key backing the
composite barcode FK, Upgrade_24), `UQ_ProductBarcodes_Product_Barcode`
(ProductId + barcode value).

### Stock-movement idempotency index

`IX_StockMovements_ManualAdjustmentSource` — filtered nonclustered index on
`StockMovements(SourceId) WHERE SourceType = 'ManualAdjustment' AND SourceId IS NOT
NULL`. It accelerates the "was this count line already posted?" lookup and mirrors
`Upgrade_13`. It is deliberately **not unique**: a shortage line may legitimately
produce several movements (one per FEFO batch consumed), all sharing `SourceId`.

### Query-supporting indexes

Notable: `IX_Invoices_Type_Status_CreatedAt` (covering the invoice browse screen —
type + status + created-at), `IX_Invoices_PartyType_PartyId`, `IX_Payments_SessionId`
(Z-report drawer attribution), `IX_Batches_ExpiryDate`, `IX_StockCounts_SessionId`,
`IX_PayrollRecords_Period`, plus standard single-column indexes on every FK used by
screens.

## 5. Database-Level Business Rules (CHECK constraints)

| Constraint | Rule |
|---|---|
| `CK_Invoices_Type` / `Status` / `PaymentStatus` / `PartyType` | Closed value sets; returns may only reverse `sale`/`purchase` semantics |
| `CK_Invoices_NonNegativeNet` | `sale`/`purchase` invoices can never have negative `NetAmount`; return invoices are negative by design and exempt |
| `CK_Payments_Amount` | Payment amount strictly positive |
| `CK_Customers_NonNegativeBalance`, `CK_Suppliers_NonNegativeBalance` | Party balances never go negative |
| `CK_StockMovements_MovementType` | Six allowed movement types |
| `CK_ProductUnits_Factor` / `CK_ProductUnits_BaseFactor` | Unit factor strictly positive; the base unit's factor is exactly 1 |
| `CK_ProductBarcodes_Barcode` / `CK_ProductBarcodes_BarcodeTrim` | Barcode value non-empty and stored trimmed |
| `CK_StockReservations_Quantity` | Reservation quantity > 0 |
| `CK_Employees_Status` / `SalaryType`, `CK_PayrollRecords_*`, `CK_CashMovements_Type`, `CK_Shifts_Times`, `CK_OfficialHolidays_Duration` | Domain value sets and ranges |
| `UQ_StockCounts_OpenProduct`, `UX_POSSessions_OneOpenPerUser` (above) | Also act as business rules, not just indexes |

## 6. Transactions and Consistency Mechanisms

- Per-operation transactions in services (Serializable where read-check-write races
  matter). See [SYSTEM_ARCHITECTURE.md §7](../architecture/SYSTEM_ARCHITECTURE.md#7-transaction-handling-and-concurrency).
- `sp_getapplock` named locks for stock-count open/post
  (`StockCountSession`/`StockCountPost`) and internal-barcode allocation
  (`BarcodeNumber:YYYYMM`, Exclusive, transaction-owned, `@LockTimeout=60000`,
  per store-local month `YYYYMM`, `clsProductService.GenerateInternalBarcodeAsync`,
  Upgrade_26; acquired in C# **and** inside the single SQL allocation batch;
  `Upgrade23ProductBarcodes` is a separate startup-schema lock; the per-month
  counter update and the generated-barcode insert share one transaction and are
  serialized across parallel terminals so two cashiers can never win the same
  monthly number; a rolled-back insert rolls the counter back with it;
  `UQ_ProductBarcodes_Barcode_Generated` is the database-level last line).
- CAS-style conditional UPDATEs for state transitions (invoice status claims, fiscal
  close, conditional batch decrement `AND BatchQuantity >= @qty`).
- Atomic raw-SQL increments for quantities and balances.
- Filtered unique indexes as the final database-level guard.

The stock-count posting flow is the one deliberately non-atomic sequence: each
line's adjustment commits in its own transaction, and the
`PostedMovementId` idempotency key makes a partial failure safe to retry.

## 7. Migration Story

| Script | Content |
|---|---|
| `SaylDB.sql` | Fresh-install full schema + seed (roles, demo product, demo customer, **no user accounts** — the app bootstraps `admin` on first run) |
| `Upgrade_09_SaylLeastPrivilege.sql` | Least-privilege SQL login for terminal installs |
| `Upgrade_10_PartyEmailNullableUnique.sql` | Filtered unique email |
| `Upgrade_11_BatchUnitCost.sql` | `Batches.UnitCost` + backfill from newest purchase items |
| `Upgrade_12_StockCountCountedAt.sql` | `StockCounts.CountedAt`, `BookQuantityAtCount`, open-product unique index |
| `Upgrade_13_StockCountPostedMovementId.sql` | `StockCounts.PostedMovementId` + `IX_StockMovements_ManualAdjustmentSource` |
| `Upgrade_16_DefaultCreditLimit.sql` | One-time customer credit-limit backfill: `Customers.CreditLimit` 0/NULL → 1000, non-zero limits preserved; guarded by a `CreditLimitMigrationV1` marker row in `Settings` (also runs at startup via `EnsureSchemaUpgradesAsync`) |
| `Upgrade_18_CreditApprovalGrantPolicy.sql` | Strict grant policy on `CreditApprovals`: `CK_CreditApprovals_GrantPolicy` requires every `granted` row to represent a real overrun of a **positive** limit (`CreditLimit > 0`, `NewCreditAmount > 0`, `ProjectedOutstanding = CurrentOutstanding + NewCreditAmount`, `ProjectedOutstanding > CreditLimit`, `ExcessAmount = ProjectedOutstanding − CreditLimit`). Status-conditional: historical `consumed`/`burned` audit rows are never rewritten; legacy violating `granted` rows transition to `burned` with a `SystemLogs` audit record. Concurrency-safe: burn + audit + constraint creation run in ONE transaction serialized across parallel app instances by an `sp_getapplock` named lock (`Upgrade18GrantPolicy`, Exclusive, transaction-owned, `@LockTimeout=10000`) with the constraint-existence re-check taken after the lock; a lock timeout skips gracefully (non-fatal for startup — the next startup reapplies) (also runs at startup via `EnsureSchemaUpgradesAsync`) |
| `Upgrade_19_AnnualInvoiceNumbering.sql` | Annual invoice numbering; `InvoiceNumberCounters` keyed by `NumberYear`, **one shared sequence across all four invoice types** `INV-YYYY-NNNNNN` (not per-type); `sp_getapplock` `Upgrade19InvoiceNumbering` (`@LockTimeout=10000`) + `InvoiceNumber:YYYY` (`@LockTimeout=10000`); also runs at startup (`EnsureSchemaUpgradesAsync`) |
| `Upgrade_20_ProductUnits.sql` | `ProductUnits` (multi-unit of measure): one base row per product + alternative units with `FactorToBase` |
| `Upgrade_21_TransactionUnitSnapshots.sql` | Text unit snapshots on invoice/purchase/count lines (`UnitName`, `UnitFactorToBase`, `EnteredQuantity`) — history freezes the unit text it was recorded with |
| `Upgrade_22_QuantityColumnsDecimal.sql` | Quantity columns INT → DECIMAL(10,3) (fractional quantities); `sp_getapplock` `Upgrade22QuantityColumns` (Exclusive, transaction-owned, `@LockTimeout=60000`, one transaction); fatal for startup on failure; also runs at startup (`EnsureQuantityColumnsDecimalAsync`) |
| `Upgrade_23_ProductBarcodes.sql` | `ProductBarcodes` table (multiple barcodes per product, each bound to a product unit) + legacy `Products.Barcode` migration; collision preflight aborts loudly naming the conflicting values, one transaction rolls back completely on failure, and a failed migration refuses startup (`Program.cs` boot gate) |
| `Upgrade_24_BarcodeUnitIntegrity.sql` | Composite foreign key `FK_ProductBarcodes_Product_Unit (ProductId, ProductUnitId)` → candidate key `UQ_ProductUnits_Product_UnitId` on `ProductUnits`: a barcode can only point at a unit of its own product (the two FKs were independent before). No cascade — barcode history is never deleted through units |
| `Upgrade_25_InternalBarcodePolicy.sql` | Internal barcode generation policy: `ProductBarcodes.IsGenerated` (permanent-reservation flag) + filtered unique index `UQ_ProductBarcodes_Barcode_Generated (Barcode) WHERE IsGenerated = 1` (ignores `IsActive` — a deactivated internal code is never reissued) + non-unique `IX_ProductBarcodes_Barcode` (occupancy lookups seek, not scan). Legacy `S + yyMMdd + 5 digit` (historical generator, store-local valid date) rows are NEVER auto-classified by Upgrade_25 (shape+valid-date is not proof of provenance). Existing `IsGenerated` metadata is authoritative; unclassified rows remain `IsGenerated=0`; never reissued. A preflight aborts loudly (`51025`) only for duplicate rows already `IsGenerated=1` (the set that enters the index), compared with the column/index collation. Re-run is a no-op for classification (index-absence guard) and does not reclassify (also runs at startup via the product-barcode ensure block). **Historical:** Upgrade_25's own `4→8`-digit escalating allocation policy is superseded by `Upgrade_26`; nothing new is generated under it |
| `Upgrade_26_MonthlyBarcodeSequence.sql` | Monthly internal barcode sequence: `BarcodeNumberCounters` table — one counter row per store-local month (`Period CHAR(6) 'YYYYMM'` primary key, `LastNumber` = **last allocated sequence number, not a generated count**, 0 before first, 0..999999 by a CHECK, plus a period-format CHECK year 2000–2099 month 01–12; `LastUpdatedAtUtc` `SYSUTCDATETIME()`; rolled back with the barcode insert on rollback; never reused). Purely additive (new empty table, no backfill): all existing barcode rows keep their values and stored `IsGenerated` classification — legacy, generated, manual, inactive and alternative-unit rows are untouched. Idempotent guarded `CREATE TABLE` (also runs at startup via the product-barcode ensure block) |

Read-only audit: `docs/database/Inspect_LegacyBarcodeClassification.sql` produces a per-row legacy-barcode classification report (KEEP / AMBIGUOUS / IMPOSSIBLE-DATE / LIKELY-EXTERNAL with product/unit/date/duplicate evidence); it never mutates data (SELECT only, not shipped in the installer).

The application also applies idempotent schema upgrades at startup
(`EnsureSchemaUpgradesAsync`, `EnsureReservationSchemaAsync`,
`EnsureCountSchemaAsync`, `EnsureProductUnitsSchemaAsync`,
`EnsureInvoiceItemSnapshotSchemaAsync`, `EnsureQuantityColumnsDecimalAsync`,
`EnsureProductBarcodesSchemaAsync`), so older databases are brought forward
automatically. `EnsureQuantityColumnsDecimalAsync` (Upgrade_22) and
`EnsureProductBarcodesSchemaAsync` (Upgrade_23/24/25/26, `Upgrade23ProductBarcodes`)
are fatal on failure.

Upgrade_15 (`Upgrade_15_UtcDefaults.sql`) redefined every technical timestamp
default to `SYSUTCDATETIME()`: defaults-only (no stored values shifted —
Upgrade_08 already converted historical data to UTC), idempotent, and it also
covers `Settings` and `StockReservations`. **`SaylDB.sql` creates `Settings`
and `StockReservations`** on fresh installs; `EnsureSchemaUpgradesAsync`
(→ `Settings`) and `EnsureReservationSchemaAsync` (→ `StockReservations`)
idempotently (re)create them at startup for older/partial databases.

## 8. Seed Data

- Three fixed roles with Arabic display names: `مدير النظام` (admin, 4095),
  `كاشير` (cashier, 0), `محاسب` (accountant, 508).
- One demo stock product with 500 units of opening inventory and a demo customer
  (seeded with `CreditLimit = 0`; the one-time `Upgrade_16` startup backfill raises
  it to 1000 on first launch — it is "legacy unset zero", not a deliberate policy).
- **No user accounts are seeded** (VULN-47): first launch creates the default
  `admin` account and forces a password change.


