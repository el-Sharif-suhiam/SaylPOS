using System.Globalization;
using Common.Results;
using Microsoft.EntityFrameworkCore;
using Sayl.Core.Data;
using Sayl.Core.Models;
using Sayl.Core.Services;
using Xunit;

namespace Sayl.Tests;

/// <summary>
/// الترقية 26 — التوليد الداخلي بالتسلسل الشهري YYYYMMNNNNNN
/// (clsInternalBarcodePolicy): 12 خانة رقمية دائمًا = YYYYMM بمعنى توقيت
/// المتجر (لا UTC) + 6 خانات تسلسل تبدأ 000001 وتُصفَّر مع كل شهر. التخصيص
/// ذرّي: قفل تطبيقي بمفتاح الشهر ('BarcodeNumber:YYYYMM') بمالك المعاملة +
/// صف عدّاد لكل شهر (dbo.BarcodeNumberCounters) + دفعة SQL واحدة تجمع
/// القراءة والبحث الحر وتحديث العدّاد، ثم إدراج الصف IsGenerated = 1 في
/// المعاملة نفسها — تراجع الإدراج يتراجع معه العدّاد. المشغول بأي حالة
/// (يدوي/معطَّل/إرثي) يُتخطى ولا يُساق عليه رمز، والنفاد عند 999999 خطأ
/// صريح لا التفاف. نمط ProductBarcodeServiceTests: سياق جديد لكل عملية
/// وبذر مرجعي عبر TestSeed.
/// </summary>
[Collection("database")]
public class InternalBarcodeGenerationTests
{
    private readonly DatabaseFixture _fx;
    public InternalBarcodeGenerationTests(DatabaseFixture fx) => _fx = fx;

    // ───────────────── أدوات مساعدة (نمط ProductBarcodeServiceTests) ─────────────────

    private async Task<TestSeed> SeedAsync(string marker)
    {
        await using var db = _fx.CreateContext();
        var seed = await TestSeed.SeedAsync(db, marker);
        await new clsProductService(db).EnsureProductUnitsSchemaAsync();
        return seed;
    }

    /// <summary>معرف صف أساس منتج (حارس الترحيل يكمله دائمًا).</summary>
    private async Task<int> BaseUnitIdAsync(int productId)
    {
        await using var db = _fx.CreateContext();
        return await db.ProductUnits.AsNoTracking()
            .Where(u => u.ProductId == productId && u.IsBase)
            .Select(u => u.ProductUnitId)
            .SingleAsync();
    }

    /// <summary>منتج ثانٍ عبر مسار الإنتاج (AddNewProductAsync) — ينشئ صف
    /// الأساس معه فبوابات التوليد تعمل كما هي.</summary>
    private async Task<int> CreateProductAsync(TestSeed actor, string name)
    {
        await using var db = _fx.CreateContext();
        var r = await new clsProductService(db).AddNewProductAsync(new Common.DTOs.DtoProduct
        {
            Name = name,
            Unit = "قطعة",
            Type = "stock",
            BasePrice = 15m,
            CostPrice = 5m
        }, actor.UserId);
        Assert.True(r.IsSuccess, r.Message);
        return r.Data!;
    }

    /// <summary>وحدة إدخال بديلة عبر مسار الإنتاج (AddProductUnitAsync).</summary>
    private async Task<int> AddAltUnitAsync(TestSeed seed, string name, decimal factor)
    {
        await using var db = _fx.CreateContext();
        var r = await new clsProductService(db).AddProductUnitAsync(
            seed.ProductId, name, factor, seed.UserId);
        Assert.True(r.IsSuccess, r.Message);
        return r.Data!;
    }

    /// <summary>فترة الشهر الحالية بمعنى المتجر (التوقيت المنشور للرَن +3
    /// ثابت) — مصدرها نفس اشتقاق الإنتاج: ساعة SQL + GetStoreToday.
    /// يُستخدم في اختبار الاشتقاق الحقيقي حصرًا؛ بقية الاختبارات تعزل
    /// عدّاداتها بشهور اصطناعية (انظر NextSyntheticPeriod).</summary>
    private static async Task<string> CurrentPeriodAsync(SaylDbContext db)
    {
        var clock = new clsStoreClockService(db);
        DateTime nowUtc = await clock.GetUtcNowAsync(db);
        DateOnly storeToday = clock.GetStoreToday(nowUtc);
        return clsInternalBarcodePolicy.FormatPeriod(storeToday.Year, storeToday.Month);
    }

    /// <summary>العزل: كل اختبار يستخدم سنة اصطناعية فريدة ثابتة (2001..2010)
    /// عبر الحقن الاختباري periodDate المقرر في المولّد لهذا الغرض — بلا حالة
    /// مشتركة بين الاختبارات فلا اعتماد على ترتيب الرَن ولا توازٍ. الأشهر
    /// داخل مدى السياسة (2000..2099) ولا ينتجها التطبيق أصلًا فلا تتصادم
    /// مع بيانات حقيقية. التاريخ الوسطي (15) يبتعد عن حواف الشهر.</summary>
    private static DateOnly SynthDate((int Year, int Month) p) => new(p.Year, p.Month, 15);
    private static string SynthPeriod((int Year, int Month) p) =>
        clsInternalBarcodePolicy.FormatPeriod(p.Year, p.Month);

    private async Task<Result<int>> GenerateAsync(int productId, int unitId, int actorUserId,
        int maxAttempts = 3, DateOnly? periodDate = null)
    {
        await using var db = _fx.CreateContext();
        return await new clsProductService(db).GenerateInternalBarcodeAsync(
            productId, unitId, actorUserId, maxAttempts, periodDate);
    }

    private async Task<Result<int>> AddBarcodeAsync(int productId, int unitId, string? code, int actorUserId)
    {
        await using var db = _fx.CreateContext();
        return await new clsProductService(db).AddProductBarcodeAsync(productId, unitId, code, actorUserId);
    }

    /// <summary>قراءة المرآة الإرثية (Products.Barcode) خامًا من القاعدة.</summary>
    private async Task<string?> MirrorAsync(int productId)
    {
        await using var db = _fx.CreateContext();
        return await db.Products.AsNoTracking()
            .Where(p => p.ProductId == productId)
            .Select(p => p.Barcode)
            .SingleAsync();
    }

    /// <summary>قيمة عدّاد فترة (0 إن غاب الصف).</summary>
    private async Task<long> CounterValueAsync(string period)
    {
        await using var db = _fx.CreateContext();
        int v = await db.BarcodeNumberCounters.AsNoTracking()
            .Where(c => c.Period == period)
            .Select(c => c.LastNumber)
            .FirstOrDefaultAsync();
        return v;
    }

    /// <summary>ضبط عدّاد فترة على قيمة (اختبارات السقف) — كتابة مباشرة
    /// خارج الخدمة بمحاكاة شهر شارف النفاد.</summary>
    private async Task SetCounterAsync(string period, int value)
    {
        await using var db = _fx.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync($@"
IF EXISTS (SELECT 1 FROM dbo.BarcodeNumberCounters WHERE Period = {period})
    UPDATE dbo.BarcodeNumberCounters SET LastNumber = {value} WHERE Period = {period}
ELSE
    INSERT INTO dbo.BarcodeNumberCounters (Period, LastNumber) VALUES ({period}, {value})");
    }

    /// <summary>شكل الرمز الشهري: 12 خانة رقمية خالصة تبدأ بفترة الشهر —
    /// الأصفار البادئة محفوظة (نص لا رقم) والأرقام ASCII حصرًا كي يقرأه
    /// أي ماسح Code128.</summary>
    private static void AssertMonthlyShape(string code, string period)
    {
        Assert.Equal(12, code.Length);
        Assert.StartsWith(period, code, StringComparison.Ordinal);
        Assert.All(code, c => Assert.True(c is >= '0' and <= '9', $"غير ASCII رقمي: {c}"));
    }

    // ═══ a) أول تخصيص في شهر جديد يبدأ 000001 (عزلة بشهر اصطناعي) ═══

    [Fact]
    public async Task Generate_FirstAllocation_FreshMonth_StartsAt000001()
    {
        var seed = await SeedAsync($"mb-a-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);
        var synth = (Year: 2001, Month: 6);
        string period = SynthPeriod(synth);
        await using (var db = _fx.CreateContext())
            Assert.Equal(0, await CounterValueAsync(period)); // شهر بكر: لا عدّاد

        var r = await GenerateAsync(seed.ProductId, baseUnit, seed.UserId,
            periodDate: SynthDate(synth));
        Assert.True(r.IsSuccess, r.Message);

        await using (var verify = _fx.CreateContext())
        {
            var row = await verify.ProductBarcodes.AsNoTracking()
                .SingleAsync(b => b.ProductBarcodeId == r.Data);
            AssertMonthlyShape(row.Barcode, period);
            Assert.Equal(period + "000001", row.Barcode); // أول تخصيص = 000001
            Assert.True(row.IsGenerated); // التصنيف المخزَّن لا شكل الرمز
            Assert.True(row.IsActive);
            Assert.Equal(1, await CounterValueAsync(period)); // العدّاد التزم
        }

        // المرآة الإرثية وُجهت للرمز الجديد (منتج بلا باركود سابق)
        string barcode;
        await using (var mirrorDb = _fx.CreateContext())
            barcode = await mirrorDb.ProductBarcodes.AsNoTracking()
                .Where(b => b.ProductBarcodeId == r.Data)
                .Select(b => b.Barcode)
                .SingleAsync();
        Assert.Equal(await MirrorAsync(seed.ProductId), barcode);
    }

    // ═══ a2) الفترة مشتقة من توقيت المتجر المحلي لا UTC (بلا حقن) ═══

    [Fact]
    public async Task Generate_PeriodDerivedFromStoreClock_NoInjection()
    {
        var seed = await SeedAsync($"mb-a2-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);

        await using (var db = _fx.CreateContext())
        {
            string period = await CurrentPeriodAsync(db);
            long before = await CounterValueAsync(period);

            var r = await new clsProductService(db).GenerateInternalBarcodeAsync(
                seed.ProductId, baseUnit, seed.UserId); // الإنتاج: periodDate=null
            Assert.True(r.IsSuccess, r.Message);

            var row = await db.ProductBarcodes.AsNoTracking()
                .SingleAsync(b => b.ProductBarcodeId == r.Data);
            AssertMonthlyShape(row.Barcode, period); // فترة يوم المتجر الحقيقي
            Assert.True(row.IsGenerated);
            // العدّاد تقدّم +1 من أي قيمة كانت (عزلًا عن ترتيب الرَن)
            Assert.Equal(before + 1, await CounterValueAsync(period));
        }
    }

    // ═══ b) التخصيصات تتصاعد: 000001 ثم 000002 — تسلسل واحد بين المنتجات ═══

    [Fact]
    public async Task Generate_SequenceIncrements_AndSharedAcrossProducts()
    {
        var seed = await SeedAsync($"mb-b-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);
        int other = await CreateProductAsync(seed, $"mb-b2-{Guid.NewGuid():N}"[..20]);
        int otherBase = await BaseUnitIdAsync(other);
        var synth = (Year: 2002, Month: 6);
        string period = SynthPeriod(synth);

        var r1 = await GenerateAsync(seed.ProductId, baseUnit, seed.UserId,
            periodDate: SynthDate(synth));
        var r2 = await GenerateAsync(other, otherBase, seed.UserId,
            periodDate: SynthDate(synth)); // منتج آخر نفس الشهر
        Assert.True(r1.IsSuccess, r1.Message);
        Assert.True(r2.IsSuccess, r2.Message);

        await using var verify = _fx.CreateContext();
        string c1 = (await verify.ProductBarcodes.AsNoTracking()
            .SingleAsync(b => b.ProductBarcodeId == r1.Data)).Barcode;
        string c2 = (await verify.ProductBarcodes.AsNoTracking()
            .SingleAsync(b => b.ProductBarcodeId == r2.Data)).Barcode;

        Assert.Equal(period + "000001", c1);
        Assert.Equal(period + "000002", c2); // تسلسل واحد للقاعدة كلها (لا لكل منتج)
        Assert.Equal(2, await CounterValueAsync(period));
    }

    // ═══ c) تحوّل الشهر: عدّاد مستقل — الشهر الجديد يبدأ 000001 ═══

    [Fact]
    public async Task Generate_MonthTransition_IndependentCounters_NewMonthStartsAt000001()
    {
        var seed = await SeedAsync($"mb-c-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);
        var monthA = (Year: 2003, Month: 1);
        // الشهر التالي لتقويم الفترة A (حتى ديسمبر يلتف ليناير بسنة جديدة)
        int nextYear = monthA.Month == 12 ? monthA.Year + 1 : monthA.Year;
        int nextMonth = monthA.Month == 12 ? 1 : monthA.Month + 1;
        var monthB = (nextYear, nextMonth);

        // شهر A: تخصيصان (000001، 000002)
        Assert.True((await GenerateAsync(seed.ProductId, baseUnit, seed.UserId,
            periodDate: SynthDate(monthA))).IsSuccess);
        Assert.True((await GenerateAsync(seed.ProductId, baseUnit, seed.UserId,
            periodDate: SynthDate(monthA))).IsSuccess);

        // شهر B: يبدأ من 000001 لا 000003
        var next = await GenerateAsync(seed.ProductId, baseUnit, seed.UserId,
            periodDate: SynthDate(monthB));
        Assert.True(next.IsSuccess, next.Message);

        await using var verify = _fx.CreateContext();
        string periodB = SynthPeriod(monthB);
        var row = await verify.ProductBarcodes.AsNoTracking()
            .SingleAsync(b => b.ProductBarcodeId == next.Data);
        AssertMonthlyShape(row.Barcode, periodB);
        Assert.Equal(periodB + "000001", row.Barcode); // تصفير شهري لا استمرار
        Assert.Equal(1, await CounterValueAsync(periodB)); // عدّاد مستقل

        // وشهر A لم يُلمس
        Assert.Equal(2, await CounterValueAsync(SynthPeriod(monthA)));
    }

    // ═══ d) اليدوي المطابق للصيغة يبقى يدويًا ويُتخطى — لا يُساق عليه رمز ═══

    [Fact]
    public async Task ExternalTwelveDigitMatchingMonthlyShape_StaysExternal_AndIsSkipped()
    {
        var seed = await SeedAsync($"mb-d-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);
        var synth = (Year: 2004, Month: 6);
        string period = SynthPeriod(synth);

        // يدوي 12 خانة بالصيغة الشهرية نفسها (أول تخصيص متوقع) — إدخال بشر
        await using (var db = _fx.CreateContext())
        {
            var add = await new clsProductService(db).AddProductBarcodeAsync(
                seed.ProductId, baseUnit, period + "000001", seed.UserId);
            Assert.True(add.IsSuccess, add.Message);

            var row = await db.ProductBarcodes.AsNoTracking()
                .SingleAsync(b => b.ProductBarcodeId == add.Data);
            Assert.False(row.IsGenerated); // التصنيف من الإدخال لا من الشكل
        }

        // التوليد يتخطى القيمة اليدوية المشغولة — يأخذ 000002
        var gen = await GenerateAsync(seed.ProductId, baseUnit, seed.UserId,
            periodDate: SynthDate(synth));
        Assert.True(gen.IsSuccess, gen.Message);
        await using (var verify = _fx.CreateContext())
        {
            var row = await verify.ProductBarcodes.AsNoTracking()
                .SingleAsync(b => b.ProductBarcodeId == gen.Data);
            Assert.Equal(period + "000002", row.Barcode);
            Assert.True(row.IsGenerated);
            Assert.Equal(2, await CounterValueAsync(period));
        }
    }

    // ═══ e) النفاد: عدّاد على السقف = خطأ صريح — لا التفاف ولا استهلاك ═══

    [Fact]
    public async Task Generate_MonthExhausted_ExplicitError_NoWraparound_CounterUnconsumed()
    {
        var seed = await SeedAsync($"mb-e-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);
        var synth = (Year: 2005, Month: 6);
        string period = SynthPeriod(synth);
        // النفاد الحقيقي: 999999 مشغول فعليًا (رمز يدوي بطبيعة الشهر) + العدّاد
        // على السقف — الاصطناعي الخالص (عدّاد بلا إشغال) يخصص 999999 بحق
        await using (var db = _fx.CreateContext())
        {
            var occ = await new clsProductService(db).AddProductBarcodeAsync(
                seed.ProductId, baseUnit, period + "999999", seed.UserId);
            Assert.True(occ.IsSuccess, occ.Message);
        }
        await SetCounterAsync(period, (int)clsInternalBarcodePolicy.MaxSequence); // السقف

        var r = await GenerateAsync(seed.ProductId, baseUnit, seed.UserId,
            periodDate: SynthDate(synth));
        Assert.False(r.IsSuccess);
        Assert.Contains("999999", r.Message); // رسالة السقف الصريحة

        // لا التفاف: لا صف باركود مولَّد جديد، والعدّاد كما هو
        await using var verify = _fx.CreateContext();
        Assert.Equal(clsInternalBarcodePolicy.MaxSequence, await CounterValueAsync(period));
        Assert.Equal(0, await verify.ProductBarcodes.AsNoTracking()
            .CountAsync(b => b.ProductId == seed.ProductId && b.IsGenerated));
    }

    // ═══ f) قرب السقف: تخصيص فوق 999997 يعمل — والسقف قيد محرك 999999 ═══

    [Fact]
    public async Task Generate_NearCapacity_AllocatesUpToMax()
    {
        var seed = await SeedAsync($"mb-f-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);
        var synth = (Year: 2006, Month: 6);
        string period = SynthPeriod(synth);

        await SetCounterAsync(period, 999_997);

        var r = await GenerateAsync(seed.ProductId, baseUnit, seed.UserId,
            periodDate: SynthDate(synth));
        Assert.True(r.IsSuccess, r.Message);

        await using var verify = _fx.CreateContext();
        var row = await verify.ProductBarcodes.AsNoTracking()
            .SingleAsync(b => b.ProductBarcodeId == r.Data);
        Assert.Equal(period + "999998", row.Barcode);
        Assert.Equal(999_998, await CounterValueAsync(period));
    }

    // ═══ g) التزامن: 8 تخصيصات متوازية — أرقام مميزة متتالية 1..8 ═══

    [Fact]
    public async Task ConcurrentGeneration_EightTerminals_DistinctSequentialCodes()
    {
        var seed = await SeedAsync($"mb-g-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);
        var synth = (Year: 2007, Month: 6);
        string period = SynthPeriod(synth);
        var synthDate = SynthDate(synth);

        // 8 طرفيات حقيقية: سياق وخدمة ومعاملة مستقلة لكل واحدة — القفل
        // التطبيقي على فترة الشهر هو من يُتسلسلها (لا أقفال تطبيق)
        var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            await using var db = _fx.CreateContext();
            return await new clsProductService(db).GenerateInternalBarcodeAsync(
                seed.ProductId, baseUnit, seed.UserId,
                periodDate: synthDate);
        })).ToArray();
        var results = await Task.WhenAll(tasks);

        Assert.All(results, r => Assert.True(r.IsSuccess, r.Message));
        Assert.Equal(8, results.Select(r => r.Data).Distinct().Count());

        await using var verify = _fx.CreateContext();
        var codes = await verify.ProductBarcodes.AsNoTracking()
            .Where(b => b.ProductId == seed.ProductId && b.IsGenerated)
            .Select(b => b.Barcode).ToListAsync();
        Assert.Equal(8, codes.Count);
        Assert.Equal(8, codes.Distinct().Count());
        // المجموعة الفعلية = تسلسلات الشهر 1..8 بلا فجوات ولا تكرار
        var expected = Enumerable.Range(1, 8)
            .Select(i => period + i.ToString("000000", CultureInfo.InvariantCulture)).ToHashSet();
        Assert.True(expected.SetEquals(codes));
        Assert.Equal(8, await CounterValueAsync(period));
    }

    // ═══ h) أول تخصيص للشهر بتزامن: صف العدّاد يُنشأ مرة واحدة تحت القفل ═══

    [Fact]
    public async Task ConcurrentFirstUseOfMonth_CounterRowCreatedOnce_NoRace()
    {
        var seed = await SeedAsync($"mb-h-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);
        var synth = (Year: 2008, Month: 6);
        string period = SynthPeriod(synth);
        var synthDate = SynthDate(synth);

        // شهر بكر فعليًا: بلا حذف ولا تلوث — كل الثمانية على «أول شهر»
        await using (var db = _fx.CreateContext())
            Assert.Equal(0, await CounterValueAsync(period));

        var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            await using var db = _fx.CreateContext();
            return await new clsProductService(db).GenerateInternalBarcodeAsync(
                seed.ProductId, baseUnit, seed.UserId,
                periodDate: synthDate);
        })).ToArray();
        var results = await Task.WhenAll(tasks);

        Assert.All(results, r => Assert.True(r.IsSuccess, r.Message));
        await using var verify = _fx.CreateContext();
        Assert.Equal(8, await CounterValueAsync(period)); // 8 أرقام مخصَّصة لا فاقد
        Assert.Equal(8, await verify.ProductBarcodes.AsNoTracking()
            .CountAsync(b => b.ProductId == seed.ProductId && b.IsGenerated));
    }

    // ═══ i) الحجز الدائم: التعطيل لا يحرر الرقم — وإعادة التفعيل بقيمته نفسها ═══

    [Fact]
    public async Task Deactivate_DoesNotReleaseNumber_ReactivateKeepsSameValue()
    {
        var seed = await SeedAsync($"mb-i-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);
        var synth = (Year: 2009, Month: 6);
        string period = SynthPeriod(synth);

        var gen = await GenerateAsync(seed.ProductId, baseUnit, seed.UserId,
            periodDate: SynthDate(synth));
        Assert.True(gen.IsSuccess, gen.Message);
        int rowId = gen.Data!;

        await using (var db = _fx.CreateContext())
        {
            var svc = new clsProductService(db);
            Assert.True((await svc.SetProductBarcodeActiveAsync(rowId, false, seed.UserId)).IsSuccess);
            // التفعيل من جديد يعيد القيمة الأصلية نفسها (القيمة لا تُلمَس أصلًا)
            var re = await svc.SetProductBarcodeActiveAsync(rowId, true, seed.UserId);
            Assert.True(re.IsSuccess, re.Message);
        }

        await using (var verify = _fx.CreateContext())
        {
            var row = await verify.ProductBarcodes.AsNoTracking()
                .SingleAsync(b => b.ProductBarcodeId == rowId);
            Assert.True(row.IsActive);
            Assert.Equal(period + "000001", row.Barcode); // القيمة كما وُلدت
        }

        // وتوليد جديد يأخذ التسلسل التالي — الرقم المعطل لا يُعاد أبدًا
        var gen2 = await GenerateAsync(seed.ProductId, baseUnit, seed.UserId,
            periodDate: SynthDate(synth));
        Assert.True(gen2.IsSuccess, gen2.Message);
        Assert.NotEqual(rowId, gen2.Data);
        await using var final = _fx.CreateContext();
        Assert.Equal(period + "000002",
            (await final.ProductBarcodes.AsNoTracking()
                .SingleAsync(b => b.ProductBarcodeId == gen2.Data)).Barcode);
    }

    // ═══ j) بوابات الدخول: منتج مفقود/وحدة أجنبية/وحدة معطَّلة/صلاحية ═══

    [Fact]
    public async Task InvalidTargets_MissingProduct_ForeignUnit_InactiveUnit()
    {
        var seed = await SeedAsync($"mb-j-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);

        int deadUnit = await AddAltUnitAsync(seed, "ميت", 2m);
        await using (var db = _fx.CreateContext())
            await db.ProductUnits.Where(u => u.ProductUnitId == deadUnit)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false));

        Assert.False((await GenerateAsync(99999999, baseUnit, seed.UserId)).IsSuccess); // منتج مفقود
        Assert.False((await GenerateAsync(seed.ProductId, 99999999, seed.UserId)).IsSuccess); // وحدة أجنبية
        Assert.False((await GenerateAsync(seed.ProductId, deadUnit, seed.UserId)).IsSuccess); // وحدة معطَّلة

        // صلاحية: مستخدم بدور بلا بت المنتجات مرفوض مع تدقيق الرفض
        await using (var db = _fx.CreateContext())
        {
            var role = await TestSeed.GetOrCreateRoleAsync(db, Common.Utils.AppPermissions.SalesInvoices);
            var user = new Sayl.Core.Models.User
            {
                Username = $"user-mb-j-{Guid.NewGuid():N}"[..40],
                PasswordHash = "x",
                Role = role,
                IsActive = true
            };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            Assert.False((await new clsProductService(db).GenerateInternalBarcodeAsync(
                seed.ProductId, baseUnit, user.UserId)).IsSuccess);
        }

        // ولا أثر جانبي: لا صف باركود للمنتج أصلًا (البوابات قبل أي تخصيص)
        await using var verify = _fx.CreateContext();
        Assert.Equal(0, await verify.ProductBarcodes.AsNoTracking()
            .CountAsync(b => b.ProductId == seed.ProductId));
    }

    // ═══ k) الإرثي يبقى مولَّدًا وقابلًا للحل — التصنيف المخزَّن هو السلطة ═══

    [Fact]
    public async Task LegacyInternalCode_StillResolves_AndMarkedGenerated()
    {
        var seed = await SeedAsync($"mb-k-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);
        var synth = (Year: 2010, Month: 6);

        // رمز إرثي S+11 خانة (نمط المولّد الأقدم) يُدخل كمولَّد مباشرة
        await using (var db = _fx.CreateContext())
        {
            var row = new ProductBarcode
            {
                ProductId = seed.ProductId,
                ProductUnitId = baseUnit,
                Barcode = "S26010100001",
                IsActive = true,
                IsGenerated = true,
                CreatedAt = DateTime.UtcNow
            };
            db.ProductBarcodes.Add(row);
            await db.SaveChangesAsync();
        }

        // 1) الحل يعمل على الإرثي
        await using (var db = _fx.CreateContext())
        {
            var resolved = await new clsProductService(db).ResolveBarcodeAsync("S26010100001");
            Assert.True(resolved.IsSuccess, resolved.Message);
            Assert.Equal(seed.ProductId, resolved.Data!.ProductId);
        }

        // 2) والتوليد الشهري الجديد لا يتأثر به: رمز رقمي منفصل بترتيبه
        var gen = await GenerateAsync(seed.ProductId, baseUnit, seed.UserId,
            periodDate: SynthDate(synth));
        Assert.True(gen.IsSuccess, gen.Message);
        await using (var verify = _fx.CreateContext())
        {
            AssertMonthlyShape((await verify.ProductBarcodes.AsNoTracking()
                .SingleAsync(b => b.ProductBarcodeId == gen.Data)).Barcode,
                SynthPeriod(synth));
        }
    }

    // ═══ l) بنية قاعدة الترقية: جدول العدّاد + قيود المحرك ═══

    [Fact]
    public async Task UpgradedFixture_HasCounterTable_WithEngineConstraints()
    {
        await using var db = _fx.CreateContext();
        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await conn.OpenAsync(); // أمر ADO خام — EF لا يفتح الاتصال تلقائيًا هنا
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT COUNT(*) FROM sys.check_constraints c
JOIN sys.tables t ON t.object_id = c.parent_object_id
WHERE t.name = N'BarcodeNumberCounters'
  AND c.name IN (N'CK_BarcodeNumberCounters_Number', N'CK_BarcodeNumberCounters_Period')";
        Assert.Equal(2, (int)(await cmd.ExecuteScalarAsync())!); // قيدا الصيغة والسقف

        cmd.CommandText = @"SELECT COUNT(*) FROM sys.key_constraints
WHERE name = N'PK_BarcodeNumberCounters'";
        Assert.Equal(1, (int)(await cmd.ExecuteScalarAsync())!); // المفتاح الأساسي
    }

    [Fact]
    public async Task Installer_Includes_Upgrade26_Migration()
    {
        string repoRoot = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..");
        string iss = await File.ReadAllTextAsync(Path.Combine(repoRoot, "installer", "setup.iss"));
        string ps1 = await File.ReadAllTextAsync(Path.Combine(repoRoot, "installer", "build-installer.ps1"));
        Assert.Contains("Upgrade_26_MonthlyBarcodeSequence.sql", iss);
        Assert.Contains("Upgrade_26_MonthlyBarcodeSequence.sql", ps1);
        Assert.True(File.Exists(Path.Combine(repoRoot, "Upgrade_26_MonthlyBarcodeSequence.sql")));
    }
}
