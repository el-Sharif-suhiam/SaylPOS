/* ============================================================
   Upgrade_26 - التسلسل الشهري للباركود الداخلي YYYYMMNNNNNN
   ------------------------------------------------------------
   لماذا: سياسة 4→8 (Upgrade_25) كانت تولّد رموزًا عشوائية الطول
   لا تحمل معنى. السياسة الجديدة: رمز شهري متسلسل ثابت الطول —
   YYYYMM (سنة وشهر توقيت المتجر) + 6 خانات تسلسل تبدأ 000001
   ويعاد تصفيرها كل شهر. تسلسل واحد على مستوى القاعدة كلها
   (لا لكل منتج/طرفية/وحدة)، والنفاد عند 999999 خطأ عمل صريح
   لا التفاف ولا إعادة استخدام.

   ضمانات المحرك:
   - BarcodeNumberCounters: صف عدّاد لكل شهر (Period CHAR(6)
     'YYYYMM' مفتاح أساسي) — العدّاد في القاعدة لا في ذاكرة
     التطبيق، وكل الطرفيات تشاركه عبر SQL Server.
   - CHECK على الصيغة: 6 أرقام وشهر بين 01 و12 وسنة 2000-2099
     — الصف الفاسد يُرفض في المحرك لا في الكود وحده.
   - CHECK على السقف: LastNumber بين 0 و999999 — تجاوز السعة
     مستحيل حتى بخطأ كود (لا قيمة 1000000 تُخزَّن أبدًا).
   - التخصيص نفسه: قفل تطبيقي بمفتاح الشهر ('BarcodeNumber:YYYYMM')
     بمالك المعاملة + تحديث العدّاد + إدراج صف الباركود في
     المعاملة نفسها (clsProductService.GenerateInternalBarcodeAsync)
     — تراجع الإدراج يتراجع معه العدّاد (لا رقم يُستهلك لفشل)،
     والالتزام يجعل الرقم مستهلكًا نهائيًا.
   - حجز الرموز المولَّدة باقٍ كما هو (Upgrade_25 لا يُمس):
     IsGenerated + UQ_ProductBarcodes_Barcode_Generated — تعطيل
     الرمز أو حذف منتجه لا يُعيد رقمه أبدًا.

   الأمان التاريخي: هذه الترقية إضافية خالصة (جدول جديد فارغ) —
   لا تُمس أي صف باركود قائم: الإرثي (S + 11 خانة) والمولَّد
   4→8 واليدوي كلها تبقى بقيمها وتصنيفها كما هي، والرموز اليدوية
   التي تصادف صيغة YYYYMMNNNNNN تبقى يدوية (التصنيف من عمود
   IsGenerated المخزَّن لا من شكل الرمز).

   Idempotent - حوار OBJECT_ID على مستوى الجدول: إعادة التشغيل
   بلا ضرر (الجدول مرة واحدة، لا backfill ولا تحديث صفوف).
   ============================================================ */

SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

-- ═══ جدول عدّاد التسلسل الشهري — صف لكل شهر (مفتاح Period) ═══
IF OBJECT_ID(N'dbo.BarcodeNumberCounters', N'U') IS NULL
    CREATE TABLE dbo.BarcodeNumberCounters
    (
        Period CHAR(6) NOT NULL
            CONSTRAINT PK_BarcodeNumberCounters PRIMARY KEY,
        LastNumber INT NOT NULL
            CONSTRAINT DF_BarcodeNumberCounters_LastNumber DEFAULT (0)
            CONSTRAINT CK_BarcodeNumberCounters_Number
                CHECK (LastNumber BETWEEN 0 AND 999999),
        LastUpdatedAtUtc DATETIME2(3) NOT NULL
            CONSTRAINT DF_BarcodeNumberCounters_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT CK_BarcodeNumberCounters_Period
            CHECK (Period LIKE '[0-9][0-9][0-9][0-9][0-9][0-9]'
                   AND SUBSTRING(Period, 5, 2) BETWEEN '01' AND '12'
                   AND SUBSTRING(Period, 1, 4) BETWEEN '2000' AND '2099')
    );
GO
