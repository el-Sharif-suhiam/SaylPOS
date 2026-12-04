using Sayl.Core.Services;
using Xunit;

namespace Sayl.Tests;

/// <summary>
/// 📖 حارس سقف مخزون السلة (clsPosStockGuard) — اختبارات نقية بلا قاعدة
/// بيانات: تحويل الوحدات للأساس يطابق معادلة CartItem.BaseQuantity حرفيًا
/// (3 منازل، AwayFromZero)، وسقف «السلة كاملةً» يمنع تجاوز المخزون المتاح
/// عند أي مسار إضافة — مع حواف الاصطلاح الموجودة: الصفر مسار NoStock
/// خاص بالمتصل، والسالب (-1) «غير مخزّن = بلا سقف» لا يمنع أبدًا،
/// والحد بالوحدة الأساس بدقة 0.001 (سياسة الكميات العشرية 10,3).
/// </summary>
public class PosStockGuardTests
{
    // ══ ToBaseQuantity — معادلة الأساس نفسها ══

    /// <summary>وحدة بديلة كرتون بمعامل 24: مسح 1 = 24 بالوحدة الأساس.</summary>
    [Fact]
    public void ToBaseQuantity_AltUnitFactor24_ConvertsTo24()
    {
        Assert.Equal(24m, clsPosStockGuard.ToBaseQuantity(1m, 24m));
    }

    /// <summary>معامل كسري (نصف): 1 × 0.5 = 0.5 بلا أي تقريب يتلف.</summary>
    [Fact]
    public void ToBaseQuantity_FractionalFactor_KeepsFraction()
    {
        Assert.Equal(0.5m, clsPosStockGuard.ToBaseQuantity(1m, 0.5m));
    }

    /// <summary>التقريب 3 منازل AwayFromZero: نقطة منتصف حقيقية (1.2345)
    /// ترتفع بعيدًا عن الصفر → 1.235، وأقل من المنتصف (1.2344) تهبط
    /// → 1.234 — مطابق لـ Math.Round(Quantity × UnitFactor, 3, AwayFromZero)
    /// في PosForm.CartItem (سطر ~56) لأن decimal دقيق أساس-عشرة.</summary>
    [Fact]
    public void ToBaseQuantity_RoundsThreeDecimalsAwayFromZero()
    {
        Assert.Equal(1.235m, clsPosStockGuard.ToBaseQuantity(1m, 1.2345m));
        Assert.Equal(1.234m, clsPosStockGuard.ToBaseQuantity(1m, 1.2344m));
    }

    /// <summary>معامل كبير: كرتون صناعي بمعامل 1000 يمر كما هو.</summary>
    [Fact]
    public void ToBaseQuantity_LargeFactor_ConvertsExactly()
    {
        Assert.Equal(1000m, clsPosStockGuard.ToBaseQuantity(1m, 1000m));
    }

    // ══ ExceedsAvailableStock — سقف السلة كاملةً ══

    /// <summary>مخزون سالب = اصطلاح «غير مخزّن = بلا سقف» (stock = -1m):
    /// لا يمنع مهما كبرت السلة — الخدمات/المصنّع يُباع بلا جرد.</summary>
    [Fact]
    public void ExceedsAvailableStock_NegativeStock_IsUnboundedNeverRejects()
    {
        Assert.False(clsPosStockGuard.ExceedsAvailableStock(1000m, 1000m, -1m));
    }

    /// <summary>مخزون صفر = مسار NoStock يملكه المتصل (يُرفض قبل هذا
    /// الفحص برسالة NoStock) — لذا الحارس يعيد false ولا يزاحمه.</summary>
    [Fact]
    public void ExceedsAvailableStock_ZeroStock_ReturnsFalse_CallerOwnsNoStockPath()
    {
        Assert.False(clsPosStockGuard.ExceedsAvailableStock(0m, 5m, 0m));
    }

    /// <summary>الحد بالضبط (السلة + المضاف = المتاح) مسموح —
    /// البيع الأخير الذي يستنفد المخزون كله يجوز.</summary>
    [Fact]
    public void ExceedsAvailableStock_ExactBoundary_IsAllowed()
    {
        Assert.False(clsPosStockGuard.ExceedsAvailableStock(23m, 1m, 24m));
    }

    /// <summary>أقل زيادة فوق الحد تُمنع: 10 + 0.001 مقابل 10 متاح.</summary>
    [Fact]
    public void ExceedsAvailableStock_BarelyAboveBoundary_IsRejected()
    {
        Assert.True(clsPosStockGuard.ExceedsAvailableStock(10m, 0.001m, 10m));
    }

    /// <summary>دقة 0.001 (سياسة الكميات العشرية 10,3): وحدة كاملة فوق
    /// 0.5 متاح تُمنع، و1 فوق 1.5 مع 0.5 في السلة (= 1.5 بالضبط) تجوز.</summary>
    [Fact]
    public void ExceedsAvailableStock_DecimalGranularity_HonorsThousandths()
    {
        Assert.True(clsPosStockGuard.ExceedsAvailableStock(0m, 1m, 0.5m));
        Assert.False(clsPosStockGuard.ExceedsAvailableStock(0.5m, 1m, 1.5m));
    }

    /// <summary>تركيب سطور متعددة كما في السلة الحقيقية: كرتونان
    /// (×12 = 24 بالأساس عبر ToBaseQuantity) + 2 أساس = 26، ثم +1 أساس
    /// → المجموع 27 بالضبط: مقابل مخزون 27 تجوز (الحد المطابق مسموح)،
    /// ومقابل 26.999 تُمنع — لأن السقف يجمع كل سطور المنتج لا السطر
    /// المضاف وحده.
    /// (ملاحظة: مواصفة المهمة ذكرت «+3 أساس = 27 ثم +1» — حسابيًا
    /// 27+1 = 28 &gt; 27 تُمنع لا تجوز؛ القيمان المرجعيتان 27/26.999
    /// تثبتان cart+added = 27، فأساس السطر الثالث 2 لا 3.)</summary>
    [Fact]
    public void ExceedsAvailableStock_ComposesMultipleCartLines_AgainstWholeCartTotal()
    {
        decimal cartBaseTotal = clsPosStockGuard.ToBaseQuantity(2m, 12m) + 2m; // 24 + 2 = 26

        Assert.Equal(26m, cartBaseTotal);
        Assert.False(clsPosStockGuard.ExceedsAvailableStock(cartBaseTotal, 1m, 27m));
        Assert.True(clsPosStockGuard.ExceedsAvailableStock(cartBaseTotal, 1m, 26.999m));
    }
}
