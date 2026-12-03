using System;
using System.Collections.Generic;

namespace Sayl.Core.Models;

/// <summary>
/// باركود منتج (المرحلة 5): كل رمز مرتبط بصف ProductUnits — الوحدة
/// التي يحلّ إليها المسح (التراثي = صف الأساس). النص يحفظ الأصفار
/// البادئة (NVARCHAR لا INT). الرمز النشط لا يظهر على منتجَين اثنين
/// (فهرس فريد مُرشَّح على IsActive = 1)، وProducts.Barcode مرآة
/// كتابة-عبر للرمز النشط صاحب أدنى ProductBarcodeId.
/// </summary>
public partial class ProductBarcode
{
    public int ProductBarcodeId { get; set; }

    public int ProductId { get; set; }

    public int ProductUnitId { get; set; }

    public string Barcode { get; set; } = null!;

    public bool IsActive { get; set; } = true;

    public DateTime CreatedAt { get; set; }

    public virtual Product Product { get; set; } = null!;

    public virtual ProductUnit ProductUnit { get; set; } = null!;
}
