using System;
using System.Collections.Generic;
using Common.Enums;
using Microsoft.EntityFrameworkCore;
using Sayl.Core.Models;

namespace Sayl.Core.Data;

public partial class SaylDbContext : DbContext
{
    public SaylDbContext()
    {
    }

    public SaylDbContext(DbContextOptions<SaylDbContext> options)
        : base(options)
    {
    }

    public virtual DbSet<Batch> Batches { get; set; }

    public virtual DbSet<CashMovement> CashMovements { get; set; }

    public virtual DbSet<CreditApproval> CreditApprovals { get; set; }

    public virtual DbSet<Customer> Customers { get; set; }

    public virtual DbSet<Employee> Employees { get; set; }

    public virtual DbSet<Expense> Expenses { get; set; }

    public virtual DbSet<Inventory> Inventories { get; set; }

    public virtual DbSet<Invoice> Invoices { get; set; }

    public virtual DbSet<InvoiceItem> InvoiceItems { get; set; }

    public virtual DbSet<InvoiceNumberCounter> InvoiceNumberCounters { get; set; }
    public virtual DbSet<BarcodeNumberCounter> BarcodeNumberCounters { get; set; }

    public virtual DbSet<Party> Parties { get; set; }

    public virtual DbSet<Payment> Payments { get; set; }

    public virtual DbSet<PosSession> PosSessions { get; set; }

    public virtual DbSet<Product> Products { get; set; }

    public virtual DbSet<ProductUnit> ProductUnits { get; set; }

    public virtual DbSet<ProductBarcode> ProductBarcodes { get; set; }

    public virtual DbSet<Role> Roles { get; set; }

    public virtual DbSet<Setting> Settings { get; set; }

    public virtual DbSet<StockMovement> StockMovements { get; set; }

    public virtual DbSet<Supplier> Suppliers { get; set; }

    public virtual DbSet<SystemLog> SystemLogs { get; set; }

    public virtual DbSet<User> Users { get; set; }

    public virtual DbSet<Shift> Shifts { get; set; }

    public virtual DbSet<EmployeeShift> EmployeeShifts { get; set; }

    public virtual DbSet<OfficialHoliday> OfficialHolidays { get; set; }

    public virtual DbSet<PayrollRecord> PayrollRecords { get; set; }

    public virtual DbSet<StockCount> StockCounts { get; set; }

    public virtual DbSet<StockReservation> StockReservations { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CashMovement>(entity =>
        {
            entity.HasKey(e => e.MovementId).HasName("PK_CashMovements");

            entity.HasIndex(e => e.SessionId, "IX_CashMovements_SessionId");

            entity.HasIndex(e => e.UserId, "IX_CashMovements_UserId");

            entity.HasIndex(e => e.CreatedAt, "IX_CashMovements_CreatedAt");

            entity.Property(e => e.MovementType)
                .HasMaxLength(1)
                .IsUnicode(false)
                .IsFixedLength();
            entity.Property(e => e.Amount)
                .HasColumnType("decimal(10, 2)")
                .HasDefaultValue(0m);
            entity.Property(e => e.Reason).HasMaxLength(255);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("(sysutcdatetime())");

            entity.HasOne(d => d.PosSession).WithMany()
                .HasForeignKey(d => d.SessionId)
                .HasConstraintName("FK_CashMovements_SessionId");

            entity.HasOne(d => d.User).WithMany()
                .HasForeignKey(d => d.UserId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("FK_CashMovements_UserId");
        });

        modelBuilder.Entity<Setting>(entity =>
        {
            entity.HasKey(e => e.SettingKey).HasName("PK_Settings");

            entity.Property(e => e.SettingKey).HasMaxLength(100);
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("(sysutcdatetime())");
        });

        modelBuilder.Entity<Batch>(entity =>
        {
            entity.HasKey(e => e.BatchId).HasName("PK__Batches__5D55CE580F5FA9C8");

            entity.HasIndex(e => e.BatchNumber, "IX_Batches_BatchNumber");

            entity.HasIndex(e => e.ExpiryDate, "IX_Batches_ExpiryDate");

            entity.HasIndex(e => e.ProductId, "IX_Batches_ProductId");

            entity.HasIndex(e => new { e.ProductId, e.BatchNumber }, "UQ_Batches_Product_Batch").IsUnique();

            entity.Property(e => e.BatchNumber).HasMaxLength(100);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("(sysutcdatetime())");
            entity.Property(e => e.IsQuarantined).HasDefaultValue(false);
            entity.Property(e => e.UnitCost).HasColumnType("decimal(10, 2)");
            // Upgrade_22: كميات كسرية
            entity.Property(e => e.BatchQuantity).HasColumnType("decimal(10, 3)");

            entity.HasOne(d => d.Product).WithMany(p => p.Batches)
                .HasForeignKey(d => d.ProductId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("FK_Batches_ProductId");
        });

        modelBuilder.Entity<CreditApproval>(entity =>
        {
            // اعتماد المدير لتجاوز حد الائتمان: سجل دائم — الاستهلاك مرة واحدة
            // (CAS داخل معاملة البيع) والفهرس الفريد المُرشَّح يمنع ربط صفين
            // بفاتورة واحدة (لا استهلاك مزدوج على مستوى المحرك).
            entity.HasKey(e => e.ApprovalId).HasName("PK_CreditApprovals");

            entity.HasIndex(e => e.CustomerId, "IX_CreditApprovals_CustomerId");

            entity.HasIndex(e => e.Status, "IX_CreditApprovals_Status");

            entity.HasIndex(e => e.ManagerUserId, "IX_CreditApprovals_ManagerUserId");

            entity.HasIndex(e => e.ConsumedByInvoiceId, "UQ_CreditApprovals_ConsumedByInvoice")
                .IsUnique()
                .HasFilter("[ConsumedByInvoiceId] IS NOT NULL");

            entity.Property(e => e.CurrentOutstanding).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.CreditLimit).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.NewCreditAmount).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.ProjectedOutstanding).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.ExcessAmount).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.Reason).HasMaxLength(500);
            entity.Property(e => e.Status).HasMaxLength(10);
            entity.Property(e => e.ApprovedAtUtc).HasDefaultValueSql("(sysutcdatetime())");

            entity.HasOne(d => d.Customer).WithMany()
                .HasForeignKey(d => d.CustomerId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("FK_CreditApprovals_CustomerId");

            entity.HasOne(d => d.Manager).WithMany()
                .HasForeignKey(d => d.ManagerUserId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("FK_CreditApprovals_ManagerUserId");

            entity.HasOne(d => d.ConsumedByInvoice).WithMany()
                .HasForeignKey(d => d.ConsumedByInvoiceId)
                .OnDelete(DeleteBehavior.SetNull)
                .HasConstraintName("FK_CreditApprovals_ConsumedByInvoiceId");
        });

        modelBuilder.Entity<Customer>(entity =>
        {
            entity.HasKey(e => e.PartyId).HasName("PK__Customer__1640CD33426764F1");

            entity.HasIndex(e => e.Balance, "IX_Customers_Balance");

            entity.Property(e => e.PartyId).ValueGeneratedNever();
            entity.Property(e => e.Balance)
                .HasDefaultValue(0m)
                .HasColumnType("decimal(10, 2)");
            entity.Property(e => e.CreditLimit)
                .HasDefaultValue(0m)
                .HasColumnType("decimal(10, 2)");

            entity.HasOne(d => d.Party).WithOne(p => p.Customer)
                .HasForeignKey<Customer>(d => d.PartyId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("FK_Customers_PartyId");
        });

        modelBuilder.Entity<Employee>(entity =>
        {
            entity.HasKey(e => e.EmployeeId).HasName("PK__Employee__7AD04F113B189FFF");

            entity.HasIndex(e => e.Department, "IX_Employees_Department");

            entity.HasIndex(e => e.Status, "IX_Employees_Status");

            entity.Property(e => e.Address).HasMaxLength(400);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("(sysutcdatetime())");
            entity.Property(e => e.Department).HasMaxLength(50);
            entity.Property(e => e.Email).HasMaxLength(150);
            entity.Property(e => e.Name).HasMaxLength(100);
            entity.Property(e => e.Phone).HasMaxLength(20);
            entity.Property(e => e.Position).HasMaxLength(50);
            entity.Property(e => e.Salary).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.SalaryType)
                .HasMaxLength(10)
                .HasConversion<string>(); // لا HasDefaultValue — تُسقط العمود من INSERT عند القيم المساوية للـ sentinel
            entity.Property(e => e.Status)
                .HasMaxLength(20)
                .HasDefaultValue("active");
        });

        modelBuilder.Entity<Shift>(entity =>
        {
            entity.HasKey(e => e.ShiftId).HasName("PK_Shifts");

            entity.HasIndex(e => e.Name, "UQ_Shifts_Name").IsUnique();

            entity.Property(e => e.Name).HasMaxLength(50);
            entity.Property(e => e.Notes).HasMaxLength(255);
        });

        modelBuilder.Entity<EmployeeShift>(entity =>
        {
            entity.HasKey(e => e.EmployeeShiftId).HasName("PK_EmployeeShifts");

            entity.HasIndex(e => e.EmployeeId, "IX_EmployeeShifts_EmployeeId");

            entity.HasIndex(e => new { e.EmployeeId, e.ShiftId, e.EffectiveFrom }, "UQ_EmployeeShifts_Active").IsUnique();

            entity.HasOne(d => d.Employee).WithMany(p => p.EmployeeShifts)
                .HasForeignKey(d => d.EmployeeId)
                .HasConstraintName("FK_EmployeeShifts_EmployeeId");

            entity.HasOne(d => d.Shift).WithMany(p => p.EmployeeShifts)
                .HasForeignKey(d => d.ShiftId)
                .HasConstraintName("FK_EmployeeShifts_ShiftId");
        });

        modelBuilder.Entity<OfficialHoliday>(entity =>
        {
            entity.HasKey(e => e.HolidayId).HasName("PK_OfficialHolidays");

            entity.HasIndex(e => e.HolidayDate, "IX_OfficialHolidays_Date");

            entity.Property(e => e.Name).HasMaxLength(100);
        });

        modelBuilder.Entity<PayrollRecord>(entity =>
        {
            entity.HasKey(e => e.PayrollId).HasName("PK_PayrollRecords");

            entity.HasIndex(e => e.EmployeeId, "IX_PayrollRecords_EmployeeId");

            entity.HasIndex(e => e.Status, "IX_PayrollRecords_Status");

            entity.HasIndex(e => new { e.PeriodFrom, e.PeriodTo }, "IX_PayrollRecords_Period");

            entity.HasIndex(e => new { e.EmployeeId, e.PeriodFrom, e.PeriodTo }, "UQ_PayrollRecords_Employee_Period").IsUnique();

            entity.Property(e => e.Additions).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.Deductions).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.Gross).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.HolidayUnits).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.Net).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.Rate).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.SalaryType).HasMaxLength(10).HasConversion<string>();
            entity.Property(e => e.Status)
                .HasMaxLength(10)
                .HasDefaultValue(enPayrollStatus.pending)
                .HasConversion<string>();
            entity.Property(e => e.WorkedUnits).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("(sysutcdatetime())");
            entity.Property(e => e.Notes).HasMaxLength(255);

            entity.HasOne(d => d.Employee).WithMany(p => p.PayrollRecords)
                .HasForeignKey(d => d.EmployeeId)
                .HasConstraintName("FK_PayrollRecords_EmployeeId");

            entity.HasOne(d => d.Expense).WithMany()
                .HasForeignKey(d => d.ExpenseId)
                .HasConstraintName("FK_PayrollRecords_ExpenseId");
        });

        modelBuilder.Entity<StockCount>(entity =>
        {
            entity.HasKey(e => e.CountId).HasName("PK_StockCounts");

            entity.HasIndex(e => e.CountSessionId, "IX_StockCounts_SessionId");

            entity.HasIndex(e => e.ProductId, "IX_StockCounts_ProductId");

            entity.Property(e => e.ProductName).HasMaxLength(100);
            entity.Property(e => e.UnitCost).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("(sysutcdatetime())");
            // Upgrade_22: كميات كسرية — الكتاب NOT NULL والمعدود/اللقطتان NULL بالدلالة القائمة
            entity.Property(e => e.BookQuantity).HasColumnType("decimal(10, 3)");
            entity.Property(e => e.CountedQuantity).HasColumnType("decimal(10, 3)");
            entity.Property(e => e.BookQuantityAtCount).HasColumnType("decimal(10, 3)");
            // CountedAt, BookQuantityAtCount, PostedMovementId are nullable with no default — conventions handle

            entity.HasOne(d => d.Product).WithMany()
                .HasForeignKey(d => d.ProductId)
                .HasConstraintName("FK_StockCounts_ProductId");
        });

        modelBuilder.Entity<Expense>(entity =>
        {
            entity.HasKey(e => e.ExpenseId).HasName("PK__Expenses__1445CFD3B7ECBCEF");

            entity.HasIndex(e => e.ExpenseDate, "IX_Expenses_ExpenseDate");

            entity.HasIndex(e => e.UserId, "IX_Expenses_UserId");

            entity.Property(e => e.Amount).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.Category)
                .HasMaxLength(50)
                .IsUnicode(true);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("(sysutcdatetime())");
            entity.Property(e => e.Description).HasMaxLength(255);

            entity.HasOne(d => d.User).WithMany(p => p.Expenses)
                .HasForeignKey(d => d.UserId)
                .HasConstraintName("FK_Expenses_UserId");
        });

        modelBuilder.Entity<Inventory>(entity =>
        {
            entity.HasKey(e => e.ProductId).HasName("PK__Inventor__B40CC6CD2BEFCB08");

            entity.ToTable("Inventory");

            entity.HasIndex(e => e.QuantityAvailable, "IX_Inventory_QuantityAvailable");

            entity.Property(e => e.ProductId).ValueGeneratedNever();
            // Upgrade_22: كميات كسرية — decimal(10,3) على مستوى القاعدة (لا float أبدًا)
            entity.Property(e => e.QuantityAvailable).HasColumnType("decimal(10, 3)").HasDefaultValue(0m);
            entity.Property(e => e.QuantityReserved).HasColumnType("decimal(10, 3)").HasDefaultValue(0m);
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("(sysutcdatetime())");

            entity.HasOne(d => d.Product).WithOne(p => p.Inventory)
                .HasForeignKey<Inventory>(d => d.ProductId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("FK_Inventory_ProductId");
        });

        modelBuilder.Entity<Invoice>(entity =>
        {
            entity.HasKey(e => e.InvoiceId).HasName("PK__Invoices__D796AAB56D46C156");

            entity.HasIndex(e => e.OriginalInvoiceId, "IX_Invoices_OriginalInvoiceId");

            entity.HasIndex(e => new { e.PartyType, e.PartyId }, "IX_Invoices_PartyType_PartyId");

            entity.HasIndex(e => e.SessionId, "IX_Invoices_SessionId");

            // C5: مؤشر مُغطي — كان (Type, Status) بلا CreatedAt، وشاشة الفواتير
            // تصفّح بالتاريخ دائمًا فكانت تقرأ الصفوف ثم تفرزها/ترشّحها عمليًا.
            // بضم CreatedAt يُنفَّذ الفرز والتصفّح (ORDER BY/CreatedAt + BETWEEN)
            // من المؤشر دون رجوع للجدول.
            entity.HasIndex(e => new { e.Type, e.Status, e.CreatedAt }, "IX_Invoices_Type_Status_CreatedAt");

            entity.HasIndex(e => e.UserId, "IX_Invoices_UserId");

            entity.HasIndex(e => e.CreatedAt, "IX_Invoices_CreatedAt");

            entity.Property(e => e.CreatedAt).HasDefaultValueSql("(sysutcdatetime())");
            entity.Property(e => e.DiscountAmount).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.NetAmount).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.PartyType)
                .HasMaxLength(1)
                .IsUnicode(false)
                .IsFixedLength();
            entity.Property(e => e.PaymentStatus)
                .HasMaxLength(20)
                .HasDefaultValue(enPaymentStatus.unpaid)
                .HasConversion<string>();
            entity.Property(e => e.Status)
                .HasMaxLength(20)
                .HasDefaultValue(enInvoicesStatus.completed)
                .HasConversion<string>();
                
            entity.Property(e => e.TaxAmount).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.TotalAmount).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.Type).HasMaxLength(20).HasConversion<string>();

            // Upgrade_19: الرقم التجاري السنوي INV-YYYY-NNNNNN — NOT NULL هيكليًا:
            // المولّد يسنده داخل معاملة كل عملية إنتاج، والمُرحِّل ملأ القديم
            // ورفض أي صف بقي بلا رقم؛ فأي إدراج بلا رقم يفشل (EF NULL → NOT NULL
            // violation) قبل أن يلمس أي شيء. فهرس فريد عادي بلا مرشِّح — كل صف
            // مميَّز برقم (حاجز محرك فوق أي فحص-ثم-إسناد).
            entity.Property(e => e.InvoiceNumber)
                .IsRequired()
                .HasMaxLength(32); // nvarchar افتراضيًا — مطابق لعمود NVARCHAR(32) في SaylDB.sql/Upgrade_19

            entity.HasIndex(e => e.InvoiceNumber, "UQ_Invoices_InvoiceNumber")
                .IsUnique();

            entity.HasOne(d => d.Party).WithMany(p => p.Invoices)
                .HasForeignKey(d => d.PartyId)
                .HasConstraintName("FK_Invoices_PartyId");

            entity.HasOne(d => d.PosSession).WithMany(p => p.Invoices)
                .HasForeignKey(d => d.SessionId)
                .HasConstraintName("FK_Invoices_SessionId");

        });

        modelBuilder.Entity<InvoiceNumberCounter>(entity =>
        {
            // عدّاد الترقيم التجاري السنوي: صف واحد لكل سنة برنامجية (UTC+3)،
            // LastIssuedNumber لا يُخفَّض أبدًا — المولّد يقرؤه ويزيده داخل
            // معاملة الإسناد، والترقيم يُلغي التصادم بين المسارات الثلاثة.
            entity.HasKey(e => e.NumberYear).HasName("PK_InvoiceNumberCounters");

            entity.Property(e => e.NumberYear).ValueGeneratedNever();
            entity.Property(e => e.LastUpdatedAtUtc).HasDefaultValueSql("(sysutcdatetime())");
        });

        modelBuilder.Entity<BarcodeNumberCounter>(entity =>
        {
            // عدّاد التسلسل الشهري للباركود الداخلي (Upgrade_26): صف واحد لكل
            // شهر بمعنى المتجر (Period 'YYYYMM')، LastNumber لا يُخفَّض أبدًا
            // (قيد محرك 0..999999) — المولّد يقرؤه ويحدّثه داخل معاملة التخصيص
            // نفسها (قفل تطبيقي بمفتاح الشهر) فتراجع الإدراج يتراجع معه.
            entity.ToTable("BarcodeNumberCounters");
            entity.HasKey(e => e.Period).HasName("PK_BarcodeNumberCounters");

            entity.Property(e => e.Period)
                .IsRequired()
                .HasColumnType("char(6)")
                .HasMaxLength(6)
                .ValueGeneratedNever();
            entity.Property(e => e.LastUpdatedAtUtc).HasDefaultValueSql("(sysutcdatetime())");
        });

        modelBuilder.Entity<InvoiceItem>(entity =>
        {
            entity.HasKey(e => e.InvoiceItemId).HasName("PK__InvoiceI__478FE09C163D578C");

            entity.HasIndex(e => e.BatchId, "IX_InvoiceItems_BatchId");

            entity.HasIndex(e => e.InvoiceId, "IX_InvoiceItems_InvoiceId");

            entity.HasIndex(e => e.ProductId, "IX_InvoiceItems_ProductId");

            // Upgrade_21: مؤشر مُرشَّح للصفوف الجديدة فقط — الانضمام الاختياري للتقارير
            entity.HasIndex(e => e.ProductUnitId, "IX_InvoiceItems_ProductUnitId")
                .HasFilter("[ProductUnitId] IS NOT NULL");

            entity.Property(e => e.ItemPrice).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.ItemCost).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.Quantity).HasColumnType("decimal(10, 3)").HasDefaultValue(1m);

            // لقطات وحدة الإدخال (Upgrade_21) — NULL = صف إرثي، لا افتراضيات ولا تحويل
            entity.Property(e => e.UnitName).HasMaxLength(20);
            entity.Property(e => e.UnitFactorToBase).HasColumnType("decimal(18, 6)");
            entity.Property(e => e.EnteredQuantity).HasColumnType("decimal(10, 3)");

            entity.HasOne(d => d.Batch).WithMany(p => p.InvoiceItems)
                .HasForeignKey(d => d.BatchId)
                .HasConstraintName("FK_InvoicesItems_BatchId");

            entity.HasOne(d => d.Invoice).WithMany(p => p.InvoiceItems)
                .HasForeignKey(d => d.InvoiceId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("FK_InvoiceItems_InvoiceId");

            entity.HasOne(d => d.Product).WithMany(p => p.InvoiceItems)
                .HasForeignKey(d => d.ProductId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("FK_InvoicesItems_ProductId");

            // Upgrade_21: مؤشر اختياري للوحدة — Restrict (اللقطات التاريخية قد تشير إليها)
            entity.HasOne(d => d.ProductUnit).WithMany(p => p.InvoiceItems)
                .HasForeignKey(d => d.ProductUnitId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("FK_ProductUnits_ProductUnitId");
        });

        modelBuilder.Entity<Party>(entity =>
        {
            entity.HasKey(e => e.PartyId).HasName("PK__Parties__1640CD3322CECA2D");

            entity.HasIndex(e => e.Email, "IX_Parties_Email");

            entity.HasIndex(e => e.Name, "IX_Parties_Name");

            entity.HasIndex(e => e.PartyType, "IX_Parties_PartyType");

            // VULN-26 follow-up: فهرس فريد **مُرشّح** — الفارغ (NULL) كثرة مسموحة
            // والفهرس الفريد العادي يقبض بعد NULL واحد فيرتد أي إضافة عميل بلا
            // بريد (منها الإضافة السريعة من الكاشير) بـ2601. See Upgrade_10.
            entity.HasIndex(e => e.Email, "parties_email_unique").IsUnique().HasFilter("[Email] IS NOT NULL");

            entity.Property(e => e.AddressLine1).HasMaxLength(400);
            entity.Property(e => e.AddressLine2).HasMaxLength(400);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("(sysutcdatetime())");
            entity.Property(e => e.Email).HasMaxLength(150);
            entity.Property(e => e.IsActive).HasDefaultValue(true);
            entity.Property(e => e.Name).HasMaxLength(150);
            entity.Property(e => e.Notes).HasMaxLength(600);
            entity.Property(e => e.PartyType)
                .HasMaxLength(1)
                .IsUnicode(false)
                .IsFixedLength();
            entity.Property(e => e.Phone1).HasMaxLength(20);
            entity.Property(e => e.Phone2).HasMaxLength(20);
        });

        modelBuilder.Entity<Payment>(entity =>
        {
            entity.HasKey(e => e.PaymentId).HasName("PK__Payments__9B556A3815C2D686");

            entity.HasIndex(e => e.InvoiceId, "IX_Payments_InvoiceId");

            // VULN-05: فهرس جلسة الدرج لتقارير Z (يُنشأ فعليًا بسكربت Upgrade_06)
            entity.HasIndex(e => e.SessionId, "IX_Payments_SessionId");

            entity.HasIndex(e => new { e.PartyType, e.PartyId }, "IX_Payments_PartyType_PartyId");

            entity.HasIndex(e => e.PaymentDate, "IX_Payments_PaymentDate");

            entity.Property(e => e.Amount).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("(sysutcdatetime())");
            entity.Property(e => e.PartyType)
                .HasMaxLength(1)
                .IsUnicode(false)
                .IsFixedLength();
            entity.Property(e => e.PaymentMethod)
                .HasMaxLength(50)
                .IsUnicode(true);
            entity.Property(e => e.Type).HasMaxLength(10).HasConversion<string>();

            entity.HasOne(d => d.Invoice).WithMany(p => p.Payments)
                .HasForeignKey(d => d.InvoiceId)
                .HasConstraintName("FK_Payments_InvoiceId");

            // VULN-05: علاقة اختيارية بجلسة الدرج (null مسموح — بيانات ما قبل الترقية)
            entity.HasOne(d => d.Session).WithMany(p => p.Payments)
                .HasForeignKey(d => d.SessionId)
                .HasConstraintName("FK_Payments_SessionId");

            entity.HasOne(d => d.Party).WithMany(p => p.Payments)
                .HasForeignKey(d => d.PartyId)
                .HasConstraintName("FK_Payments_PartyId");
        });

        modelBuilder.Entity<PosSession>(entity =>
        {
            entity.HasKey(e => e.SessionId).HasName("PK__POSSessi__C9F4929024B26B94");

            entity.ToTable("POSSessions");

            entity.HasIndex(e => e.Status, "IX_POSSessions_Status");

            entity.HasIndex(e => e.UserId, "IX_POSSessions_UserId");

            entity.Property(e => e.ClosingAmount).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.ExpectedAmount).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.OpeningAmount).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.StartedAt).HasDefaultValueSql("(sysutcdatetime())");
            entity.Property(e => e.Status)
                .HasMaxLength(10)
                .HasDefaultValue(enPosSessionStatusType.open)
                .HasConversion<string>();

            entity.HasOne(d => d.User).WithMany(p => p.PosSessions)
                .HasForeignKey(d => d.UserId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("FK_POSSessions_UserId");
        });

        modelBuilder.Entity<Product>(entity =>
        {
            entity.HasKey(e => e.ProductId).HasName("PK__Products__B40CC6CD78560467");

            entity.HasIndex(e => e.Barcode, "IX_Products_Barcode");

            entity.HasIndex(e => e.Type, "IX_Products_Type");

            entity.HasIndex(e => e.Barcode, "UQ_Products_Barcode").IsUnique();

            entity.Property(e => e.Barcode).HasMaxLength(50);
            entity.Property(e => e.BasePrice).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.CostPrice)
                .HasDefaultValue(0m)
                .HasColumnType("decimal(10, 2)");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("(sysutcdatetime())");
            entity.Property(e => e.IsActive).HasDefaultValue(true);
            entity.Property(e => e.Name).HasMaxLength(100);
            entity.Property(e => e.ReorderLevel).HasColumnType("decimal(10, 3)").HasDefaultValue(0m);
            entity.Property(e => e.Type).HasMaxLength(20);
            entity.Property(e => e.Unit).HasMaxLength(20);
        });

        modelBuilder.Entity<ProductUnit>(entity =>
        {
            // وحدات المنتج (المرحلة 3 — مخطط خامل): صف الأساس المرآة القانونية
            // لـ Product.Unit + وحدات بديلة بعامل تحويل. الفهرس الفريد المُرشَّح
            // يضمن أساسًا واحدًا بالضبط لكل منتج على مستوى المحرك (نمط UQ_Products_Barcode).
            entity.HasKey(e => e.ProductUnitId).HasName("PK_ProductUnits");

            entity.HasIndex(e => e.ProductId, "IX_ProductUnits_Product");

            entity.HasIndex(e => new { e.ProductId, e.Name }, "UQ_ProductUnits_Product_Name").IsUnique();

            // Upgrade_24: المرشّح المركّب (منتج، وحدة منتجِه) — UNIQUE CONSTRAINT
            // على مستوى المحرك يُقيد عليه FK_ProductBarcodes_Product_Unit المركّب
            // (المفتاح البديل هو تعيين EF الصحيح لقيد UNIQUE في sys.key_constraints).
            entity.HasAlternateKey(e => new { e.ProductId, e.ProductUnitId })
                .HasName("UQ_ProductUnits_Product_UnitId");

            entity.HasIndex(e => e.ProductId, "UQ_ProductUnits_Base")
                .IsUnique()
                .HasFilter("[IsBase] = 1");

            entity.Property(e => e.ProductUnitId).ValueGeneratedOnAdd();
            entity.Property(e => e.Name).HasMaxLength(20);
            entity.Property(e => e.FactorToBase).HasColumnType("decimal(18, 6)");
            entity.Property(e => e.IsBase).HasDefaultValue(false);
            entity.Property(e => e.PricePerUnit).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.IsActive).HasDefaultValue(true);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("(sysutcdatetime())");

            // NO ACTION (Restrict): اللقطات التاريخية قد تشير إلى الوحدة
            entity.HasOne(d => d.Product).WithMany(p => p.Units)
                .HasForeignKey(d => d.ProductId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("FK_ProductUnits_Product");
        });

        modelBuilder.Entity<ProductBarcode>(entity =>
        {
            // باركودات المنتج (المرحلة 5): كل رمز مرتبط بصف وحدة — الوحدة التي
            // يحلّ إليها المسح، والتراثي صف الأساس. الفهرس الفريد المُرشَّح
            // يضمن ألّا يظهر الرمز النشط على منتجَين اثنين (نمط UQ_ProductUnits_Base).
            entity.HasKey(e => e.ProductBarcodeId).HasName("PK_ProductBarcodes");

            entity.HasIndex(e => e.ProductId, "IX_ProductBarcodes_Product");

            entity.HasIndex(e => new { e.ProductId, e.Barcode }, "UQ_ProductBarcodes_Product_Barcode").IsUnique();

            entity.HasIndex(e => e.Barcode, "UQ_ProductBarcodes_Barcode_Active")
                .IsUnique()
                .HasFilter("[IsActive] = 1");

            // Upgrade_25: الرمز الداخلي المولَّد محجوز دائمًا — فهرس فريد
            // مُرشَّح بلا شرط IsActive: المعطَّل محجوز أيضًا فلا يُعاد رمز
            // داخلي أبدًا (المحرك سلطة التفرّد خلف قفل التخصيص التطبيقي).
            entity.HasIndex(e => e.Barcode, "UQ_ProductBarcodes_Barcode_Generated")
                .IsUnique()
                .HasFilter("[IsGenerated] = 1");

            // Upgrade_25: فهرس البحث — فحص «هل الرمز مشغول؟» في حلقة التخصيص
            // seek لا scan (لا مسح جدول كامل لكل رمز مولَّد).
            entity.HasIndex(e => e.Barcode, "IX_ProductBarcodes_Barcode");

            entity.Property(e => e.ProductBarcodeId).ValueGeneratedOnAdd();
            entity.Property(e => e.Barcode).HasMaxLength(50);

            // Upgrade_25: افتراضي 0 = رمز بشري المُدخل؛ المولَّد آليًا يوسم 1
            // عند إدراجه (الإرث يوسم بسكربت Upgrade_25 بنمط S الدقيق).
            entity.Property(e => e.IsGenerated).HasDefaultValue(false);
            entity.Property(e => e.IsActive).HasDefaultValue(true);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("(sysutcdatetime())");

            // NO ACTION (Restrict): التاريخ المحاسبي يشير إلى الرمز والوحدة
            entity.HasOne(d => d.Product).WithMany(p => p.Barcodes)
                .HasForeignKey(d => d.ProductId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("FK_ProductBarcodes_Product");

            // Upgrade_24: المفتاح الأجنبي مركّب (ProductId, ProductUnitId) →
            // UQ_ProductUnits_Product_UnitId — المحرك يرفض أي صف باركود يشير
            // إلى وحدة ليست من وحدات منتجِه (كان المفتاحان مستقلَّين فيُمكن
            // مسح رمز منتج أن يحلّ إلى وحدة منتج آخر). NO ACTION (Restrict):
            // التاريخ المحاسبي لا يُحذف تسلسليًا عبر الوحدات.
            entity.HasOne(d => d.ProductUnit).WithMany()
                .HasForeignKey(d => new { d.ProductId, d.ProductUnitId })
                .HasPrincipalKey(d => new { d.ProductId, d.ProductUnitId })
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("FK_ProductBarcodes_Product_Unit");
        });

        modelBuilder.Entity<Role>(entity =>
        {
            entity.HasKey(e => e.RoleId).HasName("PK__Roles__8AFACE1A39FFE028");

            entity.HasIndex(e => e.Name, "UQ_Roles_Name").IsUnique();

            entity.Property(e => e.RoleId).ValueGeneratedOnAdd();
            entity.Property(e => e.Name).HasMaxLength(100);
            entity.Property(e => e.IsActive).HasDefaultValue(true);
        });

        modelBuilder.Entity<StockMovement>(entity =>
        {
            entity.HasKey(e => e.MovementId).HasName("PK__StockMov__D182244673BFFF05");

            entity.HasIndex(e => e.BatchId, "IX_StockMovements_BatchId");

            entity.HasIndex(e => e.MovementType, "IX_StockMovements_MovementType");

            entity.HasIndex(e => e.ProductId, "IX_StockMovements_ProductId");

            entity.Property(e => e.CreatedAt).HasDefaultValueSql("(sysutcdatetime())");
            entity.Property(e => e.MovementType).HasMaxLength(30).HasConversion<string>();
            // Upgrade_22: كميات كسرية
            entity.Property(e => e.Quantity).HasColumnType("decimal(10, 3)");
            entity.Property(e => e.SourceType)
                .HasMaxLength(50)
                .IsUnicode(false);

            entity.HasOne(d => d.Batch).WithMany(p => p.StockMovements)
                .HasForeignKey(d => d.BatchId)
                .HasConstraintName("FK_StockMovements_BatchId");

            entity.HasOne(d => d.Product).WithMany(p => p.StockMovements)
                .HasForeignKey(d => d.ProductId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("FK_StockMovements_ProductId");
        });

        modelBuilder.Entity<StockReservation>(entity =>
        {
            // حجز المخزون بملكية فاتورة: صف واحد لكل (فاتورة، منتج) — الفهرس الفريد
            // يمنع الحجز المزدوج لنفس الفاتورة على نفس المنتج حتى تحت التوازي.
            entity.HasKey(e => e.ReservationId).HasName("PK_StockReservations");

            entity.HasIndex(e => e.ProductId, "IX_StockReservations_ProductId");

            entity.HasIndex(e => new { e.InvoiceId, e.ProductId }, "UQ_StockReservations_Invoice_Product").IsUnique();

            entity.Property(e => e.Quantity).HasColumnType("decimal(10, 3)").HasDefaultValue(1m);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("(sysutcdatetime())");

            entity.HasOne(d => d.Invoice).WithMany()
                .HasForeignKey(d => d.InvoiceId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("FK_StockReservations_InvoiceId");

            entity.HasOne(d => d.Product).WithMany()
                .HasForeignKey(d => d.ProductId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("FK_StockReservations_ProductId");
        });

        modelBuilder.Entity<Supplier>(entity =>
        {
            entity.HasKey(e => e.PartyId).HasName("PK__Supplier__1640CD332EDB0134");

            entity.HasIndex(e => e.Balance, "IX_Suppliers_Balance");

            entity.HasIndex(e => e.Category, "IX_Suppliers_Category");

            entity.Property(e => e.PartyId).ValueGeneratedNever();
            entity.Property(e => e.Balance)
                .HasDefaultValue(0m)
                .HasColumnType("decimal(10, 2)");
            entity.Property(e => e.Category).HasMaxLength(100);

            entity.HasOne(d => d.Party).WithOne(p => p.Supplier)
                .HasForeignKey<Supplier>(d => d.PartyId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("FK_Suppliers_PartyId");
        });

        modelBuilder.Entity<SystemLog>(entity =>
        {
            entity.HasKey(e => e.LogId).HasName("PK__SystemLo__5E548648143C7F46");

            entity.HasIndex(e => e.UserId, "IX_SystemLogs_UserId");

            entity.Property(e => e.Action).HasMaxLength(100);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("(sysutcdatetime())", "DF_SystemLogs_CreatedAt");

            entity.HasOne(d => d.User).WithMany(p => p.SystemLogs)
                .HasForeignKey(d => d.UserId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("FK_SystemLogs_UserId");
        });

        modelBuilder.Entity<User>(entity =>
        {
            entity.HasKey(e => e.UserId).HasName("PK__Users__1788CC4C55AB6BE6");

            entity.HasIndex(e => e.RoleId, "IX_Users_RoleId");

            entity.HasIndex(e => e.Username, "UQ_Users_Username").IsUnique();

            entity.Property(e => e.CreatedAt).HasDefaultValueSql("(sysutcdatetime())");
            entity.Property(e => e.PasswordHash).HasMaxLength(255);
            entity.Property(e => e.Username).HasMaxLength(50);
            entity.Property(e => e.IsActive).HasDefaultValue(true);
            entity.Property(e => e.MustChangePassword).HasDefaultValue(false);

        });

        OnModelCreatingPartial(modelBuilder);
    }

    partial void OnModelCreatingPartial(ModelBuilder modelBuilder);
}
