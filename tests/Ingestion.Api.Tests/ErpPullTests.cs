extern alias erpmock;

using System.Net;
using System.Net.Http.Json;
using k8s;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TraceStock.Ingestion.Api.Imports;
using TraceStock.Ingestion.Api.Sources;
using Xunit;
using MockProgram = erpmock::Program;

namespace TraceStock.Ingestion.Api.Tests;

// The REST connector end to end: Ingestion.Api pulls from the mock ERP, which runs in the same
// process, into PostgreSQL 18 (ADR 0015). Each test uses its own source names, so watermarks
// of other tests do not matter.
[Trait("Category", "Integration")]
[Collection(IngestDatabase.Collection)]
public sealed class ErpPullTests(IngestDatabase database)
{
    private const string Tenant = "tracestock-test";
    private const string CompanyId = "7a6ad5f9-5c74-4d7c-9f34-1f2b8d0e0c15";
    private const string ClientId = "test-client";
    private const string ClientSecret = "test-only-secret";
    private const string SapUser = "TEST_USER";
    private const string SapPassword = "test-only-password";

    // The sample: 49 invoices with 688 lines, the last at 11:58 (src/Erp.Mock/Data).
    private const long SampleLines = 688;

    private static readonly string[] SapSources = ["sap-all", "sap-late"];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task BusinessCentralPull_StagesEveryLineAsSentAndTheNextPullOnlyWhatChanged()
    {
        await using var app = await StartAsync();

        var first = await PullAndWaitAsync(app.Client, "bc-full");

        Assert.True(first.Status == "succeeded", first.Error);
        Assert.Equal(SampleLines, first.RowCount);
        Assert.StartsWith($"http://localhost/v2.0/{Tenant}/production/api/v2.0/companies({CompanyId})/salesInvoices?", first.FileName, StringComparison.Ordinal);
        Assert.Equal(64, first.FileSha256!.Length);
        Assert.True(first.FileBytes > 0);

        // The first line of the sample, as Business Central sends it: numbers keep their digits.
        Assert.Equal(
            "536365|85123A|WHITE HANGING HEART T-LIGHT HOLDER|6|2010-12-01|2.550|15.300|17850|United Kingdom",
            await database.ScalarAsync<string>("""
                SELECT concat_ws('|', order_id, sku, description, quantity, ordered_at, unit_price, net_amount, customer_id, country)
                FROM ingest.sales_row WHERE batch_id = $1 AND source_row = 1
                """, first.Id));
        Assert.Equal("salesInvoices", await database.ScalarAsync<string>(
            "SELECT DISTINCT source_sheet FROM ingest.sales_row WHERE batch_id = $1", first.Id));
        // Nothing cleaned: cancellations and the line without a customer stay.
        Assert.Equal(9L, await database.ScalarAsync<long>(
            "SELECT count(*) FROM ingest.sales_row WHERE batch_id = $1 AND order_id LIKE 'C%'", first.Id));
        Assert.Equal(1L, await database.ScalarAsync<long>(
            "SELECT count(*) FROM ingest.sales_row WHERE batch_id = $1 AND customer_id IS NULL", first.Id));
        Assert.Equal(new DateTime(2010, 12, 1, 11, 58, 0, DateTimeKind.Utc), await WatermarkAsync("bc-full"));

        var second = await PullAndWaitAsync(app.Client, "bc-full");

        Assert.True(second.Status == "succeeded", second.Error);
        Assert.Equal(0L, second.RowCount);
        Assert.Contains("lastModifiedDateTime%20gt%202010-12-01T11%3A58%3A00", second.FileName, StringComparison.Ordinal);
        Assert.Equal(first.Id, await database.ScalarAsync<Guid>("SELECT batch_id FROM ingest.source_watermark WHERE source = 'bc-full'"));
    }

    [Fact]
    public async Task SapPull_FollowsNextAndStartsAfterTheWatermark()
    {
        await using var app = await StartAsync();
        var batch = await PullAndWaitAsync(app.Client, "sap-all");
        Assert.True(batch.Status == "succeeded", batch.Error);
        Assert.Equal(SampleLines, batch.RowCount);
        Assert.Equal(
            "536365|85123A|WHITE HANGING HEART T-LIGHT HOLDER|6.000|/Date(1291161600000)/||15.300|17850|",
            await database.ScalarAsync<string>("""
                SELECT concat_ws('|', order_id, sku, description, quantity, ordered_at, coalesce(unit_price, ''), net_amount, customer_id, coalesce(country, ''))
                FROM ingest.sales_row WHERE batch_id = $1 AND source_row = 1
                """, batch.Id));

        // A source that already has a watermark: only orders changed after 11:00.
        await database.ExecuteAsync($"""
            INSERT INTO ingest.source_watermark (source, changed_after, batch_id) VALUES ('sap-late', '2010-12-01 11:00:00+00', '{batch.Id}')
            """);

        var late = await PullAndWaitAsync(app.Client, "sap-late");

        Assert.True(late.Status == "succeeded", late.Error);
        Assert.InRange(late.RowCount!.Value, 1, SampleLines - 1);
        Assert.Contains("datetimeoffset%272010-12-01T11%3A00%3A00", late.FileName, StringComparison.Ordinal);
        Assert.Equal(new DateTime(2010, 12, 1, 11, 58, 0, DateTimeKind.Utc), await WatermarkAsync("sap-late"));
    }

    [Fact]
    public async Task RefusedLogin_FailsThePullAndLeavesTheWatermark()
    {
        await using var app = await StartAsync();

        var batch = await PullAndWaitAsync(app.Client, "bc-wrong-secret");

        Assert.Equal("failed", batch.Status);
        Assert.Contains("token endpoint answered 401", batch.Error, StringComparison.Ordinal);
        Assert.Contains("invalid_client", batch.Error, StringComparison.Ordinal);
        Assert.Null(await WatermarkAsync("bc-wrong-secret"));
        Assert.Equal(0L, await database.ScalarAsync<long>("SELECT count(*) FROM ingest.sales_row WHERE batch_id = $1", batch.Id));
    }

    [Fact]
    public async Task UnknownSource_IsNotFound()
    {
        await using var app = await StartAsync();

        var response = await app.Client.PostAsync("/imports/sources/nowhere", null, Cancel);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("bc-full", await response.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
    }

    private async Task<DateTime?> WatermarkAsync(string source)
    {
        var value = await database.ScalarAsync<object>("SELECT changed_after FROM ingest.source_watermark WHERE source = $1", source);
        return value is DateTime at ? at.ToUniversalTime() : null;
    }

    private async Task<TestApp> StartAsync()
    {
        var mock = new WebApplicationFactory<MockProgram>().WithWebHostBuilder(host =>
        {
            host.UseSetting("Erp:BusinessCentral:ClientId", ClientId);
            host.UseSetting("Erp:BusinessCentral:ClientSecret", ClientSecret);
            host.UseSetting("Erp:Sap:User", SapUser);
            host.UseSetting("Erp:Sap:Password", SapPassword);
            // Small pages, so every pull follows several next links.
            host.UseSetting("Erp:Sap:PageSize", "15");
        });
        _ = mock.Server;

        var kubernetes = new FakeKubernetes { Password = database.IngestionPassword };
        var directory = Directory.CreateTempSubdirectory("ingest-uploads-").FullName;
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseSetting("Database:ConnectionString", database.IngestionConnectionString);
            host.UseSetting("Database:PasswordSecret:Namespace", FakeKubernetes.Namespace);
            host.UseSetting("Database:PasswordSecret:Name", FakeKubernetes.SecretName);
            host.UseSetting("Imports:Directory", directory);
            foreach (var (name, secret) in new[] { ("bc-full", ClientSecret), ("bc-wrong-secret", "wrong") })
            {
                host.UseSetting($"Imports:Sources:{name}:Type", "BusinessCentral");
                host.UseSetting($"Imports:Sources:{name}:Store", name);
                host.UseSetting($"Imports:Sources:{name}:BaseUrl", "http://localhost");
                host.UseSetting($"Imports:Sources:{name}:TokenUrl", $"http://localhost/{Tenant}/oauth2/v2.0/token");
                host.UseSetting($"Imports:Sources:{name}:Tenant", Tenant);
                host.UseSetting($"Imports:Sources:{name}:CompanyId", CompanyId);
                host.UseSetting($"Imports:Sources:{name}:ClientId", ClientId);
                host.UseSetting($"Imports:Sources:{name}:ClientSecret", secret);
                host.UseSetting($"Imports:Sources:{name}:PageSize", "10");
            }

            foreach (var name in SapSources)
            {
                host.UseSetting($"Imports:Sources:{name}:Type", "SapSalesOrders");
                host.UseSetting($"Imports:Sources:{name}:Store", name);
                host.UseSetting($"Imports:Sources:{name}:BaseUrl", "http://localhost");
                host.UseSetting($"Imports:Sources:{name}:User", SapUser);
                host.UseSetting($"Imports:Sources:{name}:Password", SapPassword);
            }

            host.ConfigureTestServices(services =>
            {
                services.RemoveAll<IKubernetes>();
                services.AddSingleton(kubernetes.CreateClient());
                // Every pull goes to the mock ERP in this process.
                services.AddHttpClient(SourceHttp.ClientName).ConfigurePrimaryHttpMessageHandler(() => mock.Server.CreateHandler());
            });
        });
        var app = new TestApp(factory, mock, kubernetes, directory);

        var deadline = DateTime.UtcNow.AddSeconds(60);
        while ((await app.Client.GetAsync($"/imports/{Guid.Empty}", Cancel)).StatusCode == HttpStatusCode.ServiceUnavailable)
        {
            Assert.True(DateTime.UtcNow < deadline, "The service did not get ready in 60 s.");
            await Task.Delay(200, Cancel);
        }

        return app;
    }

    private static async Task<ImportBatch> PullAndWaitAsync(HttpClient client, string source)
    {
        var response = await client.PostAsync($"/imports/sources/{source}", null, Cancel);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var id = (await response.Content.ReadFromJsonAsync<ImportBatch>(Cancel))!.Id;
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            var batch = await client.GetFromJsonAsync<ImportBatch>($"/imports/{id}", Cancel);
            if (batch!.Status is "succeeded" or "failed")
            {
                return batch;
            }

            Assert.True(DateTime.UtcNow < deadline, $"Pull {id} is still {batch.Status} after 60 s.");
            await Task.Delay(200, Cancel);
        }
    }

    private sealed class TestApp(
        WebApplicationFactory<Program> factory, WebApplicationFactory<MockProgram> mock, FakeKubernetes kubernetes, string directory)
        : IAsyncDisposable
    {
        public HttpClient Client { get; } = factory.CreateClient();

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await factory.DisposeAsync();
            await mock.DisposeAsync();
            kubernetes.Dispose();
            Directory.Delete(directory, recursive: true);
        }
    }
}
