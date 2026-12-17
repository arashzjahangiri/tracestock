using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Confluent.Kafka;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using TraceStock.Ingestion.Api.Database;
using TraceStock.Ingestion.Api.Imports;

namespace TraceStock.Ingestion.Api.Events;

// Wakes the publisher when an import committed new days, instead of waiting for its next poll.
internal sealed class EventSignal
{
    private readonly Channel<bool> _channel = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public void Notify() => _channel.Writer.TryWrite(true);

    public async Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(timeout);
        try
        {
            await _channel.Reader.ReadAsync(wait.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The poll interval passed.
        }
    }
}

// Publishes the outbox of ADR 0017: the rows of ingest.daily_sales and ingest.daily_stock whose
// content_hash differs from published_hash, as CloudEvents in structured mode, keyed
// <store>/<sku>. One pod publishes at a time (an advisory lock). A chunk holds the days of one
// import, in day order for each SKU, under one span that continues that import's trace. Rows are
// marked published only after Kafka confirmed the whole chunk: delivery is at least once, and a
// chunk sent again carries the same event ids.
internal sealed class EventPublisher(
    NpgsqlDataSource dataSource,
    ImportQueue queue,
    EventSignal signal,
    IOptions<EventOptions> options,
    IOptions<DatabaseOptions> database,
    ILogger<EventPublisher> logger) : BackgroundService
{
    public static readonly ActivitySource ActivitySource = new("TraceStock.Ingestion.Api.Events");

    // pg_try_advisory_lock key: "tracestock events".
    private const long LockKey = 0x7472_6163_6573_7401;

    private static readonly OutboxTable Sales = new(
        "ingest.daily_sales", "tracestock.sales.recorded.v1", "urn:tracestock:events:sales.recorded:v1",
        "sold, returned, written_off, net_amount, lines",
        (reader, data) =>
        {
            data["sold"] = reader.GetDecimal(3);
            data["returned"] = reader.GetDecimal(4);
            data["writtenOff"] = reader.GetDecimal(5);
            data["netAmount"] = reader.GetDecimal(6);
            data["lines"] = reader.GetInt32(7);
        });

    private static readonly OutboxTable Stock = new(
        "ingest.daily_stock", "tracestock.stock.changed.v1", "urn:tracestock:events:stock.changed:v1",
        "received, sold, on_hand",
        (reader, data) =>
        {
            data["received"] = reader.GetDecimal(3);
            data["sold"] = reader.GetDecimal(4);
            data["onHand"] = reader.GetDecimal(5);
        });

    private EventOptions Settings => options.Value;

    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(Settings.BootstrapServers))
        {
            LogDisabled();
            return;
        }

        // The migrations run in the import worker first.
        while (!queue.IsReady)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }

        using var producer = new ProducerBuilder<string, string>(new ProducerConfig
        {
            BootstrapServers = Settings.BootstrapServers,
            ClientId = "ingestion-api",
            // Exactly once and in produce order per partition, also when it retries.
            EnableIdempotence = true,
            LingerMs = 20,
            CompressionType = CompressionType.Lz4,
            MessageTimeoutMs = 120_000,
        }).Build();

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunWhileLeaderAsync(producer, stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                LogFailed(e);
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            }
        }
    }

    private async Task RunWhileLeaderAsync(IProducer<string, string> producer, CancellationToken stoppingToken)
    {
        // The lock lives as long as this session.
        await using var session = await dataSource.OpenWithRetryAsync(database.Value.PasswordRefreshInterval, stoppingToken);
        await using (var tryLock = new NpgsqlCommand("SELECT pg_try_advisory_lock($1)", session))
        {
            tryLock.Parameters.Add(new NpgsqlParameter { Value = LockKey });
            if (await tryLock.ExecuteScalarAsync(stoppingToken) is not true)
            {
                await signal.WaitAsync(Settings.PollInterval, stoppingToken);
                return;
            }
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            if (Settings.GeneratedStockStore.Length > 0 && await RefreshGeneratedStockAsync(stoppingToken))
            {
                LogStockRefreshed(Settings.GeneratedStockStore);
            }

            var sent = await PublishPendingAsync(producer, Sales, Settings.SalesTopic, stoppingToken)
                + await PublishPendingAsync(producer, Stock, Settings.StockTopic, stoppingToken);
            if (sent == 0)
            {
                await signal.WaitAsync(Settings.PollInterval, stoppingToken);
            }

            // Keeps the session, and with it the lock, alive and checked.
            await using var ping = new NpgsqlCommand("SELECT 1", session);
            await ping.ExecuteScalarAsync(stoppingToken);
        }
    }

    private async Task<bool> RefreshGeneratedStockAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenWithRetryAsync(database.Value.PasswordRefreshInterval, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var refreshed = await DailyTotals.RefreshGeneratedStockAsync(connection, Settings.GeneratedStockStore, Timeout, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return refreshed;
    }

    // Publishes every pending row of the table: batch by batch, oldest change first, each batch
    // in key order. Returns how many events were sent.
    private async Task<long> PublishPendingAsync(IProducer<string, string> producer, OutboxTable table, string topic, CancellationToken cancellationToken)
    {
        long sent = 0;
        while (await NextBatchAsync(table, cancellationToken) is { } batch)
        {
            (string Store, string Sku, DateOnly Day)? after = null;
            while (true)
            {
                var chunk = await ReadChunkAsync(table, batch.Id, after, cancellationToken);
                if (chunk.Count == 0)
                {
                    break;
                }

                await SendAsync(producer, table, topic, batch.Traceparent, chunk, cancellationToken);
                await MarkPublishedAsync(table, chunk, cancellationToken);
                sent += chunk.Count;
                after = (chunk[^1].Store, chunk[^1].Sku, chunk[^1].Day);
                if (chunk.Count < Settings.ChunkSize)
                {
                    break;
                }
            }
        }

        if (sent > 0)
        {
            LogPublished(sent, topic);
        }

        return sent;
    }

    private async Task<PendingBatch?> NextBatchAsync(OutboxTable table, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenWithRetryAsync(database.Value.PasswordRefreshInterval, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT d.batch_id, b.traceparent
            FROM {table.Name} d LEFT JOIN ingest.import_batch b ON b.id = d.batch_id
            WHERE d.published_hash IS DISTINCT FROM d.content_hash
            ORDER BY d.changed_at
            LIMIT 1
            """, connection) { CommandTimeout = (int)Timeout.TotalSeconds };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new PendingBatch(
            reader.IsDBNull(0) ? null : reader.GetGuid(0),
            reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    // Keyset paging over the primary key: one pass over the batch's rows, however many chunks.
    private async Task<List<PendingRow>> ReadChunkAsync(
        OutboxTable table, Guid? batchId, (string Store, string Sku, DateOnly Day)? after, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenWithRetryAsync(database.Value.PasswordRefreshInterval, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT store, sku, day, {table.Columns}, content_hash, changed_at
            FROM {table.Name}
            WHERE published_hash IS DISTINCT FROM content_hash
              AND batch_id IS NOT DISTINCT FROM $1
              AND ($2::text IS NULL OR (store, sku, day) > ($2, $3, $4))
            ORDER BY store, sku, day
            LIMIT $5
            """, connection) { CommandTimeout = (int)Timeout.TotalSeconds };
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)batchId ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)after?.Store ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)after?.Sku ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)after?.Day ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Date });
        command.Parameters.Add(new NpgsqlParameter { Value = Settings.ChunkSize });

        var rows = new List<PendingRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var hashColumn = reader.FieldCount - 2;
        while (await reader.ReadAsync(cancellationToken))
        {
            var store = reader.GetString(0);
            var sku = reader.GetString(1);
            var day = reader.GetFieldValue<DateOnly>(2);
            var data = new JsonObject
            {
                ["store"] = store,
                ["sku"] = sku,
                ["day"] = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            };
            table.WriteData(reader, data);
            rows.Add(new PendingRow(store, sku, day, reader.GetString(hashColumn), reader.GetFieldValue<DateTimeOffset>(hashColumn + 1), data));
        }

        return rows;
    }

    private static async Task SendAsync(
        IProducer<string, string> producer, OutboxTable table, string topic, string? importTrace, List<PendingRow> chunk,
        CancellationToken cancellationToken)
    {
        // A child of the import's trace, so one trace shows upload, import, check and publish.
        ActivityContext.TryParse(importTrace, null, out var parent);
        using var activity = ActivitySource.StartActivity($"publish {topic}", ActivityKind.Producer, parent);
        activity?.SetTag("messaging.system", "kafka");
        activity?.SetTag("messaging.operation.type", "send");
        activity?.SetTag("messaging.destination.name", topic);
        activity?.SetTag("messaging.batch.message_count", chunk.Count);
        var traceparent = activity?.Id ?? importTrace;

        var deliveries = new List<Task<DeliveryResult<string, string>>>(chunk.Count);
        foreach (var row in chunk)
        {
            var key = $"{row.Store}/{row.Sku}";
            var cloudEvent = new JsonObject
            {
                ["specversion"] = "1.0",
                ["id"] = row.ContentHash,
                ["source"] = "/tracestock/ingestion-api",
                ["type"] = table.Type,
                ["subject"] = $"{key}/{row.Data["day"]}",
                ["time"] = row.ChangedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH':'mm':'ss'.'ffffff'Z'", CultureInfo.InvariantCulture),
                ["datacontenttype"] = "application/json",
                ["dataschema"] = table.Schema,
                ["partitionkey"] = key,
                ["data"] = row.Data,
            };
            var headers = new Headers { { "content-type", Encoding.UTF8.GetBytes("application/cloudevents+json; charset=UTF-8") } };
            if (traceparent is not null)
            {
                cloudEvent["traceparent"] = traceparent;
                headers.Add("traceparent", Encoding.UTF8.GetBytes(traceparent));
            }

            deliveries.Add(producer.ProduceAsync(
                topic, new Message<string, string> { Key = key, Value = cloudEvent.ToJsonString(), Headers = headers }, cancellationToken));
        }

        try
        {
            await Task.WhenAll(deliveries);
        }
        catch (ProduceException<string, string> e)
        {
            activity?.SetStatus(ActivityStatusCode.Error, e.Error.Reason);
            throw;
        }
    }

    // Only rows still holding the values that were sent: a row an import changed meanwhile stays
    // pending and goes out again with its new values.
    private async Task MarkPublishedAsync(OutboxTable table, List<PendingRow> chunk, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenWithRetryAsync(database.Value.PasswordRefreshInterval, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            UPDATE {table.Name} d SET published_hash = v.hash
            FROM unnest($1::text[], $2::text[], $3::date[], $4::text[]) AS v (store, sku, day, hash)
            WHERE d.store = v.store AND d.sku = v.sku AND d.day = v.day AND d.content_hash = v.hash
            """, connection) { CommandTimeout = (int)Timeout.TotalSeconds };
        command.Parameters.Add(new NpgsqlParameter { Value = chunk.Select(r => r.Store).ToArray() });
        command.Parameters.Add(new NpgsqlParameter { Value = chunk.Select(r => r.Sku).ToArray() });
        command.Parameters.Add(new NpgsqlParameter { Value = chunk.Select(r => r.Day).ToArray() });
        command.Parameters.Add(new NpgsqlParameter { Value = chunk.Select(r => r.ContentHash).ToArray() });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed record OutboxTable(string Name, string Type, string Schema, string Columns, Action<NpgsqlDataReader, JsonObject> WriteData);

    private sealed record PendingBatch(Guid? Id, string? Traceparent);

    private sealed record PendingRow(string Store, string Sku, DateOnly Day, string ContentHash, DateTimeOffset ChangedAt, JsonObject Data);

    private static readonly Action<ILogger, Exception?> Disabled = LoggerMessage.Define(
        LogLevel.Information, new EventId(1, "EventsDisabled"), "Events:BootstrapServers is empty: the event publisher is off.");

    private static readonly Action<ILogger, long, string, Exception?> Published = LoggerMessage.Define<long, string>(
        LogLevel.Information, new EventId(2, "EventsPublished"), "Published {Count} events to {Topic}.");

    private static readonly Action<ILogger, string, Exception?> StockRefreshed = LoggerMessage.Define<string>(
        LogLevel.Information, new EventId(3, "StockRefreshed"), "The generated stock changed; computed the stock of store {Store} again.");

    private static readonly Action<ILogger, Exception?> Failed = LoggerMessage.Define(
        LogLevel.Warning, new EventId(4, "EventsFailed"), "Publishing events failed; trying again in 10 s.");

    private void LogDisabled() => Disabled(logger, null);

    private void LogPublished(long count, string topic) => Published(logger, count, topic, null);

    private void LogStockRefreshed(string store) => StockRefreshed(logger, store, null);

    private void LogFailed(Exception exception) => Failed(logger, exception);
}
