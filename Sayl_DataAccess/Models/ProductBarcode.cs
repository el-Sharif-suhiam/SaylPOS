using System;
using System.Collections.Generic;

namespace Sayl.Core.Models;

/// <summary>
/// باركود منتج (المرحلة 5): كل رمز مرتبط بصف ProductUnits — الوحدة
/// التي يحلّ إليها المسح (التراثي = صف الأساس). النص يحفظ الأصفار
/// البادئة (NVARCHAR لا INT). الرمز النشط لا يظهر على منتجَين اثنين
/// (فهرس فريد مُرشَّح على IsActive = 1)، وProducts.Barcode مرآة
/// كتابة-عبر للرمز النشط صاحب أدنى ProductBarcodeId.
/// Upgrade_25: IsGenerated يميّز الرمز المولَّد آليًا (تاريخيًا)؛
/// السياسة الحالية (Upgrade_26) رمز 12 خانة رقمية YYYYMMNNNNNN
/// (YYYYMM توقيت المتجر المحلي + تسلسل شهري NNNNNN بسقف 999999)
/// — صف IsGenerated محجوز دائمًا (لا يُحذف ولا يُعاد رمزه) عبر فهرس فريد
/// مُرشَّح WHERE IsGenerated = 1 يضمن ألّا يتكرر رمز داخلي مطلقًا.
/// </summary>
public partial class ProductBarcode
{
    public int ProductBarcodeId { get; set; }

    public int ProductId { get; set; }

    public int ProductUnitId { get; set; }

    public string Barcode { get; set; } = null!;

    public bool IsActive { get; set; } = true;

    public DateTime CreatedAt { get; set; }

    /// <summary>الرمز مولَّد آليًا (Upgrade_26: 12 خانة رقمية YYYYMMNNNNNN؛
    /// Upgrade_25 IsGenerated تاريخيًا): حجز دائم — لا حذف صفه ولا إعادة
    /// استخدام رمزه حتى بعد تعطيل الباركود أو منتجه.</summary>
    public bool IsGenerated { get; set; }

    public virtual Product Product { get; set; } = null!;

    public virtual ProductUnit ProductUnit { get; set; } = null!;
}
