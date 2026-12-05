using System;

namespace Sayl.Core.Models;

/// <summary>عدّاد التسلسل الشهري للباركود الداخلي (Upgrade_26): صف واحد لكل
/// شهر بمعنى المتجر (Period 'YYYYMM' — توقيت المتجر المركزي) — LastNumber
/// هو آخر تسلسل خُصِّص في ذلك الشهر عبر كل الطرفيات والمنتجات بلا فواصل
/// مُعاد استخدامها ولا التفاف. يقرؤه المولّد ويحدّثه داخل معاملة التخصيص
/// نفسها (قفل تطبيقي بمفتاح الشهر) فتراجع الإدراج يتراجع معه العدّاد.
/// السقف 999999 قيد محرك — النفاد خطأ عمل صريح لا التفاف.</summary>
public partial class BarcodeNumberCounter
{
    /// <summary>فترة الشهر 'YYYYMM' (توقيت المتجر المحلي — قاعدة المنزل) — المفتاح.</summary>
    public string Period { get; set; } = null!;

    /// <summary>آخر تسلسل خُصِّص في هذا الشهر (لا يُخفَّض أبدًا؛ قيد محرك 0..999999).</summary>
    public int LastNumber { get; set; }

    /// <summary>لحظة آخر تحديث للعدّاد (UTC — اتفاقية Upgrade_15).</summary>
    public DateTime LastUpdatedAtUtc { get; set; }
}
