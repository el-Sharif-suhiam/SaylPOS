using System.Text;
using Common.DTOs;
using Common.DTOs.RequestModels;
using Common.DTOs.ViewModel;
using Common.Results;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sayl.Core.Data;
using Sayl.Core.Services;
using Sayl.UI.Controls;
using Sayl.UI.Infrastructure;

namespace Sayl.UI.Forms
{
    /// <summary>
    /// واجهة الكاشير: بحث حي أثناء الكتابة، سلة بيع في المنتصف، وأزرار مجمعة بلمسات كبيرة.
    /// </summary>
    public class PosForm : Form
    {
        // ═══════════════════════════════════════════════
        // 📖 نماذج البيانات الصغيرة للشاشة (nested classes):
        //  • CartItem: بند السلة في الذاكرة فقط — Total خاصية محسوبة
        //    (Price × Quantity) تتحدث تلقائيًا، لا حقل يُنسى تحديثه.
        //  • SearchItem: منتج + رصيده الحالي — القائمة المنسدلة تعرض
        //    الرصيد بجانب الاسم (لماذا القائمة؟ الكاشير يقرأ «متوفر 3»
        //    قبل الإضافة لا بعدها — قرار UX بلا رسائل مزعجة).
        // قاعدة عامة: نماذج العرض الصغيرة تعيش داخل الشاشة التي تخدمها
        // ولا تتسرب للطبقات الأدنى — العزل يبقي PosForm مفهومًا كوحدة.
        // ═══════════════════════════════════════════════
        private sealed class CartItem
        {
            public int ProductId { get; init; }
            public string ProductName { get; init; } = "";

            /// <summary>المرحلة 5: سعر الوحدة الأساس (الحقيقة المخزنة VULN-14) —
            /// سعر وحدة الإدخال للعرض فقط = Math.Round(Price × UnitFactor, 2)،
            /// والإجماليات دائمًا من رياضيات الأساس (Price × BaseQuantity) —
            /// لا ضرب/قسمة مرتين. حافة الخانتين الموثقة: كرتون سعره 115
            /// ومعامله 12 → سعر الأساس 9.58 (العرض) والكرتون يظل 115 إجمالًا.</summary>
            public decimal Price { get; init; }

            /// <summary>المرحلة 5: الكمية المُدخلة بوحدة الإدخال (ما يكتبه
            /// الكاشير: 2 كرتون). الوحدة الأساس = نفس الكمية القديمة.</summary>
            public decimal Quantity { get; set; }

            /// <summary>المرحلة 5: الوحدة المختارة — IsBase = وحدة الأساس
            /// (المرآة لـ Product.Unit) وتُرسل للخدمة بلا لقطة (UnitName null).
            /// Units = وحدات المنتج النشطة (الأساس أولًا) لقائمة العمود.</summary>
            public bool IsBase { get; set; } = true;
            public string? UnitName { get; set; }
            public decimal UnitFactor { get; set; } = 1m;
            public List<DtoProductUnit> Units { get; init; } = new();

            /// <summary>الكمية بالوحدة الأساس (الحقيقة المخزنة) — نفس معادلة
            /// الخدمة بالضبط: Math.Round(Entered × Factor, 3, AwayFromZero).</summary>
            public decimal BaseQuantity => Math.Round(Quantity * UnitFactor, 3, MidpointRounding.AwayFromZero);

            /// <summary>سعر وحدة الإدخال للعرض فقط (سعر الأساس × المعامل).</summary>
            public decimal DisplayPrice => Math.Round(Price * UnitFactor, 2, MidpointRounding.AwayFromZero);

            public decimal Total => Price * BaseQuantity;
        }

        private sealed class SearchItem
        {
            public DtoProduct Product { get; init; } = null!;
            public decimal Stock { get; init; }
        }

        private readonly List<CartItem> _cart = new();
        private Dictionary<int, decimal> _stockByProduct = new();
        private int? _sessionId;

        // شريط العلوي
        private TextBox _txtSearch = null!;
        private Label _lblSession = null!;

        // قائمة البحث الحية
        private Panel _searchPopup = null!;
        private ListBox _lstResults = null!;
        private System.Windows.Forms.Timer _searchTimer = null!;
        private int _searchSeq;

        // ══ نظام Buffer للمسح الضوئي: يلتقط الباركود من أي حقل ══
        // يمنع الباركود من الوصول لحقل غير _txtSearch —
        // الكاشير قد يقف على حقل الخصم/الضريبة ومسح الباركود يذهب للحقل الخاطئ.
        private const int ScannerManualMs = 80;
        private const int ScannerDoneMs = 500;
        private readonly StringBuilder _scanBuf = new();
        private Control? _heldControl;
        private readonly System.Windows.Forms.Timer _burstTimer = new() { Interval = ScannerManualMs };
        private readonly System.Windows.Forms.Timer _doneTimer = new() { Interval = ScannerDoneMs };

        // منطقة السلة
        private Label _lblItemsBadge = null!;
        private Label _lblStockWarn = null!;
        private DataGridView _gridCart = null!;
        private System.Windows.Forms.Timer _warnTimer = null!;

        // لوحة الأوامر
        private Label _lblCustomer = null!;
        private Label _lblSubtotal = null!;
        private Label _lblNet = null!;
        private TextBox _txtDiscount = null!;
        private TextBox _txtTax = null!;
        private Button _btnPay = null!;
        private Button _btnSuspend = null!;

        private int? _customerId;
        private string? _customerName;

        public PosForm()
        {
            BuildUi();
            KeyPreview = true;
            _burstTimer.Tick += (_, _) => ReplayManual();
            _doneTimer.Tick += (_, _) => CommitScan();
            Load += async (_, _) =>
            {
                await OpenSessionAsync();
                await RefreshStockAsync();
                OpenCustomerDisplay(); // 📖 شاشة الزبون الثانية (إن وُجدت شاشة ثانية)
            };
            FormClosing += (_, _) => CloseCustomerDisplay();
        }

        // ═══════════════════════════════════════════════
        // 📖 شاشة الزبون الثانية (Customer Display) — دورة حياتها هنا:
        //
        //  1. OpenCustomerDisplay (عند فتح POS):
        //     TryCreate يفحص Screen.AllScreens — شاشة واحدة = لا شيء يفتح
        //     (صمت تام بلا أخطاء). شاشة ثانية = النافذة تفتح عليها بحدودها.
        //
        //  2. التغذية الحية:
        //     كل RefreshCart (إضافة/حذف/كمية/تعليق/مسح) يمر بـ
        //     NotifyCustomerDisplay فيصل الجديد للزبون لحظيًا.
        //
        //  3. ClearCustomerDisplay:
        //     بعد إتمام البيع نعيد شاشة الزبون للترحيب (لحظة الشكر
        //     ثم شاشة نظيفة للزبون التالي).
        //
        //  4. CloseCustomerDisplay (عند إغلاق POS): الشاشة تموت مع أمها.
        //
        //  أي فشل بالشاشة الثانية لا يمس البيع — try/catch حول كل لمسة.
        // ═══════════════════════════════════════════════
        private CustomerDisplayForm? _customerDisplay;

        private void OpenCustomerDisplay()
        {
            try
            {
                _customerDisplay = CustomerDisplayForm.TryCreate();
                _customerDisplay?.Show(this); // Show لا ShowDialog — عرض مستمر بالخلفية
            }
            catch
            {
                _customerDisplay = null; // فشل فتح الشاشة الثانية لا يعطل البيع أبدًا
            }
        }

        /// <summary>إيصال لقطة السلة الحالية لشاشة الزبون (يستدعى من RefreshCart).</summary>
        private void NotifyCustomerDisplay(bool checkoutRequested = false)
        {
            if (_customerDisplay == null || _customerDisplay.IsDisposed) return;
            try
            {
                _customerDisplay.UpdateCart(
                    _cart.Select(i => (i.ProductName, i.Quantity,
                            i.UnitName ?? i.Units.FirstOrDefault(u => u.IsBase)?.Name,
                            i.DisplayPrice, i.BaseQuantity, i.Total)).ToList(),
                    DiscountAmountForDisplay,
                    TaxAmountForDisplay,
                    NetTotal,
                    checkoutRequested);
            }
            catch
            {
                // عرض الزبون تحسين — أي خلل فيه يُهمل بصمت
            }
        }

        private void CloseCustomerDisplay()
        {
            try
            {
                _customerDisplay?.Close();
                _customerDisplay?.Dispose();
            }
            catch { /* هدوء */ }
            _customerDisplay = null;
        }

        // ══ التقاط الباركود من أي حقل ══
        // يمنع الباركود من الوصول لحقل غير _txtSearch —
        // الكاشير قد يقف على حقل الخصم/الضريبة ومسح الباركود يذهب للحقل الخاطئ.
        // الآلية: كل حرف يُخزّن في buffer ويُمنع من الوصول للحقل،
        // وعند Enter أو انتهاء القارئ (500ms) يُنسخ للحقل الصحيح.
        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            if (char.IsControl(e.KeyChar)) return;

            _scanBuf.Append(e.KeyChar);
            e.Handled = true;
            if (_scanBuf.Length == 1)
            {
                _heldControl = ActiveControl;
                _burstTimer.Stop();
                _burstTimer.Start();
            }
            else
            {
                _burstTimer.Stop();
                _doneTimer.Stop();
                _doneTimer.Start();
            }
        }

        private void ReplayManual()
        {
            _burstTimer.Stop();
            if (_scanBuf.Length >= 2) return;

            if (_heldControl is TextBox tb)
            {
                string s = _scanBuf.ToString();
                int pos = tb.SelectionStart;
                tb.Text = tb.Text.Insert(pos, s);
                tb.SelectionStart = pos + s.Length;
            }
            _scanBuf.Clear();
            _heldControl = null;
        }

        private void CommitScan()
        {
            _doneTimer.Stop();
            if (_scanBuf.Length >= 2)
            {
                string term = _scanBuf.ToString();
                _scanBuf.Clear();
                _heldControl = null;

                _txtSearch.Text = term;
                _txtSearch.Focus();
                _searchTimer.Stop();
                _ = SearchCommitAsync();
            }
            else
            {
                _scanBuf.Clear();
                _heldControl = null;
            }
        }

        // ═══════════════════════════════════════════════
        // 📖 اختصارات الكاشير (Function Keys) — تُلتقط هنا مركزيًا
        // عبر ProcessCmdKey حتى تعمل ولو كان التركيز داخل مربع البحث.
        // المفاتيح المعتمدة (تظهر على الأزرار أيضًا):
        //   F2 = دفع الآن   | F3 = تعليق   | F4 = اختيار عميل
        //   F9 = آخر فاتورة | F12 = مرتجع
        // لإضافة اختصار: أضف case هنا + أظهر المفتاح في نص الزر المعني.
        // ملاحظة الأمان: لا يوجد تعارض مع Enter (بحث/إضافة) وEsc (إغلاق القوائم)
        // لأن مفاتيح F لا تُستهلك بأي معالج آخر في هذه الشاشة.
        // ═══════════════════════════════════════════════
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            switch (keyData)
            {
                case Keys.F2:
                    _ = CheckoutAsync(suspend: false);
                    return true;

                case Keys.F3:
                    _ = CheckoutAsync(suspend: true);
                    return true;

                case Keys.F4:
                    PickCustomer();
                    return true;

                case Keys.F9:
                    using (var form = new LastInvoiceForm(SessionState.CurrentUser?.UserId ?? 0))
                        form.ShowDialog(this);
                    _txtSearch.Focus(); // الماسح جاهز بعد إغلاق النافذة
                    return true;

                case Keys.F12:
                    ShowReturnForm();
                    return true;
            }

            return base.ProcessCmdKey(ref msg, keyData);
        }

        // ═══════════════════════════════════════════════
        // بناء الواجهة
        // 📖 شاشة POS تبنى بنمط «الإرساء الثلاثي»:
        //    ┌───────────┬──────────────────┬──────────┐
        //    │ (Top)     │ شريط العلوي       │          │
        //    ├───────────┴──────────────────┤ الأزرار   │
        //    │                            │ (Right   │
        //    │   سلة الفاتورة (Fill)        │  388px)  │
        //    │                            │          │
        //    └────────────────────────────┴──────────┘
        //  قاعدة الإرساء في WinForms: **آخر ما يُضاف يُرسّى أولًا**
        //  (يأخذ حافته قبل غيره) — لذلك ترتيب الأسطر الأربعة أدناه
        //  مقصود وعكسي منطقيًا: نضيف Fill أولًا حتى يُرسى أخيرًا
        //  ويملأ فقط ما تبقى بعد Top وRight.
        //  لتغيير عرض لوحة الأزرار: Width=388 داخل BuildActionPanel.
        //  لتغيير ارتفاع الشريط العلوي: Height=74 داخل BuildTopBar.
        // ═══════════════════════════════════════════════
        private void BuildUi()
        {
            Text = AppLang.T("Pos.Form.Title");
            WindowState = FormWindowState.Maximized;
            MinimumSize = new Size(1024, 640);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = AppTheme.Bg;
            RightToLeft = RightToLeft.Yes;
            Icon = Brand.AppIcon;

            BuildCartArea();     // Fill (يُرسّى أخيرًا)
            BuildActionPanel();  // Dock Right
            BuildTopBar();       // Dock Top (يمتد بكامل العرض)
            BuildSearchPopup();
        }

        // ───────────────── الشريط العلوي ─────────────────
        // 📖 الشريط الكحلي العلوي: الشعار + اسم النظام + مربع البحث
        // (يستقبله الكتابة اليدوية والماسح الضوئي معًا) + حالة الجلسة + خروج.
        // داخل اللوحة: عناصر بإرساء Left/Right/Fill — في RTL:
        // ترتيب Add يحدد التراصف من الحواف نحو الداخل (اقرأ بترتيب الأسطر).
        private void BuildTopBar()
        {
            var top = new Panel { Dock = DockStyle.Top, Height = 74, BackColor = AppTheme.SidebarBg, Padding = new Padding(14, 12, 14, 12) };

            _lblSession = new Label
            {
                Text = AppLang.T("Pos.Session.Opening"),
                Dock = DockStyle.Left,
                Width = 170,
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = AppTheme.TextMuted,
                Font = new Font("Segoe UI", 9.5F)
            };

            var _logoMark = Brand.MakeLogo(46, AppTheme.SidebarBg);
            _logoMark.Dock = DockStyle.Left;
            _logoMark.Margin = new Padding(0);
            _logoMark.Padding = new Padding(2);

            var lblBrand = new Label
            {
                Text = AppLang.T("Pos.Brand"),
                Dock = DockStyle.Left,
                Width = 165,
                TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 13F, FontStyle.Bold)
            };

            var searchHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(24, 0, 24, 0) };
            _txtSearch = new TextBox
            {
                Dock = DockStyle.Fill,
                Font = new Font("Segoe UI", 14F),
                BackColor = AppTheme.SidebarHover,
                ForeColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle
            };
            // 📖 مربع البحث — قلب شاشة الكاشير:
            //  • الكتابة اليدوية: TextChanged → بحث حي بعد 250ms (debounce
            //    داخل _searchTimer) يعرض قائمة النتائج المنسدلة.
            //  • الماسح الضوئي/QR: يكتب بسرعة ثم Enter → SearchCommitAsync
            //    يضيف المنتج المطابق فورًا للسلة.
            //  • PlaceholderText: النص الإرشادي الرمادي — غيّره بحرية.
            //  • Font بحجم 14: مقصود كبيرًا لقراءة سريعة خلف الكاشير.
            _txtSearch.PlaceholderText = AppLang.T("Pos.Search.Placeholder");
            _txtSearch.TextChanged += (_, _) => OnSearchTextChanged();
            _txtSearch.KeyDown += Search_KeyDown;
            searchHost.Controls.Add(_txtSearch);

            var btnLogout = AppTheme.MakeButton(AppLang.T("Pos.Button.Logout"), AppTheme.SidebarHover,
                foreColor: Color.FromArgb(252, 165, 165), hoverColor: AppTheme.PrimaryDark, height: 50);
            btnLogout.Dock = DockStyle.Left;
            btnLogout.Width = 92;
            btnLogout.Font = new Font("Segoe UI", 10F, FontStyle.Bold);
            btnLogout.Click += async (_, _) => await LogoutAsync();

            // زر تبديل اللغة — كبسولة Eng/Ara بجوار زر الخروج (عموديًا وسط الشريط)
            var btnLang = AppTheme.MakeLanguageSwitchButton();
            btnLang.Dock = DockStyle.Left;
            btnLang.Width = 64;
            btnLang.Margin = new Padding(6, 8, 6, 8);

            // 🕐 VULN-45 + طلب المالك: ساعة البرنامج الحية — التاريخ والوقت
            // من AppClock (UTC+3 ثابت) لا من ساعة الجهاز: الكاشير يرى «توقيت
            // البرنامج» الرسمي الذي تُخزن به الفواتير، فلا لخبطة بين ما
            // يُسجل وما يُعرض مهما عُبث بساعة ويندوز.
            var lblClock = new Label
            {
                Dock = DockStyle.Right,
                Width = 210,
                TextAlign = ContentAlignment.MiddleRight,
                ForeColor = Color.FromArgb(147, 197, 253), // Sky — مميزة على الكحلي
                Font = new Font("Segoe UI", 11F, FontStyle.Bold)
            };
            AppClockLabel.Attach(lblClock);

            // ترتيب الإرساء المعكوس: الأخير يُرسّى أولًا
            top.Controls.Add(_txtSearch.Parent!);
            top.Controls.Add(_lblSession);
            top.Controls.Add(lblBrand);
            top.Controls.Add(_logoMark);
            top.Controls.Add(btnLogout);
            top.Controls.Add(btnLang); // زر اللغة يسار زر الخروج
            top.Controls.Add(lblClock); // الساعة: أول Right في RTL = أقصى اليمين فوق الشعار
            Controls.Add(top);
        }

        // ───────────────── قائمة نتائج البحث الحية ─────────────────
        // ═══════════════════════════════════════════════
        // 📖 BuildSearchPopup: «القائمة المنسدلة المصنوعة يدويًا» — Panel
        // عائم فوق كل شيء (BringToFront) يظهر/يختفي حسب نتائج البحث:
        //
        //  • ليس ComboBox: نحتاج بطاقة نتائج غنية (اسم + سعر + رصيد
        //    ملوّن حسب الحالة) — فنرسمها بأنفسنا (OwnerDrawFixed).
        //  • الموقع: RepositionSearchPopup يحسب إحداثيات شاشة مربع البحث
        //    (PointToScreen) ثم يعيدها لنظام النافذة (PointToClient) —
        //    القائمة «تلتصق» بالمربع حتى لو تحركت النافذة.
        //  • الارتفاع ديناميكي: صف × 54px بحد أقصى 380 (ShowSearchPopup).
        //  • مؤقتان حيويان هنا:
        //    _searchTimer (250ms) = debounce: الكتابة السريعة لا ترمي
        //      استعلامًا لكل حرف — استعلام واحد بعد توقف القلم.
        //    _warnTimer (4s) = تلاشي تلقائي لتحذيرات المخزون — الرسالة
        //      الحمراء تموت وحدها (لا نقر إغلاق إضافي على الكاشير).
        //  • Resize يخفي القائمة: نافذة كشير تتحجم كثيرًا — القائمة
        //    المعرفة على موضع قديم تبدو معلقة؛ الإخفاء أرخص من مطاردتها.
        // ═══════════════════════════════════════════════
        private void BuildSearchPopup()
        {
            _searchPopup = new Panel
            {
                Visible = false,
                Width = 600,
                Height = 320,
                BackColor = AppTheme.CardBg,
                BorderStyle = BorderStyle.FixedSingle
            };

            _lstResults = new ListBox
            {
                Dock = DockStyle.Fill,
                DrawMode = DrawMode.OwnerDrawFixed,
                ItemHeight = 54,
                BorderStyle = BorderStyle.None,
                Font = new Font("Segoe UI", 11F),
                IntegralHeight = false
            };
            _lstResults.DrawItem += LstResults_DrawItem;
            _lstResults.Click += async (_, _) => await AddSelectedResult();
            _lstResults.KeyDown += LstResults_KeyDown;
            _searchPopup.Controls.Add(_lstResults);

            Controls.Add(_searchPopup);
            _searchPopup.BringToFront();

            _searchTimer = new System.Windows.Forms.Timer { Interval = 250 };
            _searchTimer.Tick += async (_, _) =>
            {
                _searchTimer.Stop();
                await RunLiveSearchAsync();
            };

            _warnTimer = new System.Windows.Forms.Timer { Interval = 4000 };
            _warnTimer.Tick += (_, _) =>
            {
                _lblStockWarn.Text = "";
                _warnTimer.Stop();
            };

            Resize += (_, _) => { if (_searchPopup.Visible) HideSearchPopup(); };
        }

        // 📖 LstResults_DrawItem: الرسم اليدوي لبطاقة نتيجة (OwnerDraw):
        // DrawBackground ثم نرسم بأنفسنا مستطيل الخلفية (محدد=PrimaryLight)
        // وسطرين: الاسم (غامق 11.5) ثم «السعر • الرصيد» (9pt).
        // الرصيد ملوّن دلاليًا: رمادي لغير المخزني، أحمر=صفر، برتقالي≤10،
        // أخضر غير ذلك — عين الكاشير تمسك الحالة قبل قراءة الرقم.
        // StringFlags.DirectionRightToLeft: النص يرتب يمينًا داخل المستطيل.
        private void LstResults_DrawItem(object? sender, DrawItemEventArgs e)
        {
            e.DrawBackground();
            if (e.Index < 0 || e.Index >= _lstResults.Items.Count)
                return;

            bool selected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
            using var bgBrush = new SolidBrush(selected ? AppTheme.PrimaryLight : AppTheme.CardBg);
            e.Graphics.FillRectangle(bgBrush, e.Bounds);

            var item = (SearchItem)_lstResults.Items[e.Index]!;

            using var nameBrush = new SolidBrush(AppTheme.TextPrimary);
            using var subBrush = new SolidBrush(selected ? AppTheme.PrimaryDark : AppTheme.TextMuted);
            using var nameFont = new Font("Segoe UI", 11.5F, FontStyle.Bold);
            using var subFont = new Font("Segoe UI", 9F);

            var format = new StringFormat(StringFormatFlags.DirectionRightToLeft);
            var rect = new Rectangle(e.Bounds.X + 12, e.Bounds.Y + 5, e.Bounds.Width - 24, e.Bounds.Height - 10);

            string stockText = item.Product.Type == "stock"
                ? AppLang.T("Pos.Search.InStock", item.Stock)
                : AppLang.T("Pos.Search.NotStocked");
            var stockBrush = new SolidBrush(
                item.Product.Type != "stock" ? AppTheme.TextMuted :
                item.Stock <= 0 ? AppTheme.Danger :
                item.Stock <= 10 ? AppTheme.Warning : AppTheme.Success);

            e.Graphics.DrawString(item.Product.Name, nameFont, nameBrush,
                new Rectangle(rect.X, rect.Y, rect.Width - 150, 26), format);
            e.Graphics.DrawString($"{UiHelpers.Money(item.Product.BasePrice)}  •  {stockText}", subFont, stockBrush,
                new Rectangle(rect.X, rect.Y + 27, rect.Width - 24, 20), format);
        }

        // 📖 RepositionSearchPopup/Show/Hide: دورة حياة القائمة المنسدلة —
        // Show: موضع + ارتفاع ديناميكي (صفوف × 54 بحد 380) + BringToFront.
        // Hide: إخفاء + إعادة التركيز لمربع البحث (الماسح أولوية دائمًا).
        private void RepositionSearchPopup()
        {
            var host = _txtSearch.Parent!;
            var screenPoint = host.PointToScreen(new Point(host.Width - _searchPopup.Width - 4, host.Bottom + 6));
            _searchPopup.Location = PointToClient(screenPoint);
            _searchPopup.BringToFront();
        }

        private void ShowSearchPopup(int resultCount)
        {
            RepositionSearchPopup();
            // السقف 440 = 8 صفوف × 54 + هامش: كانت القيمة 380 تقتطع الصف
            // الأخير (نتائج البحث تُقص بـ8 — الكاشير كان يفقد آخر منتج دون مسح)
            _searchPopup.Height = Math.Min(resultCount * _lstResults.ItemHeight + 8, 440);
            _searchPopup.Visible = true;
            _searchPopup.BringToFront();
        }

        private void HideSearchPopup()
        {
            _searchPopup.Visible = false;
            ActiveControl = _txtSearch;
        }

        // ───────────────── تنظيف مدخلات الماسح الضوئي ─────────────────
        /// <summary>
        /// يزيل ترويسات معرّفات الرموز التي ترسلها قارئات 2D (QR/DataMatrix/GS1)
        /// مثل ]Q3 و ]C1 و ]d2، إضافة إلى أسطر الإرجاع الزائدة — حتى تطابق
        /// قيمة الباركود المخزنة في قاعدة البيانات مطابقة تامة.
        /// </summary>
        private static string CleanScannerInput(string raw)
        {
            string text = (raw ?? "").Trim().TrimEnd('\r', '\n').Trim();

            // ترويسة معرّف الرمز: ']' + حرف معرّف + محرف فك الترميز (AIM symbology identifier)
            while (text.Length > 3 && text[0] == ']' && char.IsLetter(text[1]) && char.IsLetterOrDigit(text[2]))
                text = text[3..].Trim();

            return text;
        }

        /// <summary>
        /// هل النمط يشبه إدخال ماسح ضوئي (وليس بحث اسم يدوي)؟
        /// أرقام فقط (باركود EAN) أو SKU حرفي-رقمي متصل (SAYL-0123 / P00123) —
        /// النص العربي المفصول بمسافات لا يدخل النمط أبدًا فلا تُبتلع كتابة الكاشير.
        /// </summary>
        private static bool LooksLikeScannerToken(string text) =>
            text.Length >= 4 && text.Length <= 30 && !text.Contains(' ')
            && text.All(c => char.IsAsciiDigit(c) || char.IsAsciiLetter(c) || c == '-' || c == '.');

        /// <summary>تنبيه مسح غير معروف: رسالة حمراء مؤقتة + صوت تحذير، دون أي نافذة حوارية تعيق المسح.</summary>
        private void ShowScanNotFound(string scanned)
        {
            ShowStockWarn(AppLang.T("Pos.Search.NotFound", scanned));
            System.Media.SystemSounds.Exclamation.Play();
        }

        private void OnSearchTextChanged()
        {
            _searchTimer.Stop();

            if (string.IsNullOrWhiteSpace(_txtSearch.Text))
            {
                HideSearchPopup();
                return;
            }

            _searchTimer.Start();
        }

        // ═══════════════════════════════════════════════
        // 📖 منطق مسارات البحث الثلاثة — خريطة القرار في RunLiveSearchAsync:
        //
        //  1) LooksLikeScannerToken(term) صادف المنتج → أضف فورًا وأنهِ.
        //  2) رمز نمطي لا يعرف منتجًا → ShowScanNotFound (رسالة حمراء
        //     مؤقتة + صوت) — لا صمت أبدًا: كاشير القارئ 2D يعتمد على
        //     الإشارة السلبية مثل الإيجابية.
        //  3) نص حر → 8 نتائج كحد أقصى + تحديد أول نتيجة جاهزًا لـ Enter.
        //
        // ⚠️ _searchSeq (عداد التسلسل): حارس السباق — لو بدأ الكاشير بحثًا
        //    ثم عدّل النص قبل عودة النتيجة الأولى، النتيجة القديمة
        //    تُهمل (seq != _searchSeq) فلا «يرتد» البحث لاحقًا ويكتب فوق
        //    نتائج أحدث. كل مسار async يعود للواجهة عبر هذا الحارس.
        // ═══════════════════════════════════════════════
        private async Task RunLiveSearchAsync()
        {
            string term = CleanScannerInput(_txtSearch.Text);
            if (term.Length == 0)
            {
                HideSearchPopup();
                return;
            }

            if (term != (_txtSearch.Text?.Trim() ?? ""))
                _txtSearch.Text = term; // إظهار النص المنظف (بلا ترويسة الرمز) للكاشير

            int seq = ++_searchSeq;
            try
            {
                using var scope = Program.Services.CreateScope();
                var productService = scope.ServiceProvider.GetRequiredService<clsProductService>();

                // مسار الماسح الضوئي (باركود/QR بدون Enter): إضافة فورية عند المطابقة التامة،
                // وتنبيه واضح عند عدم معرفة الرمز — لا صمت (كاشير القارئ 2D يعتمد عليه)
                if (LooksLikeScannerToken(term))
                {
                    var byBarcode = await productService.ResolveBarcodeAsync(term);
                    if (seq != _searchSeq) return;
                    if (byBarcode.IsSuccess && byBarcode.Data != null)
                    {
                        // M3-review: مسارا المسح (Enter المباشر والسباق المؤجَّل)
                        // يتعاملان مع الرمز نفسه بالطريقة نفسها — يمرر الحل للسلة
                        // فتُضاف قطعة من وحدة الرمز لا وحدة الأساس (مطابق لفرع
                        // SearchCommitAsync حرفيًا)
                        await AddToCartAsync(new DtoProduct
                        {
                            ProductId = byBarcode.Data.ProductId,
                            Name = byBarcode.Data.ProductName,
                            Barcode = byBarcode.Data.Barcode,
                            Unit = byBarcode.Data.Unit,
                            Type = byBarcode.Data.ProductType,
                            BasePrice = byBarcode.Data.BasePrice,
                            IsActive = byBarcode.Data.ProductIsActive
                        }, byBarcode.Data);
                        FinishSearchInput();
                        return;
                    }

                    // رمز نمطي-مسح لا يعرف منتجًا: ليس بحث اسم — ننبه و ننهي الإدخال
                    ShowScanNotFound(term);
                    FinishSearchInput();
                    return;
                }

                // VULN-38: الحد يُدفع إلى SQL (take: 8) — كان الكتالوج
                // يُنقل كاملًا عبر السلك ثم يُقص في الذاكرة كل ضغطة بحث حية.
                var matches = (await productService.GetProductsListAsync(term, take: 8))
                    .Select(p => new SearchItem
                    {
                        Product = p,
                        Stock = _stockByProduct.TryGetValue(p.ProductId, out decimal st) ? st : 0m
                    })
                    .ToList();

                if (seq != _searchSeq) return;

                _lstResults.BeginUpdate();
                _lstResults.Items.Clear();
                foreach (var m in matches)
                    _lstResults.Items.Add(m);
                _lstResults.EndUpdate();

                if (matches.Count == 0)
                    HideSearchPopup();
                else
                {
                    ShowSearchPopup(matches.Count);
                    _lstResults.SelectedIndex = 0;
                }
            }
            catch
            {
                // فشل البحث لا يعطل الكاشير
            }
        }

        // 📖 Search_KeyDown: مفتاحان فقط — Down ينقل التحديد للقائمة
        // (سهم الكاشير لا يحتاج فأرة)، وEnter يقطع الـ debounce ويكلف
        // فورًا (الماسح يرسل Enter — الانتظار 250ms يبطئ مسحًا متسلسلًا).
        private void Search_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Down && _searchPopup.Visible && _lstResults.Items.Count > 0)
            {
                e.SuppressKeyPress = true;
                _lstResults.Focus();
                _lstResults.SelectedIndex = Math.Max(0, _lstResults.SelectedIndex);
                return;
            }

            if (e.KeyCode != Keys.Enter)
                return;

            e.SuppressKeyPress = true;
            _searchTimer.Stop();
            _ = SearchCommitAsync();
        }

        /// <summary>Enter في مربع البحث: اختيار المحدد إن كانت القائمة ظاهرة، وإلا بحث مباشر.</summary>
        private async Task SearchCommitAsync()
        {
            if (_searchPopup.Visible && _lstResults.SelectedIndex >= 0)
            {
                await AddSelectedResult();
                return;
            }

            string term = CleanScannerInput(_txtSearch.Text);
            if (term != (_txtSearch.Text?.Trim() ?? ""))
                _txtSearch.Text = term;
            if (term.Length == 0) return;

            bool scannerLike = LooksLikeScannerToken(term);

            try
            {
                using var scope = Program.Services.CreateScope();
                var productService = scope.ServiceProvider.GetRequiredService<clsProductService>();

                var byBarcode = await productService.ResolveBarcodeAsync(term);
                if (byBarcode.IsSuccess && byBarcode.Data != null)
                {
                    // M3: مسار الحلّ الوحيد — نمرر الحل نفسه للسلة ليعرف
                    // وحدة الباركود (كرتون/علبة) فتُضاف قطعة واحدة من
                    // الوحدة الممسوحة لا وحدة الأساس (انظر AddToCartAsync).
                    await AddToCartAsync(new DtoProduct
                    {
                        ProductId = byBarcode.Data.ProductId,
                        Name = byBarcode.Data.ProductName,
                        Barcode = byBarcode.Data.Barcode,
                        Unit = byBarcode.Data.Unit,
                        Type = byBarcode.Data.ProductType,
                        BasePrice = byBarcode.Data.BasePrice,
                        IsActive = byBarcode.Data.ProductIsActive
                    }, byBarcode.Data);
                    FinishSearchInput();
                    return;
                }

                // رمز مسح بلا مطابقة: تنبيه وإنهاء — لا نوقع الكاشير في بحث اسم متبقي في الحقل
                if (scannerLike)
                {
                    ShowScanNotFound(term);
                    FinishSearchInput();
                    return;
                }

                await RunLiveSearchAsync();
                if (_lstResults.Items.Count == 1)
                    await AddSelectedResult();
            }
            catch
            {
                UiHelpers.ShowError(this, AppLang.T("Pos.Msg.SearchFailed"));
            }
        }

        // 📖 LstResults_KeyDown: تفاعل لوحة مفاتيح كامل داخل القائمة —
        // Enter=اختيار، Esc=إخفاء (وعودة للمربع)، Up عند أول عنصر يعيد
        // التركيز للمربع (دورة مغلقة: المربع ↔ القائمة بلا فأرة أبدًا).
        private void LstResults_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                _ = AddSelectedResult();
            }
            else if (e.KeyCode == Keys.Escape)
            {
                e.SuppressKeyPress = true;
                HideSearchPopup();
            }
            else if (e.KeyCode == Keys.Up && _lstResults.SelectedIndex <= 0)
            {
                e.SuppressKeyPress = true;
                _txtSearch.Focus();
            }
        }

        private async Task AddSelectedResult()
        {
            if (_lstResults.SelectedIndex < 0 || _lstResults.SelectedIndex >= _lstResults.Items.Count)
                return;

            if (_lstResults.Items[_lstResults.SelectedIndex] is not SearchItem item)
                return;

            await AddToCartAsync(item.Product);
            FinishSearchInput();
        }

        // 📖 FinishSearchInput: «تصفير دورة البحث» — يبطل أي بحث جارٍ
        // (زيادة _searchSeq تهمل نتائجه)، يوقف المؤقت، يمسح المربع،
        // ويخفي القائمة. يستدعى بعد كل إضافة ناجحة — المربع جاهز
        // دائمًا للمسح التالي (دورة ماسح متسلسلة بلا بقايا نص قديم).
        private void FinishSearchInput()
        {
            _searchSeq++;
            _searchTimer.Stop();
            _txtSearch.Clear();
            HideSearchPopup();
            _txtSearch.Focus();
        }

        // ───────────────── منطقة السلة (المنتصف) ─────────────────
        // 📖 BuildCartArea: بطاقة السلة = شريط عنوان Top + جدول Fill.
        // ⚠️ header.Paint: نمط «خط يدوي» — نرسم خطًا سفليًا فاصلًا بـ GDI+
        //    لأن Panel بلا إطار لا يملك خاصية «خط سفلي» — Paint يُستدعى
        //    كل إعادة رسم، فالخط يعاد رسمه صحيحًا دائمًا (لا يتوارى).
        // ترتيب الإرساء داخل الشريط (RTL): العنوان أقصى اليمين (Right
        // أولًا)، شارة البنود يساره، وتحذير المخزون Fill في الوسط.
        // داخل الحاوية: الجدول Fill أولًا ثم الشريط Top (ترتيب معكوس).
        private void BuildCartArea()
        {
            var container = new Panel { Dock = DockStyle.Fill, BackColor = AppTheme.Bg, Padding = new Padding(16, 12, 16, 12) };

            // شريط عنوان السلة
            var header = new Panel { Dock = DockStyle.Top, Height = 52, BackColor = AppTheme.CardBg, Padding = new Padding(16, 0, 16, 0) };
            header.Paint += (s, e) =>
                e.Graphics.DrawLine(new Pen(AppTheme.BorderColor), 0, header.Height - 1, header.Width, header.Height - 1);

            var lblTitle = new Label
            {
                Text = AppLang.T("Pos.Cart.Title"),
                Dock = DockStyle.Right,
                Width = 160,
                TextAlign = ContentAlignment.MiddleRight,
                Font = new Font("Segoe UI", 13F, FontStyle.Bold),
                ForeColor = AppTheme.TextPrimary
            };

            _lblItemsBadge = new Label
            {
                Text = AppLang.T("Pos.Cart.Empty"),
                Dock = DockStyle.Right,
                Width = 130,
                TextAlign = ContentAlignment.MiddleLeft,
                Font = new Font("Segoe UI", 10F),
                ForeColor = AppTheme.TextMuted
            };

            _lblStockWarn = new Label
            {
                Text = "",
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                Font = new Font("Segoe UI", 10F, FontStyle.Bold),
                ForeColor = AppTheme.Danger
            };

            header.Controls.Add(_lblStockWarn);
            header.Controls.Add(_lblItemsBadge);
            header.Controls.Add(lblTitle);

            // شبكة السلة
            _gridCart = new DataGridView { Dock = DockStyle.Fill, BackColor = AppTheme.CardBg };
            StyleCartGrid();

            container.Controls.Add(_gridCart);
            container.Controls.Add(header);

            Controls.Add(container);
        }

        // 📖 StyleCartGrid: جدول السلة — أثقل جدول تخصيصًا في النظام.
        // الفكرة: «أزرار داخل خلايا» — ثلاثة أعمدة أزرار (− كمية + حذف)
        // بينها عمود كمية قابل للتحرير مباشرة.
        //  • أزرار الأعمدة: DataGridViewButtonColumn — النقر يلتقط في
        //    GridCart_CellClick بمقارنة اسم العمود (وليس برقمه — لو
        //    أعدت ترتيب الأعمدة يبقى الالتقاط صحيحًا).
        //  • colQty وحده ReadOnly=false + خلفية FieldBg — «دعوة بصرية»
        //    للكتابة فوقه (بقية الجدول عرض فقط).
        //  • أرقام أكبر (12-14pt) من StyleGrid القياسي: شاشة كاشير
        //    تُقرأ من مسافة ذراع واقفًا — قاعدة «حجم الخط = مسافة القارئ».
        //  • CellValidating: حارس إدخال — أي نص غير رقمي في الكمية
        //    يُرفض قبل وصوله للبيانات (e.Cancel = ارجع للخلية).
        private void StyleCartGrid()
        {
            UiHelpers.StyleGrid(_gridCart);
            _gridCart.ReadOnly = false;
            _gridCart.RowTemplate.Height = 48;
            _gridCart.Font = new Font("Segoe UI", 12F);

            _gridCart.Columns.Clear();

            // اسم المنتج للقراءة فقط — الكاشير لا يعدل بيانات الصنف (فشل
            // طباعة الإيصال/تقارير الربح لو حُرف الاسم من السلة). الكمية وحدها قابلة للتحرير.
            _gridCart.Columns.Add(new DataGridViewTextBoxColumn { Name = "colProduct", HeaderText = AppLang.T("Common.Label.Product"), ReadOnly = true });

            var cPrice = new DataGridViewCellStyle { Format = "N2", Alignment = DataGridViewContentAlignment.MiddleCenter };
            _gridCart.Columns.Add(new DataGridViewTextBoxColumn { Name = "colPrice", HeaderText = AppLang.T("Common.Label.Price"), DefaultCellStyle = cPrice, ReadOnly = true });

            // المرحلة 5: عمود الوحدة — قائمة منسدلة لكل سطر بوحدات المنتج
            // النشطة (الأساس أولًا) من GetProductUnitsAsync. تغيير الوحدة
            // يعيد تحميل الكمية المُدخلة (نفس الكمية بالأساس بوحدة جديدة)
            // ويعيد حساب سعر العرض — الخدمة تتحقق وتحوّل عند الحد.
            var colUnit = new DataGridViewComboBoxColumn
            {
                Name = "colUnit",
                HeaderText = AppLang.T("Common.Label.Unit"),
                ReadOnly = false,
                FlatStyle = FlatStyle.Flat,
                FillWeight = 12
            };
            colUnit.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            colUnit.DefaultCellStyle.Font = new Font("Segoe UI", 11F, FontStyle.Bold);
            colUnit.DisplayStyle = DataGridViewComboBoxDisplayStyle.ComboBox;

            var colMinus = new DataGridViewButtonColumn { Name = "colMinus", HeaderText = " ", Text = "−", UseColumnTextForButtonValue = true, FlatStyle = FlatStyle.Flat, FillWeight = 6 };
            colMinus.DefaultCellStyle.ForeColor = AppTheme.Primary;
            colMinus.DefaultCellStyle.Font = new Font("Segoe UI", 14F, FontStyle.Bold);

            var colQty = new DataGridViewTextBoxColumn { Name = "colQty", HeaderText = AppLang.T("Common.Label.Qty"), ReadOnly = false, FillWeight = 10 };
            colQty.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            colQty.DefaultCellStyle.Font = new Font("Segoe UI", 13F, FontStyle.Bold);
            colQty.DefaultCellStyle.BackColor = AppTheme.FieldBg;

            var colPlus = new DataGridViewButtonColumn { Name = "colPlus", HeaderText = " ", Text = "+", UseColumnTextForButtonValue = true, FlatStyle = FlatStyle.Flat, FillWeight = 6 };
            colPlus.DefaultCellStyle.ForeColor = AppTheme.Success;
            colPlus.DefaultCellStyle.Font = new Font("Segoe UI", 14F, FontStyle.Bold);

            var colTotal = new DataGridViewTextBoxColumn { Name = "colTotal", HeaderText = AppLang.T("Common.Label.Total"), ReadOnly = true, FillWeight = 16 };
            colTotal.DefaultCellStyle = new DataGridViewCellStyle(cPrice) { Font = new Font("Segoe UI", 12F, FontStyle.Bold) };

            var colDelete = new DataGridViewButtonColumn { Name = "colDelete", HeaderText = AppLang.T("Pos.Cart.Delete"), Text = AppLang.T("Pos.Cart.Delete"), UseColumnTextForButtonValue = true, FlatStyle = FlatStyle.Flat, FillWeight = 8 };
            colDelete.DefaultCellStyle.ForeColor = AppTheme.Danger;

            _gridCart.Columns.AddRange(new DataGridViewColumn[] { colUnit, colMinus, colQty, colPlus, colTotal, colDelete });

            UiHelpers.Column(_gridCart, "colProduct").FillWeight = 33;
            UiHelpers.Column(_gridCart, "colPrice").FillWeight = 14;
            _gridCart.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;

            _gridCart.CellClick += GridCart_CellClick;
            _gridCart.CellValidating += GridCart_CellValidating;
            _gridCart.CellEndEdit += GridCart_CellEndEdit;
            _gridCart.DataError += (_, _) => { /* قيمة وحدة خارج قائمة الصف — تجاهل آمن */ };
        }

        // 📖 GridCart_CellValidating/CellEndEdit — زوج حراسة الكمية:
        //  Validating: يرفض أي نص غير رقمي قبل خروج التركيز (فيبقى
        //  المحرر مفتوحًا حتى يصحح المستخدم — لا قيمة فاسدة تصل أبدًا).
        //  CellEndEdit: قراءة القيمة → تقريب لصحيح → حد أدنى 1 →
        //  حد أقصى المتاح من المخزون (مع رسالة تقييد) → تحديث البند
        //  ثم BeginInvoke(RefreshCart): التأجيل للخارج من محرر الجدول
        //  بأمان — إعادة بناء الصفوف داخل CellEndEdit مباشرة تقتل
        //  التحرير نفسه (DataGridView يستاء من هدم صفوفه أثناء حديثه).
        private void GridCart_CellValidating(object? sender, DataGridViewCellValidatingEventArgs e)
        {
            if (_gridCart.Columns[e.ColumnIndex].Name != "colQty") return;
            if (!decimal.TryParse(e.FormattedValue?.ToString()?.Trim(), out _))
            {
                e.Cancel = true;
            }
        }

        private void GridCart_CellEndEdit(object? sender, DataGridViewCellEventArgs e)
        {
            if (e.RowIndex < 0 || e.RowIndex >= _cart.Count) return;

            var item = _cart[e.RowIndex];
            string colName = _gridCart.Columns[e.ColumnIndex].Name;

            // المرحلة 5: تغيير الوحدة — نفس الكمية بالأساس تُعاد كتابتها
            // بوحدة الإدخال الجديدة (10 كجم → 2 كيس)، والسقف يتحول (stock/معامل)
            // وسعر العرض يُعاد حسابه. الخدمة تتحقق عند الحد.
            if (colName == "colUnit")
            {
                string? selected = _gridCart[e.ColumnIndex, e.RowIndex].Value?.ToString();
                var unit = item.Units.FirstOrDefault(u => u.Name == selected);
                if (unit == null || unit.Name == item.UnitName)
                {
                    BeginInvoke(new Action(RefreshCart));
                    return;
                }

                decimal oldBase = item.BaseQuantity;
                item.UnitName = unit.IsBase ? null : unit.Name;
                item.IsBase = unit.IsBase;
                item.UnitFactor = unit.FactorToBase;

                decimal entered = Math.Round(oldBase / unit.FactorToBase, 3, MidpointRounding.AwayFromZero);
                if (entered <= 0) entered = 1;

                // سقف المخزون يتحول: stock بالأساس → entered بمعامل الوحدة
                // (أرضية لثلاثة منازل — لا يتجاوز المخزون بعد الضرب في المعامل)
                if (_stockByProduct.TryGetValue(item.ProductId, out decimal stock) &&
                    stock > 0 && entered * unit.FactorToBase > stock)
                {
                    entered = Math.Floor(stock / unit.FactorToBase * 1000m) / 1000m;
                    if (entered <= 0) entered = 1;
                    ShowStockWarn(AppLang.T("Pos.Warn.QtyCapped", item.ProductName, entered.ToString("0.###")));
                }

                item.Quantity = entered;
                BeginInvoke(new Action(RefreshCart));
                return;
            }

            if (colName != "colQty") return;

            string raw = _gridCart[e.ColumnIndex, e.RowIndex].Value?.ToString() ?? "";
            // كميات عشرية: تقريب إلى 3 منازل (AwayFromZero) — بلا اقتطاع صحيح
            decimal qty = decimal.TryParse(raw.Trim(), out decimal d)
                ? Math.Round(d, 3, MidpointRounding.AwayFromZero)
                : item.Quantity;

            if (qty <= 0) qty = 1;

            // حد أقصى صلب: لا تجاوز الكمية المتاحة — بالوحدة الأساس المقابلة
            // (المخزون بالأساس؛ الكمية المُدخلة × المعامل هي ما يُخصم فعلًا)
            if (_stockByProduct.TryGetValue(item.ProductId, out decimal stockCap) &&
                stockCap > 0 && qty * item.UnitFactor > stockCap)
            {
                decimal enteredCap = Math.Floor(stockCap / item.UnitFactor * 1000m) / 1000m;
                if (enteredCap > 0) qty = enteredCap;
                ShowStockWarn(AppLang.T("Pos.Warn.QtyCapped", item.ProductName, enteredCap.ToString("0.###")));
            }

            item.Quantity = qty;
            BeginInvoke(new Action(RefreshCart));
        }

        // 📖 GridCart_CellClick: «موزع أزرار السلة» — النقر على +/−/حذف
        // يلتقط بمقارنة اسم العمود (لا رقمه — إعادة ترتيب الأعمدة آمنة).
        //  • قبل أي شيء: إثبات التحرير المعلق (EndEdit) — الكمية المكتوبة
        //    جزء من العملية، وإلا عمل + على قيمة لم تُعتمد بعد.
        //  • + يفحص سقف المخزون قبل الزيادة (برسالة، لا صمت).
        //  • − ينزل بوحدة إدخال واحدة، وعند الكمية ≤ 1 يحذف السطر من السلة.
        private void GridCart_CellClick(object? sender, DataGridViewCellEventArgs e)
        {
            HideSearchPopup();

            // إثبات الكمية المكتوبة أولًا قبل أي عملية (+ / − / حذف)
            if (_gridCart.IsCurrentCellInEditMode)
            {
                if (!_gridCart.EndEdit())
                    _gridCart.CancelEdit();
            }

            if (e.RowIndex < 0 || e.RowIndex >= _cart.Count)
                return;

            string? colName = _gridCart.Columns[e.ColumnIndex].Name;
            var item = _cart[e.RowIndex];

            switch (colName)
            {
                case "colPlus":
                    // المرحلة 5: السقف بالوحدة الأساس — الكمية المُدخلة × المعامل
                    if (_stockByProduct.TryGetValue(item.ProductId, out decimal stockPlus) &&
                        stockPlus > 0 && item.BaseQuantity + item.UnitFactor > stockPlus)
                    {
                        ShowStockWarn(AppLang.T("Pos.Warn.CannotExceed", item.ProductName, stockPlus.ToString("0.###")));
                        return;
                    }
                    item.Quantity += 1m;
                    break;

                case "colMinus":
                    // المرحلة 5: ناقص = −1 بوحدة الإدخال؛ والكمية المُدخلة ≤ 1
                    // (بما فيها الكسور مثل 0.5 كغم) يحذف السطر من السلة —
                    // لا ناقص تحت وحدة واحدة (للحذف الزر نفسه فيُنفَّذ هنا)
                    if (item.Quantity <= 1m)
                    {
                        _cart.RemoveAt(e.RowIndex);
                        break;
                    }
                    item.Quantity -= 1m;
                    break;

                case "colDelete":
                    _cart.RemoveAt(e.RowIndex);
                    break;

                default:
                    return;
            }

            RefreshCart();
        }

        private void ShowStockWarn(string message)
        {
            _lblStockWarn.Text = message;
            _warnTimer.Stop();
            _warnTimer.Start();
        }

        // ───────────────── لوحة الأوامر (يمين) ─────────────────
        // ═══════════════════════════════════════════════════════════════
        // 📖 BuildActionPanel: عمود يمين شاشة الكاشير — «مصنع الصفوف» AddRow.
        //
        // البنية: TLP عمود واحد + AutoScroll، كل مقطع «صف» يُضاف بـ AddRow
        // (الدالة تضيف RowStyle بالارتفاع المطلوب وترسي العنصر Top):
        //   1. بطاقة العميل (68)      4. زر الدفع الكبير 78px — F2
        //   2. بطاقة الإجماليات (132)  5. تعليق/مسح — صف ثنائي MakeTwoColumns
        //   3. الصافي (62) Accent      6. عنوان + شبكة عمليات 2×2
        //   ... ثم صف Percent يمتص الفائض (قاعدة TLP الذهبية).
        //
        // 💡 لإضافة مقطع: var x = ...; AddRow(layout, x, ارتفاعه);
        //    الأرقام في AddRow = ارتفاعات مطلقة بالبكسل — عدّل بحرية.
        // بطاقات MakeCard: حدود دائرية مرسومة يدويًا (Paint) — انظر الدالة.
        // ═══════════════════════════════════════════════════════════════
        private void BuildActionPanel()
        {
            var panel = new Panel { Dock = DockStyle.Right, Width = 388, BackColor = AppTheme.Bg, Padding = new Padding(4, 12, 12, 12) };

            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                BackColor = AppTheme.Bg,
                Padding = new Padding(0),
                AutoScroll = true
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            // 1) بطاقة العميل
            var customerCard = MakeCard(64);
            _lblCustomer = new Label
            {
                Text = AppLang.T("Pos.Customer.Unknown"),
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleRight,
                Font = new Font("Segoe UI", 11F, FontStyle.Bold),
                ForeColor = AppTheme.TextPrimary,
                Padding = new Padding(0, 0, 10, 0)
            };
            var btnCustomer = AppTheme.MakeButton(AppLang.T("Pos.Customer.Button"), AppTheme.SidebarBg, hoverColor: AppTheme.SidebarHover, height: 44);
            btnCustomer.Dock = DockStyle.Left;
            btnCustomer.Width = 128;
            btnCustomer.Font = new Font("Segoe UI", 9.5F, FontStyle.Bold);
            btnCustomer.Click += (_, _) => PickCustomer();
            customerCard.Controls.Add(_lblCustomer);
            customerCard.Controls.Add(btnCustomer);
            AddRow(layout, customerCard, 68);

            // 2) بطاقة الإجماليات
            var totalsCard = MakeCard(128);
            var totals = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, BackColor = AppTheme.CardBg };
            totals.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
            totals.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));

            _lblSubtotal = new Label
            {
                Text = AppLang.T("Pos.Totals.Subtotal", UiHelpers.Money(0)),
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleRight,
                Font = new Font("Segoe UI", 11F, FontStyle.Bold),
                ForeColor = AppTheme.TextPrimary
            };
            totals.SetColumnSpan(_lblSubtotal, 2);
            totals.Controls.Add(_lblSubtotal, 0, 0);

            var lblDiscount = new Label { Text = AppLang.T("Pos.Totals.DiscountLabel"), Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight, ForeColor = AppTheme.TextMuted, Font = new Font("Segoe UI", 10F) };
            _txtDiscount = new TextBox { Dock = DockStyle.Fill, TextAlign = HorizontalAlignment.Center, Text = "0", Font = new Font("Segoe UI", 11F) };
            _txtDiscount.TextChanged += (_, _) => RefreshTotals();
            totals.Controls.Add(lblDiscount, 0, 1);
            totals.Controls.Add(_txtDiscount, 1, 1);

            var lblTax = new Label { Text = AppLang.T("Pos.Totals.TaxLabel"), Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight, ForeColor = AppTheme.TextMuted, Font = new Font("Segoe UI", 10F) };
            // VULN-44: حقل الضريبة مقفل للبلا صلاحية فواتير البيع — يعرض النسبة
            // الافتراضية المحمّلة من الإعدادات لكنه لا يقبل تحريرًا يدويًا؛
            // البوابة الحقيقية خدمية (ProcessCheckoutAsync) والقفل هنا واجهة فقط.
            _txtTax = new TextBox { Dock = DockStyle.Fill, TextAlign = HorizontalAlignment.Center, Text = "0", Font = new Font("Segoe UI", 11F), ReadOnly = !SessionState.Can(Common.Utils.AppPermissions.SalesInvoices) };
            _txtTax.TextChanged += (_, _) => RefreshTotals();
            totals.Controls.Add(lblTax, 0, 2);
            totals.Controls.Add(_txtTax, 1, 2);

            totalsCard.Controls.Add(totals);
            AddRow(layout, totalsCard, 132);

            // 3) الصافي
            _lblNet = new Label
            {
                Text = AppLang.T("Pos.Totals.Net", UiHelpers.Money(0)),
                Dock = DockStyle.Top,
                Height = 58,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Segoe UI", 17F, FontStyle.Bold),
                ForeColor = Color.White,
                BackColor = AppTheme.Accent
            };
            AddRow(layout, _lblNet, 62);

            // 4) زر الدفع الكبير — F2 (اختصار الكاشير الأشهر عالميًا)
            _btnPay = AppTheme.MakeButton(AppLang.T("Pos.Pay.Button"), AppTheme.Success, hoverColor: AppTheme.SuccessDark, height: 78);
            _btnPay.Font = new Font("Segoe UI", 16F, FontStyle.Bold);
            _btnPay.Click += async (_, _) => await CheckoutAsync(suspend: false);
            AddRow(layout, _btnPay, 82);

            // 5) تعليق + مسح (صفان متجاوران) — F3 للتعليق
            _btnSuspend = AppTheme.MakeButton(AppLang.T("Pos.Suspend.Button"), AppTheme.Warning, hoverColor: Color.FromArgb(180, 83, 9), height: 54);
            _btnSuspend.Font = new Font("Segoe UI", 9.5F, FontStyle.Bold);
            _btnSuspend.Click += async (_, _) => await CheckoutAsync(suspend: true);

            var btnClear = AppTheme.MakeButton(AppLang.T("Pos.Clear.Button"), AppTheme.Bg, foreColor: AppTheme.TextPrimary, hoverColor: AppTheme.BorderColor, height: 54);
            btnClear.Font = new Font("Segoe UI", 9.5F, FontStyle.Bold);
            btnClear.FlatAppearance.BorderSize = 1;
            btnClear.FlatAppearance.BorderColor = AppTheme.BorderColor;
            btnClear.Click += (_, _) =>
            {
                if (_cart.Count == 0) return;
                if (ConfirmationDialog.Show(this, AppLang.T("Pos.Clear.Title"), AppLang.T("Pos.Clear.Confirm")))
                    ClearCart();
            };
            AddRow(layout, MakeTwoColumns(_btnSuspend, btnClear), 58);

            // 6) عنوان قسم العمليات
            var lblOps = new Label
            {
                Text = AppLang.T("Pos.Ops.Title"),
                Dock = DockStyle.Top,
                Height = 26,
                TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = AppTheme.TextMuted,
                Font = new Font("Segoe UI", 9F)
            };
            AddRow(layout, lblOps, 30);

            // 7) عمليات 2×2
            var btnReturn = AppTheme.MakeButton(AppLang.T("Pos.Return.Button"), Color.FromArgb(124, 58, 237), hoverColor: Color.FromArgb(91, 33, 182), height: 52);
            btnReturn.Font = new Font("Segoe UI", 9.5F, FontStyle.Bold);
            btnReturn.Margin = new Padding(0, 0, 4, 8);
            btnReturn.Click += (_, _) => ShowReturnForm();

            var btnCash = AppTheme.MakeButton(AppLang.T("Pos.Cash.Button"), AppTheme.PrimaryLight, foreColor: AppTheme.TextPrimary, hoverColor: AppTheme.BorderColor, height: 52);
            btnCash.Font = new Font("Segoe UI", 9.5F, FontStyle.Bold);
            btnCash.Margin = new Padding(4, 0, 0, 8);
            btnCash.Click += (_, _) => ShowCashMovement();

            var btnSuspended = AppTheme.MakeButton(AppLang.T("Pos.Suspended.Button"), AppTheme.Primary, hoverColor: AppTheme.PrimaryDark, height: 52);
            btnSuspended.Font = new Font("Segoe UI", 9.5F, FontStyle.Bold);
            btnSuspended.Margin = new Padding(0, 0, 4, 0);
            btnSuspended.Click += (_, _) => ShowSuspendedInvoices();

            var btnCloseSession = AppTheme.MakeButton(AppLang.T("Pos.CloseSession.Button"), AppTheme.SidebarBg, hoverColor: AppTheme.SidebarHover, height: 52);
            btnCloseSession.Font = new Font("Segoe UI", 9.5F, FontStyle.Bold);
            btnCloseSession.Margin = new Padding(4, 0, 0, 0);
            btnCloseSession.Click += async (_, _) => await CloseSessionFlowAsync();

            var opsGrid = new TableLayoutPanel { Dock = DockStyle.Top, Height = 112, ColumnCount = 2, RowCount = 2, BackColor = AppTheme.Bg, Margin = new Padding(0) };
            opsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            opsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            opsGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            opsGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            btnReturn.Dock = DockStyle.Fill;
            btnCash.Dock = DockStyle.Fill;
            btnSuspended.Dock = DockStyle.Fill;
            btnCloseSession.Dock = DockStyle.Fill;
            opsGrid.Controls.Add(btnReturn, 0, 0);
            opsGrid.Controls.Add(btnCash, 1, 0);
            opsGrid.Controls.Add(btnSuspended, 0, 1);
            opsGrid.Controls.Add(btnCloseSession, 1, 1);
            AddRow(layout, opsGrid, 112);

            // 7ب) فواتير اليوم: كل فواتير هذا الكاشير لهذا اليوم + بحث بالوقت
            var btnTodayInvoices = AppTheme.MakeButton(AppLang.T("Pos.TodayInvoices.Button"), AppTheme.SidebarBg, hoverColor: AppTheme.SidebarHover, height: 52);
            btnTodayInvoices.Font = new Font("Segoe UI", 9.5F, FontStyle.Bold);
            btnTodayInvoices.Click += (_, _) => ShowTodayInvoices();
            AddRow(layout, btnTodayInvoices, 54);

            // 7ج) ملصقات باركود: طباعة ملصق الباركود + رقمه لمنتجات الرفوف
            var btnLabels = AppTheme.MakeButton(AppLang.T("Pos.LabelPrint.Button"), AppTheme.SidebarBg, hoverColor: AppTheme.SidebarHover, height: 52);
            btnLabels.Font = new Font("Segoe UI", 9.5F, FontStyle.Bold);
            btnLabels.Click += (_, _) => ShowLabelPrint();
            AddRow(layout, btnLabels, 54);

            // 8) استلام المخزون (حسب الصلاحية)
            var btnReceive = AppTheme.MakeButton(AppLang.T("Pos.ReceiveStock.Button"), AppTheme.SidebarBg, hoverColor: AppTheme.SidebarHover, height: 50);
            btnReceive.Font = new Font("Segoe UI", 10F, FontStyle.Bold);
            btnReceive.Visible = SessionState.CanReceiveStock;
            btnReceive.Click += (_, _) =>
            {
                Program.Services.GetRequiredService<ReceiveStockForm>().ShowDialog(this);
                _ = RefreshStockAsync();
            };
            AddRow(layout, btnReceive, 54);

            // صف مرن يملأ المساحة المتبقية
            AddRow(layout, new Panel { Dock = DockStyle.Fill, BackColor = AppTheme.Bg }, 0, SizeType.Percent);

            panel.Controls.Add(layout);
            Controls.Add(panel);
        }

        // 📖 MakeCard: بطاقة بيضاء بحد دائري — الحد يُرسم يدويًا في Paint:
        // Panel العادي بلا BorderRadius، فنرسم مسارًا مدورًا (CreateRoundedPath)
        // بقلم BorderColor. Paint يعاد مع كل رسم فالحد يتبع حجم البطاقة.
        private static Panel MakeCard(int height)
        {
            var card = new Panel { Dock = DockStyle.Top, Height = height, BackColor = AppTheme.CardBg, Padding = new Padding(8) };
            card.Paint += (s, e) =>
            {
                using var pen = new Pen(AppTheme.BorderColor);
                var rect = new Rectangle(0, 0, card.Width - 1, card.Height - 1);
                using var path = AppTheme.CreateRoundedPath(rect, 10);
                e.Graphics.DrawPath(pen, path);
            };
            return card;
        }

        // 📖 MakeTwoColumns: صف ثنائي 50/50 — عنصران يمين (عمود 0 في RTL)
        // ويسار (عمود 1). Margin بينهما 4px هو الفاصل البصري.
        // يُستعمل حيث الزران كثيرا يرتبطان (تعليق+مسح، مرتجع+قبض...).
        private static Control MakeTwoColumns(Control right, Control left)
        {
            var two = new TableLayoutPanel { Dock = DockStyle.Top, Height = right.Height, ColumnCount = 2, BackColor = AppTheme.Bg, Margin = new Padding(0) };
            two.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            two.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            right.Dock = DockStyle.Fill;
            left.Dock = DockStyle.Fill;
            right.Margin = new Padding(0, 0, 4, 0);
            left.Margin = new Padding(4, 0, 0, 0);
            two.Controls.Add(right, 0, 0);
            two.Controls.Add(left, 1, 0);
            return two;
        }

        // 📖 AddRow: «مصنع الصفوف» — يضيف عنصرًا كصف جديد في TLP عمودي:
        //  • Absolute: العنصر Dock=Top بارتفاع محدد (كل مقاطع اللوحة).
        //  • Percent: العنصر Dock=Fill بارتفاع 0 — يكبر ليأكل الفائض
        //    (الصف الفاصل الأخير — بلاه تتمدد كل الصفوف وتتشوه النسب).
        // Margin سفلي 10 = المسافة الرأسية بين كل مقطعين (تباعد مجاني).
        private static void AddRow(TableLayoutPanel layout, Control control, int height, SizeType sizeType = SizeType.Absolute)
        {
            control.Margin = new Padding(0, 0, 0, 10);
            control.Dock = sizeType == SizeType.Percent ? DockStyle.Fill : DockStyle.Top;
            if (sizeType == SizeType.Percent)
                control.Height = 0;
            layout.Controls.Add(control);
            layout.RowStyles.Add(new RowStyle(sizeType, sizeType == SizeType.Percent ? 100 : height));
        }

        // ───────────────── الجلسة والمخزون ─────────────────
        // 📖 OpenSessionAsync: «جلسة العمل» — النموذج المحاسبي لكل كاشير:
        //  كل عملية بيع/قبض/صرف تُنسب لجلسة لها نقد افتتاحي؛ إغلاقها (Z)
        //  يطابق النقد المتوقع مع المعدود. هنا: جلسة مفتوحة سابقًا؟ تُستأنف
        //  (استدعاء العمل بعد استراحة يكمل نفس الجلسة) وإلا OpenSessionForm
        //  لعدّ النقد الافتتاحي. ثم تُقرأ نسبة الضريبة الافتراضية من
        //  الإعدادات وتُحقن في المربع — الكاشير لا يكتبها يدويًا كل مرة.
        private async Task OpenSessionAsync()
        {
            int userId = SessionState.CurrentUser?.UserId ?? 0;
            try
            {
                using var scope = Program.Services.CreateScope();
                var posService = scope.ServiceProvider.GetRequiredService<clsPosSessionService>();

                var existing = await posService.GetOpenSessionByUserAsync(userId);
                if (existing.IsSuccess && existing.Data != null)
                {
                    _sessionId = existing.Data.SessionId;
                }
                else
                {
                    // جلسة جديدة: إدخال النقد الافتتاحي (الإلغاء = فتح بصفر)
                    decimal opening = 0;
                    using (var openForm = new OpenSessionForm())
                    {
                        if (openForm.ShowDialog(this) == DialogResult.OK)
                            opening = openForm.OpeningAmount;
                    }

                    var opened = await posService.OpenSessionAsync(userId, opening);
                    if (opened.IsSuccess)
                        _sessionId = opened.Data;
                }

                _lblSession.Text = _sessionId.HasValue ? AppLang.T("Pos.Session.Id", _sessionId.Value) : AppLang.T("Pos.Session.None");

                // نسبة الضريبة الافتراضية من الإعدادات
                var settings = scope.ServiceProvider.GetRequiredService<clsSettingsService>();
                decimal tax = await settings.GetDecimalAsync(clsSettingsService.KeyTaxPercent, 0m);
                _txtTax.Text = tax > 0 ? tax.ToString("0.##") : "0";
            }
            catch
            {
                _lblSession.Text = AppLang.T("Pos.Session.None");
            }
        }

        // 📖 RefreshStockAsync: لقطة أرصدة المخزون للذاكرة (_stockByProduct:
// معرف → «متاح صافٍ» = QuantityAvailable − QuantityReserved — محجوز
// المعلّقات يخصم من السقف حتى لا نبيع ما هو محجوز أصلًا). تُقرأ عند
// الفتح وبعد كل بيع/مرتجع/استلام، وهي مصدر «سقف الكمية» لأزرار +/−
// وللكمية المكتوبة في السطر. (مسار الإضافة نفسه يعيد قراءة القاعدة
// لحظيًا في AddToCartAsync — اللقطة هنا للشاشة والأزرار فقط.)
        // کارد: RefreshStockAsync: لقطة أرصدة المخزون للذاكرة (_stockByProduct:
// معرف → «متاح صافٍ» = QuantityAvailable − QuantityReserved — محجوز
// المعلّقات يخصم من السقف حتى لا نبيع ما هو محجوز أصلًا). تُقرأ عند
// الفتح وبعد كل بيع/مرتجع/استلام، وهي مصدر «سقف الكمية» لأزرار +/−
// وللكمية المكتوبة في السطر. (مسار الإضافة نفسه يعيد قراءة القاعدة
// لحظيًا في AddToCartAsync — اللقطة هنا للشاشة والأزرار فقط.)
// C1: بعد بيع/تعليق تُمرَّر أصناف السلة الملموسة فقط (productIds) —
// استعلام IN محدود بدل نقل الكتالوج كاملًا مع كل صفقة.
        private async Task RefreshStockAsync(params int[] productIds)
        {
            try
            {
                using var scope = Program.Services.CreateScope();
                var reports = scope.ServiceProvider.GetRequiredService<clsReportService>();
                var result = await reports.GetInventoryStatusAsync(productIds: productIds.Length > 0 ? productIds : null);
                if (result.IsSuccess && result.Data != null)
                {
                    if (productIds.Length == 0)
                    {
                        // فتح كامل للشاشة — لقطة جديدة كاملة
                        _stockByProduct = result.Data.ToDictionary(x => x.ProductId,
                            x => Math.Max(0m, x.QuantityAvailable - x.QuantityReserved));
                    }
                    else
                    {
                        // C1: بعد بيع/تعليق — تحديث أصناف السلة الملموسة فقط
                        foreach (var x in result.Data)
                            _stockByProduct[x.ProductId] = Math.Max(0m, x.QuantityAvailable - x.QuantityReserved);
                    }
                }
            }
            catch
            {
                // عرض المخزون تحسين فقط — لا يعطل البيع
            }
        }

        // ───────────────── البحث والإضافة للسلة ─────────────────
        // 📖 AddToCartAsync: قلب السلة — إضافة محمية بتحديث المخزون الحي:
        // عند كل إضافة يُقرأ «متاح» المنتج لحظيًا من قاعدة البيانات
        // (QuantityAvailable − QuantityReserved) — لا نعتمد على لقطة قديمة
        // وإضافة شاشة ثانية من جهاز آخر تنعكس فورًا على السقف. القواعد:
        //  1) منتج مخزّن بلا متاح (0) → يمنع الإضافة أصلًا — لا يبيع
        //     الكاشير ما لا يملك منه شيئًا.
        //  2) وصل الكمية إلى السقف → تمنع الزيادة (رسالة CannotExceed) —
        //     السقف على «السلة كاملةً» (كل سطور المنتج بكل وحداتها عبر
        //     clsPosStockGuard) لا على السطر المضاف وحده.
        //  3) الحد الأدنى 1 ثابت — محرر السطر (CellEndEdit) لا يسمح
        //     بالصفر أو السالب، وزر «−» يتوقف عند 1.
        private async Task AddToCartAsync(DtoProduct product, DtoBarcodeResolution? scannedUnit = null)
        {
            decimal stock = -1m; // غير مخزّن = بلا سقف (خدمات/مصنّع)
            if (product.Type == "stock")
            {
                try
                {
                    using var scope = Program.Services.CreateScope();
                    var products = scope.ServiceProvider.GetRequiredService<clsProductService>();
                    stock = await products.GetNetAvailableQuantityAsync(product.ProductId);
                    // حدّث لقطة الجلسة (أزرار +/− والكمية المكتوبة تتبعها)
                    _stockByProduct[product.ProductId] = stock;
                }
                catch
                {
                    // انقطاع لحظي للقاعدة: نرجع لسقف الجلسة إن وُجد — وإلا بلا سقف
                    // (لا نوقف عمل الكاشير؛ الحسم النهائي في السداد بالمعاملة)
                    if (!_stockByProduct.TryGetValue(product.ProductId, out stock))
                        stock = -1m;
                }
            }

            // المرحلة 5: وحدات المنتج النشطة (الأساس أولًا) لعمود «الوحدة».
            // فشل التحميل لا يوقف الكاشير: قائمة أساس اصطناعية من بيانات
            // الصنف (Product.Unit) — البيع بوحدة الأساس متاح دائمًا.
            List<DtoProductUnit> units;
            try
            {
                using var scope = Program.Services.CreateScope();
                var products2 = scope.ServiceProvider.GetRequiredService<clsProductService>();
                units = await products2.GetProductUnitsAsync(product.ProductId);
            }
            catch
            {
                units = new List<DtoProductUnit>();
            }
            if (units.Count == 0)
            {
                units = new List<DtoProductUnit>
                {
                    new()
                    {
                        ProductUnitId = 0,
                        Name = string.IsNullOrWhiteSpace(product.Unit) ? AppLang.T("Common.Label.Unit") : product.Unit,
                        FactorToBase = 1m,
                        IsBase = true,
                        PricePerUnit = product.BasePrice
                    }
                };
            }

            if (stock == 0m)
            {
                ShowStockWarn(AppLang.T("Pos.Warn.NoStock", product.Name));
                return;
            }

            // ══ سقف السلة كاملةً: إجمالي أساس كل سطور هذا المنتج في السلة ══
            // يُحسب مرة واحدة هنا ويمرّ لمسارات الإضافة الأربعة كلها (أساس/
            // بديل × دمج/سطر جديد) عبر clsPosStockGuard — الفحص يرى السلة
            // لا السطر: كرتون (24 أساسًا) فوق حبات جاهزة في السلة يجب أن
            // يُجمع فوقها وإلا بيعنا ما لا يملكه المخزن. altMatch/match
            // وأسطر الوحدات الأخرى داخل cartBaseTotal كلها بلا استثناء.
            decimal cartBaseTotal = _cart
                .Where(i => i.ProductId == product.ProductId)
                .Sum(i => i.BaseQuantity);

            // ══ M3: مسح باركود وحدة بديلة — قطعة واحدة من الحزمة الممسوحة ══
            // المسح يعني «وحدة واحدة مما يحمله الرمز»: باركود كرتون = 1 كرتون
            // (لا 12 حبة) — القاعدة الصلبة للمرحلة 8. نفس المنتج + نفس الوحدة
            // يندمجان (الكمية += 1 على السطر)، ووحدة مختلفة سطر مستقل لا
            // يندمج أبدًا. مسح وحدة الأساس والبحث اليدوي يسلكان المسار
            // القديم أدناه حرفيًا دون أي تغيير.
            if (scannedUnit != null && !scannedUnit.UnitIsBase)
            {
                // وحدة السطر تُؤخذ من قائمة الوحدات المحمّلة (المعرّف أولًا
                // ثم الاسم احتياطًا)؛ وإن غابت عنها (فشل تحميل لحظي) نبنيها
                // اصطناعيًا من نتيجة الحل — حلّ الخدمة هو مرجع الثقة (صف
                // ProductUnit حقيقي بمُعرّفه ومعامله)، وقائمة عمود «الوحدة»
                // مجرد تزيين عرض؛ بدون هذا السطر الاصطناعي لا يرسم الـcombo
                // الوحدة الممسوحة فيبدو الاختيار فارغًا مع أن السطر صحيح.
                var scannedDef = units.FirstOrDefault(u => u.ProductUnitId == scannedUnit.ProductUnitId)
                              ?? units.FirstOrDefault(u => u.Name == scannedUnit.UnitName);
                if (scannedDef == null)
                {
                    scannedDef = new DtoProductUnit
                    {
                        ProductUnitId = scannedUnit.ProductUnitId,
                        Name = scannedUnit.UnitName,
                        FactorToBase = scannedUnit.UnitFactorToBase,
                        IsBase = false,
                        PricePerUnit = scannedUnit.UnitPrice
                    };
                    units.Add(scannedDef);
                }

                // الدمج بمفتاح (المنتج، الوحدة البديلة بالاسم) — يستثني سطور
                // الأساس (IsBase) فلا يمتزج مسح الكرتون بسطور الحبة القديمة.
                var altMatch = _cart.FirstOrDefault(i =>
                    i.ProductId == product.ProductId &&
                    !i.IsBase &&
                    i.UnitName == scannedDef.Name);

                if (altMatch != null)
                {
                    // 📖 سقف السلة كاملةً (clsPosStockGuard): المضاف بالأساس =
                    // ToBaseQuantity(1 × معامل الوحدة الممسوحة) — والمقارنة ضد
                    // cartBaseTotal الذي يشمل altMatch وسطور المنتج الأخرى
                    // (أساس ووحدات بديلة) لا هذا السطر وحده؛ فحص السطر فقط
                    // كان يسمح بالتجاوز عبر مزج الوحدات في السلة.
                    if (clsPosStockGuard.ExceedsAvailableStock(
                            cartBaseTotal,
                            clsPosStockGuard.ToBaseQuantity(1m, scannedDef.FactorToBase),
                            stock))
                    {
                        ShowStockWarn(AppLang.T("Pos.Warn.CannotExceed", product.Name, stock.ToString("0.###")));
                        return;
                    }
                    altMatch.Quantity += 1m;
                }
                else
                {
                    // 📖 أول مسح لوحدة بديلة كان يُضاف بلا فحص مخزون إطلاقًا
                    // (فقط فحص stock == 0 قبل المسارات): كرتون بمعامل 24 فوق
                    // 10 حبات متاحة كان يدخل السلة ويباع — نفس سقف السلة
                    // كاملةً يمنعه قبل السطر الجديد.
                    decimal addedBase = clsPosStockGuard.ToBaseQuantity(1m, scannedDef.FactorToBase);
                    if (clsPosStockGuard.ExceedsAvailableStock(cartBaseTotal, addedBase, stock))
                    {
                        ShowStockWarn(AppLang.T("Pos.Warn.CannotExceed", product.Name, stock.ToString("0.###")));
                        return;
                    }

                    _cart.Add(new CartItem
                    {
                        ProductId = product.ProductId,
                        ProductName = product.Name,
                        // القاعدة الثابتة للسعر: سعر الأساس لكل وحدة أساس —
                        // العرض = Price × المعامل، والإجمالي من رياضيات الأساس
                        Price = product.BasePrice,
                        Quantity = 1,
                        IsBase = false,
                        UnitName = scannedDef.Name,
                        UnitFactor = scannedDef.FactorToBase,
                        Units = units
                    });
                }

                RefreshCart();
                return;
            }

            // المرحلة 5: الدمج بمفتاح (المنتج، الوحدة) — يُسمح بوحدات مختلطة
            // لنفس المنتج في السلة (1 كرتون + 3 حبات سطران)، والحجوزات تبقى
            // تجميعات بالوحدة الأساس عند الحد. الإضافة الجديدة دائمًا بوحدة
            // الأساس؛ التحويل لاحقًا من عمود «الوحدة» ينشئ قيمته الخاصة.
            var match = _cart.FirstOrDefault(i =>
                i.ProductId == product.ProductId &&
                i.IsBase &&
                i.UnitName == null);

            if (match != null)
            {
                // 📖 سقف السلة كاملةً (clsPosStockGuard): المضاف بالأساس = 1
                // (وحدة الأساس معاملها 1) والمقارنة ضد cartBaseTotal الذي
                // يشمل match وسطور المنتج الأخرى — فحص match وحده كان
                // يتجاهل سطور الوحدات البديلة لنفس المنتج.
                if (clsPosStockGuard.ExceedsAvailableStock(cartBaseTotal, 1m, stock))
                {
                    ShowStockWarn(AppLang.T("Pos.Warn.CannotExceed", product.Name, stock.ToString("0.###")));
                    return;
                }
                match.Quantity += 1m;
            }
            else
            {
                // 📖 أول إضافة بوحدة الأساس تُفحص بنفس سقف السلة — مهم
                // للمخزون الكسري (مثلًا 0.5 متاح): «1» فوقه يجب أن تُمنع
                // لا أن تمر صامتة لأن السطر جديد ولا يوجد ما يُدمج فيه.
                if (clsPosStockGuard.ExceedsAvailableStock(cartBaseTotal, 1m, stock))
                {
                    ShowStockWarn(AppLang.T("Pos.Warn.CannotExceed", product.Name, stock.ToString("0.###")));
                    return;
                }

                _cart.Add(new CartItem
                {
                    ProductId = product.ProductId,
                    ProductName = product.Name,
                    Price = product.BasePrice,
                    Quantity = 1,
                    IsBase = true,
                    UnitName = null,
                    UnitFactor = 1m,
                    Units = units
                });
            }

            RefreshCart();
        }

        // ───────────────── السلة والإجماليات ─────────────────
        // 📖 RefreshCart: «مصدر الحقيقة يرسم» — يهدم صفوف الجدول ويعيد
        // بناءها من _cart (لا تحرير موضعي للخلايا) — أبسط نموذجًا وأقل
        // إمساكًا بالحالة المتشابكة؛ جدول كاشير صغير يجعله مجاني الأداء.
        // الشارة: «N بند • M قطعة» — البنود والقطعات معلومات مختلفتان
        // (الكاشير يهتم بالقطع عند الجرد، والزبون بالبنود عند الفحص).
        // لون الصافي: رمادي عند الفراغ («لا شيء يُدفع») وAccent عند الحياة.
        // ثم التغذية الحية لشاشة الزبون الثاني (إن وجدت).
        private void RefreshCart()
        {
            _gridCart.Rows.Clear();
            foreach (var item in _cart)
            {
                // المرحلة 5: السعر المعروض = سعر وحدة الإدخال (سعر الأساس ×
                // المعامل للعرض فقط)؛ الإجمالي من رياضيات الأساس دائمًا.
                int rowIndex = _gridCart.Rows.Add(
                    item.ProductName, UiHelpers.Money(item.DisplayPrice), item.UnitName ?? "", "−",
                    item.Quantity.ToString("0.###"), "+", UiHelpers.Money(item.Total), AppLang.T("Pos.Cart.Delete"));

                // قائمة الوحدات الخاصة بالمنتج على خلية السطر (الأساس أولًا)
                if (_gridCart.Rows[rowIndex].Cells["colUnit"] is DataGridViewComboBoxCell unitCell)
                {
                    unitCell.Items.Clear();
                    foreach (var unit in item.Units)
                        unitCell.Items.Add(unit.Name);
                    unitCell.Value = item.UnitName ?? (item.Units.FirstOrDefault(u => u.IsBase)?.Name ?? "");
                }
            }

            // الشارة: القطعات بالوحدة الأساس (N بند • M قطعة) — وحدات مختلطة
            // في السلة تُجمع بالأساس دائمًا (مجموع الإدخالات المختلطة بلا معنى).
            decimal totalUnits = _cart.Sum(i => i.BaseQuantity);
            _lblItemsBadge.Text = _cart.Count == 0 ? AppLang.T("Pos.Cart.Empty") : AppLang.T("Pos.Cart.ItemsBadge", _cart.Count, totalUnits.ToString("0.###"));
            _lblNet.BackColor = _cart.Count == 0 ? AppTheme.TextMuted : AppTheme.Accent;

            RefreshTotals();

            // 📖 شاشة الزبون: كل تغيير بالسلة يصل للعرض الثاني لحظيًا
            // (الترحيب يختبئ فور أول بند — داخل CustomerDisplayForm)
            NotifyCustomerDisplay();
        }

        // 📖 معادلة التسعير (تفحصها المحاسبة — لا تعدلها بتفاهم):
        //  الصافي = (المجموع − المجموع × نسبةالخصم) × (1 + نسبةالضريبة/100)
        //  الترتيب مقصود: الخصم على المجموع أولًا، والضريبة على الصافي
        //  بعد الخصم (الطريقة الأشهر في المتاجر — لا ضريبة على مبلغ
        //  لم يُطلب أصلًا). ParsePercent: يرفض السالب ويقص فوق 100.
        //  كل القيم decimal (لا double أبدًا — فاصلة عائمة نقود = خطيئة).
        private decimal Subtotal => _cart.Sum(i => i.Total);

        private decimal DiscountPercent => ParsePercent(_txtDiscount.Text);

        private decimal TaxPercent => ParsePercent(_txtTax.Text);

        // 📖 قيم العرض لشاشة الزبون: الخصم/الضريبة بالعملة (لا بالنسبة)
        // — الزبون يفهم «−12.50» ولا يفهم «خصم 5%».
        private decimal DiscountAmountForDisplay =>
            Math.Round(Subtotal * DiscountPercent / 100m, 2);

        private decimal TaxAmountForDisplay
        {
            get
            {
                decimal afterDiscount = Subtotal - Subtotal * DiscountPercent / 100m;
                return Math.Round(afterDiscount * TaxPercent / 100m, 2);
            }
        }

        private static decimal ParsePercent(string? text) =>
            decimal.TryParse(text?.Trim(), out var v) && v > 0 ? Math.Min(v, 100m) : 0m;

        private decimal NetTotal
        {
            get
            {
                decimal afterDiscount = Subtotal - Subtotal * DiscountPercent / 100m;
                return afterDiscount + afterDiscount * TaxPercent / 100m;
            }
        }

        private void RefreshTotals()
        {
            _lblSubtotal.Text = AppLang.T("Pos.Totals.Subtotal", UiHelpers.Money(Subtotal));
            _lblNet.Text = AppLang.T("Pos.Totals.Net", UiHelpers.Money(NetTotal));
        }

        private void ClearCart()
        {
            _cart.Clear();
            _customerId = null;
            _customerName = null;
            _lblCustomer.Text = AppLang.T("Pos.Customer.Unknown");
            _txtDiscount.Text = "0";
            _txtTax.Text = "0";
            RefreshCart();
        }

        // ───────────────── العميل ─────────────────
        private void PickCustomer()
        {
            using var picker = new CustomerPickerForm();
            if (picker.ShowDialog(this) == DialogResult.OK && picker.SelectedCustomerId.HasValue)
            {
                _customerId = picker.SelectedCustomerId;
                _customerName = picker.SelectedCustomerName;
                _lblCustomer.Text = _customerName ?? AppLang.T("Pos.Customer.Word");
            }
            _txtSearch.Focus(); // الماسح ينتظر: التركيز يعود لمربع البحث فور إغلاق النافذة
        }

        // ───────────────── الدفع / التعليق ─────────────────
        // ═══════════════════════════════════════════════
        // 📖 CheckoutAsync — المسار المالي الأهم في النظام:
        //
        //  مسار البيع (suspend=false):
        //    تأكيد → إشعار شاشة الزبون («جهّز المبلغ») → PaymentForm
        //    (دفعات مقسمة/دَين لعميل) → بناء DtoCheckoutRequest →
        //    ProcessCheckoutAsync (معاملة واحدة: فاتورة+دفعات+مخزون
        //    +حركة+أرصدة) → سؤال الطباعة → تصفير السلة → تحديث المخزون.
        //
        //  مسار التعليق (suspend=true — F3):
        //    «فاتورة مؤجلة»: تحجز مخزونها (لا يبيعها كاشير آخر) وتعود
        //    من شاشة الفواتير المعلقة للاستكمال أو الإلغاء (يحرر الحجز).
        //
        //  💡 نقطة الإلغاء الحساسة: إلغاء الدفع يعيد شاشة الزبون
        //     (checkoutRequested:false) — كل مسار خروج يُعلم الشاشة
        //     الثانية، وإلا بقيت «جهّز المبلغ» لزبون لم يشترِ.
        // ═══════════════════════════════════════════════
        private async Task CheckoutAsync(bool suspend)
        {
            HideSearchPopup();

            if (_cart.Count == 0)
            {
                UiHelpers.ShowError(this, AppLang.T("Pos.Msg.CartEmpty"));
                return;
            }

            // VULN-09: لا بيع بلا جلسة — فشل فتح الجلسة كان صامتًا فكان يوم
            // كامل مبيعات بـ SessionId=null لا تراها أي تقارير Z (نقد درج بلا
            // رقابة). الآن: نحاول فتحها؛ وإن تعذّر نمنع البيع برسالة صريحة.
            if (!_sessionId.HasValue)
            {
                await OpenSessionAsync();
                if (!_sessionId.HasValue)
                {
                    UiHelpers.ShowError(this, AppLang.T("Pos.Msg.NoSession"));
                    _txtSearch.Focus();
                    return;
                }
            }

            // VULN-48: إعادة تحقق دورية من الترخيص قبل العملية المالية الأهم
            // (سياسة التوثيق §11-أ: فحوص قبل العمليات الحرجة لا عند الإقلاع فقط) —
            // انتهاء الصلاحية أو رجوع الساعة أثناء اليوم يمنع إتمام البيع برسالة
            // واضحة، و«تعذّر التحقق» يُعرض كخلل مؤقت قابل لإعادة المحاولة لا كتلاعب.
            if (!LicenseGate.EnsureValidated(this))
            {
                _txtSearch.Focus();
                return;
            }

            List<DtoPaymentInfo> payments = new();

            if (!suspend)
            {
                bool confirmSale = ConfirmationDialog.Show(this, AppLang.T("Pos.Checkout.Title"),
                    AppLang.T("Pos.Checkout.Confirm", UiHelpers.Money(NetTotal)), dangerStyle: false);
                if (!confirmSale)
                    return;

                // 📖 شاشة الزبون: لحظة بدء الدفع تظهر «يرجى تجهيز المبلغ»
                // تحت الإجمالي — سطر صامت ثابت بلا وميض (الزبون يستعد للدفع)
                NotifyCustomerDisplay(checkoutRequested: true);

                using var payForm = new PaymentForm(NetTotal, hasCustomer: _customerId.HasValue);
                if (payForm.ShowDialog(this) != DialogResult.OK || payForm.PaymentsList.Count == 0)
                {
                    // أُلغي الدفع — شاشة الزبون تعود للعرض العادي
                    NotifyCustomerDisplay(checkoutRequested: false);
                    _txtSearch.Focus();
                    return;
                }
                payments = payForm.PaymentsList;
            }
            else
            {
                bool confirm = ConfirmationDialog.Show(this, AppLang.T("Pos.Suspend.Title"),
                    AppLang.T("Pos.Suspend.Confirm"));
                if (!confirm)
                    return;
            }

            var request = new DtoCheckoutRequest
            {
                CustomerId = _customerId,
                UserId = SessionState.CurrentUser?.UserId ?? 0,
                SessionId = _sessionId,
                Items = _cart.Select(i => new DtoCheckoutItem
                {
                    ProductId = i.ProductId,
                    ProductName = i.ProductName,
                    // المرحلة 5: Quantity = الكمية بالوحدة الأساس (الحقيقة
                    // المخزنة — نفس معادلة الخدمة)، واللقطة المُدخلة تُرسل
                    // معها (الوحدة الأساس تُرسل بلا لقطة — السلوك القديم).
                    Quantity = i.BaseQuantity,
                    EnteredQuantity = i.IsBase ? null : i.Quantity,
                    UnitName = i.IsBase ? null : i.UnitName,
                    UnitFactorToBase = i.IsBase ? null : i.UnitFactor,
                    // سباق إعادة تسمية وحدة الأساس: اسم الأساس كما عُرض على السطر
                    // (لقطة الشاشة). القائمة الاصطناعية (ProductUnitId = 0 عند
                    // فشل تحميل الوحدات) لا تُرسل لقطة — سلوك قديم موثق.
                    BaseUnitName = i.Units.FirstOrDefault(u => u.IsBase && u.ProductUnitId != 0)?.Name,
                    UnitPrice = i.Price // VULN-14: snapshot سعر السلة — سعر الأساس لحظة الإضافة (لكل وحدة أساس)
                }).ToList(),
                DiscountPercent = DiscountPercent,
                DiscountAmount = 0,
                TaxPercent = TaxPercent,
                Payments = payments,
                Notes = null
            };

            Result<int> result;
            using (var scope = Program.Services.CreateScope())
            {
                var checkoutService = scope.ServiceProvider.GetRequiredService<clsCheckoutService>();
                result = await checkoutService.ProcessCheckoutAsync(request, suspend);
            }

            // ══ Task-3: تجاوز حد الائتمان — سير اعتماد المدير ══
            // الخدمة رفضت البيع بنتيجة منظمة «يتطلب موافقة المدير» (لا أثر قُيِّد):
            // نافذة الاعتماد تعرض موقف العميل وتجمع السبب + بيانات المدير،
            // الخدمة تتحقق من المدير على الخادم وتسجل الاعتماد، ثم إعادة محاولة
            // واحدة بمعرف الاعتماد — استهلاكه داخل معاملة البيع نفسها.
            if (result is CreditApprovalRequiredResult<int> approvalRequired)
            {
                var retried = await RunCreditApprovalFlowAsync(request, approvalRequired);
                if (retried == null)
                {
                    // أُلغي الاعتماد أو فشل: لا بيع — شاشة الزبون تعود للعرض العادي
                    NotifyCustomerDisplay(checkoutRequested: false);
                    _txtSearch.Focus();
                    return;
                }
                result = retried;
            }

            if (!result.IsSuccess)
            {
                UiHelpers.ShowError(this, string.IsNullOrWhiteSpace(result.Message) ? AppLang.T("Pos.Msg.SaleFailed") : result.Message);
                _txtSearch.Focus();
                return;
            }

            if (suspend)
            {
                // Commercial invoice number resolved post-commit (never the internal id);
                // failure-safe: any lookup exception/failure stays inside the helper and
                // shows the generic success message — the committed sale's flow
                // (info message, cart clear, stock refresh) always continues.
                string? suspendedNumber = await UiHelpers.GetCommercialNumberSafeAsync(result.Data);

                UiHelpers.ShowInfo(this, string.IsNullOrWhiteSpace(suspendedNumber)
                    ? AppLang.T("Common.Msg.Saved")
                    : AppLang.T("Pos.Msg.Suspended", suspendedNumber));
                // C1: أزلنسل أصناف السلة قبل المسح — نُحدّثها وحدها لا الكتالوج كاملًا
                int[] soldIds = _cart.Select(i => i.ProductId).Distinct().ToArray();
                ClearCart();
                await RefreshStockAsync(soldIds);
                _txtSearch.Focus(); // جلسة الماسح جاهزة مباشرة بعد التعليق
                return;
            }

            // قرار المالك: بلا طباعة تلقائية إطلاقًا — بعد كل بيع نافذة واحدة
            // دائمًا: حرارية 80mm / A4 رسمية / بدون طباعة (Enter = حرارية).
            var printFormat = InvoiceFormatPicker.Show(this, allowSkip: true);
            if (printFormat.HasValue)
                await InvoicePrintHelper.PrintAsync(result.Data, this, printFormat.Value);

            // C1: أزلنسل أصناف السلة قبل المسح — نُحدّثها وحدها لا الكتالوج كاملًا
            int[] soldIdsForSale = _cart.Select(i => i.ProductId).Distinct().ToArray();
            ClearCart();
            await RefreshStockAsync(soldIdsForSale);
            _txtSearch.Focus(); // الجلسة التالية: الماسح جاهز فورًا
        }

        // ───────── سير اعتماد المدير لتجاوز حد الائتمان (Task 3) ─────────
        // (أ) الخدمة رفضت البيع بنتيجة منظمة «يتطلب موافقة المدير» — لا فاتورة
        //     ولا دَين قُيِّدا (المعاملة تراجعت كاملة داخل clsCheckoutService).
        // (ب) نافذة الاعتماد تعرض موقف العميل الائتماني وتجمع سببًا إلزاميًا
        //     + بيانات مدير (اسم + كلمة مرور).
        // (ج) الخدمة (clsCreditApprovalService) تتحقق من المدير على الخادم
        //     (دخول SaylPOS نفسه + فحص دور مدير النظام) وتسجل الاعتماد granted.
        // (د) إعادة محاولة واحدة للبيع بمعرف الاعتماد — الاستهلاك (granted ->
        //     consumed) داخل معاملة البيع بعد إعادة فحص الربط: نفس العميل،
        //     نفس المبلغ، نفس لقطة الرصيد/الحد. أي انحراف = رفض واضح.
        // null = لا يوجد بيع لإتمامه (أُلغي أو فشل والرسالة عُرضت داخليًا).
        private async Task<Result<int>?> RunCreditApprovalFlowAsync(
            DtoCheckoutRequest request, CreditApprovalRequiredResult<int> approvalRequired)
        {
            var info = approvalRequired.ApprovalInfo;
            if (info == null)
                return null;

            // اسم العميل للعرض — القراءة قبل فتح النافذة (فحص تنسيق لا قرار)
            string customerName = $"#{info.CustomerId}";
            using (var scope = Program.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<SaylDbContext>();
                var name = await db.Parties.AsNoTracking()
                    .Where(p => p.PartyId == info.CustomerId)
                    .Select(p => p.Name)
                    .FirstOrDefaultAsync();
                if (!string.IsNullOrWhiteSpace(name))
                    customerName = name;
            }

            using var approvalForm = new CreditApprovalForm(customerName, info);
            if (approvalForm.ShowDialog(this) != DialogResult.OK)
                return null; // أُلغي الاعتماد — يُلغى البيع بلا أي أثر

            Result<int> retryResult;
            using (var scope = Program.Services.CreateScope())
            {
                // التحقق من المدير + منح الاعتماد — القواعد كلها على الخادم
                var approvalService = scope.ServiceProvider.GetRequiredService<clsCreditApprovalService>();
                var grant = await approvalService.ApproveCreditSaleAsync(
                    info, approvalForm.ManagerUsername, approvalForm.ManagerPassword, approvalForm.Reason);

                if (!grant.IsSuccess || grant.Data <= 0)
                {
                    // فشل مصادقة / حساب غير مصرَّح / سبب مرفوض — رسالة الخدمة نفسها
                    UiHelpers.ShowError(this, grant.Message);
                    return null;
                }

                // إعادة محاولة واحدة بمعرف الاعتماد — الاستهلاك داخل معاملة البيع
                request.CreditApprovalId = grant.Data;
                var checkoutService = scope.ServiceProvider.GetRequiredService<clsCheckoutService>();
                retryResult = await checkoutService.ProcessCheckoutAsync(request, suspend: false);
            }

            if (retryResult.IsSuccess)
                return retryResult;

            // فشل بعد الاعتماد: الاعتماد أُحرق خدميًا ولا دَين قُيِّد — تمايز الرسالة:
            // «الاعتماد لم يعد صالحًا» (ربط اعتماد لم يعد مطابقًا) مقابل فشل بيع عام.
            UiHelpers.ShowError(this,
                retryResult is CreditApprovalRequiredResult<int>
                    ? AppLang.T("CreditApproval.Msg.NotValid")
                    : $"{AppLang.T("CreditApproval.Msg.SaleFailed")}\n{retryResult.Message}");
            return null;
        }

        // ───────────────── فواتير اليوم ─────────────────
        // قائمة فواتير هذا الكاشير لليوم فقط مع بحث بالوقت (ساعة / ساعة:دقيقة)
        // واختيار الصيغة عند إعادة طباعة نسخة إضافية — نافذة TodayInvoicesForm.
        private void ShowTodayInvoices()
        {
            using var form = new TodayInvoicesForm(SessionState.CurrentUser?.UserId ?? 0);
            form.ShowDialog(this);
            _txtSearch.Focus(); // الماسح أول ما ينتظر بعد أي نافذة
        }

        // ───────────────── ملصقات باركود ─────────────────
        // طباعة ملصق (باركود المنتج + رقمه) على طابعة الملصقات — ZPL أو ESC/POS
        // — لتعليق الرفوف. لا تعمل حجز ولا مسح قاعدي: منتج بلا باركود يعود
        // برسالة صريحة تثبيت الملاحة لشاشة المنتجات.
        private void ShowLabelPrint()
        {
            using var form = new LabelPrintForm();
            form.ShowDialog(this);
            _txtSearch.Focus();
        }

        // ───────────────── المرتجع / النقد / إغلاق الجلسة ─────────────────
        // 📖 نوافذ الكاشير الجانبية — نمط موحد: ShowDialog (نافذة حوارية
        // توقف POS حتى تغلق — الكاشير لا يبيع ويعيد بنفس اللحظة)، ثم
        // «تحديث ما مسّته النافذة»: المرتجع/المعلقة تحدث المخزون، إغلاق
        // الجلسة يفتح جلسة جديدة، وكلها تعيد التركيز لمربع البحث —
        // الماسح أول ما ينتظر بعد أي نافذة (سلسلة عمل متصلة).
        private void ShowReturnForm()
        {
            // VULN-05: نمرر جلسة الدرج الحالية — استردادات اليوم تُنسب لتقرير Z اليوم
            using var form = new ReturnForm(_sessionId);
            form.ShowDialog(this);
            _ = RefreshStockAsync();
            _txtSearch.Focus();
        }

        private void ShowCashMovement()
        {
            if (!_sessionId.HasValue)
            {
                UiHelpers.ShowError(this, AppLang.T("Pos.Msg.NoOpenSession"));
                return;
            }

            using var form = new CashMovementForm(_sessionId.Value);
            form.ShowDialog(this);
            _txtSearch.Focus();
        }

        private async Task CloseSessionFlowAsync()
        {
            if (!_sessionId.HasValue)
            {
                UiHelpers.ShowError(this, AppLang.T("Pos.Msg.NoOpenSession"));
                return;
            }

            bool confirmed = ConfirmationDialog.Show(this, AppLang.T("Pos.CloseSession.Title"),
                AppLang.T("Pos.CloseSession.Confirm"));
            if (!confirmed)
                return;

            using var form = new CloseSessionForm(_sessionId.Value);
            form.ShowDialog(this);

            if (form.Closed)
            {
                ClearCart();
                await OpenSessionAsync();
            }
            _txtSearch.Focus();
        }

        private void ShowSuspendedInvoices()
        {
            // VULN-05: نمرر جلسة الدرج الحالية — دفعات الإكمال تُنسب لتقرير Z اليوم
            using var form = new SuspendedInvoicesForm(_sessionId);
            form.ShowDialog(this);
            _ = RefreshStockAsync();
            _txtSearch.Focus();
        }

        private async Task LogoutAsync()
        {
            bool confirmed = ConfirmationDialog.Show(this, AppLang.T("Main.Logout.Title"),
                AppLang.T("Main.Logout.Msg"));
            if (!confirmed)
                return;

            try
            {
                int? userId = SessionState.CurrentUser?.UserId;
                if (userId.HasValue)
                {
                    using var scope = Program.Services.CreateScope();
                    var usersService = scope.ServiceProvider.GetRequiredService<clsUsersService>();
                    await usersService.LogoutAsync(userId.Value);
                }
            }
            catch
            {
                // نتجاهل فشل تسجيل الخروج في السجل ونكمل الخروج من الواجهة.
            }

            SessionState.Clear();
            Program.Navigator.Show(Program.Services.GetRequiredService<LoginForm>());
        }
    }
}
