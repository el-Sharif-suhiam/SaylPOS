using Common.DTOs;
using Common.Results;
using Microsoft.Extensions.DependencyInjection;
using Sayl.Core.Services;
using Sayl.UI.Controls;
using Sayl.UI.Forms;
using Sayl.UI.Infrastructure;

namespace Sayl.UI.UserControls
{
    /// <summary>قسم المنتجات: عرض، بحث، إضافة/تعديل، وتفعيل/تعطيل.</summary>
    internal class ProductsControl : SectionListControl
    {
        private List<DtoProduct> _products = new();

        protected override string Title => AppLang.T("Products.Section.Title");

        // مفتاح «عرض المعطّلين» في شريط الأدوات — الافتراضي: المنتجات النشطة فقط
        protected override bool SupportsShowDeleted => true;

        // 📖 أربعة أزرار (140+110+140+110) + فواصل تحتاج ~540px، ومع صندوق
        // البحث 320 + العنوان 160 + حشوة الشريط 24 يطلب الشريط ~1028px —
        // والمتاح عند الحد الأدنى للنافذة (960) بعد الشريط الجانبي 260
        // لا يتجاوز ~684px: زرا «تعديل/تعطيل» كانا يُقصّان خلف البحث.
        // الصف الملفوف يحلّ الالتفاف بدل القص (انظر SectionListControl).
        protected override bool ToolbarUsesWrappingFlow => true;

        protected override async Task LoadDataAsync()
        {
            // الأعمدة قبل انتظار البيانات: أول فتح يظهر الجدول برأسه فورًا
            // بدل شبكة فارغة حتى تصل السجلات
            Grid.Columns.Clear();
            Grid.Columns.Add("colName", AppLang.T("Common.Label.Name"));
            Grid.Columns.Add("colBarcode", AppLang.T("Common.Label.Barcode"));
            Grid.Columns.Add("colUnit", AppLang.T("Common.Label.Unit"));
            Grid.Columns.Add("colType", AppLang.T("Common.Label.Type"));
            Grid.Columns.Add("colPrice", AppLang.T("Products.Label.SellPrice"));
            Grid.Columns.Add("colCost", AppLang.T("Common.Label.Cost"));
            Grid.Columns.Add("colReorder", AppLang.T("Common.Label.Reorder"));
            Grid.Columns.Add("colStatus", AppLang.T("Common.Label.Status"));
            UiHelpers.Column(Grid, "colName").FillWeight = 28;
            UiHelpers.Column(Grid, "colBarcode").FillWeight = 18;
            UiHelpers.Column(Grid, "colUnit").FillWeight = 9;
            UiHelpers.Column(Grid, "colType").FillWeight = 9;
            UiHelpers.Column(Grid, "colPrice").FillWeight = 12;
            UiHelpers.Column(Grid, "colCost").FillWeight = 12;
            UiHelpers.Column(Grid, "colReorder").FillWeight = 8;
            UiHelpers.Column(Grid, "colStatus").FillWeight = 8;

            try
            {
                using var scope = Program.Services.CreateScope();
                var productService = scope.ServiceProvider.GetRequiredService<clsProductService>();
                var paged = await productService.GetProductsPagedAsync(
                    TxtSearch.Text?.Trim() ?? "", includeInactive: ShowInactive,
                    page: _currentPage, pageSize: _pageSize);
                if (!ApplyPaged(paged))
                    return;
                _products = paged.Items;

                Grid.Rows.Clear();
                foreach (var p in _products)
                    Grid.Rows.Add(p.Name, p.Barcode ?? "-", p.Unit ?? "-", p.Type,
                        UiHelpers.Money(p.BasePrice), UiHelpers.Money(p.CostPrice),
                        p.ReorderLevel?.ToString("0.###") ?? "-",
                        p.IsActive ? AppLang.T("Common.Status.Active") : AppLang.T("Common.Status.Inactive"));
            }
            catch
            {
                UiHelpers.ShowError(this, AppLang.T("Products.Msg.LoadFailed"));
            }
        }

        // 📖 أزرار القسم — وصفة AddToolbarButton في SectionListControl.
        protected override void BuildToolbar()
        {
            AddToolbarButton(AppLang.T("Products.Button.Add"), AppTheme.Primary, AppTheme.PrimaryDark, (_, _) => EditProduct(null), 140);
            AddToolbarGap();
            AddToolbarButton(AppLang.T("Common.Button.Edit"), AppTheme.SidebarBg, AppTheme.SidebarHover, (_, _) => EditSelected(), 110);
            AddToolbarGap();
            AddToolbarButton(AppLang.T("Common.Button.ToggleActive"), AppTheme.Warning, Color.FromArgb(180, 83, 9), async (_, _) => await ToggleActiveAsync(), 140);

            // M2: إدارة باركودات المنتج المحدد — نفس صلاحية الشاشة (Products)،
            // والنمط كمستخدميه في الأقسام الأخرى (CustomersControl.Activate):
            // بوابية الصلاحية حول الزر لا حوله الشاشة كلها.
            if (SessionState.Can(Common.Utils.AppPermissions.Products))
            {
                AddToolbarGap();
                AddToolbarButton(AppLang.T("Products.Barcodes.Title"), AppTheme.SidebarBg, AppTheme.SidebarHover, (_, _) => OpenBarcodes(), 110);
            }
        }

        /// <summary>M2: فتح نافذة إدارة الباركودات للمنتج المحدد — تتطلب صفًا
        /// محددًا (كل صفوف الجدول منتجات قائمة فلا فحص إضافي). المرآة
        /// Products.Barcode (عمود الباركود هنا) قد تتغير داخل النافذة
        /// (إضافة/استبدال/تعطيل آخر صف) — إعادة تحميل القسم بعد الإغلاق
        /// تبقيها صادقة، بنفس نمط EditProduct بعد نجاح الحفظ.</summary>
        private void OpenBarcodes()
        {
            int idx = Grid.CurrentRow?.Index ?? -1;
            if (idx < 0 || idx >= _products.Count)
            {
                UiHelpers.ShowError(this, AppLang.T("Products.Msg.PickProduct"));
                return;
            }

            var product = _products[idx];
            using var form = new BarcodesForm(product.ProductId, product.Name, product.Type);
            form.ShowDialog(FindForm());
            _ = LoadDataAsync();
        }

        private void EditSelected()
        {
            int idx = Grid.CurrentRow?.Index ?? -1;
            if (idx < 0 || idx >= _products.Count)
            {
                UiHelpers.ShowError(this, AppLang.T("Products.Msg.PickProduct"));
                return;
            }
            EditProduct(_products[idx]);
        }

        private void EditProduct(DtoProduct? existing)
        {
            using var form = new ProductEditForm(existing);
            if (form.ShowDialog(FindForm()) == DialogResult.OK)
                _ = LoadDataAsync();
        }

        private async Task ToggleActiveAsync()
        {
            int idx = Grid.CurrentRow?.Index ?? -1;
            if (idx < 0 || idx >= _products.Count)
            {
                UiHelpers.ShowError(this, AppLang.T("Products.Msg.PickProduct"));
                return;
            }

            var product = _products[idx];
            bool confirmed = ConfirmationDialog.Show(this,
                product.IsActive ? AppLang.T("Products.Title.Deactivate") : AppLang.T("Products.Title.Activate"),
                product.IsActive
                    ? AppLang.T("Products.Msg.DeactivateConfirm", product.Name)
                    : AppLang.T("Products.Msg.ActivateConfirm", product.Name));
            if (!confirmed)
                return;

            Result result;
            using (var scope = Program.Services.CreateScope())
            {
                var productService = scope.ServiceProvider.GetRequiredService<clsProductService>();
                result = product.IsActive
                    ? await productService.DeactivateProductAsync(product.ProductId, SessionState.CurrentUser?.UserId ?? 0)
                    : await productService.ActivateProductAsync(product.ProductId, SessionState.CurrentUser?.UserId ?? 0);
            }

            UiHelpers.ShowResult(this, result);
            if (result.IsSuccess)
                await LoadDataAsync();
        }
    }
}
