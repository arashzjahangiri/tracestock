using System.Net;
using System.Net.Http.Json;
using System.Text;
using k8s;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TraceStock.Ingestion.Api.Imports;
using Xunit;

namespace TraceStock.Ingestion.Api.Tests;

// The data-quality report end to end against PostgreSQL 18 (ADR 0016): every rule on a small
// file, the typed rows, the report and the issue pages, and, when the workbook is at hand, the
// F1 counts of ADR 0013.
[Trait("Category", "Integration")]
[Collection(IngestDatabase.Collection)]
public sealed class QualityReportTests(IngestDatabase database)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // One row per rule; the comments say what the check must find. Row numbers count the header as 1.
    private const string EveryProblem = """
        order_id,sku,description,quantity,ordered_at,unit_price,customer_id,country
        536365,85123A,WHITE HANGING HEART,6,2010-07-01 10:00:00,2.55,17850,United Kingdom
        C536379,D,Discount,-1,2010-12-01 09:41:00,27.50,,United Kingdom
        536380,22961,JAM MAKING SET,twenty,2010-12-01 09:45:00,1.45,17809,United Kingdom
        536381,22962,JAM JAR,2,01/12/2010,1.45,17809,United Kingdom
        536365,85123A,WHITE HANGING HEART,6,2010-07-01 10:00:00,2.55,17850,United Kingdom
        536382,,NO STOCK CODE,1,2010-12-01 10:00:00,1.00,17810,United Kingdom
        536383,"47503J ",,3,2010-12-01 10:00:00,1e5,17811,United Kingdom
        536384,22100,RETURNED WITHOUT C,-3,2010-12-01 11:00:00,0.85,17812,United Kingdom
        A506401,B,Adjust bad debt,1,2010-12-01 12:00:00,-53594.36,,United Kingdom
        536385,22101,NO SUCH DAY,1,2010-13-45 10:00:00,1.00,17813,United Kingdom
        """;

    // row 2  sale, read in Europe/London (BST): 09:00 UTC
    // row 3  cancellation; warning: no customer
    // row 4  error: quantity "twenty"
    // row 5  error: date 01/12/2010 (ambiguous shape)
    // row 6  error: duplicate of row 2
    // row 7  error: no SKU
    // row 8  error: price 1e5; warnings: SKU "47503J " untrimmed, no description
    // row 9  sale; warning: negative quantity without a C
    // row 10 adjustment; warning: no customer
    // row 11 error: 2010-13-45 has the shape but is no date

    [Fact]
    public async Task EveryRule_IsReported_AndOnlyRowsWithoutErrorsAreTyped()
    {
        await using var app = await StartAsync();

        var batch = await UploadAndWaitAsync(app.Client, EveryProblem);

        Assert.True(batch.Status == "succeeded", batch.Error);
        Assert.Equal(10L, batch.RowCount);
        Assert.Equal(4L, batch.AcceptedRows);
        Assert.Equal(6L, batch.ErrorRows);
        Assert.Equal(4L, batch.WarningRows);

        var issues = await IssuesAsync(batch.Id);
        Assert.Equal(
        [
            "2 -", "3 warning missing_value customer_id", "4 error wrong_value quantity", "5 error wrong_value ordered_at",
            "6 error duplicate row 2", "7 error missing_value sku", "8 error wrong_value unit_price",
            "8 warning missing_value description", "8 warning untrimmed_value sku", "9 warning negative_quantity quantity",
            "10 warning missing_value customer_id", "11 error wrong_value ordered_at",
        ], Enumerable.Range(2, 10).SelectMany(row => issues.TryGetValue(row, out var found) ? found : [$"{row} -"]).ToArray());

        // Typed: trimmed text, numbers, and the time read in the profile's zone.
        Assert.Equal(
            "536365|85123A|6|2010-07-01T09:00:00Z|2.55|sale",
            await database.ScalarAsync<string>("""
                SELECT concat_ws('|', order_id, sku, quantity, to_char(ordered_at AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS"Z"'), unit_price, kind)
                FROM ingest.sales_line WHERE batch_id = $1 AND source_row = 2
                """, batch.Id));
        Assert.Equal(
            "2|3|9|10",
            await database.ScalarAsync<string>(
                "SELECT string_agg(source_row::text, '|' ORDER BY source_row) FROM ingest.sales_line WHERE batch_id = $1", batch.Id));
        Assert.Equal(
            "adjustment:1 cancellation:1 sale:2",
            await database.ScalarAsync<string>(
                "SELECT string_agg(kind || ':' || n, ' ' ORDER BY kind) FROM (SELECT kind, count(*) n FROM ingest.sales_line WHERE batch_id = $1 GROUP BY kind) k",
                batch.Id));
    }

    [Fact]
    public async Task Report_SumsUpPerRule_AndIssuesPage()
    {
        await using var app = await StartAsync();
        var batch = await UploadAndWaitAsync(app.Client, EveryProblem);

        var report = await app.Client.GetFromJsonAsync<QualityReport>($"/imports/{batch.Id}/report", Cancel);

        Assert.NotNull(report);
        Assert.Equal(4L, report.AcceptedRows);
        Assert.Equal(2L, report.AcceptedByKind["sale"]);
        var duplicate = Assert.Single(report.Rules, r => r.Rule == QualityCheck.Duplicate);
        Assert.Equal(("error", "row", 1L), (duplicate.Severity, duplicate.Field, duplicate.Count));
        Assert.Equal(new IssueExample("", 6, null, "", 2), Assert.Single(duplicate.Examples));
        var wrongDates = Assert.Single(report.Rules, r => r.Rule == QualityCheck.WrongValue && r.Field == "ordered_at");
        Assert.Equal(["01/12/2010", "2010-13-45 10:00:00"], wrongDates.Examples.Select(e => e.Value));
        // Errors first, then the larger groups.
        Assert.Equal("error", report.Rules[0].Severity);

        var first = await app.Client.GetFromJsonAsync<IssuePage>($"/imports/{batch.Id}/issues?severity=warning&limit=3", Cancel);
        var second = await app.Client.GetFromJsonAsync<IssuePage>($"/imports/{batch.Id}/issues?severity=warning&limit=3&after={first!.Next}", Cancel);
        Assert.Equal(3, first.Issues.Count);
        Assert.NotNull(first.Next);
        Assert.Equal(2, second!.Issues.Count);
        Assert.Null(second.Next);
        Assert.All(first.Issues.Concat(second.Issues), i => Assert.Equal("warning", i.Severity));

        Assert.Equal(HttpStatusCode.NotFound, (await app.Client.GetAsync($"/imports/{Guid.NewGuid()}/report", Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await app.Client.GetAsync($"/imports/{batch.Id}/issues?limit=0", Cancel)).StatusCode);
    }

    [Fact]
    public async Task FailedImport_HasNoReportAndLeavesNothing()
    {
        await using var app = await StartAsync();
        var batch = await UploadAndWaitAsync(app.Client, "wrong,headers\n1,2\n");

        Assert.Equal("failed", batch.Status);
        Assert.Equal(HttpStatusCode.Conflict, (await app.Client.GetAsync($"/imports/{batch.Id}/report", Cancel)).StatusCode);
        Assert.Equal(0L, await database.ScalarAsync<long>("SELECT count(*) FROM ingest.quality_issue WHERE batch_id = $1", batch.Id));
        Assert.Equal(0L, await database.ScalarAsync<long>("SELECT count(*) FROM ingest.sales_line WHERE batch_id = $1", batch.Id));
    }

    // Set TRACESTOCK_F1_WORKBOOK to online_retail_II.xlsx to compare with the counts of ADR 0013.
    [Fact]
    public async Task F1Workbook_MatchesTheKnownErrors()
    {
        var path = Environment.GetEnvironmentVariable("TRACESTOCK_F1_WORKBOOK");
        Assert.SkipUnless(path is not null && File.Exists(path), "TRACESTOCK_F1_WORKBOOK is not set to the F1 workbook.");
        await using var app = await StartAsync();

        var started = DateTime.UtcNow;
        using var form = new MultipartFormDataContent
        {
            { new StringContent("online-retail-ii"), "profile" },
            { new StreamContent(File.OpenRead(path!)), "file", "online_retail_II.xlsx" },
        };
        var response = await app.Client.PostAsync("/imports", form, Cancel);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var batch = await WaitForAsync(app.Client, (await response.Content.ReadFromJsonAsync<ImportBatch>(Cancel))!.Id, TimeSpan.FromMinutes(30));
        TestContext.Current.SendDiagnosticMessage($"F1 import with check: {DateTime.UtcNow - started}");

        Assert.True(batch.Status == "succeeded", batch.Error);
        Assert.Equal(1_067_371L, batch.RowCount);
        Assert.Equal(243_007L, await CountAsync(batch.Id, "missing_value", "customer_id"));
        Assert.Equal(4_382L, await CountAsync(batch.Id, "missing_value", "description"));
        // Every copy after the first of identical rows, within and across the two sheets.
        var copies = await database.ScalarAsync<long>("""
            SELECT count(*) - count(DISTINCT (order_id, sku, description, quantity, ordered_at, unit_price, net_amount, customer_id, country))
            FROM ingest.sales_row WHERE batch_id = $1
            """, batch.Id);
        Assert.Equal(copies, await CountAsync(batch.Id, "duplicate", "row"));
        // The dataset has no unreadable values: duplicates are its only errors.
        Assert.Equal(copies, batch.ErrorRows);
        Assert.Equal(batch.RowCount - copies, batch.AcceptedRows);
        Assert.Equal(0L, await database.ScalarAsync<long>(
            "SELECT count(*) FROM ingest.quality_issue WHERE batch_id = $1 AND rule = 'wrong_value'", batch.Id));
        Assert.True(await CountAsync(batch.Id, "untrimmed_value", "sku") >= 1);
        Assert.Equal(6L, await database.ScalarAsync<long>(
            "SELECT count(*) FROM ingest.sales_line WHERE batch_id = $1 AND kind = 'adjustment'", batch.Id));
        // One daily total per SKU and London day with a sale, cancellation or write-off (ADR 0017).
        var days = await database.ScalarAsync<long>(
            "SELECT count(DISTINCT (sku, day)) FROM ingest.sales_line WHERE batch_id = $1 AND kind <> 'adjustment'", batch.Id);
        TestContext.Current.SendDiagnosticMessage($"F1 daily totals: {days}");
        Assert.InRange(days, 542_000L, 542_585L);
        Assert.Equal(days, await database.ScalarAsync<long>("SELECT count(*) FROM ingest.daily_sales WHERE store = 'f1-uk'"));
    }

    private async Task<long> CountAsync(Guid batchId, string rule, string field) =>
        await database.ScalarAsync<long>(
            "SELECT count(*) FROM ingest.quality_issue WHERE batch_id = $1 AND rule = $2 AND field = $3", batchId, rule, field);

    // Row number → its issues, as "row severity rule field" (and the repeated row for duplicates).
    private async Task<Dictionary<int, List<string>>> IssuesAsync(Guid batchId)
    {
        var text = await database.ScalarAsync<string>("""
            SELECT string_agg(source_row || ' ' || severity || ' ' || rule || ' ' || field || coalesce(' ' || repeats_row, ''), '|'
                              ORDER BY source_row, severity, rule, field)
            FROM ingest.quality_issue WHERE batch_id = $1
            """, batchId);
        return text!.Split('|').GroupBy(i => int.Parse(i[..i.IndexOf(' ', StringComparison.Ordinal)], System.Globalization.CultureInfo.InvariantCulture))
            .ToDictionary(g => g.Key, g => g.ToList());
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
            host.UseSetting("Imports:Directory", directory);
            // As a UK customer's CSV: times in London time.
            host.UseSetting("Imports:Profiles:sales-csv:TimeZone", "Europe/London");
            host.ConfigureTestServices(services =>
            {
                services.RemoveAll<IKubernetes>();
                services.AddSingleton(kubernetes.CreateClient());
            });
        });
        var app = new TestApp(factory, kubernetes, directory);

        var deadline = DateTime.UtcNow.AddSeconds(60);
        while ((await app.Client.GetAsync($"/imports/{Guid.Empty}", Cancel)).StatusCode == HttpStatusCode.ServiceUnavailable)
        {
            Assert.True(DateTime.UtcNow < deadline, "The service did not get ready in 60 s.");
            await Task.Delay(200, Cancel);
        }

        return app;
    }

    private static async Task<ImportBatch> UploadAndWaitAsync(HttpClient client, string csv)
    {
        using var form = new MultipartFormDataContent
        {
            { new StringContent("sales-csv"), "profile" },
            { new ByteArrayContent(Encoding.UTF8.GetBytes(csv)), "file", "sales.csv" },
        };
        var response = await client.PostAsync("/imports", form, Cancel);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return await WaitForAsync(client, (await response.Content.ReadFromJsonAsync<ImportBatch>(Cancel))!.Id, TimeSpan.FromSeconds(60));
    }

    private static async Task<ImportBatch> WaitForAsync(HttpClient client, Guid id, TimeSpan limit)
    {
        var deadline = DateTime.UtcNow + limit;
        while (true)
        {
            var batch = await client.GetFromJsonAsync<ImportBatch>($"/imports/{id}", Cancel);
            if (batch!.Status is "succeeded" or "failed")
            {
                return batch;
            }

            Assert.True(DateTime.UtcNow < deadline, $"Import {id} is still {batch.Status} after {limit}.");
            await Task.Delay(500, Cancel);
        }
    }

    private sealed class TestApp(WebApplicationFactory<Program> factory, FakeKubernetes kubernetes, string directory) : IAsyncDisposable
    {
        public HttpClient Client { get; } = factory.CreateClient();

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await factory.DisposeAsync();
            kubernetes.Dispose();
            Directory.Delete(directory, recursive: true);
        }
    }
}
