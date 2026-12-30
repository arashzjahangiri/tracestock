using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Json.Schema;
using k8s;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TraceStock.Ingestion.Api.Imports;
using Xunit;

namespace TraceStock.Ingestion.Api.Tests;

// sales.recorded and stock.changed end to end, against PostgreSQL 18 and Kafka 4.4 (ADR 0017).
// Each test has its own store, so the shared topics and tables keep the tests apart.
[Trait("Category", "Integration")]
[Collection(IngestDatabase.Collection)]
public sealed class EventTests(IngestDatabase database, IngestKafka kafka)
{
    private static readonly TimeSpan EventWait = TimeSpan.FromSeconds(60);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private const string Header = "order_id,sku,description,quantity,ordered_at,unit_price,customer_id,country\n";

    [Fact]
    public async Task Import_PublishesDailyTotals_InDayOrder_WithTheImportsTrace()
    {
        var store = NewStore();
        await using var app = await StartAsync(store);

        var batch = await UploadAndWaitAsync(app.Client, Header + """
            536365,A1,THING,6,2010-07-01 10:00:00,2.50,17850,United Kingdom
            536366,A1,THING,4,2010-07-01 11:00:00,2.50,17851,United Kingdom
            C536367,A1,THING,-1,2010-07-01 12:00:00,2.50,17851,United Kingdom
            536368,A1,THING,3,2010-07-01T23:30:00Z,2.00,17852,United Kingdom
            536369,A1,THING,-2,2010-07-02 09:00:00,0,,United Kingdom
            A536370,A1,Adjust bad debt,1,2010-07-02 10:00:00,-5.00,,United Kingdom
            536365,A1,THING,6,2010-07-01 10:00:00,2.50,17850,United Kingdom
            536371,B2,OTHER,5,2010-07-01 10:00:00,1.00,17850,United Kingdom
            """);
        Assert.True(batch.Status == "succeeded", batch.Error);

        var messages = kafka.Read(IngestKafka.SalesTopic, store, 3, EventWait);

        Assert.Equal(3, messages.Count);
        var events = messages.Select(m => (Message: m, Event: Parse(m.Message.Value))).ToList();
        Assert.All(events, e => AssertMatchesSchema("sales.recorded.v1", e.Message.Message.Value));
        var a1 = events.Where(e => e.Message.Message.Key == $"{store}/A1").ToList();
        // 23:30 UTC on 1 July is 00:30 on 2 July in London: the second day. Kafka keeps the order.
        Assert.Equal(["2010-07-01", "2010-07-02"], a1.Select(e => Data(e.Event).GetProperty("day").GetString()));
        Assert.True(a1[0].Message.Offset < a1[1].Message.Offset);
        Assert.Equal(a1[0].Message.Partition, a1[1].Message.Partition);
        // Day 1: two sales and a cancellation; the duplicate counts once (ADR 0016).
        Assert.Equal((10m, 1m, 0m, 25m, 3), Totals(a1[0].Event));
        // Day 2: a sale and a write-off; the adjustment is bookkeeping and left out.
        Assert.Equal((3m, 0m, 2m, 6m, 2), Totals(a1[1].Event));
        var b2 = Assert.Single(events, e => e.Message.Message.Key == $"{store}/B2");
        Assert.Equal((5m, 0m, 0m, 5m, 1), Totals(b2.Event));
        Assert.Equal($"{store}/B2/2010-07-01", b2.Event.RootElement.GetProperty("subject").GetString());

        // The publish span is part of the import's trace, and the header says the same.
        var importTrace = await database.ScalarAsync<string>("SELECT traceparent FROM ingest.import_batch WHERE id = $1", batch.Id);
        Assert.NotNull(importTrace);
        var eventTrace = b2.Event.RootElement.GetProperty("traceparent").GetString()!;
        Assert.Equal(importTrace.Split('-')[1], eventTrace.Split('-')[1]);
        Assert.Equal(eventTrace, Encoding.UTF8.GetString(b2.Message.Message.Headers.GetLastBytes("traceparent")));
        Assert.Equal(
            "application/cloudevents+json; charset=UTF-8",
            Encoding.UTF8.GetString(b2.Message.Message.Headers.GetLastBytes("content-type")));
    }

    [Fact]
    public async Task SameFileTwice_PublishesNothingNew()
    {
        var store = NewStore();
        await using var app = await StartAsync(store);
        const string file = Header + """
            536365,A1,THING,6,2010-07-01 10:00:00,2.50,17850,United Kingdom
            536366,B2,OTHER,4,2010-07-02 11:00:00,1.00,17851,United Kingdom
            """;
        await UploadAndWaitAsync(app.Client, file);
        Assert.Equal(2, kafka.Read(IngestKafka.SalesTopic, store, 2, EventWait).Count);

        var again = await UploadAndWaitAsync(app.Client, file);

        Assert.Equal("succeeded", again.Status);
        Assert.Equal(0L, await PendingAsync("ingest.daily_sales", store));
        // Two polls of the publisher, then still only the first two events.
        await Task.Delay(TimeSpan.FromSeconds(5), Cancel);
        var all = kafka.Read(IngestKafka.SalesTopic, store, 3, TimeSpan.FromSeconds(10));
        Assert.Equal(2, all.Count);
        Assert.Equal(2, all.Select(m => Parse(m.Message.Value).RootElement.GetProperty("id").GetString()).Distinct().Count());
    }

    [Fact]
    public async Task LateFile_RepublishesItsDay_AndTheStockOfTheDaysAfter()
    {
        var store = NewStore();
        var sku = "G" + Guid.NewGuid().ToString("N")[..8];
        await database.ExecuteAsync($"""
            INSERT INTO gen.opening_stock VALUES ('{sku}', '2010-06-30', 100);
            INSERT INTO gen.receipt VALUES ('{sku}', '2010-06-25', '2010-07-03', 20, false);
            INSERT INTO gen.run (source_sha256, settings, tables_sha256) VALUES ('test', jsonb_build_object(), '{sku}');
            """);
        await using var app = await StartAsync(store, generatedStock: true);

        await UploadAndWaitAsync(app.Client, Header + $"""
            1001,{sku},WIDGET,10,2010-07-01 10:00:00,1.00,1,United Kingdom
            1002,{sku},WIDGET,5,2010-07-02 10:00:00,1.00,1,United Kingdom
            """);
        Assert.Equal(2, kafka.Read(IngestKafka.SalesTopic, store, 2, EventWait).Count);
        // Opening stock, two days of sales, then a receipt. The publisher may first publish the
        // stock without the sales, when it sees the generated run before the import commits;
        // the newest event per day is what counts.
        WaitForLatestStock(store, sku, ["2010-06-30 100", "2010-07-01 90", "2010-07-02 85", "2010-07-03 105"]);

        // A late file with another sale on the first day.
        await UploadAndWaitAsync(app.Client, Header + $"""
            1003,{sku},WIDGET,7,2010-07-01 15:00:00,1.00,2,United Kingdom
            """);

        var sales = kafka.Read(IngestKafka.SalesTopic, store, 3, EventWait);
        Assert.Equal(3, sales.Count);
        var latest = Parse(sales[^1].Message.Value);
        Assert.Equal(("2010-07-01", 17m), (Data(latest).GetProperty("day").GetString(), Data(latest).GetProperty("sold").GetDecimal()));
        var restocked = WaitForLatestStock(store, sku, ["2010-06-30 100", "2010-07-01 83", "2010-07-02 78", "2010-07-03 98"]);
        // The opening day never changed, so it was sent once.
        Assert.Single(restocked, s => s.Day == "2010-06-30");
        Assert.All(restocked, s => AssertMatchesSchema("stock.changed.v1", s.Value));
    }

    [Fact]
    public async Task DaysWaitInTheOutbox_UntilThePublisherRuns()
    {
        var store = NewStore();
        await using (var offline = await StartAsync(store, bootstrapServers: ""))
        {
            await UploadAndWaitAsync(offline.Client, Header + """
                536365,A1,THING,6,2010-07-01 10:00:00,2.50,17850,United Kingdom
                536366,B2,OTHER,4,2010-07-02 11:00:00,1.00,17851,United Kingdom
                """);
        }

        Assert.Equal(2L, await PendingAsync("ingest.daily_sales", store));

        await using var online = await StartAsync(store);

        Assert.Equal(2, kafka.Read(IngestKafka.SalesTopic, store, 2, EventWait).Count);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (await PendingAsync("ingest.daily_sales", store) > 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "The published days were not marked.");
            await Task.Delay(500, Cancel);
        }
    }

    private static string NewStore() => "t-" + Guid.NewGuid().ToString("N")[..12];

    private async Task<long> PendingAsync(string table, string store) => await database.ScalarAsync<long>(
        $"SELECT count(*) FROM {table} WHERE store = $1 AND published_hash IS DISTINCT FROM content_hash", store);

    private static JsonDocument Parse(string value) => JsonDocument.Parse(value);

    private static JsonElement Data(JsonDocument cloudEvent) => cloudEvent.RootElement.GetProperty("data");

    private static (decimal Sold, decimal Returned, decimal WrittenOff, decimal NetAmount, int Lines) Totals(JsonDocument cloudEvent)
    {
        var data = Data(cloudEvent);
        return (data.GetProperty("sold").GetDecimal(), data.GetProperty("returned").GetDecimal(),
            data.GetProperty("writtenOff").GetDecimal(), data.GetProperty("netAmount").GetDecimal(), data.GetProperty("lines").GetInt32());
    }

    // Reads the SKU's stock events until the newest per day equals expected (in day order), and
    // returns them all. One SKU's events share a partition, so the last one per day is the newest.
    private List<(string Day, decimal OnHand, string Value)> WaitForLatestStock(string store, string sku, string[] expected)
    {
        var deadline = DateTime.UtcNow + EventWait;
        while (true)
        {
            var events = OnHand(kafka.Read(IngestKafka.StockTopic, store, int.MaxValue, TimeSpan.FromSeconds(5)), sku);
            var latest = events.GroupBy(s => s.Day).Select(g => $"{g.Key} {g.Last().OnHand}").Order(StringComparer.Ordinal).ToArray();
            if (latest.SequenceEqual(expected) || DateTime.UtcNow > deadline)
            {
                Assert.Equal(expected, latest);
                return events;
            }
        }
    }

    // The stock events of one SKU in the order Kafka delivered them.
    private static List<(string Day, decimal OnHand, string Value)> OnHand(List<ConsumeResult<string, string>> messages, string sku) =>
        [.. messages.Where(m => m.Message.Key.EndsWith("/" + sku, StringComparison.Ordinal)).Select(m =>
        {
            var data = Data(Parse(m.Message.Value));
            return (data.GetProperty("day").GetString()!, data.GetProperty("onHand").GetDecimal(), m.Message.Value);
        })];

    private static void AssertMatchesSchema(string name, string value)
    {
        var schema = Schemas.GetOrAdd(name, n => JsonSchema.FromText(File.ReadAllText(Path.Combine(RepoRoot(), "contracts", "events", $"{n}.schema.json"))));
        var result = schema.Evaluate(JsonDocument.Parse(value).RootElement, new EvaluationOptions { OutputFormat = OutputFormat.List });
        Assert.True(result.IsValid, $"{name}: {value}\n{JsonSerializer.Serialize(result)}");
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, JsonSchema> Schemas = new();

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "TraceStock.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("TraceStock.slnx not found above the test binaries.");
    }

    private async Task<TestApp> StartAsync(string store, bool generatedStock = false, string? bootstrapServers = null)
    {
        var kubernetes = new FakeKubernetes { Password = database.IngestionPassword };
        var directory = Directory.CreateTempSubdirectory("ingest-uploads-").FullName;
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseSetting("Database:ConnectionString", database.IngestionConnectionString);
            host.UseSetting("Database:PasswordSecret:Namespace", FakeKubernetes.Namespace);
            host.UseSetting("Database:PasswordSecret:Name", FakeKubernetes.SecretName);
            host.UseSetting("Imports:Directory", directory);
            host.UseSetting("Imports:Profiles:sales-csv:Store", store);
            host.UseSetting("Imports:Profiles:sales-csv:TimeZone", "Europe/London");
            host.UseSetting("Events:BootstrapServers", bootstrapServers ?? kafka.BootstrapServers);
            host.UseSetting("Events:GeneratedStockStore", generatedStock ? store : "");
            host.UseSetting("Events:PollInterval", "00:00:02");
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
        var id = (await response.Content.ReadFromJsonAsync<ImportBatch>(Cancel))!.Id;
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            var batch = await client.GetFromJsonAsync<ImportBatch>($"/imports/{id}", Cancel);
            if (batch!.Status is "succeeded" or "failed")
            {
                return batch;
            }

            Assert.True(DateTime.UtcNow < deadline, $"Import {id} is still {batch.Status}.");
            await Task.Delay(300, Cancel);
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
