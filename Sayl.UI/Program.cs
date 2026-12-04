using DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Sayl.UI.Forms;
using Sayl.UI.Infrastructure;
using Common.DTOs.ViewModel;
using Common.Results;

namespace Sayl.UI
{
    internal static class Program
    {
        public static IServiceProvider Services { get; private set; } = default!;
        public static AppNavigator Navigator { get; private set; } = default!;

        /// <summary>ملف pending-owner المؤجل الوراثي (كانت تكتبه نسخ مثبّت أقدم من
        /// attual). لم يعد يُكتب إطلاقًا — تُبقى هذه الثابتة لحذف أي ملف قديم
        /// باقٍ على أجهزة سبق تركيبها قبل إغلاق صفحة إنشاء الحساب من المثبّت.</summary>
        private static readonly string PendingOwnerFile =
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Sayl_POS", "pending-owner.json");

        [STAThread]
        static void Main()
        {
            ApplicationConfiguration.Initialize();

            // ترميزات Windows (CP1256 للعربية على الطابعات الحرارية)
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

            // تسجيل الأخطاء غير المتوقعة في ملف للتشخيص + إظهارها للمستخدم (لا فشل صامت)
            Application.ThreadException += (_, e) =>
            {
                LogError("THREAD", e.Exception);
                ShowUnexpectedError(e.Exception);
            };
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                LogError("UNHANDLED", e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString()));

            var configuration = new ConfigurationBuilder()
                .SetBasePath(AppContext.BaseDirectory)
                .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false)
                .Build();

            // لغة الواجهة: تُقرأ قبل بناء أي نافذة وتبقى ثابتة طوال الجلسة.
            // المصدر: اختيار المستخدم المحفوظ في LocalAppData (زر تبديل اللغة)؛
            // وإن لم يوجد بعد (أول تشغيل) فقيمة "Language" من appsettings.
            var savedLang = AppLang.LoadSaved();
            AppLang.Init(savedLang == AppLanguage.Arabic
                && string.Equals(configuration["Language"], "en", StringComparison.OrdinalIgnoreCase)
                    ? AppLanguage.English
                    : savedLang);

            var connectionString = configuration.GetConnectionString("SaylDb")
                ?? throw new InvalidOperationException("Connection string 'SaylDb' not found in appsettings.json.");

            var services = new ServiceCollection();
            services.AddSaylServices(connectionString);

            // مصنع LoginForm: يربط حدث النجاح بكل نسخة جديدة (بعد تسجيل الخروج تُبنى نسخة جديدة).
            services.AddTransient<LoginForm>(_ =>
            {
                var login = new LoginForm();
                login.LoginSucceeded += _ => NavigateAfterLogin();
                return login;
            });

            services.AddTransient<MainForm>();
            services.AddTransient<PosForm>();
            services.AddTransient<AboutForm>();
            services.AddTransient<ReceiveStockForm>();

            Services = services.BuildServiceProvider();

            // بوابة التفعيل: لا يعمل البرنامج إلا بعد تفعيل صالح لهذا الجهاز —
            // ورسائل الحالة تميّز انتهاء الصلاحية/رجوع الساعة/الخلل المؤقت
            if (!LicenseGate.EnsureValidated(null))
                return;

            // VULN-47: بوابة حساب المدير الأول — يُنشأ الحساب الافتراضي (admin)
            // صامتًا عند صفر مستخدمين نشطين مع إجبار تغيير كلمة المرور أول دخول
            if (!EnsureOwnerSetup())
                return;

            Navigator = new AppNavigator(Services.GetRequiredService<LoginForm>());
            Application.Run(Navigator);
        }

        // 📖 تفرع ما بعد الدخول — نظام البتات (انظر AppPermissions):
        // • الكاشير (قيمة 0) يُحدَّد بالهوية لا بالبت → PosForm مباشرة.
        //   (فحص الهوية هنا وعند كل أمر POS في الخدمات — لا بت عليها أبدًا)
        // • غيره → MainForm: الأقسام تُبنى من قناع دوره بفحص Can(bit).
        private static void NavigateAfterLogin()
        {
            try
            {
                Form next = SessionState.IsCashier
                    ? Services.GetRequiredService<PosForm>()
                    : Services.GetRequiredService<MainForm>();

                Navigator.Show(next);
            }
            catch (Exception ex)
            {
                LogError("NAVIGATE", ex);
                ShowUnexpectedError(ex);
            }
        }

        /// <summary>سجل الأخطاء مع التاريخ الكامل.
        /// VULN-30: كان يكتب بجوار الـ exe — على Program Files يرفض ويندوز
        /// الكتابة فينفجر «معالج الأخطاء» نفسه ويقتل التطبيق بدل إنقاذه.
        /// الآن: %LocalAppData%\Sayl_POS — مكتوب دائمًا لأي مستخدم.</summary>
        public static void LogError(string source, Exception ex)
        {
            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Sayl_POS");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "ui-error.log"),
                    $"[{AppClock.NowLocal:yyyy-MM-dd HH:mm:ss}] {source}: {ex}\n");
            }
            catch
            {
                // فشل التسجيل لا يجوز أن يفجّر معالج الأخطاء — الرسالة المرئية تظل
            }
        }

        /// <summary>رسالة خطأ مرئية بالعربية عند أي خطأ غير متوقع في الواجهة.</summary>
        private static void ShowUnexpectedError(Exception ex)
        {
            try
            {
                MessageBox.Show(
                    AppLang.T("Program.Msg.UnexpectedError", ex.Message),
                    AppLang.T("Common.Title.Error"), MessageBoxButtons.OK, MessageBoxIcon.Error,
                    MessageBoxDefaultButton.Button1, MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign);
            }
            catch
            {
                // لا شيء أخطر من فشل إظهار رسالة الخطأ نفسها
            }
        }

        // ── VULN-47: بوابة حساب المدير الأول ──────────────────────────
        /// <summary>
        /// تنشئ حساب المدير الافتراضي (admin/Admin@123) صامتًا عند صفر مستخدمين
        /// نشطين — لا توجد شاشة إنشاء تفاعلية إطلاقًا، والحساب يُجبر على تغيير
        /// كلمة المرور في أول دخول (MustChangePassword=1).
        /// سباق الإقلاع بعد التثبيت: المثبّت ينطلق التطبيق فورًا وقد تكون خدمة
        /// SQL أو SQL Browser ما زالا يجهزان (TCP 258 مرتين في سجل الأخطاء)،
        /// لذا يعاد المحاولة حتى 6 مرات قبل الاستسلام.
        /// عند الفشل النهائي: رسالة واضحة ثم الاستمرار — LoginForm يُظهر خطأ
        /// الاتصال بوضوح، والإقلاع التالي يعيد محاولة الإنشاء تلقائيًا. الاستثناء
        /// الوحيد: فشل ترقية أعمدة الكميات (Upgrade_22) وترحيل الباركودات
        /// (Upgrade_23) حرجان — بعد استنفاد المحاولات يُرفض الإقلاع (لا إطلاق
        /// برنامج الكميات الكسرية أو البيع بالمسح فوق مخطط مقطوع/غير مكتمل).
        /// </summary>
        private static bool EnsureOwnerSetup()
        {
            try
            {
                using var scope = Services.CreateScope();
                var usersService = scope.ServiceProvider.GetRequiredService<Core.Services.clsUsersService>();
                var checkoutService = scope.ServiceProvider.GetRequiredService<Core.Services.clsCheckoutService>();

                // ملف pending-owner الوراثي (نسخة مثبّت أقدم) — تنظيف فقط
                SafeDelete(PendingOwnerFile);

                for (int attempt = 1; ; attempt++)
                {
                    // فشل ترقية أعمدة الكميات فادح (لا إقلاع فوق مخطط INT/مقطوع):
                    // اللافتة تُرتفع قبل ناداء الترقية وتُخفَض بعد نجاحها فقط — فالمرور
                    // اللاحق الذي يفشل قبل الترقية لا يزيلها (آخر معلوم للترحيل فشل/مجهول).
                    bool quantityMigrationAttempted = false;
                    // Upgrade_23 كذلك: فشل ترحيل الباركودات فادح (لا إقلاع فوق مخطط
                    // مقطوع — preflight الاصطدام أو فشل القيد يترك القاعدة بلا
                    // باركودات مُرحَّلة فالبيع بالمسح معطَّل بصمت = خطر محاسبي).
                    bool barcodeMigrationAttempted = false;

                    try
                    {
                        // ترقية المخطط idempotent قبل أي استعلام مستخدمين (القواعد الأقدم
                        // بلا عمود MustChangePassword أو بلا جدول Settings)
                        usersService.EnsureSchemaUpgradesAsync().GetAwaiter().GetResult();

                        // مخطط حجوزات الفواتير المعلقة (StockReservations) — idempotent كذلك
                        checkoutService.EnsureReservationSchemaAsync().GetAwaiter().GetResult();

                        // فهرس جلسة الجرد المفتوحة الفريدة (UQ_StockCounts_OpenProduct) — idempotent كذلك
                        scope.ServiceProvider.GetRequiredService<Core.Services.clsStockCountService>()
                            .EnsureCountSchemaAsync().GetAwaiter().GetResult();

                        // وحدات المنتج (ProductUnits + صفوف الأساس) ثم لقطات وحدة
                        // الإدخال على بنود الفواتير (المرحلة 3) — idempotent كذلك،
                        // ولقطات البنود تشترط وجود جدول الوحدات فتُنادى بعده.
                        var productService = scope.ServiceProvider.GetRequiredService<Core.Services.clsProductService>();
                        productService.EnsureProductUnitsSchemaAsync().GetAwaiter().GetResult();
                        productService.EnsureInvoiceItemSnapshotSchemaAsync().GetAwaiter().GetResult();

                        // أعمدة الكميات العشرة -> DECIMAL(10,3) (Upgrade_22 — idempotent
                        // كذلك): بلا اعتماد على جدول الوحدات فتُنادى بعد ضمانات المرحلة 3
                        // وآخرًا قبل أي شيفرة أعمال تلمس الكميات (الإقلاع هو ناشر الترقية
                        // الوحيد على قاعدة قائمة — المثبّت ينفّذ SaylDB.sql الجديدة فقط).
                        // فشل هذه الترقية فادح — يُعاد للمحلقة كي تُعاد المحاولة، وعند
                        // استنفاد المحاولات يُجهض الإقلاع (لا استمرار صامت فوق مخطط غير متوافق).
                        quantityMigrationAttempted = true;
                        productService.EnsureQuantityColumnsDecimalAsync().GetAwaiter().GetResult();
                        quantityMigrationAttempted = false; // نجحت — ما بعدها يبقى غير حرج كالسابق

                        // باركودات المنتج (ProductBarcodes + ترحيل الباركود الإرثي —
                        // المرحلة 5): idempotent كذلك، وتشترط وجود جدول الوحدات
                        // (اعتماد FK) فتُنادى بعد ضمانات المرحلة 3. فشلها فادح مثل
                        // Upgrade_22: الترحيل داخل معاملة + preflight اصطدام يُرمي
                        // رسالة تسمّي القيم المتصادمة — الاستمرار الصامت فوق قاعدة
                        // بترحيل باركود مقطوع يعطّل البيع بالمسح بصمت.
                        barcodeMigrationAttempted = true;
                        productService.EnsureProductBarcodesSchemaAsync().GetAwaiter().GetResult();
                        barcodeMigrationAttempted = false; // نجحت — ما بعدها يبقى غير حرج كالسابق

                        // ساعة المتجر المركزية: المضيف يسجّل توقيته، والطرفي يقرأه —
                        // فشل الساعة حرج (fail-closed): لا يعمل البرنامج إطلاقًا على
                        // الاحتياطي الإرثي (+3) بعد إقلاع ساعة فاشل، لأن حدود اليوم
                        // والتقارير ستُحسب بتوقيت خاطئ. الإصلاح: تشغيل البرنامج مرة
                        // واحدة على جهاز الخادم المركزي ثم إعادة التشغيل.
                        try
                        {
                            scope.ServiceProvider.GetRequiredService<Core.Services.clsStoreClockService>()
                                .InitializeAsync().GetAwaiter().GetResult();
                        }
                        catch (Core.Services.clsStoreClockService.StoreClockInitializationException scEx)
                        {
                            LogError("STORE_CLOCK", scEx);
                            MessageBox.Show(
                                scEx.Message + "\n" + AppLang.T("Startup.DbRetryHint"),
                                AppLang.T("Common.Title.Error"), MessageBoxButtons.OK, MessageBoxIcon.Warning,
                                MessageBoxDefaultButton.Button1,
                                MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign);
                            return false; // فشل الساعة حرج — لا استمرار في الإقلاع
                        }
                        catch (Exception clockEx)
                        {
                            LogError("STORE_CLOCK", clockEx);
                            MessageBox.Show(
                                "تعذّر تهيئة ساعة المتجر — لن يعمل البرنامج إلا بعد إصلاح المشكلة وإعادة التشغيل.\n" + clockEx.Message,
                                AppLang.T("Common.Title.Error"), MessageBoxButtons.OK, MessageBoxIcon.Warning,
                                MessageBoxDefaultButton.Button1,
                                MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign);
                            return false; // فشل الساعة حرج — لا استمرار في الإقلاع
                        }

                        // حسابات نشطة بالفعل = إعادة تثبيت على قاعدة حية: لا شيء يُنشأ.
                        if (usersService.HasActiveUsersAsync().GetAwaiter().GetResult())
                            return true;

                        var result = usersService.EnsureDefaultAdminAsync().GetAwaiter().GetResult();
                        if (result.IsSuccess)
                            return true;

                        // فشل منطقي (ليس اتصالًا) — لا شاشة إنشاء: رسالة + استمرار،
                        // والإقلاع القادم يعيد المحاولة تلقائيًا.
                        LogError("OWNER_SETUP", new Exception(result.Message));
                        MessageBox.Show(
                            AppLang.T("Owner.Err.Failed", result.Message ?? "") + "\n" +
                            AppLang.T("Startup.DbRetryHint"),
                            AppLang.T("Common.Title.Error"), MessageBoxButtons.OK, MessageBoxIcon.Warning,
                            MessageBoxDefaultButton.Button1,
                            MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign);
                        return true;
                    }
                    catch (Exception ex)
                    {
                        LogError(barcodeMigrationAttempted ? "BARCODE_MIGRATION" : (quantityMigrationAttempted ? "QTY_MIGRATION" : "OWNER_SETUP"), ex);
                        if (attempt >= 6)
                        {
                            if (quantityMigrationAttempted)
                            {
                                // الترقية الإلزامية فشلت بعد كل المحاولات — رفض الإقلاع:
                                // برنامج الكميات الكسرية على مخطط INT/مقطوع يُقرِّب الكميات
                                // صامتًا ويفسد المحاسبي، فالاستمرار غير آمن (لا صمت هنا).
                                try
                                {
                                    MessageBox.Show(
                                        "فشل ترقية أعمدة الكميات إلى DECIMAL (Upgrade_22) — لن يعمل البرنامج على قاعدة بكميات INT أو ترحيل غير مكتمل.\n" +
                                        "أصلح المشكلة (الاتصال/الصلاحيات/القاعدة) ثم أعد تشغيل البرنامج.\n" + ex.Message,
                                        AppLang.T("Common.Title.Error"), MessageBoxButtons.OK, MessageBoxIcon.Error,
                                        MessageBoxDefaultButton.Button1,
                                        MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign);
                                }
                                catch
                                {
                                    // لا شيء أخطر من فشل إظهار رسالة الخطأ نفسها
                                }
                                return false; // فشل الترقية حرج — لا استمرار في الإقلاع
                            }

                            if (barcodeMigrationAttempted)
                            {
                                // ترحيل الباركودات فشل بعد كل المحاولات — رفض الإقلاع
                                // (نمط Upgrade_22): الاستمرار فوق قاعدة بترحيل مقطوع
                                // يعطّل البيع بالمسح بصمت. رسالة preflight تسمّي القيم
                                // المتصادمة إن كان الفشل اصطدامًا (لا إخفاء للتشخيص).
                                try
                                {
                                    MessageBox.Show(
                                        "فشل ترقية باركودات المنتج (Upgrade_23) — لن يعمل البرنامج على قاعدة بترحيل باركود غير مكتمل أو قيم متصادمة.\n" +
                                        "أصلح المشكلة (القيم الإرثية المتصادمة/الاتصال/الصلاحيات) ثم أعد تشغيل البرنامج.\n" + ex.Message,
                                        AppLang.T("Common.Title.Error"), MessageBoxButtons.OK, MessageBoxIcon.Error,
                                        MessageBoxDefaultButton.Button1,
                                        MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign);
                                }
                                catch
                                {
                                    // لا شيء أخطر من فشل إظهار رسالة الخطأ نفسها
                                }
                                return false; // فشل الترحيل حرج — لا استمرار في الإقلاع
                            }

                            // كل المحاولات فشلت — رسالة اتصال صريحة، بلا أي شاشة إنشاء
                            MessageBox.Show(
                                AppLang.T("Startup.DbNotReady"),
                                AppLang.T("Common.Title.Error"), MessageBoxButtons.OK, MessageBoxIcon.Warning,
                                MessageBoxDefaultButton.Button1,
                                MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign);
                            return true;
                        }
                        Thread.Sleep(5000); // خدمة SQL/Browser قد يكونان يجهزان بعد التثبيت
                    }
                }
            }
            catch (Exception ex)
            {
                LogError("OWNER_SETUP", ex);
                // لا نمنع الدخول إذا فشل المسار غير الحرج — التحذير يكفي
                MessageBox.Show(
                    AppLang.T("Owner.Err.Unexpected"),
                    AppLang.T("Common.Title.Error"), MessageBoxButtons.OK, MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button1,
                    MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign);
                return true;
            }
        }

        private static void SafeDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { /* حذف الملف ليس حرجًا */ }
        }
    }
}
