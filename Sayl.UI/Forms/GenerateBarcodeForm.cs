using Common.DTOs;
using Microsoft.Extensions.DependencyInjection;
using Sayl.Core.Services;
using Sayl.UI.Infrastructure;

namespace Sayl.UI.Forms
{
    /// <summary>نافذة توليد باركود داخلي (M4) — نموذج صغير ثابت المقاس:
    /// وحدة المنتج (الأساس محدَّدًا افتراضيًا) + عدد النسخ + خيار طباعة الملصق
    /// بعد التوليد. التحقق هنا ديٌّ وسبق، والحكم النهائي (صلاحية/انتماء
    /// الوحدة/فريد الرمز بإعادة المحاولة) بيد الخدمة — لا تلتقط ماسحًا هنا
    /// فالرمز يولَّد لا يُدخل.</summary>
    public class GenerateBarcodeForm : DialogForm
    {
        private readonly int _productId;
        private readonly ComboBox _cmbUnit = null!;
        private readonly NumericUpDown _numCopies = null!;
        private readonly CheckBox _chkPrintAfter = null!;
        private Button _btnOk = null!;

        /// <summary>معرف الوحدة المختارة (الأساس افتراضيًا).</summary>
        public int SelectedUnitId { get; private set; }

        /// <summary>عدد نسخ الملصق المطلوب (1..100).</summary>
        public int Copies { get; private set; }

        /// <summary>هل تُطبع الملصقة بعد نجاح التوليد؟ (افتراضيًا نعم).</summary>
        public bool PrintAfter { get; private set; }

        public GenerateBarcodeForm(int productId)
        {
            _productId = productId;
            Text = AppLang.T("Products.Barcodes.Generate");
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(420, 300);
            // DialogForm أساسها بلا حدود وقابل لتغيير الحجم — ثبّتها هنا (نمط BarcodeInputForm):
            MinimumSize = new Size(420, 300);
            MaximizeBox = false;
            MinimizeBox = false;
            RightToLeft = RightToLeft.Yes;
            Font = AppTheme.FontBody;
            BackColor = AppTheme.CardBg;
            ShowInTaskbar = false;

            int x = 30, w = 360;

            // ── الوحدة: قائمة وحدات المنتج النشطة (الأساس أولًا — ترتيب الخدمة)،
            // بنفس هندسة MakeField في BarcodeInputForm: التسمية (30,20) والمربع (30,42) ──
            var lblUnit = new Label { Text = AppLang.T("Products.Barcodes.UnitLabel"), Bounds = new Rectangle(x, 20, w, 22), TextAlign = ContentAlignment.MiddleRight, ForeColor = AppTheme.TextMuted };
            _cmbUnit = new ComboBox
            {
                Bounds = new Rectangle(x, 42, w, 36),
                DropDownStyle = ComboBoxStyle.DropDownList,
                FlatStyle = FlatStyle.Flat
            };

            // ── عدد النسخ: 1..100 والافتراضي 1 — الرقم عند بداية القراءة RTL (يمين الصف) ──
            var lblCopies = new Label { Text = AppLang.T("Products.Barcodes.CopiesLabel"), Bounds = new Rectangle(x, 86, w, 22), TextAlign = ContentAlignment.MiddleRight, ForeColor = AppTheme.TextMuted };
            _numCopies = new NumericUpDown
            {
                Bounds = new Rectangle(260, 108, 130, 36),
                Minimum = 1,
                Maximum = 100,
                Value = 1,
                TextAlign = HorizontalAlignment.Center
            };

            // ── طباعة الملصق بعد التوليد — محدَّدة افتراضيًا (طلب المالك: ملصقة فورًا) ──
            _chkPrintAfter = new CheckBox
            {
                Text = AppLang.T("Products.Barcodes.PrintAfter"),
                Bounds = new Rectangle(x, 152, w, 24),
                Checked = true,
                TextAlign = ContentAlignment.MiddleRight,
                ForeColor = AppTheme.TextPrimary
            };

            // ── تلميح GS1: التمييز عن باركودات المصنع (نمط تلميح ProductEditForm:
            // TextMuted بحجم 8.5F) — الجملة تلتفّ لسطرين عربيين عند 360px فالارتفاع
            // 40 لا 34 كي لا تُقصّ أعقاد الحروف في السطر الثاني ──
            var lblHint = new Label
            {
                Text = AppLang.T("Products.Barcodes.GenerateHint"),
                Bounds = new Rectangle(x, 182, w, 40),
                TextAlign = ContentAlignment.MiddleRight,
                ForeColor = AppTheme.TextMuted,
                Font = new Font("Segoe UI", 8.5F)
            };

            // ── الأزرار: حفظ (يمين — أول Add في التدفق RTL) أعرض، إلغاء أضيق ──
            var buttonsFlow = new FlowLayoutPanel
            {
                Bounds = new Rectangle(x, 228, w, 48),
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                Margin = new Padding(0)
            };

            _btnOk = AppTheme.MakeButton(AppLang.T("Common.Button.Save"), AppTheme.Primary, hoverColor: AppTheme.PrimaryDark);
            _btnOk.Size = new Size(190, 44);
            // هامش صفر: 190+160 = 350 ≤ 360 (العرض المتاح) — تدقيق صف أزرار BarcodeInputForm نفسه
            _btnOk.Margin = new Padding(0);
            _btnOk.Click += (_, _) => Confirm();

            var btnCancel = AppTheme.MakeButton(AppLang.T("Common.Button.Cancel"), AppTheme.Bg, foreColor: AppTheme.TextPrimary, hoverColor: AppTheme.BorderColor);
            btnCancel.Size = new Size(160, 44);
            btnCancel.Margin = new Padding(0);
            btnCancel.DialogResult = DialogResult.Cancel;

            buttonsFlow.Controls.Add(_btnOk);
            buttonsFlow.Controls.Add(btnCancel);

            Controls.AddRange(new Control[]
            {
                lblUnit, _cmbUnit, lblCopies, _numCopies, _chkPrintAfter, lblHint,
                buttonsFlow
            });
            AcceptButton = _btnOk;
            CancelButton = btnCancel;

            Load += async (_, _) => await LoadUnitsAsync(productId);
        }

        private async Task LoadUnitsAsync(int productId)
        {
            try
            {
                // GetProductUnitsAsync يعيد القائمة مباشرة (لا Result) —
                // نشطة حصرًا والأساس أولًا (ترتيب الخدمة) فالتحديد 0 = الأساس.
                List<DtoProductUnit> units;
                using (var scope = Program.Services.CreateScope())
                {
                    var productService = scope.ServiceProvider.GetRequiredService<clsProductService>();
                    units = await productService.GetProductUnitsAsync(productId);
                }

                // لا وحدات (لا يُفترض — لكل منتج صف أساس) = بقاء النافذة مفتوحة
                // مع رسالة وتعطيل الحفظ (فشل مغلق — لا توليد بلا وحدة صامتة)
                if (units.Count == 0)
                {
                    _btnOk.Enabled = false;
                    _cmbUnit.Enabled = false;
                    UiHelpers.ShowError(this, AppLang.T("Common.Msg.LoadFailed"));
                    return;
                }

                foreach (var u in units)
                {
                    // الاسم كما تعرضه شبكة الوحدات في BarcodeInputForm — الاسم وحده
                    _cmbUnit.Items.Add(new UnitItem(u.ProductUnitId, u.Name, u.IsBase));
                }
                _cmbUnit.SelectedIndex = 0; // الأساس أولًا — الافتراضي الطبيعي
            }
            catch
            {
                UiHelpers.ShowError(this, AppLang.T("Common.Msg.DbConnectionFailed"));
            }
        }

        /// <summary>التحقق قبل الإغلاق — ديٌّ وسبق، والحكم النهائي بيد الخدمة.
        /// بلا وحدة محددة (فشل تحميل) لا إغلاق بنجاح أبدًا.</summary>
        private void Confirm()
        {
            if (_cmbUnit.SelectedItem is not UnitItem unit)
            {
                UiHelpers.ShowError(this, AppLang.T("Products.Barcodes.UnitRequired"));
                _cmbUnit.Focus();
                return;
            }

            SelectedUnitId = unit.ProductUnitId;
            Copies = (int)_numCopies.Value;
            PrintAfter = _chkPrintAfter.Checked;
            DialogResult = DialogResult.OK;
        }

        /// <summary>عنصر قائمة الوحدات — يعرض الاسم فقط (كما BarcodeInputForm)،
        /// والمعرف يحفظ الاختيار للخدمة.</summary>
        private sealed record UnitItem(int ProductUnitId, string Name, bool IsBase)
        {
            public override string ToString() => Name;
        }
    }
}
