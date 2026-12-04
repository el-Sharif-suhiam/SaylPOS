namespace Sayl.Core.Services
{
    /// <summary>📖 حارس سقف مخزون السلة (نقطة البيع) — مصدر الحقيقة الوحيد
    /// لسقف «السلة كاملةً» عند كل إضافة/مسح في AddToCartAsync. قبل هذا الصف
    /// كان لكل مسار من مسارات الإضافة الأربعة (أساس/بديل × دمج/سطر جديد)
    /// فحصه الخاص أو لا فحص أصلًا: مسح كرتون (24 أساسًا) فوق حبات جاهزة
    /// في السلة كان يمر بلا حساب لأن الفحص يرى السطر الجديد وحده — انحراف
    /// بين المسارات يبيع ما لا يملكه المخزن. لذلك الحساب كله هنا: الكمية
    /// المضافة تُحوَّل للوحدة الأساس وتُقارن ضد مجموع كل سطور المنتج في
    /// السلة (cartBaseTotal) لا ضد سطر واحد — مسار واحد، قاعدة واحدة،
    /// لا يمكن أن تنحرف الفحوص بعضها عن بعض مرة أخرى.
    /// (التحقق النهائي عند السداد يبقى في clsCheckoutService — هذا حارس
    /// لكل إضافة لا يعتمد عليه وحده.)</summary>
    public static class clsPosStockGuard
    {
        /// <summary>تحويل كمية مُدخلة إلى الوحدة الأساس — نفس معادلة
        /// CartItem.BaseQuantity في PosForm حرفيًا (سطر ~56):
        /// Math.Round(Entered × Factor, 3, AwayFromZero). التطابق الحرفي
        /// قاعدة صلبة: السقف يُقارن بالأساس المخزَّن نفسه لا بتقريب موازٍ
        /// يختلف منه منزلة.</summary>
        public static decimal ToBaseQuantity(decimal enteredQuantity, decimal factorToBase) =>
            Math.Round(enteredQuantity * factorToBase, 3, MidpointRounding.AwayFromZero);

        /// <summary>هل تجاوزت السلة مع الكمية الجديدة سقف المخزون المتاح؟
        ///  • availableStock &lt;= 0 → false دائمًا: الصفر يُرفض قبل هذا الفحص
        ///    في مسار NoStock الخاص بالمتصل (لا يملك منه شيئًا)، والسالب
        ///    هو اصطلاح «غير مخزّن = بلا سقف» (stock = -1m للخدمات/المصنّع).
        ///  • غير ذلك: cartBaseTotal + addedBaseQuantity &gt; availableStock —
        ///    الحد بالوحدة الأساس بمقياس الكميات العشرية (10,3).</summary>
        public static bool ExceedsAvailableStock(
            decimal cartBaseTotal, decimal addedBaseQuantity, decimal availableStock)
        {
            if (availableStock <= 0m)
                return false;

            return cartBaseTotal + addedBaseQuantity > availableStock;
        }
    }
}
