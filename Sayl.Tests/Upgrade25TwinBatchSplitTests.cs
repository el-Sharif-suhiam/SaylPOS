using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Sayl.Core.Data;
using Sayl.Core.Services;
using Xunit;

namespace Sayl.Tests;

/// <summary>
/// Regression: runtime Upgrade_25 twin must handle the real upgrade path where
/// dbo.ProductBarcodes exists but IsGenerated column does not yet exist.
/// The SQL references IsGenerated after adding it, so execution must be split
/// into batches (SQL Server compiles a batch before executing it).
/// </summary>
public partial class Upgrade25TwinBatchSplitTests
{
    private readonly string _dbName = $"SaylCogsTest_{Guid.NewGuid():N}";

    private string Cs =>
        $@"Server=(localdb)\MSSQLLocalDB;Database={_dbName};Trusted_Connection=True;TrustServerCertificate=True";

    [Fact]
    public async Task EnsureProductBarcodesSchemaAsync_TableExistsWithoutIsGenerated_AddsColumnAndIndex()
    {
        SafeDrop();
        try
        {
            ExecMaster($"CREATE DATABASE [{_dbName}];");
            ExecDb(@"
CREATE TABLE dbo.Products(ProductId INT IDENTITY(1,1) PRIMARY KEY, Name NVARCHAR(100) NOT NULL, Barcode NVARCHAR(50) NULL, Unit NVARCHAR(20) NULL);
CREATE TABLE dbo.ProductUnits(ProductUnitId INT IDENTITY(1,1) PRIMARY KEY, ProductId INT NOT NULL, Name NVARCHAR(20) NOT NULL, IsBase BIT NOT NULL);
CREATE TABLE dbo.ProductBarcodes(
    ProductBarcodeId INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ProductBarcodes PRIMARY KEY,
    ProductId INT NOT NULL,
    ProductUnitId INT NOT NULL,
    Barcode NVARCHAR(50) NOT NULL,
    IsActive BIT NOT NULL CONSTRAINT DF_ProductBarcodes_IsActive DEFAULT (1),
    CreatedAt DATETIME2 NULL CONSTRAINT DF_ProductBarcodes_CreatedAt DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT FK_ProductBarcodes_Product FOREIGN KEY (ProductId) REFERENCES dbo.Products(ProductId),
    CONSTRAINT FK_ProductBarcodes_ProductUnit FOREIGN KEY (ProductUnitId) REFERENCES dbo.ProductUnits(ProductUnitId),
    CONSTRAINT CK_ProductBarcodes_Barcode CHECK (Barcode <> N''),
    CONSTRAINT CK_ProductBarcodes_BarcodeTrim CHECK (Barcode = LTRIM(RTRIM(Barcode))),
    CONSTRAINT UQ_ProductBarcodes_Product_Barcode UNIQUE (ProductId, Barcode)
);
CREATE UNIQUE INDEX UQ_ProductBarcodes_Barcode_Active ON dbo.ProductBarcodes(Barcode) WHERE IsActive = 1;
CREATE INDEX IX_ProductBarcodes_Product ON dbo.ProductBarcodes(ProductId);
INSERT INTO dbo.Products(Name) VALUES(N'p');
INSERT INTO dbo.ProductUnits(ProductId,Name,IsBase) VALUES(1,N'piece',1);
INSERT INTO dbo.ProductBarcodes(ProductId,ProductUnitId,Barcode,IsActive) VALUES(1,1,N'S26010100001',1);
");

            var options = new DbContextOptionsBuilder<SaylDbContext>().UseSqlServer(Cs).Options;
            await using (var db = new SaylDbContext(options))
            {
                await new clsProductService(db).EnsureProductBarcodesSchemaAsync();
            }

            // Column added, index created, existing row preserved and NOT auto-classified.
            Assert.Equal(1, ScalarInt("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.ProductBarcodes') AND name = N'IsGenerated'"));
            Assert.Equal(1, ScalarInt("SELECT COUNT(*) FROM sys.indexes WHERE name = N'UQ_ProductBarcodes_Barcode_Generated' AND object_id = OBJECT_ID(N'dbo.ProductBarcodes')"));
            Assert.Equal(0, ScalarInt("SELECT IsGenerated FROM dbo.ProductBarcodes WHERE Barcode = N'S26010100001'"));
            Assert.Equal(1, ScalarInt("SELECT COUNT(*) FROM dbo.ProductBarcodes WHERE Barcode = N'S26010100001'"));

            // Idempotent rerun.
            await using (var db = new SaylDbContext(options))
            {
                await new clsProductService(db).EnsureProductBarcodesSchemaAsync();
            }
            Assert.Equal(0, ScalarInt("SELECT IsGenerated FROM dbo.ProductBarcodes WHERE Barcode = N'S26010100001'"));
        }
        finally
        {
            SafeDrop();
        }
    }

    private int ScalarInt(string sql)
    {
        using var cn = new SqlConnection(Cs);
        cn.Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private void ExecDb(string sql)
    {
        using var cn = new SqlConnection(Cs);
        cn.Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 120;
        cmd.ExecuteNonQuery();
    }

    private void ExecMaster(string sql)
    {
        var master = new SqlConnectionStringBuilder(Cs) { InitialCatalog = "master" }.ConnectionString;
        using var cn = new SqlConnection(master);
        cn.Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 120;
        cmd.ExecuteNonQuery();
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^SaylCogsTest(_[0-9a-fA-F]{32})?$")]
    private static partial System.Text.RegularExpressions.Regex SafeName();

    private void SafeDrop()
    {
        if (!SafeName().IsMatch(_dbName)) throw new InvalidOperationException("unsafe");
        var master = new SqlConnectionStringBuilder(Cs) { InitialCatalog = "master" }.ConnectionString;
        using var cn = new SqlConnection(master);
        cn.Open();
        using (var check = cn.CreateCommand())
        {
            check.CommandText = "SELECT name FROM sys.databases WHERE name=@n";
            check.Parameters.AddWithValue("@n", _dbName);
            if (check.ExecuteScalar() is null) return;
        }
        using var drop = cn.CreateCommand();
        drop.CommandText = $"ALTER DATABASE [{_dbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_dbName}];";
        drop.ExecuteNonQuery();
    }
}
