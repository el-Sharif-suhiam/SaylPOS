using System.Text;
using Common.DTOs;
using Sayl.Core.Services;

namespace Sayl.UI.Infrastructure
{
    /// <summary>لغة طابعة الملصقات — الموديل يعمم بلا ربط بجهاز:
    ///  • Zpl: عائلة Zebra وTSC وXprinter وGodex (الأوسع انتشارًا)
    ///  • EscPos: الطابعات الرخيصة بوضع الملصقات (نفس عائلة طابعة الإيصال)
    /// كلاهما يولّد الباركود داخل الطابعة نفسها — لا صور ولضغط، المطفا حادة.</summary>
    internal enum LabelPrinterLanguage { Zpl, EscPos }

    /// <summary>مقاس ملصق معد مسبقًا (مم) — المحتوى: الباركود + رقمه تحته فقط.</summary>
    internal record LabelSize(int WidthMm, int HeightMm)
    {
        public string Caption => $"{WidthMm}×{HeightMm}mm";
    }

    /// <summary>
    /// طباعة ملصقات باركود للمنتجات — باركود المنتج الحقيقي (ما دخلته عند
    /// الإضافة) + رقمه المقروء تحته. الإرسال RAW عبر Winspool (Task.Run)
    /// بنفس تقنية طابعة الإيصals. أي فشل يعود رسالة صريحة لا صمت.
    /// </summary>
    internal static class LabelPrinter
    {
        /// <summary>مقاسات جاهزة تغطي لفائف السوق — الافتراضي 40×25 (حد 25مم التالي طلب المالك).</summary>
        public static readonly LabelSize[] PresetSizes =
        [
            new(30, 20),
            new(40, 25),
            new(50, 30),
            new(58, 40),
        ];

        public static IEnumerable<string> GetInstalledPrinters() => ReceiptPrinter.GetInstalledPrinters();

        /// <summary>طباعة كمية ملصقات لباركود منتج — تعود (نجاح، رسالة).
        /// M4: اسم المنتج/الوحدة اختياريان فوق الباركود (ملصق مُثرى) —
        /// إيهما null يبقى الخرج بايتًا مطابقًا للنسخة القديمة حرفيًا.</summary>
        public static async Task<(bool ok, string message)> PrintProductBarcodeAsync(
            string barcode, int copies, LabelSize size, string printerName, LabelPrinterLanguage lang,
            string? productName = null, string? unitName = null)
        {
            if (string.IsNullOrWhiteSpace(barcode))
                return (false, AppLang.T("Label.Msg.NoBarcode"));
            if (copies < 1) copies = 1;

            // المرحلة 5: بوابة قبل الإرسال — محرف خارج ASCII المطبوع على
            // ESC/POS يصمت رمز '?' (رمز مطبوع لا يطابق ما في القاعدة) —
            // الرفض هنا صريح برسالة واضحة بدل طباعة رمز مكسور بصمت
            if (!clsBarcodeCharset.IsValidPrintableAscii(barcode.Trim()))
                return (false, AppLang.T("Label.Msg.InvalidChars"));

            return await Task.Run(() =>
            {
                try
                {
                    byte[] bytes = lang == LabelPrinterLanguage.Zpl
                        ? BuildZpl(barcode.Trim(), copies, size.WidthMm, size.HeightMm, productName, unitName)
                        : BuildEscPos(barcode.Trim(), copies, productName, unitName);

                    bool ok = ReceiptPrinter.SendBytesToPrinter(printerName, bytes, docName: "Sayl Label");
                    return ok
                        ? (true, AppLang.T("Label.Msg.Printed", copies))
                        : (false, AppLang.T("Label.Msg.PrinterUnavailable", printerName));
                }
                catch (Exception ex)
                {
                    return (false, AppLang.T("Label.Msg.PrintError", ex.Message));
                }
            });
        }

        // ───────────────────────── ZPL (203dpi افتراضي: 8 نقاط/مم) ─────────────────────────
        // مثال الطباعة: ^BC Code128 داخل الطابعة بخط معرف مقروء (Y) — الأرقام تُطبع تحته تلقائيًا.
        // M4: نص المنتج/الوحدة اختياري فوق الباركود (سطران كحد أقصى). بلا نص = الخرج
        // القديم حرفيًا. بنص = ^CI28 (UTF-8) وترميز UTF-8 — الأرقام ASCII متطابقة
        // البايت فسلوك الباركود نفسه محفوظ؛ وبلا نص يبقى ^CI27/ASCII كما كان
        // بايتًا بايتًا (لا تغيير إطلاقًا في مسار الطباعة القائم).
        // حساب أصغر مقاس 30×20مم (240×160 نقطة) بنص سطرين:
        //   سطر نص ≈ nH/10 = 16 نقطة → سطران = 32، الباركود منزَّل 32 فتبدأ عند y=36
        //   (مع هامش علوي 4)، ارتفاع الأعمدة 0.42×160 ≈ 67 → تنتهي عند 103،
        //   وأرقام HRI (تطبعها الطابعة داخل كتلة ^BC) ≈ 20 تحتها → 123 ≤ 160
        //   بفائض 37 نقطة — لا تداخل ولا قص حتى بأصغر مقاس.
        private static byte[] BuildZpl(string code, int copies, int wMm, int hMm,
            string? productName, string? unitName)
        {
            int nW = wMm * 8, nH = hMm * 8;

            // سطرا النص (المنتج ثم الوحدة) — القصّ ليناسبا عرض الملصق: ^A0N بخط
            // قابل للتحجيم يتسع ≈ nW/12 خانة تقريبًا عند ارتفاع nH/10 (الأسماء
            // العربية الطويلة تُقصّ لا تُحشر فتخرج عن حافة الملصق)
            int lineH = nH / 10;
            int maxChars = nW / 12;
            List<string> lines = new(2);
            if (!string.IsNullOrWhiteSpace(productName))
                lines.Add(TruncateForLabel(SanitizeLabelText(productName.Trim(), zpl: true), maxChars));
            if (!string.IsNullOrWhiteSpace(unitName))
                lines.Add(TruncateForLabel(SanitizeLabelText(unitName.Trim(), zpl: true), maxChars));
            bool hasText = lines.Count > 0;

            // بنص: 0.42 من الارتفاع (كان 0.55) — تصغير الأعمدة يوفر مساحة النص
            int barHeight = hasText
                ? Math.Max(30, (int)(nH * 0.42))
                : Math.Max(40, (int)(nH * 0.55));

            // تقدير عرض Code128: ~11 وحدات×2 نقطة لكل حرف + حدود — توسيط تقريبي يحمي الحواف
            int estWidth = (code.Length + 2) * 22;
            int x = Math.Max(4, (nW - Math.Min(estWidth, nW - 8)) / 2);

            // الترميز: بنص = ^CI28 (UTF-8) وترميز UTF-8؛ بلا نص = ^CI27 وASCII
            // كما كان — المخرج بايتًا بايتًا مطابق للنسخة القديمة (مسار
            // LabelPrintForm القائم) لأن المحتوى ASCII محض في الحالتين والتحول
            // يحدث حصرًا عندما يوجد نص يحتاج UTF-8 فعلًا
            string ci = hasText ? "28" : "27";
            string zpl = $"^XA^FWN^CI{ci}" +
                         $"^PW{nW}^LL{nH}^LH0,0^LT0";

            // سطرا النص فوق الباركود — توسيط تقريبي بعرض خانة ≈ lineH×0.75
            // (خط ^A0N المتحجّم: عرض الخانة قريب من ثلاثة أرباع ارتفاعها)
            int y = 4;
            if (hasText)
            {
                foreach (string line in lines)
                {
                    int charW = Math.Max(6, (int)(lineH * 0.75));
                    int tx = Math.Max(4, (nW - Math.Min(line.Length * charW, nW - 8)) / 2);
                    zpl += $"^FO{tx},{y}^A0N,{lineH},{charW}^FD{line}^FS";
                    y += lineH;
                }
            }

            // المرحلة 5: بيانات الرمز حرفية ما لم تحوِ محرف ZPL خاص (^ ~ _) —
            // وحين تحويها: ‎^FH_‎ يُفعَّل على الحقل والخاص يُهرَب سداسيًا فيبقى
            // الرمز بيانات صحيحة في Code128 ولا يُحقن أمر طابعة في حقل بيانات.
            // بلا محارف خاصة: الخرج بايتًا بايتًا مطابق للنسخة السابقة
            string special = clsBarcodeCharset.NeedsZplHexEscape(code)
                ? "^FH_"
                : string.Empty;
            zpl += $"^FO{x},{y}" +
                   $"^BY2,2.5,{barHeight}" +
                   $"^BCN,{barHeight},Y,N,N" +
                   $"{special}^FD{clsBarcodeCharset.EscapeZplFieldData(code)}^FS" +
                   $"^PQ{copies},0,0,N" +
                   $"^XZ";

            return hasText ? Encoding.UTF8.GetBytes(zpl) : Encoding.ASCII.GetBytes(zpl);
        }

        /// <summary>قصّ سطر الملصق إلى حد الخانات (تدقيق حرفي حرفيًا كي لا
        /// يتجاوز عرض الملصق) — فارغ يبقى فارغًا.</summary>
        private static string TruncateForLabel(string text, int maxChars)
            => text.Length <= maxChars ? text : text[..maxChars];

        /// <summary>تنظيف نص الملصق قبل حقنه في تدفق الطباعة: حروف التحكم تُحذف
        /// (تنكسر التعليمات وسط الملصقة)، وعلى ZPL تُستبدل محارف أوامر الطابعة
        /// (^ ~ \) بمسافة كي لا يُحقن أمر شارد داخل ^FD من اسم منتج/وحدة.
        /// الرمز نفسه (S+أرقام أو EAN) آمن حرفيًا فلا يُمس — والتنظيف في فرع
        /// النص حصرًا فمسار بلا نص يبقى بايتًا بايتًا كما كان.</summary>
        private static string SanitizeLabelText(string text, bool zpl)
        {
            var sb = new StringBuilder(text.Length);
            foreach (char c in text)
            {
                if (char.IsControl(c)) continue;                                // C0 + DEL
                if (zpl && (c == '^' || c == '~' || c == '\\')) { sb.Append(' '); continue; }
                sb.Append(c);
            }
            return sb.ToString();
        }

        // ───────────────────────── ESC/POS وضع الملصقات ─────────────────────────
        // الطابعة توزّع ملصقًا لكل «باركود + FF» — يعتمد معايرة فجوة اللوحة (إعداد الطابعة).
        // HRI تحت الباركود (GS H 2) = الرقم المقروء تلقائيًا — نفس محتوى ZPL.
        // M4: نص المنتج/الوحدة اختياري قبل كتلة الباركود بترميز CP1256 —
        // نفس تقنية الإيصال (ReceiptPrinter: ESC t 23 + Encoding 1256) حرفيًا.
        // بلا نص = بايتات النسخة القديمة تمامًا (لا ESC t ولا أسطر).
        // DefaultPaperWidthColumns في ReceiptPrinter خاص — حد آمن مطابق للإيصال 42 عمودًا.
        private const int EscPosPaperWidthColumns = 42;

        private static byte[] BuildEscPos(string code, int copies,
            string? productName, string? unitName)
        {
            var b = new List<byte>();
            b.AddRange([0x1B, 0x40]);                 // ESC @ init

            // النص اختياري: تبديل صفحة الترميز CP1256 مرة واحدة ثم أسطر المنتج/الوحدة
            // (قبل كل باركود داخل الحلقة كي تحمل كل ملصقة نصها)
            bool ean13 = code.Length == 13 && code.All(char.IsDigit);
            List<string>? textLines = null;
            Encoding? cp1256 = null;
            if (!string.IsNullOrWhiteSpace(productName) || !string.IsNullOrWhiteSpace(unitName))
            {
                // الترميز داخل الفرع حصرًا — بلا نص لا نداء ترميز إضافي أصلًا
                cp1256 = Encoding.GetEncoding(1256);
                b.AddRange([0x1B, 0x74, 0x17]);       // ESC t 23 → CP1256 (كالإيصال)
                textLines = new List<string>(2);
                if (!string.IsNullOrWhiteSpace(productName))
                    textLines.Add(TruncateForLabel(SanitizeLabelText(productName.Trim(), zpl: false), EscPosPaperWidthColumns));
                if (!string.IsNullOrWhiteSpace(unitName))
                    textLines.Add(TruncateForLabel(SanitizeLabelText(unitName.Trim(), zpl: false), EscPosPaperWidthColumns));
            }

            b.AddRange([0x1D, 0x48, 0x02]);           // HRI تحته
            b.AddRange([0x1D, 0x77, 0x02]);           // عرض الوحدة Ç2
            b.AddRange([0x1D, 0x68, 0x50]);           // ارتفاع 80 نقطة

            for (int i = 0; i < copies; i++)
            {
                if (textLines != null && cp1256 != null)
                {
                    // أسطر النص قبل الباركود داخل الحلقة — كل ملصقة تحمل نصها
                    // (ترميز CP1256 نفسه المعتمد في طابعة الإيصال للعربية)
                    foreach (string line in textLines)
                        b.AddRange(cp1256.GetBytes(line + "\n"));
                }

                if (ean13)
                {
                    // EAN-13 أصلي: GS k 2 13 + الرقم — أسرع مسار مقروء الدرجات
                    b.AddRange([0x1D, 0x6B, 0x02, 0x0D]);
                    b.AddRange(code.Select(c => (byte)c));
                }
                else
                {
                    // CODE128 (م=73): "{B" + كود ثم NUL — أي أرقام/رموز مخصصة.
                    // المرحلة 5: '{' الحرفي يُهرَّب (‎{{‎) كي لا يفسد تبديل
                    // المجموعة B — والطول يُحسب على الصورة المهرَّبة
                    string escaped = clsBarcodeCharset.EscapeEscPosCode(code);
                    byte[] data = Encoding.ASCII.GetBytes("{B" + escaped + "\0");
                    b.AddRange([(byte)0x1D, (byte)0x6B, 0x73, (byte)data.Length]);
                    b.AddRange(data);
                }
                b.Add(0x0C);                          // FF: إخراج/تقديم ملصق واحد
            }
            return [.. b];
        }
    }
}
