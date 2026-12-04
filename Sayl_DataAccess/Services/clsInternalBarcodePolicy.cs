using System;
using System.Globalization;
using System.Security.Cryptography;

namespace Sayl.Core.Services;

/// <summary>📖 سياسة التوليد الداخلي للباركودات (Upgrade_25) — مصدر الحقيقة
/// الوحيد لقاعدة «4 أرقام تصعد حتى 8 حسب الامتلاء». لماذا سياسة صريحة في صف
/// واحد؟ لأن القديم (S + تاريخ + 5 أرقام) كان يطول بلا حاجة: كاشير يُدخل
/// الرمز يدويًا عند فشل الماسح، وكل خانة زائدة تأخير وخطأ. القاعدة:
/// أقصر مساحة رقمية شغرُها فوق 40% حصرًا (التصادمات لا تزال نادرة فيها)،
/// والصعود أحادي الاتجاه — لا رجوع لطبقة أقصر بعد امتلائها حتى لو حُذفت
/// صفوف (الحجز دائم: IsGenerated لا يُحذف) فلا يحدث تذبذب في أطوال الرموز
/// المطبوعة. الأصفار البادئة جزء من الرمز (نص NVARCHAR لا رقم — تحويله
/// لعدد يهدمه)، والطول الأقصى 8 مطلقًا: نفاد مساحة 8 أرقام = خطأ عمل
/// صريح لا رمز 9 خانات صامت.
/// كل الأرقام ثوابت مسمّاة هنا — لا أرقام سحرية في الخدمة ولا الاختبارات.</summary>
public static class clsInternalBarcodePolicy
{
    /// <summary>عتبة الصعود: تُنتقل للطبقة الأطول حين يبلغ الامتلاء 60%.
    /// (40% شغورًا على الأقل كي يبقى إيجاد رمز حر سريعًا بالمسح الموجَّه.)</summary>
    public const decimal EscalationThreshold = 0.60m;

    /// <summary>سقف الفحص لكل محاولة تخصيص: المسار المُوجَّه (بداية عشوائية
    /// وخطوة أولية مشتركة) يصطدم بصف حر خلال محاولات معدودة عند أي امتلاء
    /// واقعي (< 60% تعريفًا) — السقف حاجز أمان يمنع حلقة طويلة إن اقترب
    /// الامتلاء من العتبة بخطأٍ ما، ويُرفض بعدها صراحةً (لا دوامة بحث).</summary>
    public const int MaxCandidateProbes = 1000;

    /// <summary>أقصر طبقة مسموحة: 4 أرقام (0000–9999 = 10,000 رمزًا).</summary>
    public const int MinLength = 4;

    /// <summary>أطول طبقة مسموحة: 8 أرقام (100,000,000 رمزًا) — بعدها نفاد
    /// صريح، ولا يتولَّد رمز 9 خانات إطلاقًا.</summary>
    public const int MaxLength = 8;

    /// <summary>سعة الطبقة (10^L) — الطبقة L خانية امتدادها 10^L قيمة.
    /// خارج 4..8 يُرفض (لا طبقة 3 ولا 9).</summary>
    public static long Capacity(int length) => length switch
    {
        4 => 10_000L,
        5 => 100_000L,
        6 => 1_000_000L,
        7 => 10_000_000L,
        8 => 100_000_000L,
        _ => throw new ArgumentOutOfRangeException(nameof(length),
            "سياسة التوليد الداخلي: الأطوال المسموحة 4–8 خانات فقط.")
    };

    /// <summary>اختيار طول الرمز التالي: أقصر طبقة امتلاؤها دون العتبة،
    /// والصعود أحادي (المُستدعي يمرر الامتلاءات المعلومة للطبقات 4..7 —
    /// امتلاء 8 يُفحص في IsNamespaceExhausted قبل الاستدعاء). المرتد 8
    /// يعني «كل الطبقات القصيرة بلغت العتبة».</summary>
    public static int ChooseTierLength(decimal occupied4, decimal occupied5,
        decimal occupied6, decimal occupied7)
    {
        if (occupied4 < Capacity(4) * EscalationThreshold) return 4;
        if (occupied5 < Capacity(5) * EscalationThreshold) return 5;
        if (occupied6 < Capacity(6) * EscalationThreshold) return 6;
        if (occupied7 < Capacity(7) * EscalationThreshold) return 7;
        return 8;
    }

    /// <summary>هل نفضت الطبقة؟ (امتلاء >= السعة) — على الطبقة 8 هذا هو
    /// «نفاد مساحة التوليد» الخطأ الصريح، وعلى الطبقات الأقصر لا يُنادى
    /// لأن ChooseTierLength لا تعود لطبقة بلغت العتبة أصلًا.</summary>
    public static bool IsNamespaceExhausted(int length, decimal occupied)
        => occupied >= Capacity(length);

    /// <summary>بداية عشوائية وخطوة عشوائية أولية مشتركة (gcd(step,10^L)=1
    /// أي فردي وغير مضروب في 5) — المسار start, start+step, start+2*step…
    /// بترديد mod 10^L يجول الطبقة كلها بلا تكرار قبل دورة كاملة (تعليمة
    /// كاملة-full cycle)؛ فلا مرشَّح يُفحص مرتين في محاولة تخصيص واحدة.
    /// RNG تشفيري (RandomNumberGenerator لا Random الضعيف) بأسلوب الرفض
    /// حتى يتساوى التوزيع على [0, 10^L) — لا انحياز modulo.</summary>
    public static (long Start, long Step) DrawStartAndStep(int length,
        Func<long, long>? randomLongBelow = null)
    {
        long capacity = Capacity(length);
        randomLongBelow ??= DrawLong; // الافتراضي: RNG تشفيري بلا انحياز

        long start = randomLongBelow(capacity);

        // الخطوة: أولية مشتركة مع 10^L ⟺ فردية وغير مضروبة في 5.
        long step;
        do
        {
            step = randomLongBelow(capacity - 1) + 1; // 1..capacity-1 (الصفر لا يصلح)
        } while (step % 2 == 0 || step % 5 == 0);

        return (start, step);
    }

    /// <summary>طول عشوائي تشفيري بلا انحياز في [0, max) لأجل الخطوة/البداية —
    /// GetInt32 يكفي حتى 100,000,000 ضمن int، والمدى الأكبر (10^8) داخل النطاق.</summary>
    private static long DrawLong(long exclusiveUpper)
        => RandomNumberGenerator.GetInt32(0, checked((int)exclusiveUpper));

    /// <summary>المرشَّح رقم i في مسار التخصيص: (start + i*step) mod capacity
    /// منسَّقًا D{length} — الأصفار البادئة محفوظة والثقافة ثابتة (Invariant)
    /// لأن الرمز معرَّف آلة يقرؤه الماسح لا نص عرض (اختبار الثقافة مثبَّت).
    /// الترتيب بلا تكرار داخل المحاولة الواحدة: الخطوة أولية مشتركة مع السعة
    /// فيُجول المسار الطبقة كلها قبل أن يعود لنقطته الأولى.</summary>
    public static string NextCandidate(long start, long step, long i, int length)
    {
        long index = (start + i * step) % Capacity(length);
        return index.ToString(new string('0', length), CultureInfo.InvariantCulture);
    }

    /// <summary>هل الرمز من توليد الإرث القديم (S + yyMMdd + 5 خانات = 12
    /// خانة تبدأ بـ S)؟ قاعدة دقيقة لا تخمين: هذا وحده نمط المولد القديم —
    /// لا يُصنَّف باركود مصانع (EAN-8/EAN-13 أرقام خالصة) ولا رمز أطول
    /// ولا حرف صغير by mistake. استُخدم في backfill سكربت Upgrade_25
    /// (LIKE 'S[0-9]×11' بطول 12) وتوأمها هنا للاختبارات والتدقيق.</summary>
    public static bool IsLegacyInternalCode(string? barcode)
    {
        if (string.IsNullOrEmpty(barcode) || barcode.Length != 12 || barcode[0] != 'S')
            return false;
        for (int i = 1; i < 12; i++)
            if (barcode[i] < '0' || barcode[i] > '9')
                return false;
        return true;
    }
}
