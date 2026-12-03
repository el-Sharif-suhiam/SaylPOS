using Common.DTOs.ViewModel;
using Microsoft.Extensions.DependencyInjection;
using Sayl.Core.Services;
using Sayl.UI.Controls;
using Sayl.UI.Infrastructure;

namespace Sayl.UI.Forms
{
    /// <summary>
    /// الجرد الفعلي: فتح جلسة بلقطة دفترية لكل منتج مخزني → إدخال المعدود مباشرة
    /// بالشبكة → ملخص الفروق الحي → ترحيل عبر تسويات المخزون القائمة.
    /// طباعة قائمة العد PDF/Excel للفرق وللجرد الورقي.
    /// </summary>
    public class StockCountForm : DialogForm
    {
        private DataGridView _grid = null!;
        private Label _lblSummary = null!;
        private Button _btnStart = null!;
        private Button _btnPost = null!;
        private Button _btnPrint = null!;
        private Button _btnExcel = null!;

        private List<StockCountVM> _lines = new();
        private bool _sessionOpen;
        private PagerControl _pager = null!;
        private int _currentPage = 1;
        private int _pageSize = 20;

        // صف المسح: مربع الباركود + الكمية + زر الإضافة (M5)
        private TextBox _txtScanBarcode = null!;
        private NumericUpDown _numScanQty = null!;
        private Button _btnScanAdd = null!;
        private Panel _scanBar = null!;

        // M5: حارس إعادة الدخول لالتزام المسح — true بين بدء الالتزام وانتهائه
        // كي لا يكرر Enter من الماسح الإضافة أثناء حلّ طائر (نمط PurchaseForm)
        private bool _scanBusy;

        // سطور أُعيد عدّها أثناء هذه الجلسة (لعرض علامة «أُعيد العد» في الشبكة)
        private readonly HashSet<int> _recountedIds = new();

        // فهرس السطر الكامل لصف الشبكة المعروض (ترقيم العرض — الإدخال يحفظ فوريًا للقاعدة)
        private int VisibleLineIndex(int gridRow) => (_currentPage - 1) * _pageSize + gridRow;

        public StockCountForm()
        {
            Text = AppLang.T("StockCount.Title");
            StartPosition = FormStartPosition.CenterParent;
            // M5: 732 بدل 680 — صف المسح الجديد 52 بكسل، والجدول يحتفظ بمقاسه
            ClientSize = new Size(980, 732);
            MinimumSize = new Size(760, 520);
            BackColor = AppTheme.Bg;
            RightToLeft = RightToLeft.Yes;
            Font = AppTheme.FontBody;
            ShowInTaskbar = false;

            BuildUi();
            Load += async (_, _) => await LoadSessionAsync();
        }

        private void BuildUi()
        {
            // ══ جذر: شريط علوي + جدول + ملخص/أزرار سفلي مطلق ══
            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                BackColor = AppTheme.Bg,
                Padding = new Padding(12)
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 62));    // أزرار القيادة
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));     // صف المسح (M5)
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));      // الجدول
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));     // الترقيم
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 64));     // الملخص + الترحيل

            // ═══════════════════════════════════════════════════════════════
            // 📖 شاشة الجرد — نفس «الجذر المجزّأ» (راجع PayrollForm للشرح الكامل)
            // مع لمسات خاصة بشاشات العمل اليدوية:
            //  • عمود «المعدود» بخلفية FieldBg: ينعكس بصريًا كحقق قابل للتحرير.
            //  • الصفوف غير المعدودة تُصفر بخلفية صفراء فاتحة (كود RefreshGrid)
            //    — لوحة إشارة بصرية «هذا لم يُعد بعد» بلا نصوص مزعجة.
            //  • خلية الفرق تتلون أخضر (فائض) / أحمر (عجز) في RefreshGrid.
            //  • السطر الإرشادي (hint) يملأ المساحة المتبقية من الشريط
            //    — استبدله بتعليمات متجرك الخاصة بحرية.
            // ═══════════════════════════════════════════════════════════════
            // ── الشريط العلوي ──
            var topBar = new Panel { Dock = DockStyle.Fill, BackColor = AppTheme.CardBg, Padding = new Padding(2) };

            _btnStart = AppTheme.MakeButton(AppLang.T("StockCount.Button.Start"), AppTheme.Primary, hoverColor: AppTheme.PrimaryDark, height: 44);
            _btnStart.Dock = DockStyle.Right;
            _btnStart.Width = 150;
            _btnStart.Click += async (_, _) => await StartAsync();

            _btnPrint = AppTheme.MakeButton(AppLang.T("StockCount.Button.Print"), AppTheme.SidebarBg, hoverColor: AppTheme.SidebarHover, height: 44);
            _btnPrint.Dock = DockStyle.Right;
            _btnPrint.Width = 135;
            _btnPrint.Click += async (_, _) => await PrintList();

            _btnExcel = AppTheme.MakeButton("Excel", AppTheme.Success, hoverColor: Color.FromArgb(21, 128, 61), height: 44);
            _btnExcel.Dock = DockStyle.Right;
            _btnExcel.Width = 95;
            _btnExcel.Click += (_, _) => ExportExcel();

            var hint = new Label
            {
                Text = AppLang.T("StockCount.Hint"),
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleRight,
                ForeColor = AppTheme.TextMuted,
                Padding = new Padding(0, 0, 10, 0)
            };

            topBar.Controls.Add(_btnExcel);
            topBar.Controls.Add(_btnPrint);
            topBar.Controls.Add(_btnStart);
            topBar.Controls.Add(hint);

            // ── صف المسح (M5) ──
            // الإدخال بالماسح يجمع — لا يستبدل: كل مسح يحوّل كمية وحدة الرمز إلى
            // وحدة الأساس ويجمعها على المعدود الحالي للسطر. الإدخال اليدوي في
            // الشبكة يبقى مسار الاستبدال الكامل كما هو.
            _scanBar = new Panel { Dock = DockStyle.Fill, BackColor = AppTheme.CardBg, Padding = new Padding(2) };

            _btnScanAdd = AppTheme.MakeButton(AppLang.T("Common.Button.Add"), AppTheme.Primary, hoverColor: AppTheme.PrimaryDark, height: 44);
            _btnScanAdd.Dock = DockStyle.Right;
            _btnScanAdd.Width = 110;
            _btnScanAdd.Click += async (_, _) => await ScanCountedAsync();

            // NumericUpDown للكمية: 3 منازل عشرية (كغم/لتر) — Minimum=0.001 يمنع
            // الصفر والسالب بلا تحقق يدوي (المسح جمعي فقط ولا يصفّر المعدود أبدًا).
            _numScanQty = new NumericUpDown
            {
                Minimum = 0.001m,
                Maximum = 999999m,
                Value = 1m,
                DecimalPlaces = 3,
                Increment = 1m,
                Dock = DockStyle.Right,
                // 130 وليس 110: أوسع قيمة (999999.000) بعشرة خانات بخط 12F عريض
                // لا تتسع في 110 فتُقص — والفائض يُقتطع من مربع الباركود الفارغ
                Width = 130,
                Font = new Font("Segoe UI", 12F, FontStyle.Bold) // نفس خط عمود «المعدود»
            };

            var lblScanQty = new Label
            {
                Text = AppLang.T("Common.Label.Qty"),
                Dock = DockStyle.Right,
                Width = 60,
                TextAlign = ContentAlignment.MiddleRight,
                ForeColor = AppTheme.TextMuted,
                Padding = new Padding(0, 0, 6, 0)
            };

            // مربع الباركود يملأ ما تبقى — تلميح قصير داخل Placeholder
            // (الشريط العلوي يحتفظ بتلميحه الخاص — لا تكرار)
            _txtScanBarcode = new TextBox
            {
                Dock = DockStyle.Fill,
                PlaceholderText = AppLang.T("StockCount.Scan.Placeholder"),
                Font = new Font("Segoe UI", 12F)
            };
            _txtScanBarcode.KeyDown += async (_, args) =>
            {
                // Enter من الماسح = التزام فوري — لا صف جديد ولا صوت جهاز
                if (args.KeyCode != Keys.Enter) return;
                args.SuppressKeyPress = true;
                await ScanCountedAsync();
            };

            _scanBar.Controls.Add(_txtScanBarcode);
            _scanBar.Controls.Add(lblScanQty);
            _scanBar.Controls.Add(_numScanQty);
            _scanBar.Controls.Add(_btnScanAdd);

            // ── الجدول ──
            _grid = new DataGridView { Dock = DockStyle.Fill };
            UiHelpers.StyleGrid(_grid);
            _grid.ReadOnly = false;
            _grid.EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2;

            _grid.Columns.Add("colProduct", AppLang.T("StockCount.Col.Product"));
            UiHelpers.Column(_grid, "colProduct").FillWeight = 30;
            UiHelpers.Column(_grid, "colProduct").ReadOnly = true;
            // المرحلة 5: وحدة الجرد = وحدة الأساس دائمًا (لا إدخال بوحدات
            // الإدخال في الجرد) — العمود عرض فقط ليعرف العادّ ماذا يعدّ.
            _grid.Columns.Add("colUnit", AppLang.T("Common.Label.Unit"));
            UiHelpers.Column(_grid, "colUnit").FillWeight = 8;
            UiHelpers.Column(_grid, "colUnit").ReadOnly = true;
            _grid.Columns.Add("colBook", AppLang.T("StockCount.Col.Book"));
            UiHelpers.Column(_grid, "colBook").FillWeight = 13;
            UiHelpers.Column(_grid, "colBook").ReadOnly = true;
            var colCounted = new DataGridViewTextBoxColumn { Name = "colCounted", HeaderText = AppLang.T("StockCount.Col.Counted"), FillWeight = 13 };
            colCounted.DefaultCellStyle.BackColor = AppTheme.FieldBg;
            colCounted.DefaultCellStyle.Font = new Font("Segoe UI", 12F, FontStyle.Bold);
            _grid.Columns.Add(colCounted);
            _grid.Columns.Add("colDiff", AppLang.T("StockCount.Col.Diff"));
            UiHelpers.Column(_grid, "colDiff").FillWeight = 11;
            UiHelpers.Column(_grid, "colDiff").ReadOnly = true;
            _grid.Columns.Add("colCost", AppLang.T("StockCount.Col.DiffCost"));
            UiHelpers.Column(_grid, "colCost").FillWeight = 14;
            UiHelpers.Column(_grid, "colCost").ReadOnly = true;
            // عمود الحالة: ✓ + وقت العد (وللسطر المُعاد عدّه علامة ↻) — فارغ لغير المعدود
            _grid.Columns.Add("colStatus", AppLang.T("StockCount.Col.Status"));
            UiHelpers.Column(_grid, "colStatus").FillWeight = 15;
            UiHelpers.Column(_grid, "colStatus").ReadOnly = true;

            _grid.CellEndEdit += async (_, args) => await CountedEditedAsync(args);
            _grid.KeyDown += (_, args) => { if (args.KeyCode == Keys.Enter) args.SuppressKeyPress = true; };

            _pager = new PagerControl();
            _pager.PageRequested += page =>
            {
                _currentPage = page;
                RefreshGrid();
            };
            _pager.PageSizeSelected += size =>
            {
                _pageSize = size;
                _currentPage = 1;
                RefreshGrid();
            };

            // ── الشريط السفلي ──
            var bottomBar = new Panel { Dock = DockStyle.Fill, BackColor = AppTheme.CardBg, Padding = new Padding(2, 8, 2, 8) };

            _lblSummary = new Label
            {
                Text = "",
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleRight,
                Font = new Font("Segoe UI", 10.5F, FontStyle.Bold),
                ForeColor = AppTheme.PrimaryDark
            };

            _btnPost = AppTheme.MakeButton(AppLang.T("StockCount.Button.Post"), AppTheme.Accent, hoverColor: AppTheme.AccentDark, height: 48);
            _btnPost.Dock = DockStyle.Left;
            _btnPost.Width = 150;
            _btnPost.Click += async (_, _) => await PostAsync();

            var btnClose = AppTheme.MakeButton(AppLang.T("Common.Button.Close"), AppTheme.Bg,
                foreColor: AppTheme.TextPrimary, hoverColor: AppTheme.BorderColor, height: 48);
            btnClose.Dock = DockStyle.Left;
            btnClose.Width = 110;
            btnClose.DialogResult = DialogResult.Cancel;
            btnClose.Click += (_, _) => Close();

            bottomBar.Controls.Add(_lblSummary);
            bottomBar.Controls.Add(_btnPost);
            bottomBar.Controls.Add(btnClose);

            root.Controls.Add(topBar, 0, 0);
            root.Controls.Add(_scanBar, 0, 1);
            root.Controls.Add(_grid, 0, 2);
            root.Controls.Add(_pager, 0, 3);
            root.Controls.Add(bottomBar, 0, 4);

            Controls.Add(root);
        }

        // ───────────────── التحميل ─────────────────
        private async Task LoadSessionAsync()
        {
            try
            {
                using var scope = Program.Services.CreateScope();
                var countService = scope.ServiceProvider.GetRequiredService<clsStockCountService>();

                _sessionOpen = await countService.HasOpenSessionAsync();
                _lines = _sessionOpen ? await countService.GetOpenSessionAsync() : new List<StockCountVM>();

                _currentPage = 1; // جلسة جديدة = من أول صفحة
                RefreshGrid();
            }
            catch
            {
                UiHelpers.ShowError(this, AppLang.T("StockCount.Msg.LoadFailed"));
            }
        }

        private void RefreshGrid()
        {
            _grid.Rows.Clear();

            int totalPages = Math.Max(1, (int)Math.Ceiling(_lines.Count / (double)Math.Max(1, _pageSize)));
            _currentPage = Math.Clamp(_currentPage, 1, totalPages);

            foreach (var l in _lines.Skip((_currentPage - 1) * _pageSize).Take(_pageSize))
            {
                // الحالة: ✓ + وقت العد (↻ للسطر المُعاد عدّه) — فارغة لغير المعدود
                string status = "";
                if (l.CountedAt.HasValue)
                {
                    string mark = _recountedIds.Contains(l.CountId) ? "↻ " : "✓ ";
                    status = mark + AppClock.ToLocal(l.CountedAt.Value).ToString("HH:mm");
                }

                int row = _grid.Rows.Add(l.ProductName, l.UnitName ?? "", l.BookQuantity.ToString("0.###"),
                    l.CountedQuantity?.ToString("0.###") ?? "",
                    l.Difference > 0 ? "+" + l.Difference!.Value.ToString("0.###") : l.Difference?.ToString("0.###") ?? "",
                    l.CountedQuantity.HasValue ? UiHelpers.Money(l.DifferenceCost) : "",
                    status);
                _grid.Rows[row].Tag = l;

                if (l.CountedAt.HasValue)
                    _grid.Rows[row].Cells["colStatus"].ToolTipText =
                        AppLang.T("StockCount.Status.CountedAt", AppClock.ToLocal(l.CountedAt.Value));

                if (l.Difference.HasValue)
                {
                    var color = l.Difference > 0 ? AppTheme.Success : l.Difference < 0 ? AppTheme.Danger : AppTheme.TextMuted;
                    _grid.Rows[row].Cells["colDiff"].Style.ForeColor = color;
                    _grid.Rows[row].Cells["colCost"].Style.ForeColor = color;
                }
                if (!l.CountedQuantity.HasValue)
                    _grid.Rows[row].Cells["colCounted"].Style.BackColor = Color.FromArgb(254, 243, 199); // لم يُعد — تمييز بصري
            }

            _pager.SetNavigation(_lines.Count, _currentPage);
            UpdateSummary();
            _btnStart.Enabled = !_sessionOpen;
            _btnPost.Enabled = _sessionOpen;
            _btnPrint.Enabled = _lines.Count > 0;
            _btnExcel.Enabled = _lines.Count > 0;
            // عناصر المسح تتبع الجلسة: مفعّلة فقط أثناء جلسة جرد مفتوحة (M5)
            _txtScanBarcode.Enabled = _sessionOpen;
            _numScanQty.Enabled = _sessionOpen;
            _btnScanAdd.Enabled = _sessionOpen;
        }

        private void UpdateSummary()
        {
            if (!_sessionOpen)
            {
                _lblSummary.Text = AppLang.T("StockCount.NoSession");
                _lblSummary.ForeColor = AppTheme.TextMuted;
                return;
            }

            int counted = _lines.Count(l => l.CountedQuantity.HasValue);
            int uncounted = _lines.Count - counted;
            int diffs = _lines.Count(l => l.Difference is > 0 or < 0);
            decimal cost = _lines.Where(l => l.Difference.HasValue).Sum(l => l.DifferenceCost);

            _lblSummary.ForeColor = uncounted > 0 ? AppTheme.Warning : AppTheme.PrimaryDark;
            _lblSummary.Text = uncounted > 0
                ? AppLang.T("StockCount.Summary.Counting", counted, _lines.Count, uncounted, diffs)
                : AppLang.T("StockCount.Summary.Done", counted, diffs, UiHelpers.Money(cost));
        }

        // ───────────────── إدخال المعدود ─────────────────
        private async Task CountedEditedAsync(DataGridViewCellEventArgs args)
        {
            int pi = VisibleLineIndex(args.RowIndex);
            if (args.RowIndex < 0 || pi < 0 || pi >= _lines.Count)
                return;

            var line = _lines[pi];
            string? raw = _grid.Rows[args.RowIndex].Cells["colCounted"].Value?.ToString()?.Trim();

            // كميات عشرية: تحليل عشري + تقريب إلى 3 منازل (AwayFromZero) — الصفر معدود صالح
            decimal? counted = null;
            if (!string.IsNullOrEmpty(raw))
            {
                if (!decimal.TryParse(raw, out decimal value) || value < 0)
                {
                    UiHelpers.ShowError(this, AppLang.T("StockCount.Msg.CountedInvalid"));
                    await LoadSessionAsync();
                    return;
                }
                counted = Math.Round(value, 3, MidpointRounding.AwayFromZero);
            }

            try
            {
                using var scope = Program.Services.CreateScope();
                var countService = scope.ServiceProvider.GetRequiredService<clsStockCountService>();
                bool wasCounted = line.CountedQuantity.HasValue;
                var r = await countService.SetCountedAsync(line.CountId, counted, SessionState.CurrentUser?.UserId ?? 0);
                if (!r.IsSuccess)
                {
                    UiHelpers.ShowError(this, r.Message);
                    await LoadSessionAsync();
                    return;
                }

                // إعادة تحميل من القاعدة: تجلب BookQuantityAtCount وCountedAt الحقيقيين.
                // تتبع «أُعيد العد» محلي فقط — علامة ↻ لهذه الجلسة من فتح النافذة.
                if (wasCounted && counted.HasValue)
                    _recountedIds.Add(line.CountId);
                else if (!counted.HasValue)
                    _recountedIds.Remove(line.CountId);

                await LoadSessionAsync();
            }
            catch
            {
                UiHelpers.ShowError(this, AppLang.T("StockCount.Msg.SaveCountFailed"));
            }
        }

        // ───────────────── إدخال المعدود بالماسح (M5) ─────────────────
        /// <summary>مسح باركود أثناء جلسة الجرد: يجمع — لا يستبدل. المسار
        /// الوحيد الموثوق ResolveBarcodeAsync يحدد المنتج ووحدة الرمز، ثم
        /// تُحوَّل كمية وحدة الرمز إلى وحدة الأساس مرة واحدة عند المسح وتُجمع
        /// على المعدود الحالي للسطر، ويُمرَّر الإجمالي الجديد إلى
        /// SetCountedAsync (بديلة — لذا الجمع حُسب هنا في النموذج).
        /// العدّ اليدوي في الشبكة يبقى مسار الاستبدال الكامل كما هو.
        /// لا لافتة لكل مسح ناجح — قفز الصف وعلامة ✓ هي الإشعار؛
        /// الأخطاء فقط تُعرض.</summary>
        private async Task ScanCountedAsync()
        {
            // حارس إعادة الدخول — Enter ثانٍ من الماسح أثناء حلّ طائر لا يكرر الجمع
            if (_scanBusy) return;
            _scanBusy = true;
            try
            {
                if (!_sessionOpen)
                {
                    UiHelpers.ShowError(this, AppLang.T("StockCount.Msg.NoSession"));
                    return;
                }

                // نص فارغ = لا شيء للالتزام — صمت كي لا يزعج الماسح الخامل
                string barcode = _txtScanBarcode.Text.Trim();
                if (barcode.Length == 0) return;

                try
                {
                    using var scope = Program.Services.CreateScope();
                    var productService = scope.ServiceProvider.GetRequiredService<clsProductService>();
                    var result = await productService.ResolveBarcodeAsync(barcode);
                    if (!result.IsSuccess || result.Data == null)
                    {
                        // رسائل الخدمة عربية ومميزة أصلًا (مطلوب/غير موجود/معطَّل…) — يبقى النص لإعادة المحاولة
                        UiHelpers.ShowError(this, result.Message);
                        return;
                    }
                    var r = result.Data;

                    var line = _lines.FirstOrDefault(l => l.ProductId == r.ProductId);
                    if (line == null)
                    {
                        UiHelpers.ShowError(this, AppLang.T("StockCount.Msg.NotInSession"));
                        return;
                    }

                    // التحويل مرة واحدة عند المسح: عدّ 2 وحدة أساس يدويًا + مسح 3 علب
                    // (معامل 6) + مسح 1 كرتون (معامل 24) = 2 + 3×6 + 1×24 = 44 وحدة أساس —
                    // التحويل مرة واحدة عند المسح، والقاعدة تخزن الإجمالي بوحدة الأساس فقط.
                    decimal qty = _numScanQty.Value;
                    decimal newTotal = (line.CountedQuantity ?? 0m) + qty * r.UnitFactorToBase;

                    // فهرس السطر قبل إعادة التحميل — LoadSessionAsync يعيد _currentPage = 1
                    int lineIndex = _lines.FindIndex(l => l.CountId == line.CountId);

                    using (var countScope = Program.Services.CreateScope())
                    {
                        var countService = countScope.ServiceProvider.GetRequiredService<clsStockCountService>();
                        var save = await countService.SetCountedAsync(line.CountId, newTotal, SessionState.CurrentUser?.UserId ?? 0);
                        if (!save.IsSuccess)
                        {
                            UiHelpers.ShowError(this, save.Message);
                            await LoadSessionAsync();
                            return;
                        }
                    }

                    // تتبع «أُعيد العد» كمسار الإدخال اليدوي — المسح يجمع فقط
                    // فلا يصفّر أبدًا: نضيف العلامة حين كان للسطر معدود سابق
                    if (line.CountedQuantity.HasValue)
                        _recountedIds.Add(line.CountId);

                    await LoadSessionAsync();

                    // قفز إلى صفحة السطر بعد إعادة التحميل (أعادت _currentPage = 1)
                    // ثم تحديد صف الشبكة الذي يحمل السطر — لا لافتة لكل مسح ناجح؛
                    // قفز الصف وعلامة ✓ في عمود الحالة هما تغذية العائد السريع.
                    _currentPage = Math.Max(1, lineIndex / _pageSize + 1);
                    RefreshGrid();
                    for (int i = 0; i < _grid.Rows.Count; i++)
                    {
                        if (((StockCountVM?)_grid.Rows[i].Tag)?.CountId == line.CountId)
                        {
                            _grid.ClearSelection();
                            _grid.Rows[i].Selected = true;
                            _grid.CurrentCell = _grid.Rows[i].Cells["colProduct"];
                            _grid.FirstDisplayedScrollingRowIndex = i;
                            break;
                        }
                    }

                    // راحة الماسح: تفريغ المربع وإعادة الكمية إلى 1 — أغلب
                    // المسحات وحدة واحدة، وهذه تحمي من خطأ «كمية منسية» تُضرب
                    // في المسح التالي، والتركيز يعود للمربع للسحبة التالية.
                    _txtScanBarcode.Clear();
                    _numScanQty.Value = 1m;
                    _txtScanBarcode.Focus();
                }
                catch
                {
                    UiHelpers.ShowError(this, AppLang.T("StockCount.Msg.SaveCountFailed"));
                }
            }
            finally
            {
                _scanBusy = false;
            }
        }

        // ───────────────── بدء / ترحيل ─────────────────
        private async Task StartAsync()
        {
            if (_sessionOpen) return;

            if (!ConfirmationDialog.Show(this, AppLang.T("StockCount.Start.Title"),
                    AppLang.T("StockCount.Start.Confirm"), dangerStyle: false))
                return;

            try
            {
                using var scope = Program.Services.CreateScope();
                var countService = scope.ServiceProvider.GetRequiredService<clsStockCountService>();
                var r = await countService.StartSessionAsync(SessionState.CurrentUser?.UserId ?? 0);
                UiHelpers.ShowResult(this, r);
                await LoadSessionAsync();
            }
            catch
            {
                UiHelpers.ShowError(this, AppLang.T("StockCount.Start.Failed"));
            }
        }

        private async Task PostAsync()
        {
            if (!_sessionOpen) return;

            using (var scope = Program.Services.CreateScope())
            {
                var countService = scope.ServiceProvider.GetRequiredService<clsStockCountService>();
                var summary = await countService.GetSummaryAsync();
                if (summary.UncountedLines > 0)
                {
                    UiHelpers.ShowError(this, AppLang.T("StockCount.Msg.UncountedLeft", summary.UncountedLines));
                    return;
                }
            }

            if (!ConfirmationDialog.Show(this, AppLang.T("StockCount.Post.Title"),
                    AppLang.T("StockCount.Post.Confirm"), dangerStyle: true))
                return;

            try
            {
                using var scope = Program.Services.CreateScope();
                var countService = scope.ServiceProvider.GetRequiredService<clsStockCountService>();
                var r = await countService.PostSessionAsync(SessionState.CurrentUser?.UserId ?? 0);
                UiHelpers.ShowResult(this, r);
                if (r.IsSuccess)
                {
                    _sessionOpen = false;
                    _lines = new List<StockCountVM>();
                    RefreshGrid();
                }
            }
            catch
            {
                UiHelpers.ShowError(this, AppLang.T("StockCount.Post.Failed"));
            }
        }

        // ───────────────── التصدير ─────────────────
        private (string[] headers, List<string[]> rows) CurrentTable()
        {
            string[] headers = { AppLang.T("StockCount.Col.Product"), AppLang.T("StockCount.Col.Book"), AppLang.T("StockCount.Col.Counted"), AppLang.T("StockCount.Col.CountedAt"), AppLang.T("StockCount.Col.Diff"), AppLang.T("StockCount.Col.DiffCost") };
            var rows = _lines.Select(l => new[]
            {
                l.ProductName,
                l.BookQuantity.ToString("0.###"),
                l.CountedQuantity?.ToString("0.###") ?? "-",
                l.CountedAt.HasValue ? AppClock.ToLocal(l.CountedAt.Value).ToString("yyyy-MM-dd HH:mm") : "-",
                l.Difference > 0 ? "+" + l.Difference!.Value.ToString("0.###") : l.Difference?.ToString("0.###") ?? "-",
                l.CountedQuantity.HasValue ? l.DifferenceCost.ToString("N2") : "-"
            }).ToList();
            return (headers, rows);
        }

        private async Task PrintList()
        {
            var (headers, rows) = CurrentTable();
            if (rows.Count == 0) return;

            using var save = new SaveFileDialog
            {
                Title = AppLang.T("StockCount.Save.PdfTitle"),
                Filter = AppLang.T("StockCount.Save.PdfFilter"),
                FileName = AppLang.T("StockCount.Save.FileName", AppClock.NowLocal) + ".pdf"
            };
            if (save.ShowDialog(this) != DialogResult.OK) return;

            try
            {
                // مسار async كامل — منع التجميد (نفس إصلاح التقارير)
                string storeName = AppLang.T("Common.Default.Store");
                try
                {
                    using var scope = Program.Services.CreateScope();
                    var settings = scope.ServiceProvider.GetRequiredService<clsSettingsService>();
                    storeName = await settings.GetAsync(clsSettingsService.KeyStoreName, AppLang.T("Common.Default.Store"));
                }
                catch { }

                string title = _sessionOpen ? AppLang.T("StockCount.List.Title") : AppLang.T("StockCount.List.TitleShort"),
                       period = Sayl.UI.Infrastructure.AppClock.NowLocal.ToString("yyyy-MM-dd HH:mm"),
                       user = SessionState.CurrentUser?.UserName ?? "", path = save.FileName;
                await Task.Run(() =>
                    PdfService.ExportTableReport(storeName, title, period, user, headers, rows, path));

                UiHelpers.ShowInfo(this, AppLang.T("StockCount.Msg.PdfDone", save.FileName));
            }
            catch (Exception ex)
            {
                UiHelpers.ShowError(this, AppLang.T("StockCount.Msg.PdfFailed", ex.Message));
            }
        }

        private void ExportExcel()
        {
            var (headers, rows) = CurrentTable();
            if (rows.Count == 0) return;

            using var save = new SaveFileDialog
            {
                Title = AppLang.T("StockCount.Save.ExcelTitle"),
                Filter = AppLang.T("StockCount.Save.ExcelFilter"),
                FileName = AppLang.T("StockCount.Save.FileName", AppClock.NowLocal) + ".xlsx"
            };
            if (save.ShowDialog(this) != DialogResult.OK) return;

            try
            {
                ExcelService.ExportTable(AppLang.T("StockCount.List.TitleShort"), Sayl.UI.Infrastructure.AppClock.NowLocal.ToString("yyyy-MM-dd HH:mm"), headers, rows, save.FileName);
                UiHelpers.ShowInfo(this, AppLang.T("StockCount.Msg.ExcelDone", save.FileName));
            }
            catch (Exception ex)
            {
                UiHelpers.ShowError(this, AppLang.T("StockCount.Msg.ExcelFailed", ex.Message));
            }
        }
    }
}
