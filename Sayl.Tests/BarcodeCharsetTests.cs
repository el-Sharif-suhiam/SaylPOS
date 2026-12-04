using Common.Results;
using Microsoft.EntityFrameworkCore;
using Sayl.Core.Data;
using Sayl.Core.Services;
using Xunit;

namespace Sayl.Tests;

/// <summary>
/// المرحلة 5 — بوابة محارف الباركود: ما يُحفظ هو ما يُطبع ويُمسح، فالبوابة
/// عند الحفص تقبل ASCII المطبوع (32–126) حصرًا — رموز المصنع EAN/UPC/Code39/
/// Code128 كلها ضمنه فلا رمز شرعي يُرفض. المسار الحلّي متسامح عمدًا (الماسح
/// يرسل ما هو مخزَّن) — والطبع يحرس نفسه قبل الإرسال. مساعدتا الهروب
/// (ZPL سداسي وESC/POS ضع ال قوس) صرفتان وتُختبران حتّيًا هنا بلا طابعة:
/// هروب ZPL بالترتيب المقصود (_ أولًا كي لا تُعاد هروبة بادئات ‎_5x‎ المولَّدة)،
/// وهروب ESC/POS يضاعف '{' كي لا يفسد تبديل مجموعة B.
/// </summary>
public class BarcodeCharsetTests
{
    // ═══ أ) المدى الكامل 32–126 صالح — لا استثناء ولا حرف مطبوع مرفوض ═══

    [Fact]
    public void EveryPrintableAsciiChar_IsValid()
    {
        for (int c = 0x20; c <= 0x7E; c++)
        {
            string code = ((char)c).ToString();
            Assert.True(clsBarcodeCharset.IsValidPrintableAscii(code),
                $"محرف مطبوع مرفوض بالخطأ: U+{c:X4}");
        }
    }

    [Theory]
    [InlineData("\n")]      // LF
    [InlineData("\r")]      // CR
    [InlineData("\0")]      // NUL
    [InlineData("\t")]      // TAB
    [InlineData("\x1B")]    // ESC — محرف أوامر الطابعة نفسه
    [InlineData("\x7F")]    // DEL
    [InlineData("12\n34")]  // تحكم وسط الرمز
    [InlineData("12ع34")]   // عربية — خارج ASCII المطبوع
    [InlineData("café")]    // Latin-1
    [InlineData("😀")]      // خارج BMP حتى
    [InlineData("")]
    public void InvalidInputs_AreRejected(string? code)
        => Assert.False(clsBarcodeCharset.IsValidPrintableAscii(code));

    [Fact]
    public void Null_IsRejected()
        => Assert.False(clsBarcodeCharset.IsValidPrintableAscii(null));

    // ═══ ب) محارف الطابعة الخاصة صالحة عند الحفظ (مطبوعة) — الرفض عند
    // مسارات الطباعة حصرًا (طبقة واجهة المستخدم — موثقة لا مختبرة هنا) ═══

    [Theory]
    [InlineData("12^34")]
    [InlineData("12~34")]
    [InlineData("12_34")]
    [InlineData("AB-12_34")]
    public void PrinterMetachars_ArePrintable_StorageValid(string code)
        => Assert.True(clsBarcodeCharset.IsValidPrintableAscii(code));

    // ═══ ج) هروب ZPL: الخاص فقط يُهرَّب والباقي هوية بايت كاملة ═══

    [Theory]
    [InlineData("AB^CD", "AB_5ECD")]
    [InlineData("A~B", "A_7EB")]
    [InlineData("A_B", "A_5FB")]
    [InlineData("ABCD", "ABCD")]              // المسار الشائع: بلا تغيير إطلاقًا
    [InlineData("A^_B", "A_5E_5FB")]          // الترتيب: _ أولًا وإلا فسدت البادئات
    [InlineData("12^34~56_78", "12_5E34_7E56_5F78")]
    [InlineData("6280000000017", "6280000000017")] // EAN-13 مصانع: هوية كاملة
    public void EscapeZplFieldData_HexEscapesOnlySpecials(string input, string expected)
        => Assert.Equal(expected, clsBarcodeCharset.EscapeZplFieldData(input));

    [Fact]
    public void NeedsZplHexEscape_OnlyForSpecials()
    {
        Assert.False(clsBarcodeCharset.NeedsZplHexEscape("6280000000017"));
        Assert.False(clsBarcodeCharset.NeedsZplHexEscape("ABCD"));
        Assert.True(clsBarcodeCharset.NeedsZplHexEscape("A_B"));
        Assert.True(clsBarcodeCharset.NeedsZplHexEscape("A^B"));
        Assert.True(clsBarcodeCharset.NeedsZplHexEscape("A~B"));
    }

    // ═══ د) هروب ESC/POS: '{' يُضاعف كي لا يفسد تبديل مجموعة B ═══

    [Theory]
    [InlineData("{B12", "{{B12")]
    [InlineData("A{B{C", "A{{B{{C")]
    [InlineData("6280000000017", "6280000000017")] // بلا قوس: هوية كاملة
    [InlineData("0042", "0042")]
    public void EscapeEscPosCode_DoublesOnlyBraces(string input, string expected)
        => Assert.Equal(expected, clsBarcodeCharset.EscapeEscPosCode(input));

    // ═══ هـ) نص المتطلب العربي واحد لكل المسارات ═══

    [Fact]
    public void RequirementDescription_IsStableArabicText()
    {
        Assert.False(string.IsNullOrWhiteSpace(clsBarcodeCharset.RequirementDescription));
        Assert.Contains("ASCII", clsBarcodeCharset.RequirementDescription);
    }
}

/// <summary>
/// بوابة المحارف على مسارات الحفظ الحقيقية (قاعدة): إضافة باركود برمز
/// بتحكم أو برمز عربي → رفض صريح برسالة المتطلب، وبرمز مطبوع (حتى بمحارف
/// طابعة خاصة) → نجاح. حلّ نفس الرموز يبقى متسامحًا (لا بوابة حلّية).
/// </summary>
[Collection("database")]
public class BarcodeCharsetStorageTests
{
    private readonly DatabaseFixture _fx;
    public BarcodeCharsetStorageTests(DatabaseFixture fx) => _fx = fx;

    private async Task<TestSeed> SeedAsync(string marker)
    {
        await using var db = _fx.CreateContext();
        var seed = await TestSeed.SeedAsync(db, marker);
        await new clsProductService(db).EnsureProductUnitsSchemaAsync();
        return seed;
    }

    private async Task<int> BaseUnitIdAsync(int productId)
    {
        await using var db = _fx.CreateContext();
        return await db.ProductUnits.AsNoTracking()
            .Where(u => u.ProductId == productId && u.IsBase)
            .Select(u => u.ProductUnitId)
            .SingleAsync();
    }

    private async Task<Result<int>> AddBarcodeAsync(int productId, int unitId, string? code, int actorUserId)
    {
        await using var db = _fx.CreateContext();
        return await new clsProductService(db).AddProductBarcodeAsync(productId, unitId, code, actorUserId);
    }

    // ═══ أ) محرف تحكم وسط الرمز → رفض صريح برسالة المتطلب ═══

    [Fact]
    public async Task AddBarcode_WithControlChar_FailsNamingRequirement()
    {
        var seed = await SeedAsync($"bc-a-{Guid.NewGuid():N}"[..12]);
        int unit = await BaseUnitIdAsync(seed.ProductId);

        var r = await AddBarcodeAsync(seed.ProductId, unit, "12\n34", seed.UserId);

        Assert.False(r.IsSuccess);
        Assert.Contains("محارف غير مدعومة", r.Message);
        Assert.Contains("ASCII", r.Message); // نص المتطلب الموحد

        // صفر صفوف جديدة — الرفض قبل أي حفظ (منتج البذر يبدأ بلا صفوف باركود)
        await using var verify = _fx.CreateContext();
        Assert.Equal(0, await verify.ProductBarcodes.AsNoTracking()
            .Where(b => b.ProductId == seed.ProductId)
            .CountAsync());
    }

    // ═══ ب) رمز عربي (خارج ASCII المطبوع) → رفض صريح ═══

    [Fact]
    public async Task AddBarcode_WithArabicChar_FailsNamingRequirement()
    {
        var seed = await SeedAsync($"bc-b-{Guid.NewGuid():N}"[..12]);
        int unit = await BaseUnitIdAsync(seed.ProductId);

        var r = await AddBarcodeAsync(seed.ProductId, unit, "12ع34", seed.UserId);

        Assert.False(r.IsSuccess);
        Assert.Contains("محارف غير مدعومة", r.Message);
    }

    // ═══ ج) رمز مطبوع بمحارف طابعة خاصة → نجاح عند الحفظ (الرفض عند الطبع
    // حصرًا — طبقة واجهة المستخدم تحرس نفسها قبل الإرسال) ═══

    [Fact]
    public async Task AddBarcode_PrintableAscii_WithPrinterMetachars_Succeeds()
    {
        var seed = await SeedAsync($"bc-c-{Guid.NewGuid():N}"[..12]);
        int unit = await BaseUnitIdAsync(seed.ProductId);

        // شرطة وشرطة سفلية ومحرف قوس علوي — كلها مطبوعة فالبوابة تُمرّها
        // (لاحق منتج ثابت كي لا يتصادم مع صفوف القاعدة المشتركة)
        string code = "AB-12_34^" + seed.ProductId.ToString("D2");
        var r = await AddBarcodeAsync(seed.ProductId, unit, code, seed.UserId);

        Assert.True(r.IsSuccess, r.Message);
        await using var verify = _fx.CreateContext();
        var row = await verify.ProductBarcodes.AsNoTracking()
            .SingleAsync(b => b.ProductBarcodeId == r.Data!);
        Assert.Equal(code, row.Barcode); // حُفظ حرفيًا بلا تصفية صامتة
    }

    // ═══ د) الحلّ متسامح عمدًا: رمز مخزَّن يُحلّ كما هو بلا بوابة محارف ═══

    [Fact]
    public async Task Resolve_KeepsWorking_ForExistingValues_NoCharsetGate()
    {
        var seed = await SeedAsync($"bc-d-{Guid.NewGuid():N}"[..12]);
        int unit = await BaseUnitIdAsync(seed.ProductId);

        // رمز سليم فريد (لاحق عشوائي كي لا يتصادم مع صفوف القاعدة المشتركة —
        // قيمة ثابتة مثل 6280000000017 يستخدمها اختبار التوليد أيضًا) يُحلّ —
        // الدليل أن الحل بلا بوابة يبقى كما هو (لا تغيير مسار)
        string code = $"62{Guid.NewGuid():N}"[..12];
        var r = await AddBarcodeAsync(seed.ProductId, unit, code, seed.UserId);
        Assert.True(r.IsSuccess, r.Message);

        await using var db = _fx.CreateContext();
        var resolved = await new clsProductService(db).ResolveBarcodeAsync(code);
        Assert.True(resolved.IsSuccess, resolved.Message);
        Assert.Equal(seed.ProductId, resolved.Data!.ProductId);
    }
}
