using Sayl.Core.Services;
using Xunit;

namespace Sayl.Tests;

/// <summary>
/// 📖 سياسة التوليد الداخلي (clsInternalBarcodePolicy) — اختبارات حتّة بلا
/// قاعدة: حدود الصعود بالضبط عند عتبة 60% لكل طبقة (4→5→6→7→8)، والنفاد
/// الصريح على 8 بلا رمز 9 خانات، وتنسيق الأصفار البادئة محايد الثقافة،
/// والخطوة الأولية المشتركة (فردية وغير مضروبة في 5) بجولة كاملة بلا تكرار
/// مرشَّح في المحاولة الواحدة، وقاعدة تمييز الإرث الدقيقة (S + 11 رقمًا
/// = 12 خانة) التي لا تصنّف باركود مصانع رقميًا داخليًا بالخطأ.
/// (الصعودان 6→7 و7→8 على قاعدة حقيقية نقصان ببذر 600 ألف/6 ملايين صف —
/// المعادلة واحدة مُثبتة هنا بالحدود الصريحة وعلى القاعدة في 4→5 و5→6.)
/// </summary>
public class InternalBarcodePolicyTests
{
    // ═══ أ) حدود الصعود بالضبط عند 60% لكل طبقة ═══

    [Theory]
    [InlineData(0, 0, 0, 0, 4)]                 // قاعدة جديدة: أقصر طبقة حصرًا
    [InlineData(5999, 0, 0, 0, 4)]              // 59.99% من طبقة 4: لم يصعد
    [InlineData(6000, 0, 0, 0, 5)]              // 60% بالضبط: صعود 4→5
    [InlineData(9000, 0, 0, 0, 5)]              // فوق العتبة أكثر: يبقى 5
    [InlineData(9999, 59999, 0, 0, 5)]          // طبقة 4 ممتلئة كاملةً: 5
    [InlineData(9999, 60000, 0, 0, 6)]          // 60% من طبقة 5: صعود 5→6
    [InlineData(9999, 99999, 599999, 0, 6)]     // 59.999% من طبقة 6: لم يصعد
    [InlineData(9999, 99999, 600000, 0, 7)]     // 60% من طبقة 6: صعود 6→7
    [InlineData(9999, 99999, 999999, 5999999, 7)]  // 59.999% من طبقة 7
    [InlineData(9999, 99999, 999999, 6000000, 8)]  // 60% من طبقة 7: صعود 7→8
    [InlineData(9999, 99999, 999999, 9999999, 8)]  // الصعود يتوقف عند 8 مطلقًا
    public void ChooseTierLength_EscalatesExactlyAt60Percent(
        decimal occ4, decimal occ5, decimal occ6, decimal occ7, int expected)
    {
        Assert.Equal(expected, clsInternalBarcodePolicy.ChooseTierLength(occ4, occ5, occ6, occ7));
    }

    // ═══ ب) النفاد: على 8 فقط — ولا رمز 9 خانات في التصميم أصلًا ═══

    [Fact]
    public void IsNamespaceExhausted_OnlyAtFullCapacity()
    {
        Assert.True(clsInternalBarcodePolicy.IsNamespaceExhausted(8, 100_000_000));
        Assert.False(clsInternalBarcodePolicy.IsNamespaceExhausted(8, 99_999_999));
        Assert.True(clsInternalBarcodePolicy.IsNamespaceExhausted(4, 10_000)); // طبقة ممتلئة
        Assert.False(clsInternalBarcodePolicy.IsNamespaceExhausted(4, 9_999));
    }

    [Fact]
    public void Capacity_MatchesPolicy_ThrowsOutside4To8()
    {
        Assert.Equal(10_000L, clsInternalBarcodePolicy.Capacity(4));
        Assert.Equal(100_000L, clsInternalBarcodePolicy.Capacity(5));
        Assert.Equal(1_000_000L, clsInternalBarcodePolicy.Capacity(6));
        Assert.Equal(10_000_000L, clsInternalBarcodePolicy.Capacity(7));
        Assert.Equal(100_000_000L, clsInternalBarcodePolicy.Capacity(8));
        Assert.Throws<ArgumentOutOfRangeException>(() => clsInternalBarcodePolicy.Capacity(3));
        Assert.Throws<ArgumentOutOfRangeException>(() => clsInternalBarcodePolicy.Capacity(9));
    }

    // ═══ ج) الأصفار البادئة جزء من الرمز — نص لا رقم ═══

    [Theory]
    [InlineData(0, 4, "0000")]
    [InlineData(42, 4, "0042")]
    [InlineData(42, 6, "000042")]
    [InlineData(9_999, 4, "9999")]
    [InlineData(99_999_999, 8, "99999999")]
    public void NextCandidate_PreservesLeadingZeros(long index, int length, string expected)
    {
        Assert.Equal(expected, clsInternalBarcodePolicy.NextCandidate(index, 1, 0, length));
    }

    // ═══ د) المسار المُوجَّه: بداية داخل المدى وخطوة أولية مشتركة (فردية
    // وغير مضروبة في 5) — بجولة كاملة بلا تكرار مرشَّح ═══

    [Fact]
    public void DrawStartAndStep_StepIsCoprimeWithCapacity()
    {
        foreach (int length in new[] { 4, 5, 6, 7, 8 })
        {
            long capacity = clsInternalBarcodePolicy.Capacity(length);
            for (int draw = 0; draw < 50; draw++)
            {
                var (start, step) = clsInternalBarcodePolicy.DrawStartAndStep(length);
                Assert.InRange(start, 0, capacity - 1);
                Assert.InRange(step, 1, capacity - 1);
                Assert.NotEqual(0, step % 2); // فردية (أولية مشتركة مع 2^L)
                Assert.NotEqual(0, step % 5); // غير مضروبة في 5 (أولية مع 5^L)
            }
        }
    }

    /// <summary>حقن حتمي: نفس المسار يُعاد بالضبط (الاختبارات والتصحيح).</summary>
    [Fact]
    public void DrawStartAndStep_HonorsInjectedSource()
    {
        var (start, step) = clsInternalBarcodePolicy.DrawStartAndStep(4,
            max => max switch { 10_000 => 42L, _ => 2L });
        Assert.Equal(42, start);
        Assert.Equal(3, step); // 2+1 = 3: فردية وغير مضروبة في 5
    }

    /// <summary>جولة كاملة في طبقة 4 بمسار مضمون الأولية (خطوة 3): المسار
    /// يمر بكل 10,000 مرشَّح بلا تكرار واحد (الخطوة الأولية المشتركة مع
    /// 10^4 = تعليمة كاملة full cycle) — فلا مرشَّح يُفحص مرتين في محاولة
    /// تخصيص واحدة، وأول سقف الفحص العملي (1000) كله مميز كذلك.</summary>
    [Fact]
    public void Traversal_FullCycleWithoutRepeats()
    {
        const int length = 4;
        long capacity = clsInternalBarcodePolicy.Capacity(length);

        // بداية/خطوة محقونة أوليتان مؤكدتان (2+1 = 3: فردية وغير مضروبة في 5)
        var (start, step) = clsInternalBarcodePolicy.DrawStartAndStep(length,
            max => max switch { 10_000 => 1_337L, _ => 2L });

        var full = new HashSet<string>();
        for (long i = 0; i < capacity; i++)
            full.Add(clsInternalBarcodePolicy.NextCandidate(start, step, i, length));
        Assert.Equal((int)capacity, full.Count); // 10,000 مرشَّحًا فريدًا — جولة كاملة

        // وسقف الفحص العملي (1000) بلا تكرار — أول أي إعادة سحب
        var firstProbes = new HashSet<string>();
        for (long i = 0; i < clsInternalBarcodePolicy.MaxCandidateProbes; i++)
            firstProbes.Add(clsInternalBarcodePolicy.NextCandidate(start, step, i, length));
        Assert.Equal(clsInternalBarcodePolicy.MaxCandidateProbes, firstProbes.Count);
    }

    // ═══ هـ) تمييز الإرث الدقيق: S + 11 رقمًا حصرًا — لا تصنيف خاطئ لرموز
    // المصانع (أرقام خالصة) ولا لأطوال أخرى ولا لحرف صغير ═══

    [Theory]
    [InlineData("S26120300001", true)]    // نمط المولّد القديم بالضبط
    [InlineData("S00000000000", true)]    // أصفار: نص لا رقم
    [InlineData("12345678", false)]       // EAN-8 مصانع: أرقام خالصة بلا S
    [InlineData("6280000000017", false)]  // EAN-13 مصانع
    [InlineData("S261203000011", false)]  // 13 خانة: ليس نمط المولّد
    [InlineData("S2612030000", false)]    // 11 خانة: قصير
    [InlineData("s26120300001", false)]   // حرف صغير: ليس نمطه
    [InlineData("S2612030000A", false)]   // خانة غير رقمية
    [InlineData("", false)]
    [InlineData("S", false)]
    public void IsLegacyInternalCode_PrecisePatternOnly(string code, bool expected)
    {
        Assert.Equal(expected, clsInternalBarcodePolicy.IsLegacyInternalCode(code));
    }

    [Fact]
    public void IsLegacyInternalCode_NullIsFalse()
    {
        Assert.False(clsInternalBarcodePolicy.IsLegacyInternalCode(null));
    }

    // ═══ و) الثوابت مسمّاة في مكان واحد — العتبة 0.60 لا رقم سحري منثور ═══

    [Fact]
    public void EscalationThreshold_IsTheNamedPolicyValue()
    {
        Assert.Equal(0.60m, clsInternalBarcodePolicy.EscalationThreshold);
        Assert.Equal(1000, clsInternalBarcodePolicy.MaxCandidateProbes);
    }
}
