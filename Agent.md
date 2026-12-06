# AGENTS.md — Project Context for Sayl

## 1. Overview
Sayl is a sales and inventory management system built on C# / .NET 10 with SQL Server and EF Core.
It serves retail stores, pharmacies, and small businesses.
The UI is WinForms: `LoginForm`, `PosForm` (cashier), and `MainForm` with 13 sections.
All backend services are implemented. Remaining work is listed in TASK.md.

## 2. Architecture (read before writing code)
- **Single-layer services:** business logic, validation, and data access live together
  in the service classes. Despite any "Business layer" naming, those services live in
  `Sayl_DataAccess/Services` (project `Sayl.Core`). There is no separate repository or
  business-manager layer.
- `SaylDbContext` is injected into services via constructor. Do NOT pass `DbContext`
  as a method parameter.
- All services return `Result` or `Result<T>` (`Common.Results`). Do not throw
  exceptions to the end user except in internal technical cases (guard failures inside
  a transaction are caught and converted to failed results at the operation boundary).
- DTOs cross the UI/service boundary; EF entities are never exposed to the UI.
- **Authorization lives at the service boundary.** The UI hides unauthorized screens
  (cosmetic only); every state-changing service operation checks the actor's role
  bitmask via `clsPermissions.GetUserRoleValueAsync` + `AppPermissions.Has`.
- **Time convention (reconciled — current policy):** all transactional timestamps
  are written in UTC. Server-captured UTC stamps use SQL Server `SYSUTCDATETIME()`
  (`clsStoreClockService.GetUtcNowAsync(db)` reads `SYSUTCDATETIME()`; schema
  `DEFAULT (SYSUTCDATETIME())`, Upgrade_15; `clsInvoiceNumberGenerator`,
  `BarcodeNumberCounters.LastUpdatedAtUtc`, etc.); EF client-side stamps use
  `DateTime.UtcNow`. A few legacy raw-SQL sites use `GETUTCDATE()` (same UTC
  clock); **new raw SQL uses `SYSUTCDATETIME()`**. **No `GETDATE()`.** Never use
  `ToLocalTime()`. The "shop day" is `Common.Utils.ProgramClock` +
  `clsStoreClockService` reading the **stored store timezone `StoreTimeZoneId`**
  (written by the host at startup; terminals read-only; `TimeZoneInfo.Local.Id`;
  dynamic Windows/DST rules; **no fixed UTC + 3 / no fixed offset**; not the
  machine's local time zone; **fail-closed** `ClockNotInitializedException` /
  `StoreClockInitializationException` before store-clock startup; business `DATE`
  columns keep store-local meaning) — shared by FEFO expiry, daily reports,
  payment dates, and fiscal boundaries. **The monthly internal-barcode period
  `YYYYMM` is store-local, not UTC+3** (`clsStoreClockService.GetStoreToday`;
  `clsInternalBarcodePolicy.FormatPeriod`; `BarcodeNumber:YYYYMM`; `Upgrade_26`).
  **Do not break the `Upgrade_09..26` schema chain** (this section must not remove
  the `Upgrade_09..26` idempotent migrations; see §4).
- **Stored procedures: none exist.** The schema contains tables, indexes, and CHECK
  constraints only. Data-level logic (raw atomic SQL, `sp_getapplock`, CAS
  transitions) stays as-is unless a demonstrated defect requires change.
- **Transactions:** multi-step operations use explicit EF Core transactions
  (Serializable where a read-check-write race matters), `sp_getapplock` named locks
  (stock-count open/post), and CAS-style conditional UPDATEs. Follow the existing
  envelope: permission check first, transaction, re-checks inside the transaction,
  commit, rollback on failure.

## 3. Projects
- `Common`: DTOs, enums, `Result`, `AppPermissions`, `ProgramClock`, validation helpers.
- `Sayl.Core` (folder `Sayl_DataAccess`): models, `SaylDbContext`, services.
- `DependencyInjection`: `AddSaylServices` DI registration.
- `Sayl.UI`: WinForms UI (Forms, UserControls, Infrastructure) + printing + licensing gate.
- `PosLicensing`: offline RSA-2048 licensing library (HWID-bound licenses).
- `KeygenTool`: vendor-only tool that issues licenses (never ship it).
- `installer/`: Inno Setup script + build script; MAIN role installs app + SQL Express +
  SaylDB; TERMINAL role points an extra PC at the host's SQL instance over LAN.
- `Sayl.Tests`: xUnit integration tests (760 facts) against real LocalDB with isolated per-run
  databases; `consol app` is a console E2E QA harness (scratch DB by default).
- The top-level `Services/` folder is legacy leftover code, not part of the solution.

## 4. Database (main tables)
- `Parties`: base entity for customers/suppliers (`PartyType` C/S/B).
- `Customers` / `Suppliers`: extend `Parties` (PK = FK `PartyId`); balances, credit limit.
- `Employees`, `Roles` (`RoleValue` bitmask; `RoleId` is TINYINT), `Users`
  (BCrypt hashes, optional employee link, one account per employee).
- `Products` (`Type` = stock/service/manufactured), `Batches` (lot control, `UnitCost`
  = acquisition cost = COGS source, `IsQuarantined`), `Inventory` (available/reserved
  summary), `StockReservations` (per-suspended-invoice ownership).
- `Invoices` (unified: sale/purchase/customer_return/supplier_return; returns negative
  by design, `OriginalInvoiceId`), `InvoiceItems` (one row per consumed batch),
  `Payments` (single cash ledger, drawer `SessionId` attribution).
- `StockMovements` (append-only audit; `SourceType`/`SourceId` provenance) and
  `StockCounts` (physical counts). The idempotency pair: the `StockCount` class's
  `PostedMovementId` links to the movement written with `StockMovements.SourceId =
  CountId`.
- `ProductUnits` (one base unit per product + alternative units with `FactorToBase`;
  alternative-unit prices are derived at read time from the product's base price —
  base × factor — and legacy `PricePerUnit` values are never written or read) and
  `ProductBarcodes` (multiple barcodes per product, each bound to a product unit by a
  composite FK; **`IsGenerated` authoritative**; internal codes are permanent
  reservations guarded by `UQ_ProductBarcodes_Barcode_Generated`
  (`WHERE IsGenerated = 1`, independent of `IsActive`, never reissued); manual
  `UQ_ProductBarcodes_Barcode_Active` (`WHERE IsActive=1`, reuse of a deactivated
  non-generated value; `UQ_ProductBarcodes_Product_Barcode`); generated form
  **`YYYYMMNNNNNN`** = store-local `YYYYMM` + 6-digit `NNNNNN`, 12 digits,
  `clsProductService.GenerateInternalBarcodeAsync`/`clsInternalBarcodePolicy`,
  `Upgrade_26`, `clsProductService.EnsureProductBarcodesSchemaAsync`
  (`Upgrade23ProductBarcodes`, `@LockTimeout=60000`, separate startup); allocated
  from the per-month `BarcodeNumberCounters` row (`Period`, `LastNumber` = **last
  allocated, not a count**, 0..999999 `CK_...`, `LastUpdatedAtUtc`
  `SYSUTCDATETIME()`, `@LockTimeout=60000`, `@LockOwner='Transaction'`; lock taken
  in C# + inside the SQL batch; counter update + `IsGenerated=1` insert one
  transaction; rollback rolls back counter; capacity 999999/month, explicit error;
  **store-local `YYYYMM`, not UTC+3**; `BarcodeNumber:YYYYMM`); **legacy `S + yyMMdd + 5 digit`**
  (historical shape `^S\d{11}$`, 12 chars; strict classification = uppercase ASCII
  `S` + 11 ASCII digits under binary collation + valid `yyMMdd` date,
  `clsInternalBarcodePolicy.IsLegacyInternalCode`; `IsGenerated` stored metadata
  remains authoritative) historical-only; Upgrade_25 NEVER auto-classifies by appearance (shape+valid-date is only a human-review candidate signal, not proof of provenance). Unclassified lookalikes remain `IsGenerated = 0` and stay usable; existing `IsGenerated = 1` rows are preserved. Reconcile only by explicit `ProductBarcodeId` (see `docs/database/Inspect_LegacyBarcodeClassification.sql` / `Reconcile_LegacyBarcodeClassification.sql`). Never reissued; **`Upgrade_25` `4–8`-digit policy historical, superseded by `Upgrade_26`**).
- `Expenses`, `POSSessions`, `CashMovements`, `Settings` (key/value, incl.
  `FiscalYearStart`/`FiscalYearClosedOn`/`TaxPercent`/`DefaultCreditLimit`),
  `SystemLogs` (audit), `CreditApprovals` (one manager approval per over-limit
  credit sale; consumed exactly once via CAS inside the checkout transaction;
  `CK_CreditApprovals_GrantPolicy` from Upgrade_18 enforces that a granted row
  represents a real overrun of a POSITIVE limit — legacy violating rows were
  transitioned to `burned`, never deleted).
- Schema source of truth: `SaylDB.sql` (fresh installs only — safety gate aborts if any
  table exists; no DROP statements). Idempotent `Upgrade_09..26` scripts migrate older
  databases; the app also runs idempotent schema upgrades at startup (incl. the
  one-time `Upgrade_16` credit-limit backfill guarded by a `Settings` marker and the
  Upgrade_23/24/25/26 barcode tables, policy and monthly counter).
- Documentation: `docs/database/` (overview, ER model, stored-procedure status).

## 5. Coding patterns
- **DTOs** cross layer boundaries; **partial update**: only sent (non-empty/non-null)
  fields are modified.
- **FEFO:** consumption order is first-expiry-first-out (null expiry last, skip expired
  and quarantined) using `ProgramClock.Today`. **Costing:** COGS comes from the
  consumed batch (`Batches.UnitCost ?? Product.CostPrice` documented reserve); a line
  consuming several batches becomes several `InvoiceItem` rows. Merging into an
  existing batch uses quantity-weighted average cost.
- **Suspended invoices:** suspending reserves stock via `StockReservations` (one row per
  invoice+product) and raises `Inventory.QuantityReserved` only. Completing consumes
  the invoice's own reservation; cancelling releases it; no operation touches another
  invoice's reservations.
- **Idempotency contract:** stock-count posting writes adjustments with
  `SourceType='ManualAdjustment'`, `SourceId=CountId`; before posting a line, check the
  database for an existing movement with that key and skip if found
  (`StockCounts.PostedMovementId` records the link). Never break this contract.
- **Payments:** outstanding per invoice is always computed through
  `clsPaymentAllocation` (`Net + Returns − LinkedPaid − AllocatedGeneral`, oldest-first
  general-payment allocation). Do not invent alternate balance math.
- **Credit limits:** enforcement is centralized in `clsCheckoutService.ProcessPaymentAsync`
  (the single funnel for direct sales and suspended-invoice completion). Semantics:
  `CreditLimit = 0` means credit purchases are prohibited — a HARD non-overridable
  rejection (plain failed Result, never `CreditApprovalRequiredResult`, no approval
  dialog, no `CreditApprovals` record; the only remedy is a manager permanently
  raising the customer's limit). A positive limit permits credit within it. Negative
  limits are invalid data and reject with a clear message. The projected balance
  (`Customers.Balance` ledger read fresh with `UPDLOCK` inside the Serializable
  transaction + atomic `ExecuteUpdateAsync` write) must stay within the limit;
  over-limit credit sales fail with a structured `CreditApprovalRequiredResult`
  (manager approval required — no invoice/debt persisted).
- **Credit approval (manager-only override):** `clsCreditApprovalService` re-authenticates
  the approver through the real login (`clsUsersService.LoginAsync` BCrypt) and requires
  the Admin role (`AppPermissions.IsAdmin`); a mandatory reason is stored. Before
  granting, the service re-validates the caller-supplied snapshot against the database
  (customer exists; zero/negative limit rejected; supplied balance and limit must match
  `Customers.Balance`/`CreditLimit` read with UPDLOCK; projected outstanding recomputed
  and must actually exceed the positive limit; excess recomputed) and persists ONLY the
  server-validated values — forged or stale approval info is rejected. The granted
  `CreditApprovals` row is bound to customer + exact credit amount + balance/limit
  snapshot, and is consumed exactly once (CAS `granted→consumed`) inside the checkout
  transaction after re-checking the binding; a checkout that fails after approval burns
  the approval (`granted→burned`, audit-recorded, never reusable). Approvals never modify
  the customer's permanent `CreditLimit`. UI: `CreditApprovalForm` opened from `PosForm`
  (direct sale) and `SuspendedInvoicesForm` (suspended-invoice completion).

## 6. Implemented services (all of them)
- `clsPartyService`, `clsEmployeeService`, `clsCustomerService`, `clsSupplierService`
- `clsUsersService`: login/logout/password policy/user management (+`clsPermissions`,
  `clsAudit`)
- `clsProductService`: CRUD, barcode lookup, batches, net-available quantity
- `clsRoleService`, `clsExpenseService`, `clsSettingsService`, `clsBackupService`
- `clsStockService`: receive / FEFO sell / manual adjustment / batch transfer
- `clsCheckoutService`: full checkout with suspended invoices
- `clsStockCountService`: count sessions, variance valuation, idempotent posting
- `clsPurchaseService`: purchase invoices (used by `PurchaseForm`)
- `clsPaymentService` (+`clsPaymentAllocation`), `clsReturnService` (customer/supplier),
  `clsPosSessionService`, `clsCashService`
- `clsInvoiceService`: lists, details, print model
- `clsReportService`: daily sales, inventory status, profit (COGS), top selling,
  dashboard, sales trend, expiring batches, profitability, debt ageing, cash flow
- `clsPayrollService`, `clsShiftService`, `clsFiscalYearService`

## 7. Rules for agents and contributors
1. **Business logic and validation belong in the service layer** (`Sayl.Core.Services`).
2. **The DAL (`SaylDbContext` + models) handles persistence and data access only.**
3. **The DAL must never call the API or the UI.** There is no separate API layer
   today; if one is ever introduced, it must not contain business logic, and the DAL
   must never call it.
4. **The UI layer must not contain business logic** — forms validate input format for
   convenience, but the authoritative rules live in services.
5. **Layer dependencies must follow the existing architecture:**
   `Sayl.UI → DependencyInjection → Sayl.Core → Common`. Do not add references that
   skip or invert these edges.
6. **Do not introduce unnecessary layers** (repositories, managers, mediators, CQRS).
   The single-layer service design is deliberate.
7. **Avoid unrelated refactoring.** Change only what the task requires; do not rename
   existing classes or redesign working code.
8. **Stored procedures: none exist.** Keep data-level business logic (raw SQL, app
   locks, CAS transitions) as-is unless a demonstrated defect requires change; any
   such change must state the defect and its test.
9. **Never weaken or remove tests to make builds pass.** Fix the code, or justify the
   test change explicitly.
10. **Update documentation whenever architectural or behavioral changes are made**
    (`README.md`, `Agent.md`, and the relevant `docs/` file).
11. If a database change is needed, tell the owner first and provide an idempotent
    `Upgrade_*.sql` script; never drop data.
12. Write code compatible with EF Core 10 / .NET 10; build WinForms with `UserControl`
    inside the main panel; follow existing naming and Arabic-message conventions.

## 8. Remaining work
See TASK.md and docs/MIGRATION_PLAN.md (DB restore verification, license hardening,
schema follow-ups).


