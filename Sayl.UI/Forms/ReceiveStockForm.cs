using Common.DTOs.RequestModels;
using Common.Results;
using Microsoft.Extensions.DependencyInjection;
using Sayl.Core.Services;
using Sayl.UI.Infrastructure;

namespace Sayl.UI.Forms
{
    /// <summary>استلام مخزون جديد: منتج + رقم دفعة + كمية + تاريخ انتهاء (اختياري).</summary>
    public class ReceiveStockForm : DialogForm
    {
        private TextBox _txtSearch = null!;
        private ListBox _lstProducts = null!;
        private TextBox _txtBatch = null!;
        private TextBox _txtQty = null!;
        private ComboBox _cmbUnit = null!;
        private List<Common.DTOs.DtoProductUnit> _units = new();
        private DateTimePicker _dtpExpiry = null!;
        private CheckBox _chkHasExpiry = null!;

        private List<Common.DTOs.DtoProduct> _products = new();

        public ReceiveStockForm()
        {
            BuildUi();
            Load += async (_, _) => await LoadProductsAsync("");
        }

        // ═══════════════════════════════════════════════════════════════
        // 📖 دليل البناء بالكود (لغير الملم بواجهات WinForms):
        // أسلوب «الإحداثيات اليدوية» — راجع EmployeeEditForm لشرح الأساسيات
        // (Bounds = يسار، أعلى، عرض، ارتفاع — وكيف تعدّل بأمان).
        //
        // البنية عمودية بسيطة: بحث → قائمة منتجات → (دفعة | كمية) →
        // انتهاء شرطي → (استلام | إغلاق).
        // «صف مزدوج» في الوسط: دفعة يمين (30..270) وكمية يسار (290..530)
        // — انظر التعليق عند الحقلين.
        // ═══════════════════════════════════════════════════════════════
        private void BuildUi()
        {
            Text = AppLang.T("ReceiveStock.Form.Title");
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(560, 670);
            BackColor = AppTheme.CardBg;
            RightToLeft = RightToLeft.Yes;
            Font = AppTheme.FontBody;
            ShowInTaskbar = false;

            var lblTitle = new Label
            {
                Text = AppLang.T("ReceiveStock.Title"),
                Bounds = new Rectangle(0, 18, 560, 32),
                TextAlign = ContentAlignment.MiddleCenter,
                Font = AppTheme.FontHeading,
                ForeColor = AppTheme.TextPrimary
            };

            // ── البحث: مربع يمين + زر يسار (كل عنصر بإحداثياته) ──
            // PlaceholderText: النص الرمادي الإرشادي داخل المربع الفارغ.
            _txtSearch = new TextBox
            {
                Bounds = new Rectangle(30, 58, 380, 40),
                Font = AppTheme.FontBody
            };
            _txtSearch.PlaceholderText = AppLang.T("ReceiveStock.Search.Placeholder");

            var btnSearch = AppTheme.MakeButton(AppLang.T("Common.Button.Search"), AppTheme.Primary, hoverColor: AppTheme.PrimaryDark);
            btnSearch.Bounds = new Rectangle(420, 58, 110, 40);
            btnSearch.Click += async (_, _) => await ProductSearchCommitAsync();

            var lblProducts = new Label
            {
                Text = AppLang.T("ReceiveStock.Label.Product"),
                Bounds = new Rectangle(30, 106, 500, 22),
                TextAlign = ContentAlignment.MiddleRight,
                ForeColor = AppTheme.TextMuted
            };

            // ── قائمة المنتجات: ListBox بلا Dock — Bounds ثابتة 500×170 ──
            // IntegralHeight=false: لا يقفز الارتفاع ليلائم صفوف كاملة.
            // نقر مزدوج على منتج = قفزة ذكية لمربع الكمية (توفير نقرة).
            _lstProducts = new ListBox
            {
                Bounds = new Rectangle(30, 130, 500, 170),
                Font = new Font("Segoe UI", 11F),
                BorderStyle = BorderStyle.FixedSingle,
                IntegralHeight = false
            };
            _lstProducts.DoubleClick += (_, _) => { if (_lstProducts.SelectedIndex >= 0) _txtQty.Focus(); };
            // M3: التحديد البرمجي من مسح الباركود يُدار بمساره الخاص (كبت
            // إعادة التحميل هنا) كي لا تسابق حدث الوحدات اختيار وحدة الرمز
            _lstProducts.SelectedIndexChanged += async (_, _) =>
            {
                if (_suppressUnitReload) return;
                await LoadUnitsForSelectedAsync();
            };

            // ── صف مزدوج: الدفعة يمينًا والكمية يسارًا ──
            // نفس أسلوب EmployeeEditForm: تسميتان فوق مربعين في صف واحد —
            // يمين: Left=30 عرض 240 / يسار: Left=290 عرض 240 (فاصل 20).
            // علامة * = إلزامي — يتكرر التحقق منهما في ReceiveAsync.
            var lblBatch = new Label
            {
                Text = AppLang.T("ReceiveStock.Label.Batch"),
                Bounds = new Rectangle(30, 312, 240, 22),
                TextAlign = ContentAlignment.MiddleRight,
                ForeColor = AppTheme.TextMuted
            };

            _txtBatch = new TextBox
            {
                Bounds = new Rectangle(30, 336, 240, 40),
                Font = AppTheme.FontBody
            };

            var lblQty = new Label
            {
                Text = AppLang.T("Common.Label.Qty") + " *",
                Bounds = new Rectangle(290, 312, 240, 22),
                TextAlign = ContentAlignment.MiddleRight,
                ForeColor = AppTheme.TextMuted
            };

            _txtQty = new TextBox
            {
                Bounds = new Rectangle(290, 336, 240, 40),
                Font = AppTheme.FontBody,
                TextAlign = HorizontalAlignment.Center // الرقم وسط — أسرع قراءة
            };

            // ── المرحلة 5: وحدة الإدخال — أساس أولًا ثم البديلة بالمعامل.
            // الكمية تُكتب بوحدة الإدخال (3 أكياس) والخدمة تحوّل للأساس (15 كجم).
            _cmbUnit = new ComboBox
            {
                Bounds = new Rectangle(290, 386, 240, 40),
                Font = AppTheme.FontBody,
                DropDownStyle = ComboBoxStyle.DropDownList
            };
            _cmbUnit.SelectedIndexChanged += (_, _) => { };

            // ── الانتهاء الشرطي: المفتاح يفعّل منتقي التاريخ ──
            // نمط «إدخال يُفتح بمفتاح»: _dtpExpiry معطّل (Enabled=false)
            // حتى يعلّم المستخدم المفتاح — CheckedChanged يقلب Enabled.
            // لا نحذف/نخفي العنصر — تعطيله يبصر المستخدم بوجوده.
            _chkHasExpiry = new CheckBox
            {
                Text = AppLang.T("ReceiveStock.Label.HasExpiry"),
                Bounds = new Rectangle(290, 436, 240, 26),
                TextAlign = ContentAlignment.MiddleRight,
                ForeColor = AppTheme.TextMuted
            };

            _dtpExpiry = new DateTimePicker
            {
                Bounds = new Rectangle(30, 434, 240, 40),
                Format = DateTimePickerFormat.Short,
                Enabled = false
            };
            _chkHasExpiry.CheckedChanged += (_, _) => _dtpExpiry.Enabled = _chkHasExpiry.Checked;

            // ── صف الأزرار: استلام (يمين) + إغلاق (يسار) ──
            // Height=52: أكبر من حد اللمس 48 — زر العمل الأساسي يبرز.
            var btnReceive = AppTheme.MakeButton(AppLang.T("ReceiveStock.Button.Receive"), AppTheme.Success, hoverColor: Color.FromArgb(21, 128, 61));
            btnReceive.Bounds = new Rectangle(30, 500, 240, 52);
            btnReceive.Click += async (_, _) => await ReceiveAsync();

            var btnClose = AppTheme.MakeButton(AppLang.T("Common.Button.Close"), AppTheme.Bg,
                foreColor: AppTheme.TextPrimary, hoverColor: AppTheme.BorderColor);
            btnClose.Bounds = new Rectangle(290, 500, 240, 52);
            btnClose.DialogResult = DialogResult.Cancel; // Esc = إغلاق

            Controls.AddRange(new Control[]
            {
                lblTitle, _txtSearch, btnSearch, lblProducts, _lstProducts,
                lblBatch, _txtBatch, lblQty, _txtQty, _cmbUnit, _chkHasExpiry, _dtpExpiry,
                btnReceive, btnClose
            });

            CancelButton = btnClose;
            // AcceptButton=البحث (لا الاستلام!): Enter داخل مربع البحث ينفذ
            // البحث — الاستلام عبر النقر فقط منعًا لضغطة Enter عرضة.
            CancelButton = btnClose;
            AcceptButton = btnSearch;
        }

        // ───────────────── أدوات الماسح الضوئي (نسخة خاصة بهذا النموذج) ─────────────────
        private bool _suppressUnitReload;

        /// <summary>يعطل مؤقتًا معالج SelectedIndexChanged كي لا يسابق
        /// المسح تحديد وحدة الرمز — النمط: علم على مستوى النموذج يُنظف
        /// في نفس الدالة (لا أحداث معلقة بعد عودتها).</summary>
        private void WithSuppressedUnitReload(Action action)
        {
            _suppressUnitReload = true;
            try { action(); }
            finally { _suppressUnitReload = false; }
        }

        // M3: نسخ مطابقة لدلالات نسختي PosForm الخاصة — كل نموذج يملك
        // نسخته الصغيرة على نمط البيت، لا صف مساعد مشترك جديد.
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
        /// النص العربي المفصول بمسافات لا يدخل النمط أبدًا فلا تُبتلع
        /// كتابة الموظف.</summary>
        private static bool LooksLikeScannerToken(string text) =>
            text.Length >= 4 && text.Length <= 30 && !text.Contains(' ')
            && text.All(c => char.IsAsciiDigit(c) || char.IsAsciiLetter(c) || c == '-' || c == '.');

        /// <summary>M3: الالتزام من مربع البحث (Enter عبر زر البحث
        /// AcceptButton أو نقره) — رمز يشبه المسح يُحلّ أولًا عبر المسار
        /// الوحيد ResolveBarcodeAsync؛ الصالح يحدد المنتج ووحدة الرمز ويقف
        /// على الكمية، وغير الصالح (مجهول/معطَّل/منتج غير مخزّن) يسقط
        /// للبحث القديم كما هو — لا لافتة هنا؛ السقوط للبحث هو السلوك
        /// المعمول به في هذا النموذج.</summary>
        private async Task ProductSearchCommitAsync()
        {
            string term = CleanScannerInput(_txtSearch.Text);

            if (LooksLikeScannerToken(term))
            {
                try
                {
                    using var scope = Program.Services.CreateScope();
                    var productService = scope.ServiceProvider.GetRequiredService<clsProductService>();
                    var resolution = await productService.ResolveBarcodeAsync(term);

                    // الاستلام = مخزون حصرًا (القائمة نفسها type:"stock") —
                    // مسح منتج غير مخزّن لا يفتح استلامًا، يسقط للبحث القديم.
                    if (resolution.IsSuccess && resolution.Data != null
                        && resolution.Data.ProductType == "stock")
                    {
                        await SelectScannedProductAsync(resolution.Data);
                        return;
                    }
                }
                catch
                {
                    // فشل لحظي في الحل: نسقط للبحث اليدوي — لا نوقف الاستلام
                }
            }

            await LoadProductsAsync(term);
        }

        /// <summary>M3: تحديد منتج الممسوح في القائمة (وإدراجه إن كان خارج
        /// نتائج البحث الحالي take:200) ثم تحميل وحداته واختيار وحدة الرمز
        /// (الأساس تُختار كما هي أولًا) وأخيرًا القفز لمربع الكمية — لا لمس
        /// للدفعة/الانتهاء/الحفظ.</summary>
        private async Task SelectScannedProductAsync(Common.DTOs.DtoBarcodeResolution resolution)
        {
            int idx = _products.FindIndex(p => p.ProductId == resolution.ProductId);
            if (idx < 0)
            {
                // المنتج خارج القائمة المحمّلة: نجيبه بالمعرف وندرجه أعلى
                // القائمة بنفس نص سطر LoadProductsAsync — القائمة المرئية
                // تظل مصدر الحقيقة للسطر المحدد في ReceiveAsync
                try
                {
                    using var scope = Program.Services.CreateScope();
                    var products = scope.ServiceProvider.GetRequiredService<clsProductService>();
                    var fetched = (await products.GetProductByIdAsync(resolution.ProductId)).Data;
                    if (fetched == null) { await LoadProductsAsync(resolution.ProductName); return; }

                    // M3-review: الإدراج أعلى القائمة يزيح التحديد الحالي
                    // فيطلق حدث الوحدات غير المكتوم ويسابق تحميلنا الصريح —
                    // يُكتم أثناء الإزاحة كتحديد المسح نفسه
                    WithSuppressedUnitReload(() =>
                    {
                        _products.Insert(0, fetched);
                        _lstProducts.Items.Insert(0, $"{fetched.Name}  [{fetched.Barcode ?? AppLang.T("ReceiveStock.NoBarcode")}]");
                    });
                    idx = 0;
                }
                catch
                {
                    // فشل الجيب: نسقط لإعادة البحث بالاسم — السلوك القديم
                    await LoadProductsAsync(resolution.ProductName);
                    return;
                }
            }

            // تحديد برمجي بكبت حدث الوحدات، ثم تحميل الوحدات بأنفسنا
            // واختيار وحدة الرمز بالاسم — ترتيب حتمي بلا سباق
            WithSuppressedUnitReload(() => _lstProducts.SelectedIndex = idx);
            await LoadUnitsForSelectedAsync();

            if (resolution.UnitIsBase)
            {
                // الأساس: LoadUnitsForSelectedAsync اختار الأساس أولًا أصلًا
            }
            else
            {
                int unitIdx = _cmbUnit.Items.IndexOf(resolution.UnitName);
                if (unitIdx < 0)
                {
                    // M3-review: فشل تحميل الوحدات لحظيًا يترك وحدة الرمز غائبة
                    // عن القائمة فتبقى وحدة الأساس مختارة صامتة — نفس نمط PosForm
                    // الاصطناعي: نبني الوحدة من نتيجة الحل ونمدّ بها القائمة
                    // ثم نختارها —
                    // وحدة الرمز ممتدّة اصطناعيًا من نتيجة الحل الخادمية؛ الخدمة تبقى
                    // حكم النهائي عند الحفظ (تتحقق من الاسم/المعامل/النشاط حيًّا)
                    var syntheticUnit = new Common.DTOs.DtoProductUnit
                    {
                        ProductUnitId = resolution.ProductUnitId,
                        Name = resolution.UnitName,
                        FactorToBase = resolution.UnitFactorToBase,
                        IsBase = false,
                        PricePerUnit = resolution.UnitPrice
                    };
                    _units.Add(syntheticUnit);
                    _cmbUnit.Items.Add(syntheticUnit.Name);
                    unitIdx = _cmbUnit.Items.IndexOf(syntheticUnit.Name);
                }
                if (unitIdx >= 0)
                    _cmbUnit.SelectedIndex = unitIdx;
            }

            _txtQty.Focus();

            // M3-review: مسح نص البحث بعد التثبيت — لا يُعاد حلّ رمز قديم
            // بضغطة Enter لاحقة أثناء إدخال الدفعة/الكمية
            _txtSearch.Clear();
        }

        private async Task LoadProductsAsync(string search)
        {
            try
            {
                using var scope = Program.Services.CreateScope();
                var productService = scope.ServiceProvider.GetRequiredService<clsProductService>();
                // C2: سقف 200 — الكتالوج الضخم لا يُنقل كاملًا مع كل بحث/فتح
                var products = await productService.GetProductsListAsync(search, type: "stock", take: 200);

                _products = products;
                _lstProducts.BeginUpdate();
                try
                {
                    _lstProducts.Items.Clear();
                    foreach (var p in products)
                        _lstProducts.Items.Add($"{p.Name}  [{p.Barcode ?? AppLang.T("ReceiveStock.NoBarcode")}]");
                }
                finally
                {
                    _lstProducts.EndUpdate();
                }

                if (_products.Count == 0)
                    UiHelpers.ShowInfo(this, AppLang.T("ReceiveStock.Msg.NoMatches"));
            }
            catch
            {
                UiHelpers.ShowError(this, AppLang.T("ReceiveStock.Msg.LoadFailed"));
            }
        }

        /// <summary>المرحلة 5: وحدات المنتج المختار (الأساس أولًا) — فشل التحميل
        /// لا يوقف الاستلام: القائمة تبقى فارغة والاستلام بوحدة الأساس.</summary>
        private async Task LoadUnitsForSelectedAsync()
        {
            _cmbUnit.Items.Clear();
            _units = new List<Common.DTOs.DtoProductUnit>();
            if (_lstProducts.SelectedIndex < 0 || _lstProducts.SelectedIndex >= _products.Count)
                return;

            var product = _products[_lstProducts.SelectedIndex];
            try
            {
                using var scope = Program.Services.CreateScope();
                var productService = scope.ServiceProvider.GetRequiredService<clsProductService>();
                _units = await productService.GetProductUnitsAsync(product.ProductId);
            }
            catch
            {
                _units = new List<Common.DTOs.DtoProductUnit>();
            }

            foreach (var unit in _units)
                _cmbUnit.Items.Add(unit.Name);
            if (_units.Count > 0)
                _cmbUnit.SelectedIndex = 0; // الأساس أولًا
        }

        private async Task ReceiveAsync()
        {
            if (_lstProducts.SelectedIndex < 0 || _lstProducts.SelectedIndex >= _products.Count)
            {
                UiHelpers.ShowError(this, AppLang.T("ReceiveStock.Msg.PickProduct"));
                return;
            }

            var product = _products[_lstProducts.SelectedIndex];

            if (string.IsNullOrWhiteSpace(_txtBatch.Text))
            {
                UiHelpers.ShowError(this, AppLang.T("ReceiveStock.Msg.BatchRequired"));
                _txtBatch.Focus();
                return;
            }

            // كميات عشرية: تحليل عشري + تقريب إلى 3 منازل (AwayFromZero)
            if (!decimal.TryParse(_txtQty.Text?.Trim(), out decimal qtyRaw) || qtyRaw <= 0)
            {
                UiHelpers.ShowError(this, AppLang.T("ReceiveStock.Msg.InvalidQty"));
                _txtQty.Focus();
                return;
            }
            decimal qty = Math.Round(qtyRaw, 3, MidpointRounding.AwayFromZero);

            // المرحلة 5: الكمية تُكتب بوحدة الإدخال المختار — الطلب يرسل
            // الكمية بالوحدة الأساس (الحد الخدمي يعيد الحساب والتحقق) مع
            // لقطة الوحدة. وحدة غير مختارة/غير معروفة = وحدة الأساس.
            string? unitName = _cmbUnit.SelectedItem?.ToString();
            var selectedUnit = _units.FirstOrDefault(u => u.Name == unitName && u.FactorToBase > 0);
            decimal unitFactor = selectedUnit?.FactorToBase ?? 1m;
            bool hasUnit = selectedUnit != null && !selectedUnit.IsBase;
            decimal baseQty = Math.Round(qty * unitFactor, 3, MidpointRounding.AwayFromZero);
            if (baseQty <= 0)
            {
                UiHelpers.ShowError(this, AppLang.T("ReceiveStock.Msg.InvalidQty"));
                _txtQty.Focus();
                return;
            }

            var request = new DtoStockReceiveRequest
            {
                ProductId = product.ProductId,
                BatchNumber = _txtBatch.Text.Trim(),
                Quantity = baseQty,
                ExpiryDate = _chkHasExpiry.Checked
                    ? DateOnly.FromDateTime(_dtpExpiry.Value.Date)
                    : null,
                EnteredQuantity = hasUnit ? qty : null,
                UnitName = hasUnit ? selectedUnit!.Name : null,
                UnitFactorToBase = hasUnit ? unitFactor : null,
                // سباق إعادة تسمية وحدة الأساس: اسم الأساس كما عُرض في القائمة
                // (لقطة الشاشة) — الخدمة تتحقق منه داخل القفل.
                BaseUnitName = _units.FirstOrDefault(u => u.IsBase)?.Name
            };

            int actorUserId = SessionState.CurrentUser?.UserId ?? 0;
            if (actorUserId <= 0)
            {
                UiHelpers.ShowError(this, AppLang.T("Purchase.Msg.NoUser"));
                return;
            }

            Result result = await UiHelpers.UseServiceAsync(s => s.ReceiveStockAsync(request, actorUserId: actorUserId));
            // رسالة النجاح بالوحدة الأساس (الحقيقة المخزنة) — 3 أكياس = 15 كجم.
            // 0.### حتى لا يظهر «15.000» لأرصدة decimal(10,3)
            UiHelpers.ShowResult(this, result, AppLang.T("ReceiveStock.Msg.Done", baseQty.ToString("0.###"), product.Name));

            if (result.IsSuccess)
            {
                _txtBatch.Clear();
                _txtQty.Clear();
                _chkHasExpiry.Checked = false;
                _txtBatch.Focus();
            }
        }
    }
}
