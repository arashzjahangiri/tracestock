using System.Net;
using System.Net.Http.Json;
using System.Text;
using k8s;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using TraceStock.Ingestion.Api.Imports;
using Xunit;

namespace TraceStock.Ingestion.Api.Tests;

// The connector end to end against PostgreSQL 18, with the password read from a fake
// Kubernetes Secret as in the cluster. Needs Docker: release.yml skips these (ADR 0014, decision 7).
[Trait("Category", "Integration")]
[Collection(IngestDatabase.Collection)]
public sealed class ImportEndpointTests(IngestDatabase database)
{
    private static readonly string[] RetailHeaders =
        ["Invoice", "StockCode", "Description", "Quantity", "InvoiceDate", "Price", "Customer ID", "Country"];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CsvUpload_IsStagedAsText()
    {
        await using var app = await StartAsync();
        var csv = """
            order_id,sku,description,quantity,ordered_at,unit_price,customer_id,country
            536365,85123A,"WHITE HANGING HEART T-LIGHT HOLDER",6,2010-12-01 08:26:00,2.55,17850,United Kingdom
            C536379,D,Discount,-1,2010-12-01 09:41:00,27.50,,United Kingdom
            536380,22961,JAM MAKING SET PRINTED,twenty,01/12/2010,1.45,17809,
            """;

        var response = await UploadAsync(app.Client, "sales-csv", "sales.csv", Encoding.UTF8.GetBytes(csv));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var accepted = await response.Content.ReadFromJsonAsync<ImportBatch>(Cancel);
        Assert.Equal($"/imports/{accepted!.Id}", response.Headers.Location?.OriginalString);
        Assert.Equal("sales.csv", accepted.FileName);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(csv))), accepted.FileSha256);

        var batch = await WaitForAsync(app.Client, accepted.Id);
        Assert.Equal("succeeded", batch.Status);
        Assert.Equal(3, batch.RowCount);
        // Bad values stay as they were: task 6 reports them.
        Assert.Equal("twenty", await database.ScalarAsync<string>(
            "SELECT quantity FROM ingest.sales_row WHERE batch_id = $1 AND source_row = 4", batch.Id));
        Assert.Equal(DBNull.Value, await database.ScalarAsync<object>(
            "SELECT customer_id FROM ingest.sales_row WHERE batch_id = $1 AND source_row = 3", batch.Id));
    }

    [Fact]
    public async Task ExcelUpload_WithTheOnlineRetailProfile_StagesBothYearSheets()
    {
        await using var app = await StartAsync();
        var workbook = TestWorkbook.Create(
            ("Year 2009-2010", [RetailHeaders, ["489434", "85048", "15CM CHRISTMAS GLASS BALL 20 LIGHTS", 12, new DateTime(2009, 12, 1, 7, 45, 0), 6.95, 13085, "United Kingdom"]]),
            ("Year 2010-2011", [RetailHeaders, ["536365", "85123A", "WHITE HANGING HEART T-LIGHT HOLDER", 6, new DateTime(2010, 12, 1, 8, 26, 0), 2.55, 17850, "United Kingdom"]]));

        var response = await UploadAsync(app.Client, "online-retail-ii", "online_retail_II.xlsx", workbook);
        var batch = await WaitForAsync(app.Client, (await response.Content.ReadFromJsonAsync<ImportBatch>(Cancel))!.Id);

        Assert.Equal("succeeded", batch.Status);
        Assert.Equal(2, batch.RowCount);
        Assert.Equal("2010-12-01 08:26:00", await database.ScalarAsync<string>(
            "SELECT ordered_at FROM ingest.sales_row WHERE batch_id = $1 AND source_sheet = 'Year 2010-2011'", batch.Id));
    }

    [Fact]
    public async Task AFileThatDoesNotMatchItsProfile_FailsWithItsReasonAndLeavesNoRows()
    {
        await using var app = await StartAsync();

        var response = await UploadAsync(app.Client, "sales-csv", "sales.csv", "order_id,sku\n1,2\n"u8.ToArray());
        var batch = await WaitForAsync(app.Client, (await response.Content.ReadFromJsonAsync<ImportBatch>(Cancel))!.Id);

        Assert.Equal("failed", batch.Status);
        Assert.StartsWith("Column 'description' (field description) is not in the header row of the file.", batch.Error, StringComparison.Ordinal);
        Assert.Equal(0L, await database.ScalarAsync<long>("SELECT count(*) FROM ingest.sales_row WHERE batch_id = $1", batch.Id));
    }

    [Fact]
    public async Task AFailureAfterRowsWereSent_RollsThemBackAndTheNextImportWorks()
    {
        await using var app = await StartAsync();
        // The first sheet's rows are sent before the reader finds that the second sheet is missing.
        var workbook = TestWorkbook.Create(
            ("Year 2009-2010", [RetailHeaders, ["489434", "85048", "BALL", 12, new DateTime(2009, 12, 1), 6.95, 13085, "United Kingdom"]]));

        var response = await UploadAsync(app.Client, "online-retail-ii", "only-one-year.xlsx", workbook);
        var failed = await WaitForAsync(app.Client, (await response.Content.ReadFromJsonAsync<ImportBatch>(Cancel))!.Id);

        Assert.Equal("failed", failed.Status);
        Assert.Equal("The workbook has no sheet 'Year 2010-2011'.", failed.Error);
        Assert.Equal(0L, await database.ScalarAsync<long>("SELECT count(*) FROM ingest.sales_row WHERE batch_id = $1", failed.Id));
        var csv = "order_id,sku,description,quantity,ordered_at,unit_price,customer_id,country\n1,A,,1,,,,\n"u8.ToArray();
        Assert.Equal("succeeded", (await UploadAndWaitAsync(app.Client, csv)).Status);
    }

    [Fact]
    public async Task UnknownProfileOrMissingFile_IsRejectedAtOnce()
    {
        await using var app = await StartAsync();

        var unknown = await UploadAsync(app.Client, "no-such-profile", "a.csv", "x"u8.ToArray());
        using var noFile = new MultipartFormDataContent { { new StringContent("sales-csv"), "profile" } };
        var missing = await app.Client.PostAsync("/imports", noFile, Cancel);

        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Contains("online-retail-ii, sales-csv", await unknown.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.Client.GetAsync($"/imports/{Guid.NewGuid()}", Cancel)).StatusCode);
    }

    [Fact]
    public async Task AfterARotation_NewConnectionsUseTheNewPassword()
    {
        await using var app = await StartAsync();
        var csv = "order_id,sku,description,quantity,ordered_at,unit_price,customer_id,country\n1,A,,1,,,,\n"u8.ToArray();
        Assert.Equal("succeeded", (await UploadAndWaitAsync(app.Client, csv)).Status);

        // CloudNativePG changes the role's password, then the Secret. Pooled connections stay
        // authenticated, so close them to force new ones.
        await database.RotatePasswordAsync();
        app.Kubernetes.Password = database.IngestionPassword;
        NpgsqlConnection.ClearAllPools();

        Assert.Equal("succeeded", (await UploadAndWaitAsync(app.Client, csv)).Status);
    }

    [Fact]
    public async Task AtStart_UnfinishedBatchesFailAndMigrationsRunOnce()
    {
        var id = Guid.CreateVersion7();
        await using (var first = await StartAsync())
        {
            await database.ExecuteAsync($"""
                INSERT INTO ingest.import_batch (id, profile, kind, file_name, file_sha256, file_bytes, status)
                VALUES ('{id}', 'sales-csv', 'sales', 'lost.csv', '00', 1, 'running')
                """);
        }

        await using var second = await StartAsync();

        var batch = await second.Client.GetFromJsonAsync<ImportBatch>($"/imports/{id}", Cancel);
        Assert.Equal("failed", batch!.Status);
        Assert.Contains("Upload the file again", batch.Error, StringComparison.Ordinal);
        Assert.Equal((long)TraceStock.Ingestion.Api.Database.Migrator.Scripts.Count, await database.ScalarAsync<long>("SELECT count(*) FROM ingest.schema_migration"));
    }

    private async Task<TestApp> StartAsync()
    {
        var kubernetes = new FakeKubernetes { Password = database.IngestionPassword };
        var directory = Directory.CreateTempSubdirectory("ingest-uploads-").FullName;
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseSetting("Database:ConnectionString", database.IngestionConnectionString);
            host.UseSetting("Database:PasswordSecret:Namespace", FakeKubernetes.Namespace);
            host.UseSetting("Database:PasswordSecret:Name", FakeKubernetes.SecretName);
            host.UseSetting("Database:PasswordRefreshInterval", "00:00:01");
            host.UseSetting("Imports:Directory", directory);
            host.ConfigureTestServices(services =>
            {
                services.RemoveAll<IKubernetes>();
                services.AddSingleton(kubernetes.CreateClient());
            });
        });
        var app = new TestApp(factory, kubernetes, directory);

        // The worker migrates first; until then the endpoints answer 503.
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while ((await app.Client.GetAsync($"/imports/{Guid.Empty}", Cancel)).StatusCode == HttpStatusCode.ServiceUnavailable)
        {
            Assert.True(DateTime.UtcNow < deadline, "The service did not get ready in 60 s.");
            await Task.Delay(200, Cancel);
        }

        return app;
    }

    private static async Task<ImportBatch> UploadAndWaitAsync(HttpClient client, byte[] csv)
    {
        var response = await UploadAsync(client, "sales-csv", "sales.csv", csv);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return await WaitForAsync(client, (await response.Content.ReadFromJsonAsync<ImportBatch>(Cancel))!.Id);
    }

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient client, string profile, string fileName, byte[] content)
    {
        using var form = new MultipartFormDataContent
        {
            { new StringContent(profile), "profile" },
            { new ByteArrayContent(content), "file", fileName },
        };
        return await client.PostAsync("/imports", form, Cancel);
    }

    private static async Task<ImportBatch> WaitForAsync(HttpClient client, Guid id)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            var batch = await client.GetFromJsonAsync<ImportBatch>($"/imports/{id}", Cancel);
            if (batch!.Status is "succeeded" or "failed")
            {
                return batch;
            }

            Assert.True(DateTime.UtcNow < deadline, $"Import {id} is still {batch.Status} after 60 s.");
            await Task.Delay(200, Cancel);
        }
    }

    private sealed class TestApp(WebApplicationFactory<Program> factory, FakeKubernetes kubernetes, string directory) : IAsyncDisposable
    {
        public HttpClient Client { get; } = factory.CreateClient();

        public FakeKubernetes Kubernetes => kubernetes;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await factory.DisposeAsync();
            kubernetes.Dispose();
            Directory.Delete(directory, recursive: true);
        }
    }
}
