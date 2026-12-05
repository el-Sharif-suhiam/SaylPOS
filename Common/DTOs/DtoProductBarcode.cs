using System;

namespace Common.DTOs
{
    /// <summary>المرحلة 7: صف باركود منتج لعرضه وإدارته في شاشة المنتج —
    /// كل صفوف المنتج (النشطة والمعطلة) مرتبة: النشط أولًا ثم برقم الصف.
    /// الوحدة المحلَّمة محمَّلة بالاسم/المعامل/هل هي الأساس كي لا يعيد
    /// الواجهة الاستعلام عن الوحدات منفصلًا.</summary>
    public class DtoProductBarcode
    {
        public int ProductBarcodeId { get; set; }

        public int ProductId { get; set; }

        public int ProductUnitId { get; set; }

        /// <summary>النص المخزن حرفيًا — الأصفار البادئة محفوظة.</summary>
        public string Barcode { get; set; } = null!;

        public bool IsActive { get; set; }

        /// <summary>اسم الوحدة التي يحلّ إليها هذا الباركود.</summary>
        public string UnitName { get; set; } = null!;

        public bool UnitIsBase { get; set; }

        public decimal UnitFactorToBase { get; set; }

        /// <summary>المرحلة 6: هل الوحدة المحلَّمة حيّة؟ صف نشط فوق وحدة
        /// معطَّلة يعرضه الUI بـ«الوحدة معطَّلة» بدل «نشط» المضلِّل — والمسح
        /// يرفضه برسالة الوحدة المعطَّلة في كل الأحوال.</summary>
        public bool UnitIsActive { get; set; }

        /// <summary>الترقية 26: هل الرمز مولَّد داخليًا؟ التصنيف المخزَّن
        /// (عمود IsGenerated) هو السلطة — لا شكل الرمز ولا طوله: الرموز
        /// اليدوية التي تصادف صيغة YYYYMMNNNNNN تبقى يدوية (false)، والإرثي
        /// S+11 خانة يبقى مولَّدًا (true). الUI يعرضه بعمود النوع ويمنع
        /// «تعديل» الرمز المولَّد (مسار الاستبدال).</summary>
        public bool IsGenerated { get; set; }
    }
}
