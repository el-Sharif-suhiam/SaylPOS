using System.Globalization;
using Sayl.Core.Services;
using Xunit;

namespace Sayl.Tests;

/// <summary>
/// الترقية 26 — قواعد صيغة التسلسل الشهري YYYYMMNNNNNN في
/// clsInternalBarcodePolicy (نقية بلا قاعدة): فترة الشهر بمعنى توقيت
/// المتجر، 12 خانة رقمية، الأصفار البادئة محفوظة (نص لا رقم)، الثقافة
/// مثبتة Invariant لأن الرمز يقرؤه الماسح، وسقف التسلسل 999999 (النفاد
/// خطأ عمل لا التفاف)، والإرثي S+11 خانة لا يختلط بالشهري أبدًا.
/// </summary>
public class InternalBarcodePolicyTests
{
    // ══ 1) صياغة الفترة: YYYYMM بأصفار محفوظة وثقافة مثبتة ══

    [Fact]
    public void FormatPeriod_ZeroPadsMonth_AndUsesInvariant()
    {
        Assert.Equal("202601", clsInternalBarcodePolicy.FormatPeriod(2026, 1));
        Assert.Equal("202612", clsInternalBarcodePolicy.FormatPeriod(2026, 12));
        Assert.Equal("209911", clsInternalBarcodePolicy.FormatPeriod(2099, 11));
    }

    [Fact]
    public void FormatPeriod_RejectsOutOfRangeYear_AndMonth()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => clsInternalBarcodePolicy.FormatPeriod(1999, 6));
        Assert.Throws<ArgumentOutOfRangeException>(() => clsInternalBarcodePolicy.FormatPeriod(2100, 6));
        Assert.Throws<ArgumentOutOfRangeException>(() => clsInternalBarcodePolicy.FormatPeriod(2026, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => clsInternalBarcodePolicy.FormatPeriod(2026, 13));
    }

    // ══ 2) التحقق من الفترة: 6 أرقام وشهر 01-12 وسنة في المدى ══

    [Fact]
    public void IsValidPeriod_AcceptsValid_RejectsMalformed()
    {
        Assert.True(clsInternalBarcodePolicy.IsValidPeriod("202612"));
        Assert.True(clsInternalBarcodePolicy.IsValidPeriod("200001"));
        Assert.False(clsInternalBarcodePolicy.IsValidPeriod("202613")); // شهر 13
        Assert.False(clsInternalBarcodePolicy.IsValidPeriod("202600")); // شهر 00
        Assert.False(clsInternalBarcodePolicy.IsValidPeriod("199912")); // سنة خارج المدى
        Assert.False(clsInternalBarcodePolicy.IsValidPeriod("2026120")); // 7 خانات
        Assert.False(clsInternalBarcodePolicy.IsValidPeriod("20261"));  // 5 خانات
        Assert.False(clsInternalBarcodePolicy.IsValidPeriod("20261a")); // حرف
        Assert.False(clsInternalBarcodePolicy.IsValidPeriod(""));       // فارغة
        Assert.False(clsInternalBarcodePolicy.IsValidPeriod(null));     // null
    }

    // ══ 3) بناء الرمز: فترة + تسلسل بأصفاره = 12 خانة ══

    [Fact]
    public void BuildBarcode_FirstOfMonth_IsPeriodPlus000001()
    {
        Assert.Equal("202612000001", clsInternalBarcodePolicy.BuildBarcode("202612", 1));
    }

    [Fact]
    public void BuildBarcode_LeadingZerosOfSequence_Preserved()
    {
        Assert.Equal("202612000042", clsInternalBarcodePolicy.BuildBarcode("202612", 42));
        Assert.Equal("202612099999", clsInternalBarcodePolicy.BuildBarcode("202612", 99_999));
    }

    [Fact]
    public void BuildBarcode_AtMaxSequence_IsTwelveDigits()
    {
        string code = clsInternalBarcodePolicy.BuildBarcode("202612", clsInternalBarcodePolicy.MaxSequence);
        Assert.Equal("202612999999", code);
        Assert.Equal(12, code.Length);
    }

    [Fact]
    public void BuildBarcode_RejectsZeroSequence_AboveMax_AndBadPeriod()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => clsInternalBarcodePolicy.BuildBarcode("202612", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => clsInternalBarcodePolicy.BuildBarcode("202612", 1_000_000));
        Assert.Throws<ArgumentOutOfRangeException>(() => clsInternalBarcodePolicy.BuildBarcode("20261", 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => clsInternalBarcodePolicy.BuildBarcode("سنة", 1));
    }

    // ══ 4) الثوابت المسمّاة: 12 خانة = 6+6 والسقف 999999 ══

    [Fact]
    public void PolicyConstants_LengthsAndCap_MatchSpecification()
    {
        Assert.Equal(12, clsInternalBarcodePolicy.BarcodeLength);
        Assert.Equal(6, clsInternalBarcodePolicy.PeriodDigits);
        Assert.Equal(6, clsInternalBarcodePolicy.SequenceDigits);
        Assert.Equal(999_999, clsInternalBarcodePolicy.MaxSequence);
        Assert.Equal(12, clsInternalBarcodePolicy.PeriodDigits + clsInternalBarcodePolicy.SequenceDigits);
    }

    // ══ 5) الإرثي: S + 11 خانة يُميَّز بدقة — والشهري لا يُصنَّف إرثيًا ══

    [Fact]
    public void IsLegacyInternalCode_LegacyPatternOnly()
    {
        Assert.True(clsInternalBarcodePolicy.IsLegacyInternalCode("S26010100001")); // إرثي فعلي
        Assert.False(clsInternalBarcodePolicy.IsLegacyInternalCode("202612000001")); // شهري جديد
        Assert.False(clsInternalBarcodePolicy.IsLegacyInternalCode("S2601010000"));  // 11 خانة
        Assert.False(clsInternalBarcodePolicy.IsLegacyInternalCode("S260101000012")); // 13 خانة
        Assert.False(clsInternalBarcodePolicy.IsLegacyInternalCode("123456789012")); // رقمي خالص (مصنع)
        Assert.False(clsInternalBarcodePolicy.IsLegacyInternalCode("X26010100001")); // بادئة أخرى
        Assert.False(clsInternalBarcodePolicy.IsLegacyInternalCode(""));
        Assert.False(clsInternalBarcodePolicy.IsLegacyInternalCode(null));
    }
}
