using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Testcontainers.Kafka;
using Xunit;

namespace TraceStock.Ingestion.Api.Tests;

// Kafka 4.4.0 in KRaft mode, the cluster's version (ADR 0012), with the two topics as
// deploy/gitops/platform/data/topics.yaml declares them. Tests tell their events apart by store.
public sealed class IngestKafka : IAsyncLifetime
{
    public const string Image = "apache/kafka:4.4.0@sha256:833b867a9585a141da455dc2b57431c65cbccb27f11c91f694444cca9f777e0f";

    public const string SalesTopic = "sales.recorded";

    public const string StockTopic = "stock.changed";

    private readonly KafkaContainer _container = new KafkaBuilder(Image).Build();

    public string BootstrapServers => _container.GetBootstrapAddress();

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = BootstrapServers }).Build();
        await admin.CreateTopicsAsync(
        [
            new TopicSpecification { Name = SalesTopic, NumPartitions = 6, ReplicationFactor = 1 },
            new TopicSpecification { Name = StockTopic, NumPartitions = 6, ReplicationFactor = 1 },
        ]);
    }

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();

    // Every message of the topic whose key starts with "<store>/", in the order of each
    // partition, read until count arrived or the time is up.
    public List<ConsumeResult<string, string>> Read(string topic, string store, int count, TimeSpan limit)
    {
        using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = BootstrapServers,
            GroupId = "test-" + Guid.NewGuid().ToString("N"),
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false,
        }).Build();
        consumer.Subscribe(topic);
        var found = new List<ConsumeResult<string, string>>();
        var deadline = DateTime.UtcNow + limit;
        while (found.Count < count && DateTime.UtcNow < deadline)
        {
            if (consumer.Consume(TimeSpan.FromMilliseconds(500)) is { } result && result.Message.Key.StartsWith(store + "/", StringComparison.Ordinal))
            {
                found.Add(result);
            }
        }

        consumer.Close();
        return found;
    }
}
