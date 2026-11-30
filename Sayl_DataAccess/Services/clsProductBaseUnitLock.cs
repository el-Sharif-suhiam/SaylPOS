using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Sayl.Core.Data;

namespace Sayl.Core.Services
{
    /// <summary>
    /// قفل تطبيقي مسمّى لكل منتج (sp_getapplock بمالك المعاملة) يُسلسِل إعادة
    /// تسمية وحدة الأساس مع كُتّاب الحركات/المخزون: التسمية تأخذ Exclusive،
    /// ومن يُدخل بنود فواتير/دفعات/حركات/جرد/حجوزات لمنتج ما يأخذ Shared
    /// أول المعاملة — فلا تُدرج صفوف بوحدة الأساس القديمة بين فحص التاريخ
    /// في التسمية والتزامها. القفل لكل منتج: منتجات غير مرتبطة لا تُتسلسل.
    /// </summary>
    public static class clsProductBaseUnitLock
    {
        public static string Resource(int productId) => $"ProductBaseUnitRename:{productId}";

        private const int LockTimeoutMs = 10000;

        /// <summary>
        /// يأخذ Shared على موارد منتجات العملية داخل المعاملة الجارية — يُنادى
        /// أول المعاملة قبل أي قراءة/كتابة على جداول الحركات. يعيد رسالة ازدحام
        /// عربية عند فشل القفل (انتهاء المهلة) أو null عند النجاح.
        /// </summary>
        public static async Task<string?> AcquireSharedAsync(
            SaylDbContext dbContext, IEnumerable<int> productIds)
        {
            // ترتيب ثابت تصاعديًا لمعرفات المنتجات — تعدد الأقفال بترتيب واحد
            // يمنع الطريق المسدود بين كاتبين متوازيين يحملان مجموعات متداخلة.
            foreach (int productId in productIds.Distinct().OrderBy(id => id))
            {
                string? error = await AcquireAsync(dbContext, productId, "Shared");
                if (error != null)
                    return error;
            }

            return null;
        }

        /// <summary>Exclusive للتسمية — يُنادى داخل معاملة التسمية قبل إعادة قراءة التاريخ.</summary>
        public static async Task<string?> AcquireExclusiveAsync(SaylDbContext dbContext, int productId)
            => await AcquireAsync(dbContext, productId, "Exclusive");

        private static async Task<string?> AcquireAsync(SaylDbContext dbContext, int productId, string lockMode)
        {
            var conn = (Microsoft.Data.SqlClient.SqlConnection)dbContext.Database.GetDbConnection();
            int lockResult;
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = (Microsoft.Data.SqlClient.SqlTransaction)dbContext.Database.CurrentTransaction!.GetDbTransaction();
                cmd.CommandText = "DECLARE @r int; EXEC @r = sys.sp_getapplock @Resource = @res, @LockMode = @mode, @LockOwner = 'Transaction', @LockTimeout = "
                    + LockTimeoutMs + "; SELECT @r";
                cmd.Parameters.AddWithValue("@res", Resource(productId));
                cmd.Parameters.AddWithValue("@mode", lockMode);
                lockResult = (int)(await cmd.ExecuteScalarAsync())!;
            }

            return lockResult < 0
                ? "ازدحام في العمليات — إعادة تسمية وحدة أساس قيد التنفيذ على أحد المنتجات، حاول مرة أخرى بعد لحظات."
                : null;
        }
    }
}
