using Common.DTOs;
using Common.Results;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Sayl.Core.Data;
using Sayl.Core.Models;
using Sayl.Core.Services;
using System.Data.Common;
using Xunit;

namespace Sayl.Tests;

/// <summary>
/// الملاحظة 1 (عالية) — سباق تخصيص الباركود بين المسار المولَّد والمسارات اليدوية.
///
/// 📖 الخلل: GenerateInternalBarcodeAsync يقفل فترة الشهر ('BarcodeNumber:YYYYMM')
/// ويبحث أول تسلسل حر (لا صف بالقيمة بأي حالة) ثم يُدرج IsGenerated = 1. لكن
/// الإضافة/التنشيط/التعديل/إنشاء المنتج اليدوية لا تقفل شيئًا على القيمة نفسها:
/// فحصها المسبق خارج المعاملة (أو بمعناها الضيق: صف نشط أو صف على المنتج نفسه)
/// يعتمد على الفهرسين المُرشَّحين UQ_Active و UQ_Generated، وكلٌّ منهما لا يرى
/// الصف الآخر (يدوي معطَّل مقابل مولَّد نشط، أو مولَّد معطَّل مقابل يدوي نشط) —
/// فيبقى للقيمة الواحدة صفان (تاريخية) ويمكن تنشيط الاثنين بالتتابع.
///
/// هذه الاختبارات على قاعدة SQL حقيقية (DatabaseFixture) بسياقات واتصالات
/// مستقلة ومعاملات حقيقية:
///  • سباق الاتجاهين: المولَّد يفحص ثم اليدوي يُدرج ويُعطِّل قبل إدراج المولَّد
///    (نافذة السباق الحقيقية)، واليدوي غير الملتزم ثم المولَّد.
///  • إعادة استخدام قيمة مولَّدة بعد تعطيلها، والقيمة اليدوية المعطَّلة.
///  • التراجع: فشل إدراج المولَّد يُرجع العدّاد كاملًا (لا رقم يُستهلك).
///  • أول استخدام للشهر بتوازٍ، والحالة التاريخية المكررة التي يسمح بها المخطط.
/// </summary>
[Collection("database")]
public class BarcodeAllocationRaceTests
{
    private readonly DatabaseFixture _fx;
    public BarcodeAllocationRaceTests(DatabaseFixture fx) => _fx = fx;

    // ───────────────── أدوات مساعدة (نمط ProductBarcodeServiceTests) ─────────────────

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

    /// <summary>منتج ثانٍ بصف أساس وحدة — بلا سجل مخزون عمدًا: اختبارات لوحة
    /// التحكم المشتركة تعدّ المنتجات ذات سجل مخزون، فمنتج مخزني بكمية صفر
    /// كان يزاحم قائمة «منخفض المخزون» المحدودة بعشرة فيُسقط اختبارات أخرى
    /// (قاعدة مشتركة لكل الرَن). مسارات الباركود تحتاج المنتج ووحدته فقط.</summary>
    private async Task<int> CreateProductAsync(string name)
    {
        await using var db = _fx.CreateContext();
        var product = new Product
        {
            Name = name,
            Unit = "قطعة",
            Type = "stock",
            BasePrice = 15m,
            CostPrice = 5m,
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        };
        db.Products.Add(product);
        await db.SaveChangesAsync();

        db.ProductUnits.Add(new ProductUnit
        {
            ProductId = product.ProductId,
            Name = "قطعة",
            FactorToBase = 1m,
            IsBase = true,
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        return product.ProductId;
    }

    private async Task<Result<int>> GenerateAsync(int productId, int unitId, int actorUserId,
        DateOnly? periodDate = null)
    {
        await using var db = _fx.CreateContext();
        return await new clsProductService(db).GenerateInternalBarcodeAsync(
            productId, unitId, actorUserId, periodDate: periodDate);
    }

    private async Task<Result<int>> AddBarcodeAsync(int productId, int unitId, string? code, int actorUserId)
    {
        await using var db = _fx.CreateContext();
        return await new clsProductService(db).AddProductBarcodeAsync(productId, unitId, code, actorUserId);
    }

    private async Task<Result> SetActiveAsync(int productBarcodeId, bool isActive, int actorUserId)
    {
        await using var db = _fx.CreateContext();
        return await new clsProductService(db).SetProductBarcodeActiveAsync(
            productBarcodeId, isActive, actorUserId);
    }

    private async Task<Result<DtoBarcodeResolution>> ResolveAsync(string code)
    {
        await using var db = _fx.CreateContext();
        return await new clsProductService(db).ResolveBarcodeAsync(code);
    }

    private async Task<string> BarcodeOfAsync(int productBarcodeId)
    {
        await using var db = _fx.CreateContext();
        return await db.ProductBarcodes.AsNoTracking()
            .Where(b => b.ProductBarcodeId == productBarcodeId)
            .Select(b => b.Barcode)
            .SingleAsync();
    }

    private async Task<int> CountRowsAsync(string code)
    {
        await using var db = _fx.CreateContext();
        return await db.ProductBarcodes.AsNoTracking()
            .CountAsync(b => b.Barcode == code);
    }

    private async Task<int> CountActiveRowsAsync(string code)
    {
        await using var db = _fx.CreateContext();
        return await db.ProductBarcodes.AsNoTracking()
            .CountAsync(b => b.Barcode == code && b.IsActive);
    }

    private async Task<long> CounterValueAsync(string period)
    {
        await using var db = _fx.CreateContext();
        return await db.BarcodeNumberCounters.AsNoTracking()
            .Where(c => c.Period == period)
            .Select(c => (long)c.LastNumber)
            .FirstOrDefaultAsync();
    }

    /// <summary>ضبط عدّاد فترة على قيمة (نمط InternalBarcodeGenerationTests.SetCounterAsync)
    /// — كتابة مباشرة خارج الخدمة لمحاكاة شهر شارف على النفاد.</summary>
    private async Task SetCounterAsync(string period, int value)
    {
        await using var db = _fx.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync($@"
IF EXISTS (SELECT 1 FROM dbo.BarcodeNumberCounters WHERE Period = {period})
    UPDATE dbo.BarcodeNumberCounters SET LastNumber = {value} WHERE Period = {period}
ELSE
    INSERT INTO dbo.BarcodeNumberCounters (Period, LastNumber) VALUES ({period}, {value})");
    }

    /// <summary>سياق مستقل بمُعترِض أوامر (اعتراض الأوامر SQL) — لبناء نافذة السباق
    /// الحتمية: إيقاف المولَّد بين تخصيص الرقم وإدراج صف الباركود بالضبط.</summary>
    private static SaylDbContext CreateContextWithInterceptor(DbCommandInterceptor interceptor)
    {
        var options = new DbContextOptionsBuilder<SaylDbContext>()
            .UseSqlServer(DatabaseFixture.ConnectionString)
            .AddInterceptors(interceptor)
            .Options;
        return new SaylDbContext(options);
    }

    /// <summary>إدراج صف باركود خام (خارج الخدمة) — لبناء حالات تاريخية مسموحة
    /// بالمخطط (معطَّل/مولَّد) لا تُنتجها الخدمة الحالية. يعيد معرف الصف.</summary>
    private static async Task<int> RawInsertBarcodeAsync(int productId, int unitId, string code,
        bool isActive, bool isGenerated)
    {
        await using var cn = new SqlConnection(DatabaseFixture.ConnectionString);
        await cn.OpenAsync();
        await using var cmd = cn.CreateCommand();
        cmd.CommandText = @"
INSERT INTO dbo.ProductBarcodes (ProductId, ProductUnitId, Barcode, IsActive, IsGenerated)
VALUES (@p, @u, @c, @a, @g);
SELECT CAST(SCOPE_IDENTITY() AS int);";
        cmd.Parameters.AddWithValue("@p", productId);
        cmd.Parameters.AddWithValue("@u", unitId);
        cmd.Parameters.AddWithValue("@c", code);
        cmd.Parameters.AddWithValue("@a", isActive);
        cmd.Parameters.AddWithValue("@g", isGenerated);
        return (int)(await cmd.ExecuteScalarAsync())!;
    }

    private static DateOnly SynthDate((int Year, int Month) p) => new(p.Year, p.Month, 15);

    private static string SynthPeriod((int Year, int Month) p) =>
        clsInternalBarcodePolicy.FormatPeriod(p.Year, p.Month);

    // ───────────────── اعتراضات الأوامر ─────────────────

    /// <summary>يوقف الأمر قبل تنفيذ INSERT على ProductBarcodes (بعد دفعة التخصيص
    /// وقبل الإدراج) — نافذة السباق الدقيقة، والتحرير من الاختبار.</summary>
    private sealed class PauseBeforeProductBarcodeInsert : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _reached =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reached => _reached.Task;
        public void Release() => _release.TrySetResult();

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO [ProductBarcodes]", StringComparison.OrdinalIgnoreCase))
            {
                _reached.TrySetResult();
                await _release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }
            return result;
        }
    }

    /// <summary>يفشل أمر INSERT على ProductBarcodes عمدًا — لإثبات تراجع المعاملة
    /// والعدّاد معًا (لا رقم يُستهلك لفشل).</summary>
    private sealed class ThrowBeforeProductBarcodeInsert : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO [ProductBarcodes]", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("injected barcode insert failure (test)");
            return new ValueTask<InterceptionResult<DbDataReader>>(result);
        }
    }

    // ═══ 1) إعادة استخدام قيمة مولَّدة بعد تعطيلها — مرفوضة (المولَّد محجوز دائمًا) ═══
    // قبل الإصلاح: الإضافة اليدوية تنجح (صف يدوي نشط فوق صف مولَّد معطَّل = صفان).

    [Fact]
    public async Task DeactivatedGeneratedValue_ManualAdd_Rejected()
    {
        var seed = await SeedAsync($"br-1-{Guid.NewGuid():N}"[..12]);
        int base1 = await BaseUnitIdAsync(seed.ProductId);
        int p2 = await CreateProductAsync($"br-1-p2-{Guid.NewGuid():N}"[..20]);
        int base2 = await BaseUnitIdAsync(p2);
        var synth = (Year: 2081, Month: 1);
        string period = SynthPeriod(synth);
        string code = period + "000001";

        var gen = await GenerateAsync(seed.ProductId, base1, seed.UserId, SynthDate(synth));
        Assert.True(gen.IsSuccess, gen.Message);
        Assert.Equal(code, await BarcodeOfAsync(gen.Data!));

        var deactivate = await SetActiveAsync(gen.Data!, false, seed.UserId);
        Assert.True(deactivate.IsSuccess, deactivate.Message);

        var add = await AddBarcodeAsync(p2, base2, code, seed.UserId);

        // صف واحد فقط للقيمة (المولَّد المعطَّل) — لا توأم يدوي
        Assert.Equal(1, await CountRowsAsync(code));
        Assert.Equal(0, await CountActiveRowsAsync(code));
        Assert.False(add.IsSuccess);
        Assert.Equal("الباركود مستخدم لمنتج آخر.", add.Message);
    }

    // ═══ 2) قيمة يدوية معطَّلة قائمة — المولّد يتخطاها ولا يعيد إصدارها ═══

    [Fact]
    public async Task InactiveManualValue_NeverReissuedByGenerator()
    {
        var seed = await SeedAsync($"br-2-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);
        var synth = (Year: 2081, Month: 2);
        string period = SynthPeriod(synth);
        string occupied = period + "000001";

        var add = await AddBarcodeAsync(seed.ProductId, baseUnit, occupied, seed.UserId);
        Assert.True(add.IsSuccess, add.Message);
        var deactivate = await SetActiveAsync(add.Data!, false, seed.UserId);
        Assert.True(deactivate.IsSuccess, deactivate.Message);

        var gen = await GenerateAsync(seed.ProductId, baseUnit, seed.UserId, SynthDate(synth));
        Assert.True(gen.IsSuccess, gen.Message);
        Assert.Equal(period + "000002", await BarcodeOfAsync(gen.Data!));
        Assert.Equal(2, await CounterValueAsync(period));
        Assert.Equal(1, await CountRowsAsync(occupied)); // الصف اليدوي المعطَّل وحده
    }

    // ═══ 3) سباق الاتجاه الأول (نافذة السباق الحقيقية): المولَّد يفحص القيمة حرة
    //        ثم اليدوي يُدرجها (ويُعطِّلها) قبل إدراج المولَّد ═══
    // قبل الإصلاح: الإدراج المولَّد ينجح فوق اليدوي المعطَّل = صفان للقيمة.
    // بعد الإصلاح: اليدوي ينتظر قفل القيمة الذي يحمله المولَّد فيُرفض.

    [Fact]
    public async Task Race_GeneratedAllocatedThenManualInsertDeactivate_NoDuplicateValue()
    {
        var seed = await SeedAsync($"br-3-{Guid.NewGuid():N}"[..12]);
        int base1 = await BaseUnitIdAsync(seed.ProductId);
        int p2 = await CreateProductAsync($"br-3-p2-{Guid.NewGuid():N}"[..20]);
        int base2 = await BaseUnitIdAsync(p2);
        var synth = (Year: 2081, Month: 3);
        string period = SynthPeriod(synth);
        string code = period + "000001";

        var pause = new PauseBeforeProductBarcodeInsert();
        await using var genDb = CreateContextWithInterceptor(pause);
        var genTask = new clsProductService(genDb).GenerateInternalBarcodeAsync(
            seed.ProductId, base1, seed.UserId, periodDate: SynthDate(synth));

        // المولَّد خصَّص الرقم (العدّاد تقدم) وأوقفناه قبل الإدراج بالضبط
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(30));

        var manualTask = Task.Run(() => AddBarcodeAsync(p2, base2, code, seed.UserId));
        // قبل الإصلاح اليدوي يكتمل خلال المهلة (لا قفل على القيمة) فيُدرج ويُعطَّل؛
        // بعد الإصلاح ينتظر قفل القيمة فلا يكتمل.
        bool manualFinishedFirst = await Task.WhenAny(manualTask, Task.Delay(2000)) == manualTask;
        try
        {
            if (manualFinishedFirst)
            {
                var manual = await manualTask;
                Assert.True(manual.IsSuccess, manual.Message);
                var deactivate = await SetActiveAsync(manual.Data!, false, seed.UserId);
                Assert.True(deactivate.IsSuccess, deactivate.Message);
            }
        }
        finally
        {
            // مسار الفشل: أي assert داخل الفرع كان يترك المولّد منتظرًا في المعترض
            // (30 ثانية) / على القفل (60 ثانية). Release مُكرَّرة آمنة (TrySetResult)
            // فالمسار الطبيعي يحرر هنا مرة واحدة.
            pause.Release();
        }

        var gen = await genTask;
        Assert.True(gen.IsSuccess, gen.Message);
        var manualFinal = await manualTask;

        // اليدوي مرفوض والقيمة لها صف واحد فقط (المولَّد)
        Assert.Equal(1, await CountRowsAsync(code));
        Assert.Equal(code, await BarcodeOfAsync(gen.Data!));
        Assert.False(manualFinal.IsSuccess);
        Assert.Equal("الباركود مستخدم لمنتج آخر.", manualFinal.Message);
    }

    // ═══ 4) سباق الاتجاه الثاني: اليدوي أدخل القيمة في معاملة غير ملتزمة ثم المولَّد ═══
    // المولَّد ينتظر قفل مفتاح الصف غير الملتزم ثم يرى القيمة بعد الالتزام فيتخطاها
    // — هذا الاتجاه لا يُنتج تكرارًا (الفهرس/القفل يمنعانه) ويبقى محروسًا.

    [Fact]
    public async Task Race_ManualUncommittedInsertThenGenerate_GeneratorSkipsValue()
    {
        var seed = await SeedAsync($"br-4-{Guid.NewGuid():N}"[..12]);
        int base1 = await BaseUnitIdAsync(seed.ProductId);
        int p2 = await CreateProductAsync($"br-4-p2-{Guid.NewGuid():N}"[..20]);
        int base2 = await BaseUnitIdAsync(p2);
        var synth = (Year: 2081, Month: 4);
        string period = SynthPeriod(synth);
        string code = period + "000001";

        await using var cn = new SqlConnection(DatabaseFixture.ConnectionString);
        await cn.OpenAsync();
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync();
        await using (var cmd = cn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = @"
INSERT INTO dbo.ProductBarcodes (ProductId, ProductUnitId, Barcode, IsActive)
VALUES (@p, @u, @c, 1);";
            cmd.Parameters.AddWithValue("@p", p2);
            cmd.Parameters.AddWithValue("@u", base2);
            cmd.Parameters.AddWithValue("@c", code);
            await cmd.ExecuteNonQueryAsync();
        }

        var genTask = Task.Run(() => GenerateAsync(seed.ProductId, base1, seed.UserId, SynthDate(synth)));
        await Task.Delay(400); // المولَّد الآن ينتظر مفتاح الصف غير الملتزم
        await tx.CommitAsync();

        var gen = await genTask;
        Assert.True(gen.IsSuccess, gen.Message);
        Assert.Equal(period + "000002", await BarcodeOfAsync(gen.Data!));
        Assert.Equal(1, await CountRowsAsync(code));
        Assert.Equal(2, await CounterValueAsync(period));
    }

    // ═══ 5) التراجع: فشل إدراج المولَّد يُرجع العدّاد كاملًا ثم يُعاد استخدام الرقم ═══

    [Fact]
    public async Task Generate_InjectedInsertFailure_RollsBackCounter_ThenSequenceReused()
    {
        var seed = await SeedAsync($"br-5-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);
        var synth = (Year: 2081, Month: 5);
        string period = SynthPeriod(synth);

        await using (var db = CreateContextWithInterceptor(new ThrowBeforeProductBarcodeInsert()))
        {
            var failed = await new clsProductService(db).GenerateInternalBarcodeAsync(
                seed.ProductId, baseUnit, seed.UserId, periodDate: SynthDate(synth));
            Assert.False(failed.IsSuccess);
        }

        // التراجع شمل العدّاد — لا رقم استُهلك لفشل
        Assert.Equal(0, await CounterValueAsync(period));
        Assert.Equal(0, await CountRowsAsync(period + "000001"));

        // والمحاولة التالية تأخذ التسلسل الأول نفسه
        var ok = await GenerateAsync(seed.ProductId, baseUnit, seed.UserId, SynthDate(synth));
        Assert.True(ok.IsSuccess, ok.Message);
        Assert.Equal(period + "000001", await BarcodeOfAsync(ok.Data!));
        Assert.Equal(1, await CounterValueAsync(period));
    }

    // ═══ 6) أول استخدام للشهر بتوازٍ: صف العدّاد يُنشأ مرة واحدة والتسلسلات متمايزة ═══

    [Fact]
    public async Task ConcurrentFirstUse_SixTerminals_DistinctSequentialCodes()
    {
        var seed = await SeedAsync($"br-6-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);
        var synth = (Year: 2081, Month: 6);
        string period = SynthPeriod(synth);

        Assert.Equal(0, await CounterValueAsync(period)); // شهر بكر: لا عدّاد

        var tasks = Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
        {
            await using var db = _fx.CreateContext();
            return await new clsProductService(db).GenerateInternalBarcodeAsync(
                seed.ProductId, baseUnit, seed.UserId, periodDate: SynthDate(synth));
        })).ToArray();
        var results = await Task.WhenAll(tasks);

        Assert.All(results, r => Assert.True(r.IsSuccess, r.Message));
        Assert.Equal(6, results.Select(r => r.Data).Distinct().Count());
        Assert.Equal(6, await CounterValueAsync(period));
    }

    // ═══ 7) تنشيط صف يدوي بينما توأمه المولَّد معطَّل — مرفوض ═══
    // الصف اليدوي المعطَّل يُبنى خامًا (حالة تاريخية مسموحة بالمخطط)؛ قبل الإصلاح
    // التنشيط ينجح فيصير للقيمة صف مولَّد معطَّل + صف يدوي نشط.

    [Fact]
    public async Task ActivateManualRow_WhenInactiveGeneratedTwinExists_Rejected()
    {
        var seed = await SeedAsync($"br-7-{Guid.NewGuid():N}"[..12]);
        int base1 = await BaseUnitIdAsync(seed.ProductId);
        int p2 = await CreateProductAsync($"br-7-p2-{Guid.NewGuid():N}"[..20]);
        int base2 = await BaseUnitIdAsync(p2);
        var synth = (Year: 2081, Month: 7);
        string period = SynthPeriod(synth);
        string code = period + "000001";

        var gen = await GenerateAsync(seed.ProductId, base1, seed.UserId, SynthDate(synth));
        Assert.True(gen.IsSuccess, gen.Message);
        Assert.True((await SetActiveAsync(gen.Data!, false, seed.UserId)).IsSuccess);

        int manualRowId = await RawInsertBarcodeAsync(p2, base2, code, isActive: false, isGenerated: false);

        var activate = await SetActiveAsync(manualRowId, true, seed.UserId);
        Assert.Equal(0, await CountActiveRowsAsync(code));
        Assert.False(activate.IsSuccess);
        Assert.Equal("الباركود مستخدم لمنتج آخر.", activate.Message);
    }

    // ═══ 8) الحالة التاريخية المكررة: المخطط يسمح بها (كل فهرس مُرشَّح يرى صفًا واحدًا)
    //        وسياسات الخدمة عليها: الحل يفضّل النشط، الإضافة والتنشيط مرفوضان،
    //        والمولّد يتخطى القيمة المشغولة بأي حالة ═══

    [Fact]
    public async Task HistoricalDuplicateRows_GeneratedInactiveAndManualActive_PoliciesHold()
    {
        var seed = await SeedAsync($"br-8-{Guid.NewGuid():N}"[..12]);
        int base1 = await BaseUnitIdAsync(seed.ProductId);
        int p2 = await CreateProductAsync($"br-8-p2-{Guid.NewGuid():N}"[..20]);
        int base2 = await BaseUnitIdAsync(p2);
        int p3 = await CreateProductAsync($"br-8-p3-{Guid.NewGuid():N}"[..20]);
        int base3 = await BaseUnitIdAsync(p3);
        var synth = (Year: 2081, Month: 8);
        string period = SynthPeriod(synth);
        string code = period + "000001";

        // الصفان معًا: مولَّد معطَّل + يدوي نشط (منتج آخر) — كل فهرس مُرشَّح يرى واحدًا
        int genRowId = await RawInsertBarcodeAsync(seed.ProductId, base1, code, isActive: false, isGenerated: true);
        await RawInsertBarcodeAsync(p2, base2, code, isActive: true, isGenerated: false);
        Assert.Equal(2, await CountRowsAsync(code));

        // الحل يفضّل الصف النشط حتمًا
        var resolved = await ResolveAsync(code);
        Assert.True(resolved.IsSuccess, resolved.Message);
        Assert.Equal(p2, resolved.Data!.ProductId);

        // المولّد في تلك الفترة يتخطى القيمة (مشغولة بأي حالة)
        var gen = await GenerateAsync(p3, base3, seed.UserId, SynthDate(synth));
        Assert.True(gen.IsSuccess, gen.Message);
        Assert.Equal(period + "000002", await BarcodeOfAsync(gen.Data!));

        // الإضافة اليدوية على منتج ثالث مرفوضة (صف نشط للقيمة)
        var add = await AddBarcodeAsync(p3, base3, code, seed.UserId);
        Assert.False(add.IsSuccess);
        Assert.Equal("الباركود مستخدم لمنتج آخر.", add.Message);

        // تنشيط الصف المولَّد المعطَّل مرفوض (التوأم النشط)
        var reactivate = await SetActiveAsync(genRowId, true, seed.UserId);
        Assert.False(reactivate.IsSuccess);
        Assert.Equal("الباركود مستخدم لمنتج آخر.", reactivate.Message);
    }

    // ═══ 9) إنشاء منتج بباركود أثناء تخصيص المولّد للقيمة نفسها — مُتسلسل ═══
    // قبل الإصلاح: الإنشاء اليدوي يسبق إدراج المولَّد (لا قفل على القيمة).
    // بعد الإصلاح: ينتظر قفل القيمة ثم يرفض لأن المولَّد حجزها.

    [Fact]
    public async Task Race_AddNewProductBarcode_SerializedAgainstGenerator()
    {
        var seed = await SeedAsync($"br-9-{Guid.NewGuid():N}"[..12]);
        int base1 = await BaseUnitIdAsync(seed.ProductId);
        var synth = (Year: 2081, Month: 9);
        string period = SynthPeriod(synth);
        string code = period + "000001";

        var pause = new PauseBeforeProductBarcodeInsert();
        await using var genDb = CreateContextWithInterceptor(pause);
        var genTask = new clsProductService(genDb).GenerateInternalBarcodeAsync(
            seed.ProductId, base1, seed.UserId, periodDate: SynthDate(synth));
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(30));

        await using var addDb = _fx.CreateContext();
        var addTask = new clsProductService(addDb).AddNewProductAsync(new DtoProduct
        {
            Name = $"br-9-{Guid.NewGuid():N}"[..20],
            Unit = "قطعة",
            Type = "stock",
            BasePrice = 10m,
            CostPrice = 4m,
            Barcode = code
        }, seed.UserId);

        await Task.WhenAny(addTask, Task.Delay(1500));
        pause.Release();
        var gen = await genTask;
        Assert.True(gen.IsSuccess, gen.Message);
        var add = await addTask;

        Assert.Equal(1, await CountRowsAsync(code));
        Assert.False(add.IsSuccess);
        Assert.Equal("الباركود مستخدم لمنتج آخر.", add.Message);
    }

    // ═══ 10) تعديل منتج بباركود أثناء تخصيص المولّد للقيمة نفسها — مُتسلسل ═══

    [Fact]
    public async Task Race_UpdateProductBarcode_SerializedAgainstGenerator()
    {
        var seed = await SeedAsync($"br-10-{Guid.NewGuid():N}"[..12]);
        int base1 = await BaseUnitIdAsync(seed.ProductId);
        int p2 = await CreateProductAsync($"br-10-p2-{Guid.NewGuid():N}"[..20]);
        var synth = (Year: 2081, Month: 10);
        string period = SynthPeriod(synth);
        string code = period + "000001";

        var pause = new PauseBeforeProductBarcodeInsert();
        await using var genDb = CreateContextWithInterceptor(pause);
        var genTask = new clsProductService(genDb).GenerateInternalBarcodeAsync(
            seed.ProductId, base1, seed.UserId, periodDate: SynthDate(synth));
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(30));

        await using var updDb = _fx.CreateContext();
        var updTask = new clsProductService(updDb).UpdateProductAsync(new DtoProduct
        {
            ProductId = p2,
            Barcode = code
        }, seed.UserId);

        await Task.WhenAny(updTask, Task.Delay(1500));
        pause.Release();
        var gen = await genTask;
        Assert.True(gen.IsSuccess, gen.Message);
        var upd = await updTask;

        Assert.Equal(1, await CountRowsAsync(code));
        Assert.False(upd.IsSuccess);
        Assert.Equal("الباركود مستخدم لمنتج آخر.", upd.Message);
    }

    // ═══ 11) النفاد عند سقف الشهر: آخر رقم 999999 يُخصَّص مرة واحدة، والطلب التالي
    //        يفشل صراحةً بلا التفاف ولا استهلاك ولا إعادة استخدام ═══
    // العدّاد يُضبط على 999998 مباشرة ثم يُخصَّص 999999، والطلب الثاني يجد العدّاد
    // على السقف والقيمة مشغولة => خطأ عمل صريح (لا رمز 13 خانة ولا 000001).

    [Fact]
    public async Task Generate_AtMonthCapacity_ExhaustsWithoutWraparoundOrReuse()
    {
        var seed = await SeedAsync($"br-11-{Guid.NewGuid():N}"[..12]);
        int baseUnit = await BaseUnitIdAsync(seed.ProductId);
        var synth = (Year: 2081, Month: 11);
        string period = SynthPeriod(synth);
        string lastCode = period + "999999";

        // 1) العدّاد على 999998: التسلسل التالي هو الأخير
        await SetCounterAsync(period, 999_998);

        // 2) التخصيص الأخير ينجح ويستهلك السقف
        var last = await GenerateAsync(seed.ProductId, baseUnit, seed.UserId, SynthDate(synth));
        Assert.True(last.IsSuccess, last.Message);
        Assert.Equal(lastCode, await BarcodeOfAsync(last.Data!));
        Assert.Equal(999_999, await CounterValueAsync(period));

        // 3) الطلب التالي: نفاد صريح — الرسالة تسمّي السقف، والعدّاد لا يُستهلك
        var exhausted = await GenerateAsync(seed.ProductId, baseUnit, seed.UserId, SynthDate(synth));
        Assert.False(exhausted.IsSuccess);
        Assert.Contains("999999", exhausted.Message);
        Assert.Equal(999_999, await CounterValueAsync(period));

        // لا التفاف إلى 000001 ولا صف جديد، والرقم السابق لم يُعد استخدامه
        Assert.Equal(0, await CountRowsAsync(period + "000001"));
        Assert.Equal(1, await CountRowsAsync(lastCode));

        await using (var db = _fx.CreateContext())
        {
            var generated = await db.ProductBarcodes.AsNoTracking()
                .Where(b => b.Barcode.StartsWith(period) && b.IsGenerated)
                .OrderBy(b => b.Barcode)
                .Select(b => b.Barcode)
                .ToListAsync();
            Assert.Equal(new[] { lastCode }, generated);
            Assert.Equal(last.Data, await db.ProductBarcodes.AsNoTracking()
                .Where(b => b.Barcode == lastCode)
                .Select(b => b.ProductBarcodeId)
                .SingleAsync());
        }

        // 4) لا قيمة مكررة ملتزمة في الفترة كلها
        await using (var dupDb = _fx.CreateContext())
        {
            int duplicateValues = await dupDb.ProductBarcodes.AsNoTracking()
                .Where(b => b.Barcode.StartsWith(period))
                .GroupBy(b => b.Barcode)
                .CountAsync(g => g.Count() > 1);
            Assert.Equal(0, duplicateValues);
        }
    }

}
