using Common.DTOs;
using Common.Results;
using Microsoft.Extensions.DependencyInjection;
using Sayl.Core.Services;
using Sayl.UI.Controls;
using Sayl.UI.Infrastructure;

namespace Sayl.UI.Forms
{
    /// <summary>إدارة باركودات منتج واحد (المرحلة M2) — تُفتح من قسم المنتجات.
    /// كل الوصول عبر clsProductService ضمن Scope (لا استعلام مباشر عن الجداول
    /// ولا DbContext هنا). دورة حياة الصف: نشط (يحلّ إليه المسح) → معطَّل
    /// (تاريخ صافٍ) → حذف نهائي للمعطَّل حصرًا. «تعديل» رمز قائم = استبدال
    /// (إضافة رمز جديد على نفس الوحدة ثم تعطيل القديم عند نجاح الإضافة —
    /// راجع شرح الاستبدال عند ReplaceSelectedAsync).</summary>
    public class BarcodesForm : DialogForm
    {
        private readonly int _productId;
        private readonly string _productName;
        private readonly string _productType;

        private DataGridView _gridBarcodes = null!;
        private Label _lblHint = null!;
        private Button _btnAdd = null!;
        private Button _btnGenerate = null!;
        private Button _btnEdit = null!;
        private Button _btnToggle = null!;
        private Button _btnDelete = null!;
        private Button _btnPrintLabel = null!;

        private List<DtoProductBarcode> _barcodes = new();

        public BarcodesForm(int productId, string productName, string productType)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(productName);
            ArgumentException.ThrowIfNullOrWhiteSpace(productType); // واصف الشاشة صادق — لا نافذة بلا هوية
            _productId = productId;
            _productName = productName;
            _productType = productType;

            // العنوان: اسم المنتج + كلمة «الباركودات» — هوية النافذة (منتج واحد).
            Text = _productName + " — " + AppLang.T("Products.Barcodes.Title");
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(824, 520);
            // عرض الحد الأدنى 824 (تدقيق تخطيط M4): صف الأزرار السبعة 120+130+100
            // +110+100+110+100 = 770px (هوامش صفرية — انظر أدناه) + حشوة الجذر
            // 24×2 = 48 → 770+48 = 818 ≤ 824 بفائض 6px فلا يُقص أي زر («توليد»
            // 130 و«طباعة ملصق» 110 يستوعبان نصيهما العربيين). النافذة توأم
            // DialogForm بلا حدود (FormBorderStyle.None) فلا مساحة غير عميلة:
            // MinimumSize يقيس مساحة العميل نفسها — 824 يكفي كما هو.
            // عمود الباركود عند الحد الأدنى: 824−48 = 776 (759 مع شريط تمرير
            // رأسي) × 44% ≈ 334-341px — أرحب من السابق، وكود 50 خانة يظهر
            // بالحذف (…) والنافذة قابلة للتمدد فتظهر كاملة.
            MinimumSize = new Size(824, 420);
            RightToLeft = RightToLeft.Yes;
            Font = AppTheme.FontBody;
            BackColor = AppTheme.CardBg;
            ShowInTaskbar = false;
            MaximizeBox = false;
            MinimizeBox = false;

            BuildUi();
            Load += async (_, _) => await ReloadAsync();
        }

        private void BuildUi()
        {
            // ══ جذر «الجذر المجزّأ» — نمط ConfirmationDialog: TLP عمود واحد ══
            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                Padding = new Padding(24, 20, 24, 20)
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 56));  // العنوان + الفرعي
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); // الشبكة
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 64));  // الأزرار

            // ── العنوان: اسم المنتج (عريض) وتحته «الباركودات» خافت ──
            var headerPanel = new Panel { Dock = DockStyle.Fill, BackColor = AppTheme.CardBg, Padding = new Padding(0) };
            var lblName = new Label
            {
                Text = _productName,
                Font = AppTheme.FontHeading,
                ForeColor = AppTheme.TextPrimary,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleRight
            };
            _lblHint = new Label
            {
                Text = AppLang.T("Products.Barcodes.Hint"),
                Dock = DockStyle.Bottom,
                Height = 20,
                TextAlign = ContentAlignment.MiddleRight,
                ForeColor = AppTheme.TextMuted,
                Font = new Font("Segoe UI", 8.5F)
            };
            headerPanel.Controls.Add(lblName);
            headerPanel.Controls.Add(_lblHint);

            // ── شبكة الباركودات: Barcode 44 / Unit 34 / Status 22 ──
            _gridBarcodes = new DataGridView { Dock = DockStyle.Fill };
            UiHelpers.StyleGrid(_gridBarcodes);
            _gridBarcodes.Columns.Add(new DataGridViewTextBoxColumn
            {
                Name = "colBarcode",
                HeaderText = AppLang.T("Products.Barcodes.ColBarcode"),
                ReadOnly = true,
                FillWeight = 40
            });
            _gridBarcodes.Columns.Add(new DataGridViewTextBoxColumn
            {
                Name = "colUnit",
                HeaderText = AppLang.T("Products.Barcodes.ColUnit"),
                ReadOnly = true,
                FillWeight = 30
            });
            _gridBarcodes.Columns.Add(new DataGridViewTextBoxColumn
            {
                Name = "colStatus",
                HeaderText = AppLang.T("Products.Barcodes.ColStatus"),
                ReadOnly = true,
                FillWeight = 17
            });
            // الترقية 26: عمود النوع — التمييز بين المولَّد واليدوي من التصنيف
            // المخزَّن (IsGenerated) لا من شكل الرمز: الرمز اليدوي الذي يطابق
            // صيغة YYYYMMNNNNNN يبقى «يدوي»
            _gridBarcodes.Columns.Add(new DataGridViewTextBoxColumn
            {
                Name = "colType",
                HeaderText = AppLang.T("Products.Barcodes.ColType"),
                ReadOnly = true,
                FillWeight = 13
            });
            _gridBarcodes.CellDoubleClick += (_, _) => EditSelected();
            _gridBarcodes.SelectionChanged += (_, _) => UpdateToggleLabel();
            _gridBarcodes.KeyDown += (_, args) =>
            {
                // حده الأدنى: Enter = تعديل فقط — لا حذف بلوحة المفاتيح (لا over-wiring)
                if (args.KeyCode == Keys.Enter)
                {
                    args.SuppressKeyPress = true;
                    EditSelected();
                }
            };

            // ── صف الأزرار: إضافة / تعديل / تعطيل-تنشيط / حذف + إغلاق ──
            // (RTL: أول Add بالكود يظهر أقصى اليمين — الفعل الرئيسي أولًا بصريًا.)
            var buttonsFlow = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false
            };

            _btnAdd = AppTheme.MakeButton(AppLang.T("Products.Barcodes.Add"), AppTheme.Primary, hoverColor: AppTheme.PrimaryDark);
            _btnAdd.Size = new Size(120, 48);
            // هامش صفر: FlowLayoutPanel يجمع Margin الافتراضي (3×2 لكل زر =
            // +30px للصف) فيحسب التدقيق عليه — صفر يجعل 770px الجملة صادقة
            // مع العرض المتاح 776px عند الحد الأدنى (راجع حساب العرض أعلاه).
            _btnAdd.Margin = new Padding(0);
            _btnAdd.Click += async (_, _) => await AddAsync();

            // توليد باركود داخلي (M4) — فعل أساسي بجانب الإضافة (نفس اللون الأول)
            _btnGenerate = AppTheme.MakeButton(AppLang.T("Products.Barcodes.Generate"), AppTheme.Primary, hoverColor: AppTheme.PrimaryDark);
            _btnGenerate.Size = new Size(130, 48);
            _btnGenerate.Margin = new Padding(0);
            _btnGenerate.Click += async (_, _) => await GenerateAsync();

            _btnEdit = AppTheme.MakeButton(AppLang.T("Common.Button.Edit"), AppTheme.SidebarBg, foreColor: AppTheme.TextPrimary, hoverColor: AppTheme.SidebarHover);
            _btnEdit.Size = new Size(100, 48);
            _btnEdit.Margin = new Padding(0);
            _btnEdit.Click += (_, _) => EditSelected();

            _btnToggle = AppTheme.MakeButton(AppLang.T("Products.Barcodes.Deactivate"), AppTheme.Warning, hoverColor: Color.FromArgb(180, 83, 9));
            _btnToggle.Size = new Size(110, 48);
            _btnToggle.Margin = new Padding(0);
            _btnToggle.Click += async (_, _) => await ToggleActiveAsync();

            _btnDelete = AppTheme.MakeButton(AppLang.T("Common.Button.Delete"), AppTheme.Danger, hoverColor: Color.FromArgb(185, 28, 28));
            _btnDelete.Size = new Size(100, 48);
            _btnDelete.Margin = new Padding(0);
            _btnDelete.Click += async (_, _) => await DeleteSelectedAsync();

            // طباعة ملصق الصف المحدد (M4) — إعدادات الطابعة من المحفوظات لا نافذة إعدادات
            _btnPrintLabel = AppTheme.MakeButton(AppLang.T("Products.Barcodes.PrintLabel"), AppTheme.SidebarBg, foreColor: AppTheme.TextPrimary, hoverColor: AppTheme.SidebarHover);
            _btnPrintLabel.Size = new Size(110, 48);
            _btnPrintLabel.Margin = new Padding(0);
            _btnPrintLabel.Click += async (_, _) => await PrintSelectedLabelAsync();

            var btnClose = AppTheme.MakeButton(AppLang.T("Common.Button.Close"), AppTheme.Bg, foreColor: AppTheme.TextPrimary, hoverColor: AppTheme.BorderColor);
            btnClose.Size = new Size(100, 48);
            btnClose.Margin = new Padding(0);
            btnClose.DialogResult = DialogResult.Cancel;

            // RTL: أول Add يظهر أقصى اليمين — الترتيب البصري يمين→يسار:
            // إضافة / توليد / تعديل / تعطيل / حذف / طباعة ملصق / إغلاق (أقصى اليسار)
            buttonsFlow.Controls.Add(_btnAdd);
            buttonsFlow.Controls.Add(_btnGenerate);
            buttonsFlow.Controls.Add(_btnEdit);
            buttonsFlow.Controls.Add(_btnToggle);
            buttonsFlow.Controls.Add(_btnDelete);
            buttonsFlow.Controls.Add(_btnPrintLabel);
            buttonsFlow.Controls.Add(btnClose);

            layout.Controls.Add(headerPanel, 0, 0);
            layout.Controls.Add(_gridBarcodes, 0, 1);
            layout.Controls.Add(buttonsFlow, 0, 2);
            Controls.Add(layout);

            CancelButton = btnClose;
        }

        /// <summary>تسمية زر الحالة حسب الصف المحدد: «تعطيل» لصف نشط،
        /// «تنشيط» لصف معطَّل — وبلا صف محدد ترجع «تعطيل» (اللون Warning ثابت).</summary>
        private void UpdateToggleLabel()
        {
            var row = SelectedBarcode();
            _btnToggle.Text = AppLang.T(row is { IsActive: true } ? "Products.Barcodes.Deactivate" : "Products.Barcodes.Activate");
        }

        private DtoProductBarcode? SelectedBarcode() => _gridBarcodes.CurrentRow?.Tag as DtoProductBarcode;

        /// <summary>بوابة المستخدم الفاعل — النمط الموجود: بلا مستخدم مسجَّل
        /// لا عملية تحدث (كل عمليات الخدمة تتطلب actorUserId صالحًا).</summary>
        private bool EnsureActor()
        {
            int actorUserId = SessionState.CurrentUser?.UserId ?? 0;
            if (actorUserId <= 0)
            {
                UiHelpers.ShowError(this, AppLang.T("Purchase.Msg.NoUser"));
                return false;
            }
            return true;
        }

        // ───────────────── التحميل ─────────────────
        private async Task ReloadAsync()
        {
            try
            {
                List<DtoProductBarcode> rows;
                using (var scope = Program.Services.CreateScope())
                {
                    var productService = scope.ServiceProvider.GetRequiredService<clsProductService>();
                    var res = await productService.GetProductBarcodesAsync(_productId);
                    if (!res.IsSuccess)
                    {
                        UiHelpers.ShowError(this, string.IsNullOrWhiteSpace(res.Message) ? AppLang.T("Common.Msg.LoadFailed") : res.Message);
                        return;
                    }
                    rows = res.Data ?? new List<DtoProductBarcode>();
                }
                _barcodes = rows;
                RefreshGrid();
                _gridBarcodes.Focus(); // التركيز يعود للشبكة بعد كل تحميل (نافذة بلا ماسح)
            }
            catch
            {
                UiHelpers.ShowError(this, AppLang.T("Common.Msg.DbConnectionFailed"));
            }
        }

        /// <summary>تعبئة الشبكة + تلوين الحالة بحلقة على التحميل (نمط
        /// StockCountForm.RefreshGrid — تلوين خلايا الفرق بنفس الأسلوب):
        /// نشط = «نشط» بلون Success، معطَّل = «معطَّل» رمادي TextMuted.
        /// المرحلة 6: صف نشط فوق وحدة معطَّلة = «الوحدة معطَّلة» بلون تحذيري —
        /// «نشط» المجرّد كان كذبًا: المسح يرفض هذا الصف برسالة الوحدة المعطَّلة.</summary>
        private void RefreshGrid()
        {
            _gridBarcodes.Rows.Clear();
            foreach (var b in _barcodes)
            {
                // الحالة المعروضة: معطَّل (الصف) / الوحدة معطَّلة (صف نشط فوق
                // وحدة ميتة) / نشط — الثلاثي يطابق ما يقبله الحلّ فعلًا
                string statusKey = !b.IsActive ? "Products.Barcodes.StatusInactive"
                    : !b.UnitIsActive ? "Products.Barcodes.UnitInactiveStatus"
                    : "Products.Barcodes.StatusActive";
                int row = _gridBarcodes.Rows.Add(b.Barcode, b.UnitName, AppLang.T(statusKey),
                    AppLang.T(b.IsGenerated ? "Products.Barcodes.TypeGenerated" : "Products.Barcodes.TypeManual"));
                _gridBarcodes.Rows[row].Tag = b; // الإجراءات تحلّ الصف بالكامل — بلا تحليل أعمدة

                var cell = _gridBarcodes.Rows[row].Cells["colStatus"];
                cell.Style.ForeColor = !b.IsActive ? AppTheme.TextMuted
                    : !b.UnitIsActive ? AppTheme.Warning
                    : AppTheme.Success;

                // النوع: المولَّد بلون الهوية (يُقرأ فورًا كرمز نظام)، واليدوي
                // رمادي هادئ (أدخله المستخدم ولا تمييز خاص به)
                var typeCell = _gridBarcodes.Rows[row].Cells["colType"];
                typeCell.Style.ForeColor = b.IsGenerated ? AppTheme.Primary : AppTheme.TextMuted;
            }

            // حالة فارغة بسيطة: التلميح الفرعي يبقى ظاهرًا دائمًا (بلا رسوم خاصة)
            _lblHint.Visible = true;
        }

        // ───────────────── الإجراءات ─────────────────

        /// <summary>إضافة باركود: نافذة الإدخال بوحدات المنتج ثم الخدمة.
        /// الحكم النهائي للتكرار بيد الخدمة (الفهرس الفريد) — النافذة لا تفحص.</summary>
        private async Task AddAsync()
        {
            if (!EnsureActor()) return;

            using var dlg = new BarcodeInputForm(_productId, 0, null);
            if (dlg.ShowDialog(this) != DialogResult.OK)
                return;

            try
            {
                using var scope = Program.Services.CreateScope();
                var productService = scope.ServiceProvider.GetRequiredService<clsProductService>();
                var res = await productService.AddProductBarcodeAsync(
                    _productId, dlg.SelectedUnitId, dlg.BarcodeValue,
                    SessionState.CurrentUser!.UserId);
                if (!res.IsSuccess)
                {
                    UiHelpers.ShowError(this, string.IsNullOrWhiteSpace(res.Message) ? AppLang.T("Common.Msg.SaveFailed") : res.Message);
                    return;
                }
                UiHelpers.ShowResult(this, res, AppLang.T("Products.Barcodes.Saved"));
                await ReloadAsync();
            }
            catch
            {
                UiHelpers.ShowError(this, AppLang.T("Common.Msg.DbConnectionFailed"));
            }
        }

        /// <summary>توليد باركود داخلي (M4): نافذة اختيار الوحدة والنسخ و«طباعة
        /// بعد التوليد» ثم الخدمة — الحكم النهائي للفريد بيد الفهرس في القاعدة
        /// (إعادة المحاولة داخل الخدمة). النجاح = رسالة + تحميل + تحديد الصف
        /// الجديد؛ ثم إن طُلبت الطباعة تُطبع بمعطيات الصف الجديد. فشل الطباعة
        /// لا يبطل التوليد أبدًا — التوليد نجح وتراجعه غير ممكن، فالخطأ
        /// يُعرض وحده والمستخدم يعيد الطباعة من زر «طباعة ملصق».</summary>
        private async Task GenerateAsync()
        {
            if (!EnsureActor()) return;

            using var dlg = new GenerateBarcodeForm(_productId);
            if (dlg.ShowDialog(this) != DialogResult.OK)
                return;

            try
            {
                using var scope = Program.Services.CreateScope();
                var productService = scope.ServiceProvider.GetRequiredService<clsProductService>();
                var res = await productService.GenerateInternalBarcodeAsync(
                    _productId, dlg.SelectedUnitId, SessionState.CurrentUser!.UserId);
                if (!res.IsSuccess)
                {
                    UiHelpers.ShowError(this, string.IsNullOrWhiteSpace(res.Message) ? AppLang.T("Common.Msg.SaveFailed") : res.Message);
                    return;
                }
                UiHelpers.ShowResult(this, res, AppLang.T("Products.Barcodes.Generated"));
                await ReloadAsync();
                SelectRow(res.Data!);

                if (dlg.PrintAfter)
                {
                    // الصف الجديد من القائمة المُحمَّلة — به الرمز واسم الوحدة معًا
                    var row = _barcodes.FirstOrDefault(b => b.ProductBarcodeId == res.Data);
                    if (row != null)
                        await PrintLabelAsync(row.Barcode, row.UnitName, dlg.Copies);
                }
            }
            catch
            {
                UiHelpers.ShowError(this, AppLang.T("Common.Msg.DbConnectionFailed"));
            }
        }

        /// <summary>تحديد صف باركود بمعرفه (بعد التوليد) — بلا صف مطابق يبقى
        /// التحديد كما هو (لا انهيار).</summary>
        private void SelectRow(int productBarcodeId)
        {
            foreach (DataGridViewRow row in _gridBarcodes.Rows)
                if (row.Tag is DtoProductBarcode b && b.ProductBarcodeId == productBarcodeId)
                {
                    _gridBarcodes.CurrentCell = row.Cells["colBarcode"];
                    return;
                }
        }

        /// <summary>طباعة ملصق الصف المحدد — نفس مسار الزر المولَّد حديثًا
        /// (الرمز واسم الوحدة من الصف، النسخ واحدة).</summary>
        private async Task PrintSelectedLabelAsync()
        {
            var row = SelectedBarcode();
            if (row == null)
            {
                UiHelpers.ShowError(this, AppLang.T("Products.Barcodes.PickRow"));
                return;
            }
            // الملصق للكود الحي حصرًا — طباعة كود معطَّل تنتج ملصقًا لا يحلّ
            // عند أي ماسح (المسار الوحيد يرفضه) — فعِّله أولًا لطباعة ملصقه
            if (!row.IsActive)
            {
                UiHelpers.ShowError(this, AppLang.T("Products.Barcodes.RowInactive"));
                return;
            }
            await PrintLabelAsync(row.Barcode, row.UnitName, copies: 1);
        }

        /// <summary>مساعد الطباعة المشترك (M4): قراءة الطابعة/اللغة/المقاس من
        /// الإعدادات المحفوظة بنفس مفاتيح ومنطق LabelPrintForm (قراءة/افتراضي
        /// حرفيًا) — بلا طابعة محفوظة = رسالة الطلب إلى الإعدادات (M4 لا يفتح
        /// نافذة إعدادات). النجاح = معلومة Printed، وفشل أو استثناء = خطأ —
        /// والمستدعي (توليد) لا يعدّل نجاح التوليد مهما كانت النتيجة.</summary>
        private async Task PrintLabelAsync(string barcode, string? unitName, int copies)
        {
            try
            {
                string printer = "", sizeCaption = "", langKey = "";
                using (var scope = Program.Services.CreateScope())
                {
                    var settings = scope.ServiceProvider.GetRequiredService<clsSettingsService>();
                    printer = await settings.GetAsync("LabelPrinter");
                    langKey = await settings.GetAsync("LabelPrinterLanguage");
                    sizeCaption = await settings.GetAsync("LabelPrinterSize");
                }

                // بلا طابعة محفوظة = غير مضبوط — رسالة الطلب بمفتاح القائمة القائم
                if (string.IsNullOrWhiteSpace(printer))
                {
                    UiHelpers.ShowError(this, AppLang.T("Label.Msg.NoPrinter"));
                    return;
                }

                // اللغة: escpos مخزَّنة وإلا ZPL — والمقاس: المُطابق للمحفوظ وإلا
                // الافتراضي 40×25 (نفس منطق LoadPersistedAsync في LabelPrintForm)
                var lang = langKey == "escpos" ? LabelPrinterLanguage.EscPos : LabelPrinterLanguage.Zpl;
                var size = LabelPrinter.PresetSizes.FirstOrDefault(s => s.Caption == sizeCaption)
                           ?? LabelPrinter.PresetSizes[Math.Min(1, LabelPrinter.PresetSizes.Length - 1)];

                var (ok, message) = await LabelPrinter.PrintProductBarcodeAsync(
                    barcode, copies, size, printer, lang, _productName, unitName);
                if (ok)
                    UiHelpers.ShowInfo(this, message);
                else
                    UiHelpers.ShowError(this, message);
            }
            catch
            {
                UiHelpers.ShowError(this, AppLang.T("Common.Msg.OperationFailed"));
            }
        }

        /// <summary>تعديل رمز قائم = «استبدال» — دلالة مقصودة (شرح عربي):
        /// خدمة M1 بلا RenameBarcode، وتغيير نص الباركود فعليًا «استبدال صف»:
        /// نضيف الرمز الجديد على نفس الوحدة أولًا، وعند نجاح الإضافة نعطِّل
        /// الصف القديم. إن فشلت الإضافة (تكرار: الرمز مستخدم لمنتج آخر أو
        /// موجود بهذا المنتج) نعرض الخطأ ونتوقف — الصف القديم يبقى كما هو
        /// بلا أي أثر. الرمز الجديد على نفس الوحدة يفشل إن طابق القديم نفسه
        /// (فريد مركّب على المنتج) — لهذا الرمز غير المتغير = بلا عمل (no-op).
        /// قاعدة العمل: وحدة باركود قائم لا تتغير — قائمة الوحدة معطّلة
        /// في نافذة الإدخال (BarcodeInputForm بوضع الاستبدال).</summary>
        private void EditSelected()
        {
            var row = SelectedBarcode();
            if (row == null)
            {
                UiHelpers.ShowError(this, AppLang.T("Products.Barcodes.PickRow"));
                return;
            }
            // صف معطَّل لا يُعدَّل: تعديله يضيف صفًا نشطًا جديدًا فيعيد الكود
            // للحياة صامتًا — فعِّله أولًا (زر تفعيل) أو احذفه
            if (!row.IsActive)
            {
                UiHelpers.ShowError(this, AppLang.T("Products.Barcodes.RowInactive"));
                return;
            }
            // الترقية 26: الرمز المولَّد لا يُعدَّل (قيمة الشهر/التسلسل ثابتة بعد
            // الإنشاء) — «التعديل» هنا = استبدال (إضافة صف جديد + تعطيل القديم)
            // فيبدو الرمز قد تغيّر رغم أنه مولَّد لا يُلمَس؛ التفعيل/التعطيل
            // يبقى متاحًا بقواعده نفسها
            if (row.IsGenerated)
            {
                UiHelpers.ShowError(this, AppLang.T("Products.Barcodes.GeneratedImmutable"));
                return;
            }
            _ = ReplaceAsync(row);
        }

        private async Task ReplaceAsync(DtoProductBarcode oldRow)
        {
            using var dlg = new BarcodeInputForm(_productId, oldRow.ProductUnitId, oldRow.Barcode);
            if (dlg.ShowDialog(this) != DialogResult.OK)
                return;

            // الرمز نفسه بعد التطبيع = لا تغيير حقيقي — أغلق بلا استدعاء خدمة
            if (dlg.BarcodeValue == oldRow.Barcode)
                return;

            if (!EnsureActor()) return;

            try
            {
                using var scope = Program.Services.CreateScope();
                var productService = scope.ServiceProvider.GetRequiredService<clsProductService>();

                // 1) الإضافة أولًا: فشلها (تكرار) يوقف العملية والصف القديم سليم
                var added = await productService.AddProductBarcodeAsync(
                    _productId, dlg.SelectedUnitId, dlg.BarcodeValue,
                    SessionState.CurrentUser!.UserId);
                if (!added.IsSuccess)
                {
                    UiHelpers.ShowError(this, string.IsNullOrWhiteSpace(added.Message) ? AppLang.T("Common.Msg.SaveFailed") : added.Message);
                    return;
                }

                // 2) نجاح الإضافة = عطِّل القديم — إن فشل التعطيل (نادر:
                //    اتصال) نُظهر الخطأ ويبقى الرمزان ظاهرين؛ المستخدم يعطِّل يدويًا.
                var deact = await productService.DeactivateProductBarcodeAsync(
                    oldRow.ProductBarcodeId, SessionState.CurrentUser!.UserId);
                if (!deact.IsSuccess)
                {
                    UiHelpers.ShowError(this, string.IsNullOrWhiteSpace(deact.Message) ? AppLang.T("Common.Msg.OperationFailed") : deact.Message);
                    await ReloadAsync();
                    return;
                }

                UiHelpers.ShowResult(this, deact, AppLang.T("Products.Barcodes.Saved"));
                await ReloadAsync();
            }
            catch
            {
                UiHelpers.ShowError(this, AppLang.T("Common.Msg.DbConnectionFailed"));
            }
        }

        /// <summary>تعطيل/تنشيط — قابل للعكس فلا تأكيد مطلوب. تعطيل آخر صف
        /// نشط مسموح (منتج بلا باركودات حالة صالحة per M1). الخدمة idempotent.</summary>
        private async Task ToggleActiveAsync()
        {
            var row = SelectedBarcode();
            if (row == null)
            {
                UiHelpers.ShowError(this, AppLang.T("Products.Barcodes.PickRow"));
                return;
            }

            if (!EnsureActor()) return;

            try
            {
                using var scope = Program.Services.CreateScope();
                var productService = scope.ServiceProvider.GetRequiredService<clsProductService>();
                var res = await productService.SetProductBarcodeActiveAsync(
                    row.ProductBarcodeId, !row.IsActive, SessionState.CurrentUser!.UserId);
                if (res.IsSuccess)
                    UiHelpers.ShowResult(this, res, AppLang.T(row.IsActive ? "Products.Barcodes.Deactivated" : "Products.Barcodes.Activated"));
                else
                    UiHelpers.ShowError(this, string.IsNullOrWhiteSpace(res.Message) ? AppLang.T("Common.Msg.OperationFailed") : res.Message);
                await ReloadAsync();
            }
            catch
            {
                UiHelpers.ShowError(this, AppLang.T("Common.Msg.DbConnectionFailed"));
            }
        }

        /// <summary>حذف نهائي — للصفوف المعطَّلة حصرًا (الخدمة تفرض القاعدة)
        /// مع تأكيد مخيف (dangerStyle) لأنه غير قابل للعكس.</summary>
        private async Task DeleteSelectedAsync()
        {
            var row = SelectedBarcode();
            if (row == null)
            {
                UiHelpers.ShowError(this, AppLang.T("Products.Barcodes.PickRow"));
                return;
            }

            if (!ConfirmationDialog.Show(this, AppLang.T("Common.Button.Delete"),
                    AppLang.T("Products.Barcodes.DeleteConfirm", row.Barcode), dangerStyle: true))
                return;

            if (!EnsureActor()) return;

            try
            {
                using var scope = Program.Services.CreateScope();
                var productService = scope.ServiceProvider.GetRequiredService<clsProductService>();
                var res = await productService.DeleteProductBarcodeAsync(
                    row.ProductBarcodeId, SessionState.CurrentUser!.UserId);
                if (res.IsSuccess)
                    UiHelpers.ShowResult(this, res, AppLang.T("Products.Barcodes.Deleted"));
                else
                    UiHelpers.ShowError(this, string.IsNullOrWhiteSpace(res.Message) ? AppLang.T("Common.Msg.OperationFailed") : res.Message);
                await ReloadAsync();
            }
            catch
            {
                UiHelpers.ShowError(this, AppLang.T("Common.Msg.DbConnectionFailed"));
            }
        }
    }
}
