/*
===========================================================
SaylDB
Full SQL Server Script
Purpose:
- Creates the database
- Creates all tables
- Creates keys and constraints
- Creates useful indexes
Designed for:
- Sales and inventory management system
- Supports customers, suppliers, employees, users and roles
- Tracks stock movements with batch/lot control
NOTE: - Fresh installs ONLY: a safety gate right after USE aborts
        the whole script if any table already exists.
      - No DROP statements exist in this file.
      - Session SET options come first because filtered unique indexes
        (concurrency guards) require them.
      - Technical timestamp defaults (CreatedAt/UpdatedAt/StartedAt) use
        SYSUTCDATETIME() — UTC per the unified time policy (Upgrade_15).
        Business dates (PaymentDate, ExpiryDate, fiscal periods) stay DATE
        with local business meaning.
===========================================================
*/

-----------------------------------------------------------
-- 0) Session options (required for filtered indexes)
-----------------------------------------------------------
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;
GO

-----------------------------------------------------------
-- 1) Create Database
-----------------------------------------------------------
IF DB_ID('SaylDB') IS NULL
BEGIN
    CREATE DATABASE SaylDB;
END
GO

USE SaylDB;
GO

-----------------------------------------------------------
-- SAFETY GATE: fresh installs only. If ANY table already
-- exists the script STOPS here - it never drops anything.
-- (An earlier DROP-block version destroyed a live DB when
--  run against it; this gate is absolute and runs FIRST.)
-----------------------------------------------------------
IF OBJECT_ID('dbo.Parties', 'U') IS NOT NULL
BEGIN
    RAISERROR('SaylDB already contains schema objects. Fresh installs only - DROP the database manually if you really want to rebuild.', 16, 1);
    SET NOEXEC ON;   -- disables execution for ALL remaining batches on this connection
    RETURN;           -- stops this batch; NOEXEC keeps every later batch inert
END
IF OBJECT_ID('dbo.Users', 'U') IS NOT NULL
BEGIN
    RAISERROR('SaylDB already contains schema objects (Users). Fresh installs only.', 16, 1);
    SET NOEXEC ON;
    RETURN;
END
GO

-----------------------------------------------------------
-- 2) Schema tables (no DROP statements anywhere in this
--    file - the safety gate above guarantees fresh-install)
-----------------------------------------------------------

-----------------------------------------------------------
-- 3) Create Parties
--    Base entity for all external parties (customers & suppliers)
-----------------------------------------------------------
CREATE TABLE Parties
(
    PartyId INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    PartyType CHAR(1) NOT NULL,               -- C=Customer, S=Supplier, B=Both
    Name NVARCHAR(150) NOT NULL,
    Phone1 NVARCHAR(20) NULL,
    Phone2 NVARCHAR(20) NULL,
    Email NVARCHAR(150) NULL,
    AddressLine1 NVARCHAR(400) NULL,
    AddressLine2 NVARCHAR(400) NULL,
    Notes NVARCHAR(600) NULL,
    IsActive BIT NOT NULL DEFAULT (1),
    CreatedAt DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME()),
    UpdatedAt DATETIME2 NULL,

    CONSTRAINT CK_Parties_PartyType CHECK (PartyType IN ('C','S','B'))
);

CREATE UNIQUE INDEX parties_email_unique ON Parties(email) WHERE email IS NOT NULL;

-----------------------------------------------------------
-- 4) Create Customers
--    Extends Parties with customer-specific fields
-----------------------------------------------------------
CREATE TABLE Customers
(
    PartyId INT NOT NULL PRIMARY KEY,
    Balance DECIMAL(10,2) NULL DEFAULT (0),
    CreditLimit DECIMAL(10,2) NULL DEFAULT (0),
    CONSTRAINT FK_Customers_PartyId FOREIGN KEY (PartyId) REFERENCES Parties(PartyId)

);

-----------------------------------------------------------
-- 5) Create Suppliers
--    Extends Parties with supplier-specific fields
-----------------------------------------------------------
CREATE TABLE Suppliers
(
    PartyId INT NOT NULL PRIMARY KEY,
    Balance DECIMAL(10,2) NULL DEFAULT (0),
    Category NVARCHAR(100) NULL,
    CONSTRAINT FK_Suppliers_PartyId FOREIGN KEY (PartyId) REFERENCES Parties(PartyId)


);


-----------------------------------------------------------
-- 6) Create Employees
-----------------------------------------------------------
CREATE TABLE Employees
(
    EmployeeId INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    Name NVARCHAR(100) NOT NULL,
    Phone NVARCHAR(20) NULL,
    Email NVARCHAR(150) NULL,
    Salary DECIMAL(10,2) NULL,
    SalaryType NVARCHAR(10) NOT NULL DEFAULT ('monthly'),   -- hourly / daily / monthly
    HireDate DATE NULL,
    ResignDate DATE NULL,                                   -- resignation cutoff for monthly proration
    Address NVARCHAR(400) NULL,
    Status NVARCHAR(20) NOT NULL DEFAULT ('active'),
    Position NVARCHAR(50) NOT NULL,
    Department NVARCHAR(50) NULL,
    CreatedAt DATETIME2 DEFAULT (SYSUTCDATETIME()),

    CONSTRAINT CK_Employees_Status CHECK (Status IN ('active','on_leave','resigned')),
    CONSTRAINT CK_Employees_SalaryType CHECK (SalaryType IN ('hourly','daily','monthly'))
);
GO
-----------------------------------------------------------
-- 7) Create Roles
--    Each user has a single role; roles define permissions
-----------------------------------------------------------
CREATE TABLE Roles
(
    RoleId TINYINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    Name NVARCHAR(100) NOT NULL,
    RoleValue INT NOT NULL,
    IsActive BIT NOT NULL DEFAULT 1,

    CONSTRAINT UQ_Roles_Name UNIQUE (Name)
);
GO

-----------------------------------------------------------
-- 8) Create Users
--    Login accounts; optional link to Employees
-----------------------------------------------------------
CREATE TABLE Users
(
    UserId INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    Username NVARCHAR(50) NOT NULL,
    PasswordHash NVARCHAR(255) NOT NULL,
    EmployeeId INT NULL,
    RoleId TINYINT NOT NULL,
    IsActive bit NOT NULL DEFAULT 1,
    MustChangePassword bit NOT NULL DEFAULT 0,
    CreatedAt DATETIME2 DEFAULT (SYSUTCDATETIME()),

    CONSTRAINT UQ_Users_Username UNIQUE (Username),
    -- one account per employee (filtered: NULL = standalone account, unlimited)
    CONSTRAINT FK_Users_EmployeeId FOREIGN KEY (EmployeeId) REFERENCES Employees(EmployeeId),
    CONSTRAINT FK_Users_RoleId FOREIGN KEY (RoleId) REFERENCES Roles(RoleId)

);
GO
-----------------------------------------------------------
-- 9) Create Products
--    Stock items, services, and manufactured products
-----------------------------------------------------------
CREATE TABLE Products
(
    ProductId INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    Name NVARCHAR(100) NOT NULL,
    Barcode NVARCHAR(50) NULL,
    Unit NVARCHAR(20) NULL,
    Type NVARCHAR(20) NOT NULL,
    BasePrice DECIMAL(10,2) NOT NULL DEFAULT (0),
    CostPrice DECIMAL(10,2) NOT NULL DEFAULT (0),
    ReorderLevel DECIMAL(10,3) NULL DEFAULT (0), -- Upgrade_22: كميات كسرية (3 منازل — وزن/حجم)
    IsActive BIT NOT NULL DEFAULT (1),
    CreatedAt DATETIME2 DEFAULT (SYSUTCDATETIME()),
    
    CONSTRAINT CK_Products_Type CHECK (Type IN ('stock','service','manufactured'))
);
GO
CREATE UNIQUE INDEX UQ_Products_Barcode
ON dbo.Products(Barcode)
WHERE Barcode IS NOT NULL;
GO
-----------------------------------------------------------
-- 10) Create Batches
--     Tracks inventory batches/lots (expiry, batch numbers)
-----------------------------------------------------------
CREATE TABLE Batches
(
    BatchId INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    ProductId INT NOT NULL,
    BatchNumber NVARCHAR(100) NOT NULL,
    ExpiryDate DATE NULL,
    BatchQuantity DECIMAL(10,3) NOT NULL, -- Upgrade_22: كميات كسرية
    UnitCost DECIMAL(10,2) NULL, -- تكلفة الاقتناء التاريخية للوحدة (بعد خصم الشراء) — مصدر COGS
    CreatedAt DATETIME2 DEFAULT (SYSUTCDATETIME()),

    CONSTRAINT FK_Batches_ProductId FOREIGN KEY (ProductId) REFERENCES Products(ProductId),
    CONSTRAINT UQ_Batches_Product_Batch UNIQUE (ProductId, BatchNumber)

);
GO

-----------------------------------------------------------
-- 11) Create Inventory
--     Current stock summary per product (fast read)
-----------------------------------------------------------
CREATE TABLE Inventory
(
    ProductId INT NOT NULL PRIMARY KEY,
    QuantityAvailable DECIMAL(10,3) NULL DEFAULT (0), -- Upgrade_22: كميات كسرية
    QuantityReserved DECIMAL(10,3) NULL DEFAULT (0), -- Upgrade_22: كميات كسرية
    UpdatedAt DATETIME2 DEFAULT (SYSUTCDATETIME()),
    LastCountedAt DATETIME2 NULL,
    CONSTRAINT FK_Inventory_ProductId FOREIGN KEY (ProductId) REFERENCES Products(ProductId)

);
GO

-----------------------------------------------------------
-- 11b) Create ProductUnits
--      وحدات المنتج: صف أساس واحد لكل منتج (IsBase=1, FactorToBase=1)
--      هو المرآة القانونية لـ Product.Unit، ووحدات بديلة اختيارية بعامل
--      تحويل (1 كرتون = 12 حبة). المرحلة 3: مخطط خامل فقط.
--      NO ACTION على المفتاح الأجنبي: اللقطات التاريخية قد تشير للوحدة.
-----------------------------------------------------------
CREATE TABLE ProductUnits
(
    ProductUnitId INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ProductUnits PRIMARY KEY,
    ProductId INT NOT NULL,
    Name NVARCHAR(20) NOT NULL,              -- اسم الوحدة كما يُدخل ويُعرض (نفس عرض Products.Unit)
    FactorToBase DECIMAL(18,6) NOT NULL,     -- 1 وحدة بديلة = FactorToBase وحدة أساس؛ صف الأساس = 1
    IsBase BIT NOT NULL CONSTRAINT DF_ProductUnits_IsBase DEFAULT (0),   -- صف الأساس الوحيد لكل منتج
    PricePerUnit DECIMAL(10,2) NULL,         -- سعر بيع افتراضي اختياري لهذه الوحدة
    IsActive BIT NOT NULL CONSTRAINT DF_ProductUnits_IsActive DEFAULT (1),
    CreatedAt DATETIME2 CONSTRAINT DF_ProductUnits_CreatedAt DEFAULT (SYSUTCDATETIME()),

    CONSTRAINT FK_ProductUnits_Product FOREIGN KEY (ProductId) REFERENCES Products(ProductId),
    CONSTRAINT CK_ProductUnits_Factor CHECK (FactorToBase > 0),
    CONSTRAINT CK_ProductUnits_BaseFactor CHECK (IsBase = 0 OR FactorToBase = 1),
    CONSTRAINT UQ_ProductUnits_Product_Name UNIQUE (ProductId, Name),
    -- Upgrade_24: المرشّح المركّب (منتج، وحدة منتجِه) — يُقيد عليه
    -- FK_ProductBarcodes_Product_Unit فلا يشير باركود إلا لوحدة من وحدات منتجِه
    CONSTRAINT UQ_ProductUnits_Product_UnitId UNIQUE (ProductId, ProductUnitId)
);
GO
-- أساس واحد بالضبط لكل منتج: فهرس فريد مُرشَّح (نمط UQ_Products_Barcode)
CREATE UNIQUE INDEX UQ_ProductUnits_Base
ON dbo.ProductUnits(ProductId)
WHERE IsBase = 1;
GO

-----------------------------------------------------------
-- 11c) Create ProductBarcodes
--      باركودات متعددة لكل منتج (المرحلة 5): كل رمز مرتبط بصف
--      ProductUnits (الوحدة التي يحلّ إليها المسح)، والتراثي =
--      صف الأساس. النص يحفظ الأصفار البادئة (NVARCHAR لا INT).
--      فهرس فريد مركّب (المنتج، الرمز) + فهرس فريد مُرشَّح على
--      الرمز النشط (نمط UQ_ProductUnits_Base) + CHECK مقصوص الأطراف.
-----------------------------------------------------------
CREATE TABLE ProductBarcodes
(
    ProductBarcodeId INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ProductBarcodes PRIMARY KEY,
    ProductId INT NOT NULL,
    ProductUnitId INT NOT NULL,              -- الوحدة التي يحلّ إليها الباركود؛ التراثي = صف الأساس
    Barcode NVARCHAR(50) NOT NULL,           -- نص يحفظ الأصفار البادئة
    IsActive BIT NOT NULL CONSTRAINT DF_ProductBarcodes_IsActive DEFAULT (1),
    CreatedAt DATETIME2 CONSTRAINT DF_ProductBarcodes_CreatedAt DEFAULT (SYSUTCDATETIME()),
    -- Upgrade_25: علم الحجز الدائم للرمز المولَّد آليًا (4→8 أرقام تاريخية؛ السياسة الحالية Upgrade_26: رمز 12 خانة رقمية YYYYMMNNNNNN) —
    -- صف الرمز الداخلي لا يُحذف ولا يُعاد رمزه حتى بعد تعطيل الباركود أو منتجه
    IsGenerated BIT NOT NULL CONSTRAINT DF_ProductBarcodes_IsGenerated DEFAULT (0),

    CONSTRAINT FK_ProductBarcodes_Product FOREIGN KEY (ProductId) REFERENCES Products(ProductId),
    -- Upgrade_24: المفتاح الأجنبي مركّب (منتج، وحدة) → المرشّح المركّب أعلاه —
    -- المحرك يرفض (547) أي صف يشير إلى وحدة ليست من وحدات منتجِه. NO ACTION:
    -- تاريخ الباركود لا يُحذف تسلسليًا عبر الوحدات.
    CONSTRAINT FK_ProductBarcodes_Product_Unit FOREIGN KEY (ProductId, ProductUnitId) REFERENCES ProductUnits(ProductId, ProductUnitId),
    CONSTRAINT CK_ProductBarcodes_Barcode CHECK (Barcode <> N''),
    CONSTRAINT CK_ProductBarcodes_BarcodeTrim CHECK (Barcode = LTRIM(RTRIM(Barcode))),
    CONSTRAINT UQ_ProductBarcodes_Product_Barcode UNIQUE (ProductId, Barcode)
);
GO
-- فهرس فريد مُرشَّح: الرمز النشط لا يظهر على منتجَين اثنين مطلقًا —
-- صفوف IsActive = 0 معفاة (تاريخ مُعطَّل لا يعترض إعادة استخدام الرمز)
CREATE UNIQUE INDEX UQ_ProductBarcodes_Barcode_Active
ON dbo.ProductBarcodes(Barcode)
WHERE IsActive = 1;
GO

CREATE INDEX IX_ProductBarcodes_Product ON ProductBarcodes(ProductId);
GO

-- Upgrade_25: فهرس فريد مُرشَّح للرموز الداخلية المولَّدة — بلا شرط
-- IsActive: المعطَّل محجوز أيضًا فلا يتكرر رمز داخلي مطلقًا (المحرك
-- سلطة التفرّد النهائية خلف قفل التخصيص التطبيقي sp_getapplock).
CREATE UNIQUE INDEX UQ_ProductBarcodes_Barcode_Generated
ON dbo.ProductBarcodes(Barcode)
WHERE IsGenerated = 1;
GO

-- Upgrade_25: فهرس البحث — فحص «هل الرمز مشغول؟» في حلقة التخصيص
-- seek لا scan (لا مسح جدول كامل لكل رمز مولَّد).
CREATE INDEX IX_ProductBarcodes_Barcode ON ProductBarcodes(Barcode);
GO

-----------------------------------------------------------
-- 12) Create Invoices
--     Unified table for sales, purchases and returns
-----------------------------------------------------------
CREATE TABLE Invoices
(
    InvoiceId INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    Type NVARCHAR(20) NOT NULL,
    Status NVARCHAR(20) NOT NULL DEFAULT ('completed'),
    PaymentStatus NVARCHAR(20) NOT NULL DEFAULT ('unpaid'),
    PartyType CHAR(1) NULL,
    PartyId INT NULL,
    UserId INT NOT NULL,
    SessionId INT NULL,
    OriginalInvoiceId INT NULL,
    TotalAmount DECIMAL(10,2) NOT NULL DEFAULT (0),
    DiscountAmount DECIMAL(10,2) NOT NULL DEFAULT (0),
    TaxAmount DECIMAL(10,2) NOT NULL DEFAULT (0),
    NetAmount DECIMAL(10,2) NOT NULL DEFAULT (0),
    Notes NVARCHAR(MAX) NULL,
    CreatedAt DATETIME2 DEFAULT (SYSUTCDATETIME()),
    -- Upgrade_19: الرقم التجاري السنوي المشترك لكل أنواع الفواتير — NOT NULL
    -- هيكليًا: المولّد يسنده داخل معاملة كل عملية إنتاج، والفهرس الفريد
    -- العادي بالأسفل يمنع تكرار الرقم عبر كل الصفوف.
    InvoiceNumber NVARCHAR(32) NOT NULL,

    CONSTRAINT CK_Invoices_Type CHECK (Type IN ('sale','purchase','customer_return','supplier_return')),
    CONSTRAINT CK_Invoices_Status CHECK (Status IN ('completed','suspended','cancelled')),
    CONSTRAINT CK_Invoices_PaymentStatus CHECK (PaymentStatus IN ('unpaid','partial','paid')),
    CONSTRAINT CK_Invoices_PartyType CHECK (PartyType IS NULL OR PartyType IN ('C','S')),

    CONSTRAINT FK_Invoices_PartyId FOREIGN KEY (PartyId) REFERENCES Parties(PartyId),
    CONSTRAINT FK_Invoices_UserId FOREIGN KEY (UserId) REFERENCES Users(UserId),
    CONSTRAINT FK_Invoices_OriginalInvoiceId FOREIGN KEY (OriginalInvoiceId) REFERENCES Invoices(InvoiceId)

);
GO

-----------------------------------------------------------
-- 13) Create InvoiceItems
--     Line items of an invoice; batch linkage optional
-----------------------------------------------------------
CREATE TABLE InvoiceItems
(
    InvoiceItemId INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    InvoiceId INT NOT NULL,
    ProductId INT NOT NULL,
    Quantity DECIMAL(10,3) NOT NULL DEFAULT (1), -- Upgrade_22: كميات كسرية (بوحدة الأساس)
    BatchId INT NULL,
    ItemPrice DECIMAL(10,2) NOT NULL,
    ItemCost DECIMAL(10,2) NULL,
    -- Upgrade_21: لقطات وحدة الإدخال — NULL = صف إرثي/وحدة أساس (لا تُختلق تاريخيًا)
    UnitName NVARCHAR(20) NULL,              -- الوحدة كما أُدخلت ('كرتون')
    UnitFactorToBase DECIMAL(18,6) NULL,     -- عامل التحويل لحظة الحركة
    EnteredQuantity DECIMAL(10,3) NULL,      -- الكمية كما أُدخلت في وحدة الإدخال
    ProductUnitId INT NULL,                  -- مؤشر اختياري للتقارير — ليس حمولة حرجة

    CONSTRAINT FK_InvoiceItems_InvoiceId FOREIGN KEY (InvoiceId) REFERENCES Invoices(InvoiceId),
    CONSTRAINT FK_InvoicesItems_ProductId FOREIGN KEY (ProductId) REFERENCES Products(ProductId),
    CONSTRAINT FK_InvoicesItems_BatchId FOREIGN KEY (BatchId) REFERENCES Batches(BatchId),
    CONSTRAINT FK_ProductUnits_ProductUnitId FOREIGN KEY (ProductUnitId) REFERENCES ProductUnits(ProductUnitId)
);
GO

-----------------------------------------------------------
-- 13b) Create StockReservations
--      Per-invoice stock reservations for suspended invoices:
--      one row per (invoice, product) — the owner of a hold.
--      Inventory.QuantityReserved stays the aggregate (sum of these rows).
-----------------------------------------------------------
CREATE TABLE StockReservations
(
    ReservationId INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    InvoiceId INT NOT NULL,
    ProductId INT NOT NULL,
    Quantity DECIMAL(10,3) NOT NULL DEFAULT (1), -- Upgrade_22: كميات كسرية
    CreatedAt DATETIME2 DEFAULT (SYSUTCDATETIME()),

    CONSTRAINT FK_StockReservations_InvoiceId FOREIGN KEY (InvoiceId) REFERENCES Invoices(InvoiceId),
    CONSTRAINT FK_StockReservations_ProductId FOREIGN KEY (ProductId) REFERENCES Products(ProductId),
    CONSTRAINT CK_StockReservations_Quantity CHECK (Quantity > 0)
);
GO

CREATE UNIQUE INDEX UQ_StockReservations_Invoice_Product
    ON StockReservations(InvoiceId, ProductId);
GO

CREATE INDEX IX_StockReservations_ProductId
    ON StockReservations(ProductId);
GO

-----------------------------------------------------------
-- 13c) Create CreditApprovals
--      Durable record of one manager approval for a credit sale
--      that exceeds the customer's limit. Consumed exactly once
--      (CAS transition granted -> consumed) inside the checkout
--      transaction; burned = approval granted but checkout failed
--      (kept as audit, never reusable). Does NOT change the
--      customer's permanent CreditLimit.
-----------------------------------------------------------
CREATE TABLE CreditApprovals
(
    ApprovalId INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    CustomerId INT NOT NULL,
    ManagerUserId INT NOT NULL,
    ConsumedByInvoiceId INT NULL,
    CurrentOutstanding DECIMAL(10,2) NOT NULL,
    CreditLimit DECIMAL(10,2) NOT NULL,
    NewCreditAmount DECIMAL(10,2) NOT NULL,
    ProjectedOutstanding DECIMAL(10,2) NOT NULL,
    ExcessAmount DECIMAL(10,2) NOT NULL,
    Reason NVARCHAR(500) NOT NULL,
    Status NVARCHAR(10) NOT NULL DEFAULT (N'granted'),
    ApprovedAtUtc DATETIME2 DEFAULT (SYSUTCDATETIME()),
    ConsumedAtUtc DATETIME2 NULL,

    CONSTRAINT CK_CreditApprovals_Status CHECK (Status IN (N'granted', N'consumed', N'burned')),
    CONSTRAINT CK_CreditApprovals_Reason CHECK (LEN(Reason) >= 2),
    CONSTRAINT CK_CreditApprovals_Amounts CHECK (
        NewCreditAmount > 0 AND ExcessAmount > 0
        AND ProjectedOutstanding = CurrentOutstanding + NewCreditAmount),
    -- Upgrade_18: grant policy — a granted approval MUST represent a real
    -- overrun of a POSITIVE limit (zero limit = absolute prohibition a
    -- manager can never override; negative = invalid data). Status-conditional
    -- on purpose: historical consumed/burned audit rows are never rewritten.
    CONSTRAINT CK_CreditApprovals_GrantPolicy CHECK (
        Status <> N'granted'
        OR (CreditLimit > 0
            AND NewCreditAmount > 0
            AND ProjectedOutstanding = CurrentOutstanding + NewCreditAmount
            AND ProjectedOutstanding > CreditLimit
            AND ExcessAmount = ProjectedOutstanding - CreditLimit)),
    CONSTRAINT FK_CreditApprovals_CustomerId FOREIGN KEY (CustomerId) REFERENCES Customers(PartyId),
    CONSTRAINT FK_CreditApprovals_ManagerUserId FOREIGN KEY (ManagerUserId) REFERENCES Users(UserId),
    CONSTRAINT FK_CreditApprovals_ConsumedByInvoiceId FOREIGN KEY (ConsumedByInvoiceId) REFERENCES Invoices(InvoiceId)
);
GO

CREATE INDEX IX_CreditApprovals_CustomerId ON CreditApprovals(CustomerId);
GO

CREATE INDEX IX_CreditApprovals_Status ON CreditApprovals(Status);
GO

CREATE INDEX IX_CreditApprovals_ManagerUserId ON CreditApprovals(ManagerUserId);
GO

-- One consumption per invoice: engine-level barrier above the CAS transition
CREATE UNIQUE INDEX UQ_CreditApprovals_ConsumedByInvoice
    ON CreditApprovals(ConsumedByInvoiceId) WHERE ConsumedByInvoiceId IS NOT NULL;
GO

-----------------------------------------------------------
-- 13d) Create InvoiceNumberCounters (Upgrade_19)
--      Annual commercial invoice numbering: one counter row
--      per program year (UTC+3) shared across ALL FOUR
--      invoice types (sale/purchase/customer_return/supplier_return).
--      LastIssuedNumber = highest sequence issued in that
--      year; the runtime generator reads it and advances it,
--      and Upgrade_19 seeds it above the highest preserved
--      suffix so re-runs never collide.
-----------------------------------------------------------
CREATE TABLE InvoiceNumberCounters
(
    NumberYear INT NOT NULL PRIMARY KEY,
    LastIssuedNumber BIGINT NOT NULL DEFAULT (0),
    LastUpdatedAtUtc DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME())
);
GO

-----------------------------------------------------------
-- 13e) Create BarcodeNumberCounters (Upgrade_26)
--      Monthly internal barcode sequence YYYYMMNNNNNN: one
--      counter row per store-local month (Period 'YYYYMM'
--      primary key) shared across ALL terminals. LastNumber
--      = highest sequence allocated in that month; the
--      runtime generator advances it inside the allocation
--      transaction (app lock 'BarcodeNumber:YYYYMM') so a
--      rolled-back insertion rolls the counter back too.
--      Capacity 999999 per month: exhaustion is an explicit
--      business error, never a wraparound.
-----------------------------------------------------------
CREATE TABLE BarcodeNumberCounters
(
    Period CHAR(6) NOT NULL
        CONSTRAINT PK_BarcodeNumberCounters PRIMARY KEY,
    LastNumber INT NOT NULL
        CONSTRAINT DF_BarcodeNumberCounters_LastNumber DEFAULT (0)
        CONSTRAINT CK_BarcodeNumberCounters_Number
            CHECK (LastNumber BETWEEN 0 AND 999999),
    LastUpdatedAtUtc DATETIME2(3) NOT NULL
        CONSTRAINT DF_BarcodeNumberCounters_UpdatedAt DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT CK_BarcodeNumberCounters_Period
        CHECK (Period LIKE '[0-9][0-9][0-9][0-9][0-9][0-9]'
               AND SUBSTRING(Period, 5, 2) BETWEEN '01' AND '12'
               AND SUBSTRING(Period, 1, 4) BETWEEN '2000' AND '2099')
);
GO

-- Duplicates of a completed number are engine-barred; unnumbered (NULL)
-- rows stay free until the migration/generator assigns them.
CREATE UNIQUE INDEX UQ_Invoices_InvoiceNumber
    ON Invoices(InvoiceNumber);
GO

-----------------------------------------------------------
-- 14) Create Payments
--     Records incoming/outgoing payments; links to invoice or party
-----------------------------------------------------------
CREATE TABLE Payments
(
    PaymentId INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    Type NVARCHAR(10) NOT NULL,              -- 'income' or 'outcome'
    InvoiceId INT NULL,
    PartyType CHAR(1) NOT NULL,                  -- 'C' or 'S' when no invoice
    PartyId INT NULL,                        -- refers to Parties.PartyId
    Amount DECIMAL(10,2) NOT NULL,
    PaymentDate DATE NOT NULL,
    PaymentMethod NVARCHAR(50) NOT NULL,
    Notes NVARCHAR(MAX) NULL,
    CreatedAt DATETIME2 DEFAULT (SYSUTCDATETIME()),

    -- Cash-drawer attribution (VULN-05): the POS session that physically
    -- received/paid this payment. May differ from the invoice's session
    -- (suspended resume in a later shift, return processed today for an
    -- old sale). NULL = no session / pre-migration rows (session reports
    -- fall back to the invoice's session for those).
    SessionId INT NULL,

    CONSTRAINT CK_Payments_Type CHECK (Type IN ('income','outcome')),
    CONSTRAINT FK_Payments_InvoiceId FOREIGN KEY (InvoiceId) REFERENCES Invoices(InvoiceId),
    CONSTRAINT FK_Payments_PartyId FOREIGN KEY (PartyId) REFERENCES Parties(PartyId),
    CONSTRAINT CK_Payments_PartyType CHECK (PartyType IN ('C','S')),
    CONSTRAINT CK_Payments_Amount CHECK (Amount > 0)

);
GO

-----------------------------------------------------------
-- 15) Create StockMovements
--     Audit log of every stock change
-----------------------------------------------------------
CREATE TABLE StockMovements
(
    MovementId INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    ProductId INT NOT NULL,
    MovementType NVARCHAR(30) NOT NULL,
    Quantity DECIMAL(10,3) NOT NULL,         -- positive in, negative out (Upgrade_22: كسرية)
    SourceType VARCHAR(50) NOT NULL,         -- 'Invoice', 'ManualAdjustment', etc.
    SourceId INT NULL,
    BatchId INT NULL,
    CreatedAt DATETIME2 DEFAULT (SYSUTCDATETIME()),

    CONSTRAINT CK_StockMovements_MovementType CHECK (MovementType IN (
        'purchase','sale','customer_return','supplier_return','adjustment_in','adjustment_out'
    )),
    CONSTRAINT FK_StockMovements_ProductId FOREIGN KEY (ProductId) REFERENCES Products(ProductId),
    CONSTRAINT FK_StockMovements_BatchId FOREIGN KEY (BatchId) REFERENCES Batches(BatchId)

);
GO

-- فهرس فحص idempotency لترحيل الجرد: الحركات المرتبطة بسطور الجرد
-- (SourceType = 'ManualAdjustment' مع SourceId = CountId) — Upgrade_13
CREATE NONCLUSTERED INDEX IX_StockMovements_ManualAdjustmentSource
    ON StockMovements(SourceId)
    WHERE SourceType = 'ManualAdjustment' AND SourceId IS NOT NULL;
GO

-----------------------------------------------------------
-- 16) Create Expenses
--     Operational costs (rent, utilities, etc.)
-----------------------------------------------------------
CREATE TABLE Expenses
(
    ExpenseId INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    Description NVARCHAR(255) NOT NULL,
    Amount DECIMAL(10,2) NOT NULL,
    ExpenseDate DATE NOT NULL,
    Category NVARCHAR(50) NULL,
    Notes NVARCHAR(MAX) NULL,
    UserId INT NULL,
    CreatedAt DATETIME2 DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT CK_Expenses_Amount CHECK (Amount > 0),
    CONSTRAINT FK_Expenses_UserId FOREIGN KEY (UserId) REFERENCES Users(UserId)
);
GO

-----------------------------------------------------------
-- 17) Create SystemLogs
--     User activity tracking
-----------------------------------------------------------
CREATE TABLE SystemLogs
(
    LogId INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    -- Upgrade_14: NULL مسموح — محاولات الدخول الفاشلة باسم مستخدم غير معروف
    -- تُدقَّق بلا فاعل (كاشف تصيّد بيانات الدخول). FK يبقى قائمًا على القيمة إن وُجدت.
    UserId INT NULL,
    Action NVARCHAR(100) NOT NULL,
    Details NVARCHAR(MAX) NULL,
    CreatedAt DATETIME2 NULL CONSTRAINT DF_SystemLogs_CreatedAt DEFAULT (SYSUTCDATETIME()),

    CONSTRAINT FK_SystemLogs_UserId FOREIGN KEY (UserId) REFERENCES Users(UserId)
);
GO

-----------------------------------------------------------
-- 18) Create POSSessions
--     Cash drawer sessions for POS operations
-----------------------------------------------------------
CREATE TABLE POSSessions
(
    SessionId INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    UserId INT NOT NULL,
    OpeningAmount DECIMAL(10,2) NOT NULL,
    ClosingAmount DECIMAL(10,2) NULL,
    ExpectedAmount DECIMAL(10,2) NULL,
    StartedAt DATETIME2  DEFAULT (SYSUTCDATETIME()),
    ClosedAt DATETIME2 NULL,
    Status NVARCHAR(10) DEFAULT ('open'),

    CONSTRAINT CK_POSSessions_Status CHECK (Status IN ('open','closed')),
    CONSTRAINT FK_POSSessions_UserId FOREIGN KEY (UserId) REFERENCES Users(UserId)
    
);
GO
-----------------------------------------------------------
-- 19) Link Invoices to POS Sessions
--     Added after POSSessions creation (forward reference)
-----------------------------------------------------------
ALTER TABLE Invoices
    ADD CONSTRAINT FK_Invoices_SessionId FOREIGN KEY (SessionId) REFERENCES POSSessions(SessionId);
GO
ALTER TABLE Payments
    ADD CONSTRAINT FK_Payments_SessionId FOREIGN KEY (SessionId) REFERENCES POSSessions(SessionId);
GO
-----------------------------------------------------------
-- 19a) Create Settings
--      App configuration (store info, VAT, receipt, backup)
-----------------------------------------------------------
CREATE TABLE Settings
(
    SettingKey   NVARCHAR(100)  NOT NULL CONSTRAINT PK_Settings PRIMARY KEY,
    SettingValue NVARCHAR(MAX)  NULL,
    UpdatedAt    DATETIME       NULL CONSTRAINT DF_Settings_UpdatedAt DEFAULT (SYSUTCDATETIME())
);
GO
-----------------------------------------------------------
-- 19b) Create CashMovements
--      Cash in/out during POS sessions
-----------------------------------------------------------
CREATE TABLE CashMovements
(
    MovementId   INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_CashMovements PRIMARY KEY,
    SessionId    INT           NULL,
    MovementType CHAR(1)       NOT NULL CONSTRAINT CK_CashMovements_Type CHECK (MovementType IN ('I','O')),
    Amount       DECIMAL(10,2) NOT NULL CONSTRAINT DF_CashMovements_Amount DEFAULT (0),
    Reason       NVARCHAR(255) NULL,
    UserId       INT           NOT NULL,
    CreatedAt    DATETIME      NULL CONSTRAINT DF_CashMovements_CreatedAt DEFAULT (SYSUTCDATETIME()),

    CONSTRAINT FK_CashMovements_SessionId FOREIGN KEY (SessionId) REFERENCES POSSessions(SessionId),
    CONSTRAINT FK_CashMovements_UserId    FOREIGN KEY (UserId)    REFERENCES Users(UserId)
);
GO
-----------------------------------------------------------
-- 20) Create Shifts
--     Shift DEFINITIONS ONLY (expected schedule, not attendance)
-----------------------------------------------------------
CREATE TABLE Shifts
(
    ShiftId INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    Name NVARCHAR(50) NOT NULL,
    StartTime TIME NOT NULL,
    EndTime TIME NOT NULL,          -- End < Start = crosses midnight (night shift)
    Notes NVARCHAR(255) NULL,

    CONSTRAINT UQ_Shifts_Name UNIQUE (Name),
    CONSTRAINT CK_Shifts_Times CHECK (StartTime <> EndTime)
);
GO
-----------------------------------------------------------
-- 21) Create EmployeeShifts
--     Shift assignment per employee per weekday (bitmask: Sun=1..Sat=64)
-----------------------------------------------------------
CREATE TABLE EmployeeShifts
(
    EmployeeShiftId INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    EmployeeId INT NOT NULL,
    ShiftId INT NOT NULL,
    DaysOfWeek TINYINT NOT NULL,               -- bitmask 1..127 (bit0=Sunday .. bit6=Saturday)
    EffectiveFrom DATE NOT NULL,
    EffectiveTo DATE NULL,                      -- NULL = open-ended

    CONSTRAINT FK_EmployeeShifts_EmployeeId FOREIGN KEY (EmployeeId) REFERENCES Employees(EmployeeId),
    CONSTRAINT FK_EmployeeShifts_ShiftId FOREIGN KEY (ShiftId) REFERENCES Shifts(ShiftId),
    CONSTRAINT CK_EmployeeShifts_Days CHECK (DaysOfWeek BETWEEN 1 AND 127),
    CONSTRAINT UQ_EmployeeShifts_Active UNIQUE (EmployeeId, ShiftId, EffectiveFrom)
);
GO
-----------------------------------------------------------
-- 22) Create OfficialHolidays
--     Paid official holidays (affect daily payroll; annual = recurring)
-----------------------------------------------------------
CREATE TABLE OfficialHolidays
(
    HolidayId INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    Name NVARCHAR(100) NOT NULL,
    HolidayDate DATE NOT NULL,
    DurationDays INT NOT NULL DEFAULT (1),
    IsAnnual BIT NOT NULL DEFAULT (0),

    CONSTRAINT CK_OfficialHolidays_Duration CHECK (DurationDays >= 1)
);
GO
-----------------------------------------------------------
-- 23) Create PayrollRecords
--     Payroll per employee per period; paying creates a linked Expense
-----------------------------------------------------------
CREATE TABLE PayrollRecords(
    PayrollId INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    EmployeeId INT NOT NULL,
    PeriodFrom DATE NOT NULL,
    PeriodTo DATE NOT NULL,
    SalaryType NVARCHAR(10) NOT NULL,           -- snapshot of employee type at generation
    WorkedUnits DECIMAL(10,2) NOT NULL DEFAULT (0),   -- hours (hourly) or days (daily)
    HolidayUnits DECIMAL(10,2) NOT NULL DEFAULT (0), -- paid holiday days (daily)
    Rate DECIMAL(10,2) NOT NULL DEFAULT (0),
    Gross DECIMAL(10,2) NOT NULL DEFAULT (0),
    Deductions DECIMAL(10,2) NOT NULL DEFAULT (0),
    Additions DECIMAL(10,2) NOT NULL DEFAULT (0),
    Net DECIMAL(10,2) NOT NULL DEFAULT (0),
    Status NVARCHAR(10) NOT NULL DEFAULT ('pending'),  -- pending / paid
    PaidAt DATETIME2 NULL,
    ExpenseId INT NULL,                         -- linked expense created on payment
    Notes NVARCHAR(255) NULL,
    CreatedAt DATETIME2 DEFAULT (SYSUTCDATETIME()),

    CONSTRAINT FK_PayrollRecords_EmployeeId FOREIGN KEY (EmployeeId) REFERENCES Employees(EmployeeId),
    CONSTRAINT FK_PayrollRecords_ExpenseId FOREIGN KEY (ExpenseId) REFERENCES Expenses(ExpenseId),
    CONSTRAINT CK_PayrollRecords_Period CHECK (PeriodTo >= PeriodFrom),
    CONSTRAINT CK_PayrollRecords_Status CHECK (Status IN ('pending','paid')),
    CONSTRAINT CK_PayrollRecords_Net CHECK (Net >= 0),
    CONSTRAINT UQ_PayrollRecords_Employee_Period UNIQUE (EmployeeId, PeriodFrom, PeriodTo) -- idempotent generation
);
GO
-----------------------------------------------------------
-- 24) Create StockCounts
--     Physical inventory count lines: book snapshot vs counted, posted via stock adjustment
-----------------------------------------------------------
CREATE TABLE StockCounts
(
    CountId INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    CountSessionId INT NOT NULL,              -- one physical count session (same value for all lines)
    ProductId INT NOT NULL,
    ProductName NVARCHAR(100) NOT NULL,      -- snapshot of product name at count time
    BookQuantity DECIMAL(10,3) NOT NULL,     -- system quantity snapshot at session start (Upgrade_22: كسرية)
    CountedQuantity DECIMAL(10,3) NULL,      -- actual counted (null = not counted yet)
    UnitCost DECIMAL(10,2) NOT NULL DEFAULT (0),
    IsPosted BIT NOT NULL DEFAULT (0),       -- difference applied to inventory?
    CountedBy INT NOT NULL,
    CreatedAt DATETIME2 DEFAULT (SYSUTCDATETIME()),
    CountedAt DATETIME2 NULL,                -- moment this specific line was physically counted
    BookQuantityAtCount DECIMAL(10,3) NULL,  -- system quantity at the moment of counting (snapshot)
    PostedMovementId INT NULL,               -- idempotency: StockMovement created by posting this line

    CONSTRAINT FK_StockCounts_ProductId FOREIGN KEY (ProductId) REFERENCES Products(ProductId)
);
GO
-- جلسة جرد مفتوحة واحدة لكل منتج: فهرس فريد مُرشَّح (السطور غير المرحّلة فقط)
-- — حاجز قاعدي ضد جلستَي جرد متوازيتين لنفس المنتج
CREATE UNIQUE INDEX UQ_StockCounts_OpenProduct ON StockCounts(ProductId) WHERE IsPosted = 0;
GO
-----------------------------------------------------------
-- 20) Create Indexes for Performance
-----------------------------------------------------------

-- Parties
CREATE INDEX IX_Parties_PartyType ON Parties(PartyType);
CREATE INDEX IX_Parties_Name ON Parties(Name);
CREATE INDEX IX_Parties_Email ON Parties(Email);

-- Customers
CREATE INDEX IX_Customers_Balance ON Customers(Balance);

-- Suppliers
CREATE INDEX IX_Suppliers_Balance ON Suppliers(Balance);
CREATE INDEX IX_Suppliers_Category ON Suppliers(Category);

-- Employees
CREATE INDEX IX_Employees_Status ON Employees(Status);
CREATE INDEX IX_Employees_Department ON Employees(Department);

-- EmployeeShifts
CREATE INDEX IX_EmployeeShifts_EmployeeId ON EmployeeShifts(EmployeeId);

-- OfficialHolidays
CREATE INDEX IX_OfficialHolidays_Date ON OfficialHolidays(HolidayDate);

-- PayrollRecords
CREATE INDEX IX_PayrollRecords_EmployeeId ON PayrollRecords(EmployeeId);
CREATE INDEX IX_PayrollRecords_Status ON PayrollRecords(Status);
CREATE INDEX IX_PayrollRecords_Period ON PayrollRecords(PeriodFrom, PeriodTo);

-- StockCounts
CREATE INDEX IX_StockCounts_SessionId ON StockCounts(CountSessionId);
CREATE INDEX IX_StockCounts_ProductId ON StockCounts(ProductId);

-- Users
CREATE INDEX IX_Users_RoleId ON Users(RoleId);
-- one account per linked employee (standalone NULL accounts excluded)
CREATE UNIQUE INDEX UX_Users_OnePerEmployee ON Users(EmployeeId) WHERE EmployeeId IS NOT NULL;

-- Products
CREATE INDEX IX_Products_Type ON Products(Type);
CREATE INDEX IX_Products_Barcode ON Products(Barcode);


-- Batches
CREATE INDEX IX_Batches_ProductId ON Batches(ProductId);
CREATE INDEX IX_Batches_ExpiryDate ON Batches(ExpiryDate);
CREATE INDEX IX_Batches_BatchNumber ON Batches(BatchNumber);

-- Inventory
CREATE INDEX IX_Inventory_QuantityAvailable ON Inventory(QuantityAvailable);

-- Invoices 
-- C5: مؤشر مُغطي — كان (Type, Status) بلا CreatedAt وشاشة الفواتير تصفّح بالتاريخ دائمًا
CREATE INDEX IX_Invoices_Type_Status_CreatedAt ON Invoices(Type, Status, CreatedAt);
CREATE INDEX IX_Invoices_PartyType_PartyId ON Invoices(PartyType, PartyId);
CREATE INDEX IX_Invoices_UserId ON Invoices(UserId);
CREATE INDEX IX_Invoices_SessionId ON Invoices(SessionId);
CREATE INDEX IX_Invoices_OriginalInvoiceId ON Invoices(OriginalInvoiceId);
CREATE INDEX IX_Invoices_CreatedAt ON Invoices(CreatedAt);

-- InvoiceItems
CREATE INDEX IX_InvoiceItems_InvoiceId ON InvoiceItems(InvoiceId);
CREATE INDEX IX_InvoiceItems_ProductId ON InvoiceItems(ProductId);
CREATE INDEX IX_InvoiceItems_BatchId ON InvoiceItems(BatchId);
-- Upgrade_21: مؤشر وحدة الإدخال — الصفوف الجديدة فقط (الإرثي ProductUnitId = NULL)
CREATE INDEX IX_InvoiceItems_ProductUnitId ON InvoiceItems(ProductUnitId) WHERE ProductUnitId IS NOT NULL;

-- ProductUnits
CREATE INDEX IX_ProductUnits_Product ON ProductUnits(ProductId);

-- Payments
CREATE INDEX IX_Payments_InvoiceId ON Payments(InvoiceId);
CREATE INDEX IX_Payments_PartyType_PartyId ON Payments(PartyType, PartyId);
CREATE INDEX IX_Payments_PaymentDate ON Payments(PaymentDate);
CREATE INDEX IX_Payments_SessionId ON Payments(SessionId);

-- StockMovements
CREATE INDEX IX_StockMovements_ProductId ON StockMovements(ProductId);
CREATE INDEX IX_StockMovements_MovementType ON StockMovements(MovementType);
CREATE INDEX IX_StockMovements_BatchId ON StockMovements(BatchId);

-- SystemLogs
CREATE INDEX IX_SystemLogs_UserId ON SystemLogs(UserId);

-- Expenses
CREATE INDEX IX_Expenses_ExpenseDate ON Expenses(ExpenseDate);
CREATE INDEX IX_Expenses_UserId ON Expenses(UserId);

-- POSSessions
CREATE INDEX IX_POSSessions_UserId ON POSSessions(UserId);
CREATE INDEX IX_POSSessions_Status ON POSSessions(Status);

-- CashMovements
CREATE INDEX IX_CashMovements_SessionId ON CashMovements(SessionId);
CREATE INDEX IX_CashMovements_UserId ON CashMovements(UserId);
CREATE INDEX IX_CashMovements_CreatedAt ON CashMovements(CreatedAt);

-----------------------------------------------------------
-- Concurrency guards: one open POS session per user.
-- Filtered unique index — enforced by the database engine,
-- protects against double-click / parallel open requests
-- even when the application check (AnyAsync) is bypassed.
-- (session SET options were applied at the top of this script)
-----------------------------------------------------------
CREATE UNIQUE INDEX UX_POSSessions_OneOpenPerUser
    ON POSSessions(UserId)
    WHERE Status = 'open';
GO

-----------------------------------------------------------
-- Financial amount guards (VULN-02/06, defense-in-depth
-- under the service-level validation):
--   1) sale/purchase invoices can never have a negative net
--      (return invoices are negative BY DESIGN and excluded);
--   2) party balances can never go negative.
-----------------------------------------------------------
ALTER TABLE Invoices
    ADD CONSTRAINT CK_Invoices_NonNegativeNet
    CHECK ([Type] IN ('customer_return', 'supplier_return') OR NetAmount >= 0);
GO

ALTER TABLE Suppliers
    ADD CONSTRAINT CK_Suppliers_NonNegativeBalance CHECK (Balance >= 0);
GO

ALTER TABLE Customers
    ADD CONSTRAINT CK_Customers_NonNegativeBalance CHECK (Balance >= 0);
GO
-----------------------------------------------------------
-- 25) Seed data (minimum for a fresh install to boot)
--     Roles + one demo stock product — NO accounts are seeded (VULN-47):
--     on first launch with zero active users the app creates the default
--     admin (admin) and forces a password change at first sign-in.
-----------------------------------------------------------

-- Roles (bitmask values — see AppPermissions.cs: admin=4095, cashier=0, accountant=508)
-- Fixed roles are IsActive=1 and protected from edit/deactivate in the service layer.
INSERT INTO Roles (Name, RoleValue, IsActive) VALUES
(N'مدير النظام', 4095, 1),
(N'كاشير', 0, 1),
(N'محاسب', 508, 1);

-- Demo stock product (delete after real catalog import)
INSERT INTO Products (Name, Barcode, Unit, Type, BasePrice, CostPrice, ReorderLevel, IsActive, CreatedAt)
VALUES (N'منتج تجريبي', N'6281002123450', N'قطعة', 'stock', 12.50, 6.00, 5, 1, GETUTCDATE());

-- Upgrade_20 (CONFIG-ONLY): صف الأساس الوحيد للمنتج التجريبي — المرآة القانونية لـ Product.Unit
INSERT INTO ProductUnits (ProductId, Name, FactorToBase, IsBase, IsActive)
VALUES (SCOPE_IDENTITY(), ISNULL(NULLIF(LTRIM(RTRIM(N'قطعة')), N''), N'وحدة'), 1, 1, 1);

-- Opening inventory for the demo product
INSERT INTO Inventory (ProductId, QuantityAvailable, QuantityReserved, UpdatedAt)

VALUES (SCOPE_IDENTITY(), 500, 0, GETUTCDATE());

-- Upgrade_23: ترحيل الباركود الإرثي — رمز المنتج التجريبي يُربط بصف الأساس
-- (نفس INSERT لسكربت Upgrade_23_ProductBarcodes.sql — توأم تعريفي حرفي).
-- مقصودًا بعد INSERT المخزون أعلاه: SCOPE_IDENTITY() في هذه الدفعة يظل
-- معناه كما كان قبل هذه المرحلة (آخر INSERT هوية هو المخزون).
-- Preflight (توأم السكربت): التركيب الجديد لا رموزًا قائمة له (الجدول فارغ
-- هنا) فاصطدام مرشَّح-مع-قائم مستحيل، لكن منتجَين بترميز مرجعي بذرِيّ
-- يتطابقان بعد قصّ الأطراف كان الثاني منهما سينتهك فهرس التفرّد — الكشف
-- قبل الإدخال برسالة تسمّي القيم والمعرفات (لا اختيار صامت).
DECLARE @pbSeedConflicts nvarchar(max) = N'';
SELECT @pbSeedConflicts = @pbSeedConflicts
    + CASE WHEN @pbSeedConflicts = N'' THEN N'' ELSE N'; ' END
    + N'''' + LTRIM(RTRIM(p.Barcode)) + N''': ProductId=' + CAST(p.ProductId AS nvarchar(20))
FROM dbo.Products p
JOIN dbo.ProductUnits base ON base.ProductId = p.ProductId AND base.IsBase = 1
WHERE p.Barcode IS NOT NULL
  AND LTRIM(RTRIM(p.Barcode)) <> N''
  AND NOT EXISTS (SELECT 1 FROM dbo.ProductBarcodes b
                  WHERE b.ProductId = p.ProductId AND b.Barcode = LTRIM(RTRIM(p.Barcode)))
  AND (EXISTS (
          SELECT 1 FROM dbo.Products p2
          JOIN dbo.ProductUnits base2 ON base2.ProductId = p2.ProductId AND base2.IsBase = 1
          WHERE p2.ProductId <> p.ProductId
            AND p2.Barcode IS NOT NULL
            AND LTRIM(RTRIM(p2.Barcode)) <> N''
            AND LTRIM(RTRIM(p2.Barcode)) = LTRIM(RTRIM(p.Barcode))
            AND NOT EXISTS (SELECT 1 FROM dbo.ProductBarcodes b2
                            WHERE b2.ProductId = p2.ProductId
                              AND b2.Barcode = LTRIM(RTRIM(p2.Barcode))))
    OR EXISTS (
          SELECT 1 FROM dbo.ProductBarcodes b3
          WHERE b3.Barcode = LTRIM(RTRIM(p.Barcode))
            AND b3.IsActive = 1
            AND b3.ProductId <> p.ProductId));
IF @pbSeedConflicts <> N''
BEGIN
    DECLARE @pbSeedMsg nvarchar(2048) =
        N'SaylDB: منتجات بباركودات بذرية تتطابق بعد قصّ الأطراف — ترحيل Upgrade_23 كان سينتهك فهرس التفرّد. أصلح القيم الإرثية يدويًا (لا اختيار صامت): ' + @pbSeedConflicts;
    THROW 51023, @pbSeedMsg, 1;
END;

INSERT INTO dbo.ProductBarcodes (ProductId, ProductUnitId, Barcode, IsActive)
SELECT p.ProductId, base.ProductUnitId, LTRIM(RTRIM(p.Barcode)) AS Barcode, 1
FROM dbo.Products p
JOIN dbo.ProductUnits base ON base.ProductId = p.ProductId AND base.IsBase = 1
WHERE p.Barcode IS NOT NULL
  AND LTRIM(RTRIM(p.Barcode)) <> N''
  AND NOT EXISTS (SELECT 1 FROM dbo.ProductBarcodes b
                  WHERE b.ProductId = p.ProductId AND b.Barcode = LTRIM(RTRIM(p.Barcode)));
GO

-----------------------------------------------------------
-- Demo customer (harness settles test debt against party id 1)
-----------------------------------------------------------
INSERT INTO Parties (PartyType, Name, IsActive, CreatedAt)
VALUES ('C', N'Demo Customer', 1, GETUTCDATE());

INSERT INTO Customers (PartyId, Balance, CreditLimit)
VALUES (SCOPE_IDENTITY(), 0, 0);
GO