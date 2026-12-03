using System.Text;
using Common.DTOs;
using Microsoft.Extensions.DependencyInjection;
using Sayl.Core.Services;
using Sayl.UI.Infrastructure;

namespace Sayl.UI.Forms
{
    /// <summary>نافذة إدخال/تحرير باركود منتج (المرحلة M2) — نموذج صغير ثابت
    /// المقاس: حقل الباركود (التقاط الماسح) + قائمة وحدات المنتج. في وضع
    /// «تعديل/استبدال» قائمة الوحدة معطّلة (قاعدة عمل: لا تتغير وحدة باركود
    /// قائم) — والتحقق هنا ديٌّ وسبق، والحكم النهائي لتكرار الرمز بيد الخدمة
    /// (الفهرس الفريد في القاعدة) فلا تفحص النافذة التكرار مسبقًا أبدًا.</summary>
    public class BarcodeInputForm : DialogForm
    {
        // ═══════════════════════════════════════════════════════════════
        // 📖 التقاط المسح — نسخة حرفية من نمط ProductEditForm (سطور 54-134):
        //  1) القارئ "لوحة مفاتيح" — كل حرف يصل يُحفظ فورًا في _scanBuf
        //     ولا يصل لأي حقل (لا تسريب أصلًا).
        //  2) عند مرور 500ms دون حرف جديد = القارئ انتهى من إرسال الكود.
        //  3) عندها فقط يُملأ حقل الباركود بالقيمة كاملة — بلا Enter.
        //     الكتابة اليدوية البطيئة تُعرض في حقلها كالمعتاد.
        // ملاحظة RTL: نص الالتقاط يبقى كما هو (رموز الباركود لاتينية دائمًا).
        // ═══════════════════════════════════════════════════════════════
        private const int ManualConfirmMs = 80;  // مهلة التفريق: حرف واحد بطيء = كتابة يدوية
        private const int ReaderDoneMs = 500;    // فجوة تأكيد انتهاء القارئ

        private readonly StringBuilder _scanBuf = new();
        private Control? _heldControl;
        private readonly System.Windows.Forms.Timer _burstTimer = new() { Interval = ManualConfirmMs };
        private readonly System.Windows.Forms.Timer _doneTimer = new() { Interval = ReaderDoneMs };

        private readonly TextBox _txtBarcode = null!;
        private readonly ComboBox _cmbUnit = null!;
        private readonly Label _lblUnitLocked = null!;
        private Button _btnOk = null!;

        /// <summary>الوضع الحقيقي للنافذة: true = تعديل/استبدال باركود قائم
        /// (الوحدة مثبَّتة) — false = إضافة باركود جديد.</summary>
        public bool IsEditMode { get; }

        /// <summary>FIX (fail-closed): هل وحدة الباركود الثابتة موجودة في قائمة
        /// الوحدات النشطة؟ false في وضع التعديل إذا عُطِّلت الوحدة بعد إنشاء
        /// الباركود — عندها تُعطَّل نافذة الإدخال (زر الحفظ معطّل وConfirm
        /// يرفض) فلا يمكن إسناد الباركود صامتًا لوحدة أخرى (قاعدة: لا تغيير
        /// وحدة صامت). الافتراضي true — يظهر false فقط من مسار تحميل الوحدات.</summary>
        public bool UnitAvailable { get; private set; } = true;

        /// <summary>الرمز المُدخل بعد التحقق (مطبَّع بلا أطراف).</summary>
        public string BarcodeValue { get; private set; } = "";

        /// <summary>معرف الوحدة المختارة (المثبَّتة في وضع التعديل).</summary>
        public int SelectedUnitId { get; private set; }

        /// <summary>unitId/initialCode ليست فارغة = وضع تعديل/استبدال: القائمة
        /// تُثبَّت على الوحدة الممرَّرة وتُعطَّل. قائمة الوحدات تُحمَّل من الخدمة
        /// (أساس أولًا) — فشل التحميل يُغلق النافذة برسالة فلا تُفتح نافذة معطلة.</summary>
        public BarcodeInputForm(int productId, int unitId, string? initialCode)
        {
            IsEditMode = unitId > 0;

            // FIX: في وضع التعديل العنوان «الباركودات» (مفتاح Title) لا «إضافة باركود»
            Text = AppLang.T(IsEditMode ? "Products.Barcodes.Title" : "Products.Barcodes.Add");
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(420, 300);
            // DialogForm أساسها بلا حدود وقابل لتغيير الحجم — ثبّتها هنا:
            // MinimumSize == ClientSize (والحد الأقصى للنافذة يمنع التمدد
            // لأن DialogForm يثبّت الحد الأدنى فقط) + MaximizeBox=false
            // فيبقى الشكل مضغوطًا كنافذة حوار ثابتة.
            MinimumSize = new Size(420, 300);
            MaximizeBox = false;
            MinimizeBox = false;
            RightToLeft = RightToLeft.Yes;
            Font = AppTheme.FontBody;
            BackColor = AppTheme.CardBg;
            ShowInTaskbar = false;
            KeyPreview = true;

            int x = 30, w = 360;

            // ── حقل الباركود بهندسة MakeField القياسية: التسمية (30,20) والمربع
            // تحتها بـ y+22 (42..78)، وتلميح الماسح تحت المربع (يشرح مصدري الإدخال) ──
            var lblBarcode = new Label { Text = AppLang.T("Products.Barcodes.BarcodeLabel"), Bounds = new Rectangle(x, 20, w, 22), TextAlign = ContentAlignment.MiddleRight, ForeColor = AppTheme.TextMuted };
            _txtBarcode = new TextBox { Bounds = new Rectangle(x, 42, w, 36), Font = AppTheme.FontBody, MaxLength = 50 };
            if (!string.IsNullOrEmpty(initialCode))
                _txtBarcode.Text = initialCode;
            var lblScanHint = new Label { Text = AppLang.T("Products.Barcodes.ScanHint"), Bounds = new Rectangle(x, 82, w, 18), TextAlign = ContentAlignment.MiddleRight, ForeColor = AppTheme.TextMuted, Font = new Font("Segoe UI", 8.5F) };

            // ── الوحدة: قائمة وحدات المنتج (الأساس أولًا — ترتيب الخدمة)؛
            // بنفس هندسة MakeField: التسمية (30,120) والمربع (30,142) ──
            var lblUnit = new Label { Text = AppLang.T("Products.Barcodes.UnitLabel"), Bounds = new Rectangle(x, 120, w, 22), TextAlign = ContentAlignment.MiddleRight, ForeColor = AppTheme.TextMuted };
            _cmbUnit = new ComboBox
            {
                Bounds = new Rectangle(x, 142, w, 36),
                DropDownStyle = ComboBoxStyle.DropDownList,
                FlatStyle = FlatStyle.Flat
            };

            _lblUnitLocked = new Label
            {
                Text = AppLang.T("Products.Barcodes.UnitLocked"),
                Bounds = new Rectangle(x, 182, w, 18),
                TextAlign = ContentAlignment.MiddleRight,
                ForeColor = AppTheme.TextMuted,
                Font = new Font("Segoe UI", 8.5F),
                Visible = IsEditMode
            };

            // ── الأزرار: حفظ (يمين — أول Add في التدفق RTL) أعرض، إلغاء أضيق ──
            var buttonsFlow = new FlowLayoutPanel
            {
                Bounds = new Rectangle(x, 228, w, 48),
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                Margin = new Padding(0)
            };

            // زر الحفظ حقلاً (لا محليًا) — مسار تحميل الوحدات قد يعطّله
            // (FIX: وحدة الباركود غير نشطة في وضع التعديل).
            _btnOk = AppTheme.MakeButton(AppLang.T("Common.Button.Save"), AppTheme.Primary, hoverColor: AppTheme.PrimaryDark);
            _btnOk.Size = new Size(190, 44);
            // هامش صفر: 190+160 = 350 ≤ 360 (العرض المتاح) — مع الهوامش الافتراضية
            // لكان الصف 362 > 360 فيُقص «إلغاء» حرفيًا 2px (تدقيق التخطيط).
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
                lblBarcode, lblScanHint, _txtBarcode, lblUnit, _cmbUnit, _lblUnitLocked,
                buttonsFlow
            });
            AcceptButton = _btnOk;
            CancelButton = btnCancel;

            _burstTimer.Tick += (_, _) => ReplayManual();
            _doneTimer.Tick += (_, _) => CommitScan();

            Load += async (_, _) => await LoadUnitsAsync(productId, unitId);
        }

        private async Task LoadUnitsAsync(int productId, int fixedUnitId)
        {
            try
            {
                // GetProductUnitsAsync يعيد القائمة مباشرة (لا Result) —
                // نشطة حصرًا والأساس أولًا (ترتيب الخدمة).
                List<DtoProductUnit> units;
                using (var scope = Program.Services.CreateScope())
                {
                    var productService = scope.ServiceProvider.GetRequiredService<clsProductService>();
                    units = await productService.GetProductUnitsAsync(productId);
                }

                if (units.Count == 0)
                {
                    UiHelpers.ShowError(this, AppLang.T("Common.Msg.LoadFailed"));
                    Close();
                    return;
                }

                foreach (var u in units)
                {
                    // الاسم كما تعرضه شبكة الوحدات في ProductEditForm (colUName)
                    // — الاسم وحده، ووحدة الأساس بلا أي لاحقة إضافية.
                    _cmbUnit.Items.Add(new UnitItem(u.ProductUnitId, u.Name, u.IsBase));
                }

                if (IsEditMode)
                {
                    // ═══ FIX (fail-closed) — وحدة الباركود غير موجودة في القائمة النشطة ═══
                    // GetProductUnitsAsync تعيد النشطة حصرًا؛ إن عُطِّلت وحدة الباركود
                    // الثابتة بعد إنشائه فالفهرس −1. القديم: SelectedIndex = 0 = إسناد
                    // صامت للوحدة الأساس — مخالفة قاعدة «لا تغيير وحدة صامت». الجديد:
                    // إغلاق المسار: رسالة توضح البديل (تعطيل/حذف) + UnitAvailable=false
                    // + تعطيل زر الحفظ (وConfirm يرفض أيضًا) — الإلغاء (Esc/إغلاق)
                    // يعمل والنافذة تبقى مفتوحة ليقرأ المستخدم الرسالة. لا تغيير
                    // لمسار الإضافة: قائمة النشطة أساس-أولًا صحيحة هناك.
                    int idx = IndexOfUnit(fixedUnitId);
                    if (idx < 0)
                    {
                        UnitAvailable = false;
                        _btnOk.Enabled = false;
                        _cmbUnit.Enabled = false;
                        UiHelpers.ShowError(this, AppLang.T("Products.Barcodes.UnitInactive"));
                        return;
                    }

                    // وضع الاستبدال: الوحدة مثبتة ومعطلة — بديلها تعطيل + إضافة جديدة.
                    _cmbUnit.SelectedIndex = idx;
                    _cmbUnit.Enabled = false;
                }
                else
                {
                    _cmbUnit.SelectedIndex = 0; // الأساس أولًا — الافتراضي الطبيعي
                }
            }
            catch
            {
                UiHelpers.ShowError(this, AppLang.T("Common.Msg.DbConnectionFailed"));
                Close();
            }
        }

        private int IndexOfUnit(int productUnitId)
        {
            for (int i = 0; i < _cmbUnit.Items.Count; i++)
                if (_cmbUnit.Items[i] is UnitItem item && item.ProductUnitId == productUnitId)
                    return i;
            return -1;
        }

        // ═══ التحقق قبل الإغلاق — نمط UnitInputForm.Confirm: ديٌّ وسبق،
        // والحكم النهائي (تكرار الرمز، حد الطول الفعلي، انتماء الوحدة) بيد الخدمة ═══
        private void Confirm()
        {
            // FIX (fail-closed): وحدة غير نشطة = نافذة معطلة كليًا — الحفظ
            // (زرًا أو Enter عبر AcceptButton) لا يفتح ثغرة الإسناد الصامت أبدًا.
            if (!UnitAvailable)
                return;

            if (string.IsNullOrWhiteSpace(_txtBarcode.Text))
            {
                // لا مفتاح «مطلوب» في كتالوج M2 — التلميح هنا رسالة إرشادية تصلح:
                // «امسح بالقارئ أو اكتب يدويًا» توضح المطلوب عند حقل فارغ.
                UiHelpers.ShowError(this, AppLang.T("Products.Barcodes.ScanHint"));
                _txtBarcode.Focus();
                return;
            }

            if (_cmbUnit.SelectedItem is not UnitItem unit)
            {
                UiHelpers.ShowError(this, AppLang.T("Products.Barcodes.UnitLabel"));
                _cmbUnit.Focus();
                return;
            }

            BarcodeValue = _txtBarcode.Text.Trim();
            SelectedUnitId = unit.ProductUnitId;
            DialogResult = DialogResult.OK;
        }

        // ═══ التقاط المسح — مطابق لـ ProductEditForm ═══
        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            if (char.IsControl(e.KeyChar)) return;

            _scanBuf.Append(e.KeyChar);          // يُخزَّن كاملًا قبل أي شيء
            e.Handled = true;                    // لا يصل لأي حقل — لا تسريب
            if (_scanBuf.Length == 1)
            {
                _heldControl = ActiveControl;
                _burstTimer.Stop();
                _burstTimer.Start();
            }
            else
            {
                _burstTimer.Stop();              // نبضة قارئ مؤكدة — تابع الجمع
                _doneTimer.Stop();
                _doneTimer.Start();
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            // Enter الماسح الإضافي لا يضغط «حفظ» أثناء تجميع الكود
            if (keyData == Keys.Enter && _scanBuf.Length > 0)
                return true;
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void ReplayManual()
        {
            _burstTimer.Stop();
            if (_scanBuf.Length >= 2) return;    // نبضة قارئ — يديرها CommitScan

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
            if (_scanBuf.Length >= 2)            // اكتمل الكود: القارئ انتهى
            {
                _txtBarcode.Text = _scanBuf.ToString();
                _txtBarcode.Focus();
            }
            _scanBuf.Clear();
            _heldControl = null;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _burstTimer.Dispose();
                _doneTimer.Dispose();
            }
            base.Dispose(disposing);
        }

        /// <summary>عنصر قائمة الوحدات — يعرض الاسم فقط (كما شبكة الوحدات)،
        /// والمعرف يحفظ الاختيار للخدمة.</summary>
        private sealed record UnitItem(int ProductUnitId, string Name, bool IsBase)
        {
            public override string ToString() => Name;
        }
    }
}
