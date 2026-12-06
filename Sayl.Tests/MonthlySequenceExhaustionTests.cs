using Common.Results;
using Microsoft.EntityFrameworkCore;
using Sayl.Core.Services;
using Xunit;

namespace Sayl.Tests;

/// <summary>
/// حارس «التسلسل الملتزم لا يُعاد استخدامه» عند حدود الشهر:
/// عدّاد الفترة (dbo.BarcodeNumberCounters.LastNumber) هو آخر رقم
/// التُزم فعليًا. إذا بلغ السقف 999999 فالشهر منتهٍ — حتى لو غاب صف
/// الباركود YYYYMM999999 (حذف خارجي أو تلف بيانات): لا يجوز إعادة
/// إصدار 999999 ولا تخصيص رقم أدنى منه.
///
/// العزل كسائر اختبارات التوليد: شهور اصطناعية (2090-01/02) لا
/// تستخدمها بقية الاختبارات، والحقن عبر periodDate.
/// </summary>
[Collection("database")]
public class MonthlySequenceExhaustionTests
{
    private readonly DatabaseFixture _fx;
    public MonthlySequenceExhaustionTests(DatabaseFixture fx) => _fx = fx;

    // ───────────────── أدوات مساعدة (نمط InternalBarcodeGenerationTests) ─────────────────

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

    private async Task<Result<int>> GenerateAsync(int productId, int unitId, int actorUserId,
        DateOnly periodDate)
    {
        await using var db = _fx.CreateContext();
        return await new clsProductService(db).GenerateInternalBarcodeAsync(
            productId, unitId, actorUserId, periodDate: periodDate);
    }

    /// <summary>قيمة العدّاد الخام؛ null يعني أن صف الشهر غير موجود أصلًا.</summary>
    private async Task<int?> CounterLastNumberAsync(string period)
    {
        await using var db = _fx.CreateContext();
        return await db.BarcodeNumberCounters.AsNoTracking()
            .Where(c => c.Period == period)
            .Select(c => (int?)c.LastNumber)
            .SingleOrDefaultAsync();
    }

    /// <summary>ضبط عدّاد فترة على قيمة (محاكاة شهر على السقف) بكتابة مباشرة.</summary>
    private async Task SetCounterAsync(string period, int value)
    {
        await using var db = _fx.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync($@"
IF EXISTS (SELECT 1 FROM dbo.BarcodeNumberCounters WHERE Period = {period})
    UPDATE dbo.BarcodeNumberCounters SET LastNumber = {value} WHERE Period = {period}
ELSE
    INSERT INTO dbo.BarcodeNumberCounters (Period, LastNumber) VALUES ({period}, {value})");
    }

    /// <summary>عدد صفوف الباركود في الفترة (أي حالة، يدوي أو مولَّد).</summary>
    private async Task<int> PeriodRowCountAsync(string period)
    {
        await using var db = _fx.CreateContext();
        return await db.ProductBarcodes.AsNoTracking()
            .CountAsync(b => b.Barcode.StartsWith(period));
    }

    private async Task<int> PeriodGeneratedCountAsync(string period)
    {
        await using var db = _fx.CreateContext();
        return await db.ProductBarcodes.AsNoTracking()
            .CountAsync(b => b.Barcode.StartsWith(period) && b.IsGenerated);
    }

    private static DateOnly SynthDate((int Year, int Month) p) => new(p.Year, p.Month, 15);
    private static string SynthPeriod((int Year, int Month) p) =>
        clsInternalBarcodePolicy.FormatPeriod(p.Year, p.Month);

    // ═══ 1) العدّاد على السقف وصف 999999 غائب: نفاد صريح — لا إعادة إصدار ═══

    [Fact]
    public async Task CounterAtMax_WithMissingMaxRow_ExhaustsInsteadOfReissuing()
    {
        var seed = await SeedAsync($"mse-a-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);
        var synth = (Year: 2090, Month: 1);
        string period = SynthPeriod(synth);
        string maxCode = period + "999999";

        // الحالة المعطوبة: العدّاد يقول «آخر رقم ملتزم = 999999» لكن صفه غائب.
        await SetCounterAsync(period, (int)clsInternalBarcodePolicy.MaxSequence);

        // تمهيد الفرضية: لا صف للشهر أصلًا — ولا سيما 999999.
        Assert.Equal((int)clsInternalBarcodePolicy.MaxSequence, await CounterLastNumberAsync(period));
        Assert.Equal(0, await PeriodRowCountAsync(period));

        var r = await GenerateAsync(seed.ProductId, baseUnit, seed.UserId, SynthDate(synth));

        // نفاد عمل صريح — الرسالة تسمّي السقف، ولا رمز ناجح (لا 999999 ولا أدنى).
        Assert.False(r.IsSuccess,
            $"يجب أن يفشل التوليد عند عدّاد 999999؛ أعاد النجاح برمز: {maxCode} (Data={r.Data})");
        Assert.Contains("999999", r.Message);

        // العدّاد لا يُستهلك ولا يُعاد كتابته إلى قيمة أخرى.
        Assert.Equal((int)clsInternalBarcodePolicy.MaxSequence, await CounterLastNumberAsync(period));

        // لا صف جديد في الفترة: لا إعادة لـ 999999، ولا التفاف إلى 000001،
        // ولا أي تسلسل أدنى من العدّاد الملتزم.
        Assert.Equal(0, await PeriodRowCountAsync(period));
        Assert.Equal(0, await PeriodGeneratedCountAsync(period));
    }

    // ═══ 2) أول استخدام للشهر (صف العدّاد غائب) يعمل كما هو: 000001 ═══

    [Fact]
    public async Task CounterRowAbsent_FirstUse_Allocates000001AndCreatesCounter()
    {
        var seed = await SeedAsync($"mse-b-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);
        var synth = (Year: 2090, Month: 2);
        string period = SynthPeriod(synth);

        // شهر بكر: صف العدّاد غير موجود إطلاقًا (لا مجرد قيمة صفر).
        Assert.True((await CounterLastNumberAsync(period)) is null,
            "صف عدّاد الشهر يجب ألا يكون موجودًا قبل أول تخصيص.");

        var r = await GenerateAsync(seed.ProductId, baseUnit, seed.UserId, SynthDate(synth));
        Assert.True(r.IsSuccess, r.Message);

        await using var db = _fx.CreateContext();
        var row = await db.ProductBarcodes.AsNoTracking()
            .SingleAsync(b => b.ProductBarcodeId == r.Data);
        Assert.Equal(period + "000001", row.Barcode);
        Assert.True(row.IsGenerated);
        Assert.Equal(1, await CounterLastNumberAsync(period));
    }
}
