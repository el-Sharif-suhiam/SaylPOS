using System;

namespace Common.DTOs
{
    /// <summary>المرحلة 7: نتيجة حلّ باركود واحد — المسار الوحيد الموثوق لمسح
    /// الباركود. يحمّل المنتج (حالته وسعره ووحدته الإرثية) وصف الباركود
    /// والوحدة التي يحلّ إليها (الاسم/المعامل/هل هي الأساس/سعر الوحدة).
    /// كل الحالات غير الصالحة تُرفض عند حد الخدمة برسائل عربية مميزة —
    /// هذا الـDTO يُنشر فقط للحالة الصالحة (Valid).</summary>
    public class DtoBarcodeResolution
    {
        public int ProductId { get; set; }

        public string ProductName { get; set; } = null!;

        public string ProductType { get; set; } = null!;

        public bool ProductIsActive { get; set; }

        public decimal BasePrice { get; set; }

        /// <summary>وحدة المنتج الإرثية (Products.Unit — مرآة صف الأساس).</summary>
        public string? Unit { get; set; }

        public int ProductBarcodeId { get; set; }

        /// <summary>النص المخزن حرفيًا — الأصفار البادئة محفوظة.</summary>
        public string Barcode { get; set; } = null!;

        public bool BarcodeIsActive { get; set; }

        public int ProductUnitId { get; set; }

        /// <summary>اسم الوحدة التي يحلّ إليها الباركود (اسم صف الأساس للأساس).</summary>
        public string UnitName { get; set; } = null!;

        public bool UnitIsBase { get; set; }

        public decimal UnitFactorToBase { get; set; }

        /// <summary>سعر وحدة الإدخال (ProductUnits.PricePerUnit) — null = اتبع سعر الأساس.</summary>
        public decimal? UnitPrice { get; set; }

        public bool UnitIsActive { get; set; }
    }
}
