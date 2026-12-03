using System.Globalization;
using Common.DTOs;
using Common.DTOs.RequestModels;
using Common.Results;
using Microsoft.Extensions.DependencyInjection;
using Sayl.Core.Models;
using Sayl.Core.Services;
using Sayl.UI.Infrastructure;

namespace Sayl.UI.Forms
{
    /// <summary>
    /// فاتورة شراء جديدة: مورد + بنود (منتج مخزني، دفعة، كمية، تكلفة، انتهاء اختياري)
    /// + خصم وضريبة + دفع كلي/جزئي. تُنشئ الفاتورة عبر clsPurchaseService داخل معاملة واحدة
    /// فتُحدَّث الدفعات والمخزون وحركة المخزون وتكلفة المنتج ورصيد المورد تلقائيًا في الخدمة.
    /// </summary>
    public class PurchaseForm : DialogForm
    {
        private TextBox _txtSupplierSearch = null!;
        private ListBox _lstSuppliers = null!;
        private List<Supplier> _suppliers = new();

        private TextBox _txtProductSearch = null!;
        private ListBox _lstProducts = null!;
        private List<DtoProduct> _products = new();
        private Button _btnAddProduct = null!;

        private DataGridView _grid = null!;
        private TextBox _txtDiscount = null!;
        private TextBox _txtTaxPercent = null!;
        private TextBox _txtPaid = null!;
        private ComboBox _cmbMethod = null!;
        private TextBox _txtNotes = null!;

        private Label _lblSubtotal = null!;
        private Label _lblNet = null!;
        private Label _lblRemaining = null!;
        private Button _btnSave = null!;

        private decimal _net;
        private bool _saved;
        private NumericUpDown _nudQty = null!;

        // المرحلة 5: وحدات المنتج النشطة (الأساس أولًا) لكل منتج أُضيف للجدول —
        // مصدر معامل التحويل عند الحفظ (وحدة غير معروفة/فارغة = الأساس).
        private readonly Dictionary<int, List<DtoProductUnit>> _unitsByProduct = new();
        public PurchaseForm()
        {
            Text = AppLang.T("Purchase.Title");
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(900, 760);
            MinimumSize = new Size(880, 660);
            BackColor = AppTheme.CardBg;
            RightToLeft = RightToLeft.Yes;
            Font = AppTheme.FontBody;
            ShowInTaskbar = false;

            BuildUi();
            Load += async (_, _) =>
            {
                await LoadSuppliersAsync("");
                await LoadProductsAsync("");
                await LoadDefaultTaxAsync();
            };
        }

        // ═══════════════════════════════════════════════════════════════
        // 📖 دليل البناء — نمط «الجذر المجزّأ» بأربعة صفوف (راجع PayrollForm):
        //
        //   ┌──────────────────────────────────────┐
        //   │ صف0 (Absolute 60): الترويسة + زر ×   │
        //   ├──────────────────┬───────────────────┤
        //   │ صف1 (Absolute 170): المورد | المنتجات │ ← عمودان 50/50
        //   ├──────────────────┴───────────────────┤
        //   │ صف2 (Percent 100): جدول البنود        │ ← يتمدد مع النافذة
        //   ├──────────────────┬───────────────────┤
        //   │ صف3 (Absolute 290): دفع | إجماليات    │ ← عمودان 55/45
        //   └──────────────────┴───────────────────┘
        //
        // أبرز ما هنا — نمط «ماستر-ديتيل» المصغّر:
        // أعلى: قائمتا بحث (مورد يمينًا، منتج يسارًا) — تختار منهما،
        // وسط: جدول البنود يتراكم، أسفل: المبالغ تتحدث حيًا (RecalcTotals).
        //
        // ⚠️ علامة * في «المورد *» و«رقم الدفعة *» = إلزامي (لا حفظ بدونه).
        // ═══════════════════════════════════════════════════════════════
        private void BuildUi()
        {
            // ── الحاوية الرئيسية: عمود واحد + 4 صفوف (المقاسات فوق) ──
            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                Margin = new Padding(0),
                Padding = new Padding(0)
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 60));    // الترويسة
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 170));   // الموردين والمنتجات
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));    // الجدول (يتمدد)
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 290));   // الإجماليات والأزرار

            // ── الترويسة: عنوان وسط + زر × دائري أعلى اليسار ──
            // الزر الدائري فوق Label بـ Dock=Fill — Bounds يدوي داخل اللوحة.
            // Anchor=Top|Left: يبقى بالزاوية عند تغيير حجم النافذة (نافذة
            // قابلة للتحجيم هنا — Anchor يحافظ على موقع الزر النسبي).
            var header = new Panel { Dock = DockStyle.Fill, BackColor = AppTheme.CardBg };
            var lblTitle = new Label
            {
                Text = AppLang.T("Purchase.Title"),
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = AppTheme.FontHeading,
                ForeColor = AppTheme.TextPrimary
            };
            var btnCloseTop = AppTheme.MakeCircleButton("×", 44,
                back: AppTheme.BorderColor, hoverBack: AppTheme.Danger,
                fore: AppTheme.TextPrimary, parentBack: AppTheme.CardBg, fontSize: 15f);
            btnCloseTop.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            btnCloseTop.Bounds = new Rectangle(16, 8, 44, 44);
            btnCloseTop.Click += (_, _) => Close();
            header.Controls.Add(lblTitle);
            header.Controls.Add(btnCloseTop);

            // ── منطقة الاختيار: عمودان 50/50 — جدول داخلي داخل صف الجذر ──
            // مع RightToLeft.Yes: العمود 0 يظهر يمينًا — لذلك نضع المورد
            // (الأساس في الشراء) في العمود 1... انظر Controls.Add أسفل:
            // المورد أُضيف للعمود 1 (يظهر يمينًا)، المنتجات للعمود 0 (يسارًا).
            var selectionPanel = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                Margin = new Padding(0),
                Padding = new Padding(24, 0, 24, 0)
            };
            selectionPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            selectionPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));

            // المورد (يمين): تسمية + صف بحث أفقي + قائمة تملأ الباقي
            var supplierPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 6, 12, 6) };
            var lblSupplier = MakeCaption(AppLang.T("Purchase.Label.Supplier"), new Rectangle(0, 0, 200, 22));
            // FlowLayoutPanel بـ FlowDirection=RightToLeft: صف أفقي يرتص
            // من اليمين — أول Controls.Add يظهر أقصى اليمين.
            // WrapContents=false: لا التفاف للسطر التالي مهما ضاقت المساحة.
            // Height=40: ارتفاع الصف ثابت (زر البحث 32 + هوامش).
            var supplierSearchRow = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                Height = 40
            };
            // Enter داخل مربع البحث = زر البحث (SuppressKeyPress يمنع «بيب»)
            _txtSupplierSearch = new TextBox { Width = 180, Height = 30 };
            _txtSupplierSearch.PlaceholderText = AppLang.T("Purchase.Search.Placeholder");
            _txtSupplierSearch.KeyDown += async (_, args) =>
            {
                if (args.KeyCode == Keys.Enter)
                {
                    args.SuppressKeyPress = true;
                    await LoadSuppliersAsync(_txtSupplierSearch.Text.Trim());
                }
            };
            var btnSupplierSearch = AppTheme.MakeButton(AppLang.T("Purchase.Button.Search"), AppTheme.PrimaryLight,
                foreColor: AppTheme.PrimaryDark, hoverColor: Color.FromArgb(200, 216, 233), height: 32);
            btnSupplierSearch.Width = 80;
            btnSupplierSearch.Click += async (_, _) => await LoadSuppliersAsync(_txtSupplierSearch.Text.Trim());
            // الترتيب داخل Flow (RTL): أول Add أقصى اليمين — الزر يمين المربع
            supplierSearchRow.Controls.Add(btnSupplierSearch);
            supplierSearchRow.Controls.Add(_txtSupplierSearch);

            // ListBox: قائمة الموردين — Dock=Fill تملأ ما تبقى تحت صف البحث.
            // IntegralHeight=false: لا «يقفز» الارتفاع لعرض صفوف كاملة فقط.
            _lstSuppliers = new ListBox
            {
                Dock = DockStyle.Fill,
                Font = new Font("Segoe UI", 10.5F),
                BorderStyle = BorderStyle.FixedSingle,
                IntegralHeight = false
            };
            // ⚠️ ترتيب الإرساء داخل supplierPanel (آخر Add يُرسّى أولًا):
            // 1) القائمة Fill أولًا — ترسو أخيرة وتملأ الباقي،
            // 2) صف البحث Top — يأخذ حافته قبلها،
            // 3) التسمية Bounds يدوية فلا تشارك بالتراصف.
            supplierPanel.Controls.Add(_lstSuppliers);
            supplierPanel.Controls.Add(supplierSearchRow);
            supplierPanel.Controls.Add(lblSupplier);

            // المنتجات (يسار): نفس بنية المورد تمامًا + كمية وزر إضافة
            var productPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 6, 12, 6) };
            var lblProduct = MakeCaption(AppLang.T("Purchase.Label.Product"), new Rectangle(0, 0, 200, 22));
            var productSearchRow = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                Height = 40
            };
            _txtProductSearch = new TextBox { Width = 180, Height = 30 };
            _txtProductSearch.PlaceholderText = AppLang.T("Purchase.Search.Placeholder");
            _txtProductSearch.KeyDown += async (_, args) =>
            {
                if (args.KeyCode == Keys.Enter)
                {
                    args.SuppressKeyPress = true;
                    await ProductSearchCommitAsync();
                }
            };
            var btnProductSearch = AppTheme.MakeButton(AppLang.T("Purchase.Button.Search"), AppTheme.PrimaryLight,
                foreColor: AppTheme.PrimaryDark, hoverColor: Color.FromArgb(200, 216, 233), height: 32);
            btnProductSearch.Width = 80;
            // M3-review: الزر يمر بمسار الالتزام نفسه (حلّ المسح أولًا) —
            // لا مساران لرمز واحد في النموذج
            btnProductSearch.Click += async (_, _) => await ProductSearchCommitAsync();

            // زر الإضافة معطّل حتى يُختار منتج (SelectedIndexChanged يشغّله)
            _btnAddProduct = AppTheme.MakeButton(AppLang.T("Purchase.Button.AddItem"), AppTheme.Accent,
                hoverColor: AppTheme.AccentDark, height: 32);
            _btnAddProduct.Width = 130;
            _btnAddProduct.Enabled = false;
            _btnAddProduct.Click += (_, _) => AddSelectedItem();

            var lblQty = new Label
            {
                Text = AppLang.T("Purchase.Label.Qty"),
                AutoSize = true,
                ForeColor = AppTheme.TextMuted,
                Margin = new Padding(4, 6, 2, 0) // هامش صغير يحاذي الارتفاع داخل صف 40
            };

            // NumericUpDown بدل TextBox للكمية: أسهم + حد أدنى/أقصى مدمج —
            // Minimum=1 يمنع الصفر والسالب بلا تحقق يدوي.
            // كميات عشرية: 3 منازل عشرية (كغم/لتر) — Phase 4
            _nudQty = new NumericUpDown
            {
                Minimum = 1,
                Maximum = 10000,
                Value = 1,
                DecimalPlaces = 3,
                Increment = 1m,
                Width = 76,
                Height = 30,
                Font = AppTheme.FontBody,
                Margin = new Padding(2, 2, 4, 0)
            };

            // ترتيب صف منتجات البحث (RTL): بحث ← المربع ← الكمية ← الرقم ← إضافة
            productSearchRow.Controls.Add(btnProductSearch);
            productSearchRow.Controls.Add(_txtProductSearch);
            productSearchRow.Controls.Add(lblQty);
            productSearchRow.Controls.Add(_nudQty);
            productSearchRow.Controls.Add(_btnAddProduct);

            _lstProducts = new ListBox
            {
                Dock = DockStyle.Fill,
                Font = new Font("Segoe UI", 10.5F),
                BorderStyle = BorderStyle.FixedSingle,
                IntegralHeight = false
            };
            // نقر مزدوج على منتج = إضافته (اختصار الماسح الذكي للمستخدم)
            _lstProducts.DoubleClick += (_, _) => AddSelectedItem();
            // تفعيل زر الإضافة فقط عند تحديد صالح — حرسة واجهة قبل الحفظ
            _lstProducts.SelectedIndexChanged += (_, _) =>
                _btnAddProduct.Enabled = _lstProducts.SelectedIndex >= 0
                                      && _lstProducts.SelectedIndex < _products.Count;

            productPanel.Controls.Add(_lstProducts);
            productPanel.Controls.Add(productSearchRow);
            productPanel.Controls.Add(lblProduct);

            // الجذر مقلوب بسبب RTL: العمود 1 = يمين (المورد)، العمود 0 = يسار
            selectionPanel.Controls.Add(supplierPanel, 1, 0);
            selectionPanel.Controls.Add(productPanel, 0, 0);

            // ── جدول البنود: المرن — يتراكم فيه ما أُضيف من القائمتين ──
            // Margin أفقي 24: يباعد الجدول عن حواف النافذة ويحاذي منطقة الاختيار.
            // ReadOnly=false هنا فقط (خلاف StyleGrid الافتراضي): الدفعة/الكمية/
            // التكلفة/الانتهاء تُحرَّر داخل الجدول مباشرة — أما colProduct
            // وcolTotal وcolDelete فأعمدة عرض فقط (ReadOnly=true لكل منها تحت).
            _grid = new DataGridView
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(24, 0, 24, 0)
            };
            UiHelpers.StyleGrid(_grid);
            _grid.ReadOnly = false;
            _grid.EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2;
            _grid.Columns.Add("colProduct", AppLang.T("Purchase.Col.Product"));
            _grid.Columns.Add("colBatch", AppLang.T("Purchase.Col.Batch"));
            // المرحلة 5: قائمة وحدات الإدخال (تُملأ لكل سطر من وحدات المنتج)
            _grid.Columns.Add(new DataGridViewComboBoxColumn
            {
                Name = "colUnit",
                HeaderText = AppLang.T("Common.Label.Unit"),
                FlatStyle = FlatStyle.Flat
            });
            _grid.Columns.Add("colQty", AppLang.T("Purchase.Col.Qty"));
            _grid.Columns.Add("colCost", AppLang.T("Purchase.Col.Cost"));
            _grid.Columns.Add("colExpiry", AppLang.T("Purchase.Col.Expiry"));
            _grid.Columns.Add("colTotal", AppLang.T("Purchase.Col.Total"));
            _grid.Columns.Add("colDelete", "");
            UiHelpers.Column(_grid, "colProduct").ReadOnly = true;
            UiHelpers.Column(_grid, "colProduct").FillWeight = 26;
            UiHelpers.Column(_grid, "colBatch").FillWeight = 14;
            // المرحلة 5: عمود الوحدة — قائمة وحدات المنتج (الأساس أولًا)؛
            // الكمية والتكلفة تُدخل بوحدة الإدخال والخدمة تحوّل للأساس.
            UiHelpers.Column(_grid, "colUnit").FillWeight = 10;
            UiHelpers.Column(_grid, "colUnit").DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            UiHelpers.Column(_grid, "colQty").FillWeight = 9;
            UiHelpers.Column(_grid, "colQty").DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            UiHelpers.Column(_grid, "colCost").FillWeight = 11;
            UiHelpers.Column(_grid, "colCost").DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            UiHelpers.Column(_grid, "colExpiry").FillWeight = 13;
            UiHelpers.Column(_grid, "colExpiry").DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            UiHelpers.Column(_grid, "colTotal").ReadOnly = true;
            UiHelpers.Column(_grid, "colTotal").FillWeight = 12;
            UiHelpers.Column(_grid, "colDelete").ReadOnly = true;
            UiHelpers.Column(_grid, "colDelete").FillWeight = 9;
            // CellEndEdit: بعد انتهاء تحرير أي خلية تُعاد الحسابات — إجمالي
            // السطر وكل الملخصات أسفل النافذة يتحدثان فورًا. تغيير الوحدة
            // يُعيد اشتقاق التكلفة المعروضة (انظر Grid_CellEndEdit).
            _grid.CellBeginEdit += Grid_CellBeginEdit;
            _grid.CellEndEdit += Grid_CellEndEdit;
            _grid.DataError += (_, _) => { /* قيمة وحدة خارج قائمة الصف — تجاهل آمن */ };
            // CellClick مع فلترة عمود: نقر «حذف» فقط يحذف السطر —
            // args.ColumnIndex نقارن بفهرس العمود الاسمي لا برقم ثابت.
            _grid.CellClick += (_, args) =>
            {
                if (args.RowIndex < 0 || args.ColumnIndex != UiHelpers.Column(_grid, "colDelete").Index) return;
                if (args.RowIndex < _grid.Rows.Count && !_grid.Rows[args.RowIndex].IsNewRow)
                    _grid.Rows.RemoveAt(args.RowIndex);
                RecalcTotals();
            };

            // ── الصف السفلي: عمودان — دفع (يمين) | إجماليات (يسار) ──
            var bottomPanel = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                Margin = new Padding(0),
                Padding = new Padding(24, 8, 24, 12)
            };
            bottomPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
            bottomPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));

            // الجهة اليمنى: 4 صفوف × عمودان (تسمية | إدخال) — خصم/ضريبة/مدفوع/طريقة
            var paymentPanel = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 4,
                Padding = new Padding(0)
            };
            paymentPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            paymentPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));

            var lblDiscount = MakeCaption(AppLang.T("Purchase.Label.Discount"), new Rectangle(0, 0, 100, 22));
            _txtDiscount = new TextBox
            {
                Dock = DockStyle.Fill,
                TextAlign = HorizontalAlignment.Center,
                Text = "0",
                Margin = new Padding(6)
            };
            // TextChanged = إعادة حساب حية: كل تعديل خصم يحدّث الصافي فورًا
            _txtDiscount.TextChanged += (_, _) => RecalcTotals();

            var lblTax = MakeCaption(AppLang.T("Purchase.Label.TaxPercent"), new Rectangle(0, 0, 100, 22));
            _txtTaxPercent = new TextBox
            {
                Dock = DockStyle.Fill,
                TextAlign = HorizontalAlignment.Center,
                Text = "0",
                Margin = new Padding(6)
            };
            _txtTaxPercent.TextChanged += (_, _) => RecalcTotals();

            var lblPaid = MakeCaption(AppLang.T("Purchase.Label.PaidNow"), new Rectangle(0, 0, 100, 22));
            _txtPaid = new TextBox
            {
                Dock = DockStyle.Fill,
                TextAlign = HorizontalAlignment.Center,
                Text = "0",
                Margin = new Padding(6)
            };
            _txtPaid.TextChanged += (_, _) => UpdateRemaining();

            var lblMethod = MakeCaption(AppLang.T("Purchase.Label.Method"), new Rectangle(0, 0, 100, 22));
            _cmbMethod = new ComboBox
            {
                Dock = DockStyle.Fill,
                DropDownStyle = ComboBoxStyle.DropDownList,
                FlatStyle = FlatStyle.Flat,
                Margin = new Padding(6)
            };
            _cmbMethod.Items.AddRange(new object[] { AppLang.T("Purchase.Method.Cash"), AppLang.T("Purchase.Method.Card") });
            _cmbMethod.SelectedIndex = 0;

            // عمود TLP بـ RTL: العمود 0 يمين (التسميات) والعمود 1 يسار (الإدخال)
            paymentPanel.Controls.Add(lblDiscount, 0, 0);
            paymentPanel.Controls.Add(_txtDiscount, 1, 0);
            paymentPanel.Controls.Add(lblTax, 0, 1);
            paymentPanel.Controls.Add(_txtTaxPercent, 1, 1);
            paymentPanel.Controls.Add(lblPaid, 0, 2);
            paymentPanel.Controls.Add(_txtPaid, 1, 2);
            paymentPanel.Controls.Add(lblMethod, 0, 3);
            paymentPanel.Controls.Add(_cmbMethod, 1, 3);

            // الجهة اليسرى: الإجماليات (تتحدث حيًا) + ملاحظات + صف أزرار
            var totalsPanel = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                Padding = new Padding(6)
            };
            // ثلاثة Labels بـ Dock=Top داخل عمود واحد: تتراصف فوق بعضها
            // بترتيب الإضافة (المجموع ثم الصافي الأبرز ثم المتبقي).
            _lblSubtotal = new Label
            {
                Text = AppLang.T("Purchase.Subtotal", "0.00"),
                Dock = DockStyle.Top,
                ForeColor = AppTheme.TextMuted,
                TextAlign = ContentAlignment.MiddleLeft
            };
            _lblNet = new Label
            {
                Text = AppLang.T("Purchase.Net", "0.00"),
                Dock = DockStyle.Top,
                Font = new Font("Segoe UI", 12.5F, FontStyle.Bold), // الأبرز — رقم القرار
                ForeColor = AppTheme.PrimaryDark,
                TextAlign = ContentAlignment.MiddleLeft
            };
            _lblRemaining = new Label
            {
                Text = AppLang.T("Purchase.Remaining", "0.00"),
                Dock = DockStyle.Top,
                ForeColor = AppTheme.Warning,
                TextAlign = ContentAlignment.MiddleLeft
            };

            var lblNotes = MakeCaption(AppLang.T("Purchase.Label.Notes"), new Rectangle(0, 0, 100, 22));
            _txtNotes = new TextBox
            {
                Dock = DockStyle.Fill,     // يملأ المساحة بين التسمية وصف الأزرار
                Multiline = true
            };

            // صف الأزرار: FlowPanel بـ Dock=Bottom — يُرسّى أولًا (آخر Add)
            // فيحجز قاع العمود، والملاحظات Fill فوقه.
            var btnRow = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                Height = 60
            };
            _btnSave = AppTheme.MakeButton(AppLang.T("Purchase.Button.Save"), AppTheme.Success, hoverColor: Color.FromArgb(21, 128, 61));
            _btnSave.Width = 180;
            _btnSave.Height = 50;
            _btnSave.Click += async (_, _) => await SaveAsync();

            var btnClose = AppTheme.MakeButton(AppLang.T("Common.Button.Close"), AppTheme.Bg,
                foreColor: AppTheme.TextPrimary, hoverColor: AppTheme.BorderColor);
            btnClose.Width = 160;
            btnClose.Height = 50;
            // DialogResult=Cancel: Esc يغلق — رغم أن زر × أعلى موجود أيضًا
            btnClose.DialogResult = DialogResult.Cancel;

            // RTL Flow: أول Add (حفظ) أقصى اليمين
            btnRow.Controls.Add(_btnSave);
            btnRow.Controls.Add(btnClose);

            // ⚠️ عمود TLP بتراصف رأسي: التسمية/الأزرار بـ Top/Bottom تُرسّى
            // حسب ترتيب الإضافة المعكوس — Dock=Fill (الملاحظات) يُضاف قبلها
            // هنا كي يبقى آخر من يرسو بعد حجز Top/Bottom.
            totalsPanel.Controls.Add(_lblSubtotal);
            totalsPanel.Controls.Add(_lblNet);
            totalsPanel.Controls.Add(_lblRemaining);
            totalsPanel.Controls.Add(lblNotes);
            totalsPanel.Controls.Add(_txtNotes);
            totalsPanel.Controls.Add(btnRow);

            // bottomPanel بـ RTL: العمود 1 (الدفع) يمين، العمود 0 (الإجماليات) يسار
            bottomPanel.Controls.Add(paymentPanel, 1, 0);
            bottomPanel.Controls.Add(totalsPanel, 0, 0);

            // ── تجميع صفوف الجذر — الترتيب يطابق RowStyles أعلاه ──
            root.Controls.Add(header, 0, 0);
            root.Controls.Add(selectionPanel, 0, 1);
            root.Controls.Add(_grid, 0, 2);
            root.Controls.Add(bottomPanel, 0, 3);

            Controls.Add(root);
            CancelButton = btnClose;
        }
        // 📖 MakeCaption: تسمية رمادية موحدة (نص، Bounds، محاذاة يمين) —
        // Bounds هنا تُتجاهل داخل TLP (TLP يوزع بنفسه) — بقيت للتوافق.
        private static Label MakeCaption(string text, Rectangle bounds)
        {
            return new Label
            {
                Text = text,
                Bounds = bounds,
                TextAlign = ContentAlignment.MiddleRight,
                ForeColor = AppTheme.TextMuted
            };
        }

        // ── التحميل ──
        private async Task LoadSuppliersAsync(string search)
        {
            try
            {
                using var scope = Program.Services.CreateScope();
                var supplierService = scope.ServiceProvider.GetRequiredService<clsSupplierService>();
                _suppliers = await supplierService.GetSupplierListAsync(search);

                _lstSuppliers.Items.Clear();
                foreach (var s in _suppliers)
                    _lstSuppliers.Items.Add(AppLang.T("Purchase.SupplierLine", s.Party.Name, UiHelpers.Money(s.Balance ?? 0)));
            }
            catch
            {
                UiHelpers.ShowError(this, AppLang.T("Purchase.Msg.SuppliersLoadFailed"));
            }
        }

        private async Task LoadProductsAsync(string search)
        {
            try
            {
                using var scope = Program.Services.CreateScope();
                var productService = scope.ServiceProvider.GetRequiredService<clsProductService>();
                // C2: سقف 200 — الكتالوج الضخم لا يُنقل كاملًا مع كل بحث/فتح
                _products = await productService.GetProductsListAsync(search, type: "stock", take: 200);

                _lstProducts.BeginUpdate();
                try
                {
                    _lstProducts.Items.Clear();
                    foreach (var p in _products)
                        _lstProducts.Items.Add(AppLang.T("Purchase.ProductLine", p.Name, p.Barcode ?? AppLang.T("ReceiveStock.NoBarcode")));
                }
                finally
                {
                    _lstProducts.EndUpdate();
                }

                if (_products.Count == 0)
                    _lstProducts.Items.Add(AppLang.T("Purchase.Msg.NoMatches"));
                else if (_products.Count == 1)
                    _lstProducts.SelectedIndex = 0;
            }
            catch
            {
                UiHelpers.ShowError(this, AppLang.T("Purchase.Msg.ProductsLoadFailed"));
            }
        }

        // ───────────────── أدوات الماسح الضوئي (نسخة خاصة بهذا النموذج) ─────────────────
        // M3: نسخ مطابقة لدلالات نسختي PosForm الخاصة (تبقى هناك خاصة بذاتها) —
        // لا صف مساعد مشترك جديد؛ كل نموذج يملك نسخته الصغيرة على نمط البيت.
        /// <summary>يزيل ترويسات معرّفات الرمز (AIM) وأسطر الإرجاع الزائدة.</summary>
        private static string CleanScannerInput(string raw)
        {
            string text = (raw ?? "").Trim().TrimEnd('\r', '\n').Trim();

            // ترويسة معرّف الرمز: ']' + حرف معرّف + محرف فك الترميز
            while (text.Length > 3 && text[0] == ']' && char.IsLetter(text[1]) && char.IsLetterOrDigit(text[2]))
                text = text[3..].Trim();

            return text;
        }

        /// <summary>هل النمط يشبه إدخال ماسح ضوئي (وليس بحث اسم يدوي)؟
        /// أرقام فقط أو SKU حرفي-رقمي متصل — النص العربي المفصول بمسافات
        /// لا يدخل النمط أبدًا فلا تُبتلع كتابة الموظف.</summary>
        private static bool LooksLikeScannerToken(string text) =>
            text.Length >= 4 && text.Length <= 30 && !text.Contains(' ')
            && text.All(c => char.IsAsciiDigit(c) || char.IsAsciiLetter(c) || c == '-' || c == '.');

        // M3-review: حارس إعادة الدخول لالتزام البحث/المسح — true بين بدء
        // الالتزام وانتهائه كي لا يكرر Enter ثانٍ الإضافة أثناء حلّ طائر
        private bool _scanCommitting;

        /// <summary>Enter في مربع بحث المنتج (M3): رمز يشبه المسح يُحلّ أولًا
        /// عبر المسار الوحيد ResolveBarcodeAsync — الصالح يضيف سطر شراء
        /// بوحدة الرمز ويُصفّي المربع، وغير الصالح (مجهول/معطَّل/منتج غير
        /// مخزّن) يسقط للبحث اليدوي القديم كما هو — لا لافتة هنا؛ هذا
        /// النموذج بلا تنبيهات مسح وسقوطه للبحث هو سلوكه المعمول به.</summary>
        private async Task ProductSearchCommitAsync()
        {
            // M3-review: حارس إعادة الدخول — Enter ثانٍ أثناء حلّ طائر
            // لا يكرر الإضافة (لا أقفال ولا إشارات — نمط البيت الأدنى)
            if (_scanCommitting) return;
            _scanCommitting = true;
            try
            {
                string term = CleanScannerInput(_txtProductSearch.Text);

                if (LooksLikeScannerToken(term))
                {
                    try
                    {
                        using var scope = Program.Services.CreateScope();
                        var productService = scope.ServiceProvider.GetRequiredService<clsProductService>();
                        var resolution = await productService.ResolveBarcodeAsync(term);

                        // شراء = مخزون حصرًا (القائمة نفسها type:"stock") — مسح
                        // منتج غير مخزّن (خدمة/مصنّع) لا يفتح سطر شراء، يسقط
                        // للبحث القديم فتظهر «لا مطابقات» كما في اليوم الأول.
                        if (resolution.IsSuccess && resolution.Data != null
                            && resolution.Data.ProductType == "stock")
                        {
                            // M3-review: الإضافة أولًا ثم التصفية — لو فشل
                            // شيء فلم يُضف سطرًا ولا يُطفأ نص الماسح
                            await AddScannedLine(resolution.Data);
                            _txtProductSearch.Clear();
                            return;
                        }
                    }
                    catch
                    {
                        // فشل لحظي في الحل: نسقط للبحث اليدوي — لا نوقف الشراء
                    }
                }

                await LoadProductsAsync(term);
            }
            finally
            {
                _scanCommitting = false;
            }
        }

        /// <summary>M3: سطر شراء من مسح باركود — كمية <c>_nudQty</c> الحالية
        /// بوحدة الرمز (قطعة واحدة من الحزمة الممسوحة لكل عملية إضافة):
        /// نفس المنتج + نفس الوحدة يندمجان بالجمع، ووحدة مختلفة سطر مستقل
        /// لا يندمج أبدًا. مسح وحدة الأساس يمر بدمج سطر الأساس (خلية وحدة
        /// فارغة) — نفس دلالات AddSelectedItem حرفيًا.</summary>
        private async Task AddScannedLine(DtoBarcodeResolution resolution)
        {
            int productId = resolution.ProductId;
            decimal requestedQty = Math.Round(_nudQty.Value, 3, MidpointRounding.AwayFromZero);

            // 1) الدمج: Tag = معرف المنتج + الوحدة المطابقة (الأساس = خلية
            //    فارغة كما في AddSelectedItem؛ البديلة تُقارن بالاسم حرفيًا).
            foreach (DataGridViewRow row in _grid.Rows)
            {
                if (row.IsNewRow || row.Tag is not int id || id != productId) continue;
                string rowUnit = row.Cells["colUnit"].Value?.ToString() ?? "";
                bool sameUnit = resolution.UnitIsBase
                    ? string.IsNullOrWhiteSpace(rowUnit)
                    : string.Equals(rowUnit.Trim(), resolution.UnitName.Trim(), StringComparison.Ordinal);
                if (!sameUnit) continue;

                decimal currentQty = ParseDecimal(row.Cells["colQty"].Value);
                row.Cells["colQty"].Value = (currentQty + requestedQty).ToString("0.###");
                _grid.CurrentCell = row.Cells["colQty"];
                RecalcTotals();
                return;
            }

            // 2) سطر جديد بنفس أعمدة AddSelectedItem — التكلفة الإرثية تُجلب
            //    من القائمة المحمّلة أولًا ثم من الخدمة (المنتج قد يكون خارج
            //    نتائج البحث الحالي take:200)؛ وفشل الجلب تُرك خلية التكلفة
            //    فارغة (0) والخدمة تتحقق عند الحفظ — دلالة فشل موجودة أصلًا.
            var known = _products.FirstOrDefault(p => p.ProductId == productId);
            if (known == null)
            {
                try
                {
                    using var scope = Program.Services.CreateScope();
                    var products = scope.ServiceProvider.GetRequiredService<clsProductService>();
                    known = (await products.GetProductByIdAsync(productId)).Data;
                }
                catch
                {
                    // التكلفة الإرثية ترف لا شرط — الخلية الفارغة تصلح بالتحرير
                }
            }

            // للوحدة البديلة: قيمة colUnit تُضبط قبل LoadUnitsForRowAsync —
            // منطق «إبقاء اختيار المستخدم» في التعبئة يحفظ القيمة المضبوطة
            // مسبقًا ويختار الأساس فقط للخلية الفارغة، فيولد السطر على
            // وحدة الرمز مباشرة. للأساس لا نضبط شيئًا (السلوك القديم).
            int rowIndex = _grid.Rows.Add(
                resolution.ProductName,
                string.Empty,
                resolution.UnitIsBase ? string.Empty : resolution.UnitName,
                requestedQty.ToString("0.###"),
                known != null ? known.CostPrice.ToString("0.##") : string.Empty,
                string.Empty,
                string.Empty,
                AppLang.T("Purchase.Delete"));

            _grid.Rows[rowIndex].Tag = productId;
            _grid.Rows[rowIndex].Cells["colDelete"].Style.ForeColor = AppTheme.Danger;
            _grid.CurrentCell = _grid.Rows[rowIndex].Cells["colBatch"];
            await LoadUnitsForRowAsync(_grid.Rows[rowIndex], productId);

            // M3-review: فشل تحميل الوحدات (لحظي أو ذاكرة ناقصة) يترك خلية
            // الوحدة باسم بلا عناصر — RowFactor حينها يعاملها أساسًا (معامل 1)
            // فينزلق الكرتون الممسوح أساسًا عند الحفظ. نفس نمط PosForm
            // الاصطناعي: نبني الوحدة من نتيجة الحل ونمدّ بها القائمة المخزنة
            // وعناصر الخلية ثم نضبط القيمة —
            // وحدة الرمز ممتدّة اصطناعيًا من نتيجة الحل الخادمية؛ الخدمة تبقى
            // حكم النهائي عند الحفظ (تتحقق من الاسم/المعامل/النشاط حيًّا)
            if (!resolution.UnitIsBase
                && _grid.Rows[rowIndex].Cells["colUnit"] is DataGridViewComboBoxCell scanUnitCell
                && !scanUnitCell.Items.Contains(resolution.UnitName))
            {
                var syntheticUnit = new DtoProductUnit
                {
                    ProductUnitId = resolution.ProductUnitId,
                    Name = resolution.UnitName,
                    FactorToBase = resolution.UnitFactorToBase,
                    IsBase = false,
                    PricePerUnit = resolution.UnitPrice
                };
                if (_unitsByProduct.TryGetValue(productId, out var cachedUnits))
                    cachedUnits.Add(syntheticUnit);
                else
                    _unitsByProduct[productId] = new List<DtoProductUnit> { syntheticUnit };
                scanUnitCell.Items.Add(syntheticUnit.Name);
                scanUnitCell.Value = syntheticUnit.Name;
            }

            RecalcTotals();
        }

        private async Task LoadDefaultTaxAsync()
        {
            try
            {
                using var scope = Program.Services.CreateScope();
                var settings = scope.ServiceProvider.GetRequiredService<clsSettingsService>();
                decimal tax = await settings.GetDecimalAsync(clsSettingsService.KeyTaxPercent, 0);
                _txtTaxPercent.Text = tax.ToString("0.##");
            }
            catch
            {
                // الضريبة الافتراضية ليست حرجة — نبقيها صفر عند الفشل
            }
        }

        // ── إضافة بند ──
        //private void AddSelectedItem()
        //{
        //    if (_lstProducts.SelectedIndex < 0 || _lstProducts.SelectedIndex >= _products.Count)
        //    {
        //        UiHelpers.ShowInfo(this, "اختر منتجًا من القائمة أولًا (ابحث ثم انقر نقرًا مزدوجًا على المنتج أو استخدم زر الإضافة).");
        //        return;
        //    }

        //    var p = _products[_lstProducts.SelectedIndex];
        //    int rowIndex = _grid.Rows.Add(p.Name, string.Empty, "1",
        //        p.CostPrice.ToString("0.##"), string.Empty, string.Empty, "حذف");
        //    _grid.Rows[rowIndex].Tag = p.ProductId;
        //    _grid.Rows[rowIndex].Cells["colDelete"].Style.ForeColor = AppTheme.Danger;
        //    _grid.CurrentCell = _grid.Rows[rowIndex].Cells["colBatch"];
        //    RecalcTotals();
        //}


        private void AddSelectedItem()
        {
            if (_lstProducts.SelectedIndex < 0 || _lstProducts.SelectedIndex >= _products.Count)
            {
                UiHelpers.ShowInfo(this, AppLang.T("Purchase.Msg.PickProductFirst"));
                return;
            }

            var p = _products[_lstProducts.SelectedIndex];
            int productId = p.ProductId;
            decimal requestedQty = Math.Round(_nudQty.Value, 3, MidpointRounding.AwayFromZero);   // الكمية المطلوبة

            // 1) ابحث إذا كان المنتج موجودًا مسبقًا بنفس الوحدة (الأساس = خلية فارغة) —
            //    وحدات مختلطة لنفس المنتج تبقى سطورًا منفصلة (المرحلة 5).
            foreach (DataGridViewRow row in _grid.Rows)
            {
                if (row.IsNewRow) continue;
                string rowUnit = row.Cells["colUnit"].Value?.ToString() ?? "";
                bool rowIsBase = string.IsNullOrWhiteSpace(rowUnit);
                if (row.Tag is int id && id == productId && rowIsBase)
                {
                    decimal currentQty = ParseDecimal(row.Cells["colQty"].Value);
                    row.Cells["colQty"].Value = (currentQty + requestedQty).ToString("0.###");
                    _grid.CurrentCell = row.Cells["colQty"];
                    RecalcTotals();
                    return;
                }
            }

            // 2) لم يوجد، أضف سطرًا جديدًا بالكمية المطلوبة (بوحدة الأساس افتراضيًا)
            int rowIndex = _grid.Rows.Add(
                p.Name,
                string.Empty,
                string.Empty,
                requestedQty.ToString("0.###"),
                p.CostPrice.ToString("0.##"),
                string.Empty,
                string.Empty,
                AppLang.T("Purchase.Delete"));

            _grid.Rows[rowIndex].Tag = p.ProductId;
            _grid.Rows[rowIndex].Cells["colDelete"].Style.ForeColor = AppTheme.Danger;
            _grid.CurrentCell = _grid.Rows[rowIndex].Cells["colBatch"];
            LoadUnitsForRowAsync(_grid.Rows[rowIndex], productId);
            RecalcTotals();
        }

        // المرحلة 5: تعبئة قائمة الوحدات لسطر الشراء (خلفية — فشل التحميل لا
        // يوقف الشراء: الخلية تبقى فارغة = وحدة الأساس).
        private async Task LoadUnitsForRowAsync(DataGridViewRow row, int productId)
        {
            try
            {
                List<DtoProductUnit> units;
                if (_unitsByProduct.TryGetValue(productId, out var cached))
                {
                    units = cached;
                }
                else
                {
                    using var scope = Program.Services.CreateScope();
                    var products = scope.ServiceProvider.GetRequiredService<clsProductService>();
                    units = await products.GetProductUnitsAsync(productId);
                    if (units.Count > 0)
                        _unitsByProduct[productId] = units;
                }

                if (row.DataGridView == null || row.IsNewRow) return;
                if (row.Cells["colUnit"] is DataGridViewComboBoxCell cell && cell.Items.Count == 0)
                {
                    foreach (var u in units)
                        cell.Items.Add(u.Name);
                    if (!string.IsNullOrWhiteSpace(cell.Value?.ToString()))
                        cell.Value = cell.Value; // إبقاء اختيار المستخدم
                    else
                        cell.Value = units.FirstOrDefault(u => u.IsBase)?.Name ?? "";
                    RefreshRowTotals();
                }
            }
            catch
            {
                // قائمة فارغة = الأساس — الحد الخدمي يتحقق أصلًا
            }
        }

        /// <summary>المرحلة 5: معامل التحويل للسطر — من قائمة الوحدات المحمّلة
        /// حسب الاسم المختار. اسم فارغ/غير معروف = وحدة الأساس (1).</summary>
        private decimal RowFactor(DataGridViewRow row)
        {
            if (row.Tag is not int productId) return 1m;
            if (!_unitsByProduct.TryGetValue(productId, out var units)) return 1m;
            string? name = row.Cells["colUnit"].Value?.ToString();
            if (string.IsNullOrWhiteSpace(name)) return 1m;
            var unit = units.FirstOrDefault(u => u.Name == name.Trim());
            return unit != null && unit.FactorToBase > 0 ? unit.FactorToBase : 1m;
        }
        // ── الحسابات ──

        /// <summary>المرحلة 5: معامل الوحدة قبل بدء تحرير خلية الوحدة —
        /// يُلتقط في CellBeginEdit (قيمة الخلية لا تزال القديمة) ليعرف
        /// Grid_CellEndEdit التكلفة المُدخلة بوأي وحدة كُتبت.</summary>
        private decimal _unitEditOldFactor = 1m;

        private void Grid_CellBeginEdit(object? sender, DataGridViewCellCancelEventArgs e)
        {
            if (e.RowIndex < 0 || _grid.Columns[e.ColumnIndex].Name != "colUnit") return;
            var row = _grid.Rows[e.RowIndex];
            if (row.IsNewRow || row.Tag == null) return;
            _unitEditOldFactor = RowFactor(row); // معامل الوحدة قبل التغيير
        }

        /// <summary>المرحلة 5: تغيير الوحدة في سطر الشراء — نفس دلالة PosForm:
        /// الكمية المُدخلة تبقى كما كُتبت، وتُشتق التكلفة المعروضة لوحدة
        /// الإدخال الجديدة من تكلفة الأساس (الحقيقة المخزنة لا تتبدل —
        /// 120/كرتون → 10/حبة)، والإجمالي يُحسب من جديد بالمعامل الجديد.</summary>
        private void Grid_CellEndEdit(object? sender, DataGridViewCellEventArgs e)
        {
            if (e.RowIndex >= 0 && _grid.Columns[e.ColumnIndex].Name == "colUnit")
            {
                var row = _grid.Rows[e.RowIndex];
                if (!row.IsNewRow && row.Tag != null)
                {
                    decimal newFactor = RowFactor(row);
                    decimal oldCost = ParseDecimal(row.Cells["colCost"].Value);
                    if (oldCost > 0 && newFactor > 0)
                    {
                        // تكلفة الأساس (المُدخل ÷ المعامل القديم) ثم تكلفة الوحدة
                        // الجديدة = الأساس × المعامل الجديد — خانتان AwayFromZero
                        decimal baseCost = Math.Round(oldCost / _unitEditOldFactor, 2, MidpointRounding.AwayFromZero);
                        row.Cells["colCost"].Value = Math.Round(baseCost * newFactor, 2, MidpointRounding.AwayFromZero).ToString("0.##");
                    }
                }
            }
            RefreshRowTotals();
        }

        private void RefreshRowTotals()
        {
            foreach (DataGridViewRow row in _grid.Rows)
            {
                if (row.IsNewRow || row.Tag == null) continue;
                // المرحلة 5: الإجمالي المعروض من رياضيات الأساس — الكمية
                // الأساس × تكلفة الأساس (المُدخل بوحدة الإدخال يُحوَّل كما
                // تفعل الخدمة بالضبط) — لا ضرب/قسمة مرتين.
                decimal qty = ParseDecimal(row.Cells["colQty"].Value);
                decimal cost = ParseDecimal(row.Cells["colCost"].Value);
                decimal factor = RowFactor(row);
                decimal baseQty = Math.Round(qty * factor, 3, MidpointRounding.AwayFromZero);
                decimal baseCost = Math.Round(cost / factor, 2, MidpointRounding.AwayFromZero);
                row.Cells["colTotal"].Value = UiHelpers.Money(baseQty * baseCost);
            }
            RecalcTotals();
        }

        private void RecalcTotals()
        {
            decimal total = 0;
            foreach (DataGridViewRow row in _grid.Rows)
            {
                if (row.IsNewRow || row.Tag == null) continue;
                decimal qty = ParseDecimal(row.Cells["colQty"].Value);
                decimal cost = ParseDecimal(row.Cells["colCost"].Value);
                decimal factor = RowFactor(row);
                total += Math.Round(qty * factor, 3, MidpointRounding.AwayFromZero)
                       * Math.Round(cost / factor, 2, MidpointRounding.AwayFromZero);
            }

            decimal discount = Math.Max(0, ParseDecimal(_txtDiscount.Text));
            decimal taxPercent = Math.Max(0, ParseDecimal(_txtTaxPercent.Text));
            decimal afterDiscount = total - discount;
            if (afterDiscount < 0) afterDiscount = 0;
            decimal tax = taxPercent > 0 ? afterDiscount * taxPercent / 100 : 0;
            _net = afterDiscount + tax;

            _lblSubtotal.Text = AppLang.T("Purchase.Subtotal", UiHelpers.Money(total));
            _lblNet.Text = AppLang.T("Purchase.Net", UiHelpers.Money(_net));
            UpdateRemaining();
        }

        private void UpdateRemaining()
        {
            decimal paid = Math.Max(0, ParseDecimal(_txtPaid.Text));
            decimal remaining = _net - paid;
            if (remaining < 0) remaining = 0;
            _lblRemaining.Text = AppLang.T("Purchase.Remaining", UiHelpers.Money(remaining));
        }

        private static decimal ParseDecimal(object? value)
        {
            return decimal.TryParse(value?.ToString()?.Trim(), NumberStyles.Any,
                CultureInfo.InvariantCulture, out decimal d) ? d : 0;
        }

        private static bool TryParseExpiry(string? text, out DateOnly? value, out string error)
        {
            value = null;
            error = "";
            if (string.IsNullOrWhiteSpace(text)) return true;

            if (DateOnly.TryParseExact(text.Trim(),
                    new[] { "yyyy-MM-dd", "yyyy/MM/dd", "dd-MM-yyyy", "dd/MM/yyyy" },
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly parsed))
            {
                value = parsed;
                return true;
            }

            error = text.Trim();
            return false;
        }

        // ── الحفظ ──
        private async Task SaveAsync()
        {
            if (_lstSuppliers.SelectedIndex < 0 || _lstSuppliers.SelectedIndex >= _suppliers.Count)
            {
                UiHelpers.ShowError(this, AppLang.T("Purchase.Msg.PickSupplier"));
                return;
            }

            if (SessionState.CurrentUser == null)
            {
                UiHelpers.ShowError(this, AppLang.T("Purchase.Msg.NoUser"));
                return;
            }

            var items = new List<DtoPurchaseItem>();
            decimal subtotal = 0;
            foreach (DataGridViewRow row in _grid.Rows)
            {
                if (row.IsNewRow || row.Tag == null) continue;

                string productName = row.Cells["colProduct"].Value?.ToString() ?? "?";
                string batch = row.Cells["colBatch"].Value?.ToString()?.Trim() ?? "";

                if (batch.Length == 0)
                {
                    UiHelpers.ShowError(this, AppLang.T("Purchase.Msg.BatchRequiredFor", productName));
                    _grid.CurrentCell = row.Cells["colBatch"];
                    return;
                }

                decimal qtyRaw = ParseDecimal(row.Cells["colQty"].Value);
                // كميات عشرية: تقريب إلى 3 منازل (AwayFromZero) — يُرفض الصفر والسالب فقط
                decimal qty = Math.Round(qtyRaw, 3, MidpointRounding.AwayFromZero);
                if (qty <= 0)
                {
                    UiHelpers.ShowError(this, AppLang.T("Purchase.Msg.QtyInvalidFor", productName));
                    _grid.CurrentCell = row.Cells["colQty"];
                    return;
                }

                decimal cost = ParseDecimal(row.Cells["colCost"].Value);
                if (cost < 0)
                {
                    UiHelpers.ShowError(this, AppLang.T("Purchase.Msg.CostInvalidFor", productName));
                    _grid.CurrentCell = row.Cells["colCost"];
                    return;
                }

                if (!TryParseExpiry(row.Cells["colExpiry"].Value?.ToString(), out DateOnly? expiry, out string bad))
                {
                    UiHelpers.ShowError(this, AppLang.T("Purchase.Msg.ExpiryInvalid", bad, productName));
                    _grid.CurrentCell = row.Cells["colExpiry"];
                    return;
                }

                // المرحلة 5: الكمية والتكلفة تُدخلان بوحدة الإدخال (1 كرتون
                // @ 120) — الطلب يرسل الكمية بالوحدة الأساس (الحد الخدمي يعيد
                // الحساب والتحقق) مع لقطة الوحدة، وتكلفة وحدة الإدخال كما
                // كُتبت (الخدمة تحوّلها للأساس = Round(التكلفة/المعامل, 2)).
                decimal unitFactor = RowFactor(row);
                decimal baseQty = Math.Round(qty * unitFactor, 3, MidpointRounding.AwayFromZero);
                if (baseQty <= 0)
                {
                    UiHelpers.ShowError(this, AppLang.T("Purchase.Msg.QtyInvalidFor", productName));
                    _grid.CurrentCell = row.Cells["colQty"];
                    return;
                }

                string? unitName = row.Cells["colUnit"].Value?.ToString()?.Trim();
                bool hasUnit = !string.IsNullOrWhiteSpace(unitName) && unitFactor != 1m;

                // إجمالي الخصم/الدفع يُقاس على الأساس — نفس رياضيات الخدمة
                subtotal += baseQty * Math.Round(cost / unitFactor, 2, MidpointRounding.AwayFromZero);
                items.Add(new DtoPurchaseItem
                {
                    ProductId = (int)row.Tag,
                    BatchNumber = batch,
                    Quantity = baseQty,
                    UnitCost = cost,
                    ExpiryDate = expiry,
                    EnteredQuantity = hasUnit ? qty : null,
                    UnitName = hasUnit ? unitName : null,
                    UnitFactorToBase = hasUnit ? unitFactor : null,
                    // سباق إعادة تسمية وحدة الأساس: اسم الأساس كما عُرض على السطر
                    // (لقطة الشاشة) — الخدمة تتحقق منه داخل القفل.
                    BaseUnitName = _unitsByProduct.TryGetValue((int)row.Tag, out var rowUnits)
                        ? rowUnits.FirstOrDefault(u => u.IsBase)?.Name
                        : null
                });
            }

            if (items.Count == 0)
            {
                UiHelpers.ShowError(this, AppLang.T("Purchase.Msg.OneItemRequired"));
                return;
            }

            decimal discount = Math.Max(0, ParseDecimal(_txtDiscount.Text));
            if (discount > subtotal)
            {
                UiHelpers.ShowError(this, AppLang.T("Purchase.Msg.DiscountTooBig", UiHelpers.Money(subtotal)));
                _txtDiscount.Focus();
                _txtDiscount.SelectAll();
                return;
            }

            decimal taxPercent = Math.Max(0, ParseDecimal(_txtTaxPercent.Text));
            decimal afterDiscount = subtotal - discount;
            decimal tax = taxPercent > 0 ? afterDiscount * taxPercent / 100 : 0;
            decimal net = afterDiscount + tax;

            decimal paid = Math.Max(0, ParseDecimal(_txtPaid.Text));
            if (paid > net)
            {
                UiHelpers.ShowError(this, AppLang.T("Purchase.Msg.Overpaid", UiHelpers.Money(net)));
                _txtPaid.Focus();
                _txtPaid.SelectAll();
                return;
            }

            var request = new DtoPurchaseRequest
            {
                SupplierId = _suppliers[_lstSuppliers.SelectedIndex].PartyId,
                UserId = SessionState.CurrentUser.UserId,
                Items = items,
                DiscountAmount = discount,
                TaxPercent = taxPercent,
                Notes = string.IsNullOrWhiteSpace(_txtNotes.Text) ? null : _txtNotes.Text.Trim(),
                Payment = paid > 0
                    ? new DtoPaymentInfo
                    {
                        Amount = paid,
                        PaymentDate = AppClock.Today,
                        Method = _cmbMethod.SelectedIndex == 1 ? "card" : "cash"
                    }
                    : null
            };

            _btnSave.Enabled = false;
            try
            {
                Result<int> result;
                using (var scope = Program.Services.CreateScope())
                {
                    var purchaseService = scope.ServiceProvider.GetRequiredService<clsPurchaseService>();
                    result = await purchaseService.CreatePurchaseInvoiceAsync(request);
                }

                // Commercial invoice number resolved post-commit (never the internal id);
                // failure-safe: any lookup exception/failure stays inside the helper and
                // shows the generic success message — it can never fail the
                // already-committed purchase via this method's outer catch.
                string? successMessage = null;
                if (result.IsSuccess)
                {
                    var commercialNumber = await UiHelpers.GetCommercialNumberSafeAsync(result.Data);
                    successMessage = string.IsNullOrWhiteSpace(commercialNumber)
                        ? AppLang.T("Common.Msg.Saved")
                        : AppLang.T("Purchase.Msg.Created", commercialNumber);
                }

                UiHelpers.ShowResult(this, result, successMessage);

                if (result.IsSuccess)
                {
                    _saved = true;
                    DialogResult = DialogResult.OK;
                    Close();
                }
            }
            catch
            {
                UiHelpers.ShowError(this, AppLang.T("Common.Msg.DbConnectionFailed"));
            }
            finally
            {
                _btnSave.Enabled = true;
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // إغلاق عبر X أو Esc بعد نجاح الحفظ لا يجب أن يبدو إلغاءً
            if (_saved) DialogResult = DialogResult.OK;
            base.OnFormClosing(e);
        }
    }
}
