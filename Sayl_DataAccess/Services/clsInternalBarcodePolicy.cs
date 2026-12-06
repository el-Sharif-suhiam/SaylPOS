using System;
using System.Globalization;

namespace Sayl.Core.Services;

/// <summary>📖 سياسة التوليد الداخلي للباركودات (Upgrade_26) — مصدر الحقيقة
/// الوحيد لقاعدة «رمز شهري متسلسل YYYYMMNNNNNN». لماذا شهري متسلسل؟ لأن
/// سياسة 4→8 العشوائية (Upgrade_25) كانت تولّد رموزًا لا تحمل معنى ولا
/// ترتيبًا يُتتبَّع. القاعدة الجديدة: 12 خانة رقمية دائمًا — YYYYMM
/// (سنة وشهر توقيت المتجر المحلي لا UTC) + 6 خانات تسلسل تبدأ 000001
/// وتُصفَّر مع بداية كل شهر. التسلسل واحد على مستوى القاعدة كلها (كل
/// الطرفيات والمنتجات والمستخدمون يشاركونه عبر صف العدّاد في SQL Server)،
/// والنفاد عند 999999 خطأ عمل صريح — لا التفاف ولا إعادة استخدام رقم.
/// الرمز نص NVARCHAR لا رقم (الأصفار البادئة جزء منه — تحويله لعدد يهدمه)،
/// والثقافة ثابتة (Invariant) لأنه يقرؤه الماسح لا البشر.
/// كل الأرقام ثوابت مسمّاة هنا — لا أرقام سحرية في الخدمة ولا الاختبارات.</summary>
public static class clsInternalBarcodePolicy
{
    /// <summary>طول الرمز المولَّد الكامل: 12 خانة رقمية دائمًا
    /// (6 خانات فترة + 6 خانات تسلسل).</summary>
    public const int BarcodeLength = 12;

    /// <summary>خانات فترة الشهر (YYYYMM).</summary>
    public const int PeriodDigits = 6;

    /// <summary>خانات التسلسل الشهري (NNNNNN).</summary>
    public const int SequenceDigits = 6;

    /// <summary>سقف التسلسل الشهري: 999999 رمزًا في الشهر الواحد كحد أقصى.
    /// النفاد بعده خطأ عمل صريح من المولّد — لا رقم 1000000 ولا التفاف
    /// إلى 000001 أبدًا (الرقم المُلتزم مستهلك نهائيًا).</summary>
    public const long MaxSequence = 999_999;

    /// <summary>حدا سنة الفترة — خانات YYYY قابلة للقراءة ولا تقبل الصفر
    /// أو المستقبل البعيد (الرمز مولَّد بفترة لا تُخترع يدويًا أصلًا).</summary>
    public const int MinYear = 2000;
    public const int MaxYear = 2099;

    /// <summary>صياغة فترة الشهر YYYYMM من مكونات التاريخ المحلي —
    /// ترمي على شهر/سنة خارجة عن المدى بدل صياغة فترة فاسدة يقبلها
    /// قيد المحرك بالخطأ. الثقافة Invariant والأصفار البادئة محفوظة.</summary>
    public static string FormatPeriod(int year, int month)
    {
        if (year < MinYear || year > MaxYear)
            throw new ArgumentOutOfRangeException(nameof(year),
                $"سنة فترة الباركود خارج المدى ({MinYear}-{MaxYear}).");
        if (month < 1 || month > 12)
            throw new ArgumentOutOfRangeException(nameof(month), "شهر فترة الباركود يجب أن يكون 1-12.");

        return year.ToString("0000", CultureInfo.InvariantCulture)
             + month.ToString("00", CultureInfo.InvariantCulture);
    }

    /// <summary>هل النص فترة شهرية صحيحة (6 أرقام، شهر 01-12، سنة في المدى)؟</summary>
    public static bool IsValidPeriod(string? period)
    {
        if (string.IsNullOrEmpty(period) || period.Length != PeriodDigits)
            return false;
        for (int i = 0; i < PeriodDigits; i++)
            if (period[i] < '0' || period[i] > '9')
                return false;
        int year = int.Parse(period[..4], CultureInfo.InvariantCulture);
        int month = int.Parse(period[4..], CultureInfo.InvariantCulture);
        return year >= MinYear && year <= MaxYear && month >= 1 && month <= 12;
    }

    /// <summary>بناء الرمز من الفترة ورقم التسلسل: YYYYMM + NNNNNN
    /// (الأصفار البادئة محفوظة). التسلسل 1..999999 حصرًا — الصفر ليس رمزًا
    /// (العدّاد يبدأ من 0 والتخصيص الأول ينتج 1)، وفوق السقف يُرمى
    /// (النفاد قرار المولّد برسالة عمل لا استثناء فوري هنا).</summary>
    public static string BuildBarcode(string period, long sequence)
    {
        if (!IsValidPeriod(period))
            throw new ArgumentOutOfRangeException(nameof(period), "فترة الباركود غير صالحة (YYYYMM).");
        if (sequence < 1 || sequence > MaxSequence)
            throw new ArgumentOutOfRangeException(nameof(sequence),
                $"تسلسل الباركود خارج المدى (1-{MaxSequence}).");

        string barcode = period + sequence.ToString(
            new string('0', SequenceDigits), CultureInfo.InvariantCulture);

        // شبكة أمان: رمز السياسة 12 خانة رقمية بحكم البناء — الصرمة
        // تُفشل بصوت عالٍ إن انحرفت السياسة يومًا (لا رمز منحرف صامت)
        if (barcode.Length != BarcodeLength)
            throw new InvalidOperationException("انحراف في سياسة الباركود الشهري: الطول ليس 12 خانة.");
        return barcode;
    }

    /// <summary>هل الرمز من توليد الإرث الأقدم (S + yyMMdd + 5 أرقام = 12
    /// خانة)؟ المعيار الصارم نفسه في SQL (Upgrade_25 preflight/backfill):
    /// S كبيرة و11 رقمًا ASCII فقط (Ordinal — لا s صغيرة ولا أرقام علوية)،
    /// وتاريخ yyMMdd صالح على قرن 2000..2099 (نفس TRY_CONVERT بصيغة 112
    /// مع بادئة '20'). المولّد القديم كان يكتب تاريخ المتجر الصالح دائمًا،
    /// فالتاريخ المستحيل ليس إرثيًا. الرموز الشهرية الجديدة أرقام خالصة
    /// فلا تختلط به أبدًا، ورموز المصانع (EAN أرقام خالصة) لا تُصنَّف
    /// داخليًا بالخطأ. يبقى لأجل الاختبارات والتدقيق — التصنيف المخزَّن
    /// (IsGenerated) هو السلطة.</summary>
    public static bool IsLegacyInternalCode(string? barcode)
    {
        if (string.IsNullOrEmpty(barcode) || barcode.Length != 12 || barcode[0] != 'S')
            return false;
        for (int i = 1; i < 12; i++)
            if (barcode[i] < '0' || barcode[i] > '9')
                return false;

        // نفس فحص SQL: '20' + yyMMdd بصيغة 112 (yyyyMMdd) — فسنة 99 تعني
        // 2099 لا 1999 (فرق قاعدة السنة الكبيسة بين 2000 و1900)، ومطابقة تامة
        // ترفض الشهر 13 واليوم 30 في شباط.
        return DateTime.TryParseExact(
            "20" + barcode.Substring(1, 6), "yyyyMMdd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    }
}
