using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using TraceStock.Ingestion.Api.Database;
using TraceStock.Ingestion.Api.Events;

namespace TraceStock.Ingestion.Api.Imports;

internal sealed record ImportBatch(
    Guid Id,
    string Profile,
    string Kind,
    string FileName,
    string? FileSha256,
    long? FileBytes,
    string Status,
    long? RowCount,
    long? AcceptedRows,
    long? ErrorRows,
    long? WarningRows,
    string? Error,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt);

internal sealed record QualityReport(
    Guid BatchId,
    string Status,
    long? RowCount,
    long? AcceptedRows,
    long? ErrorRows,
    long? WarningRows,
    IReadOnlyDictionary<string, long> AcceptedByKind,
    IReadOnlyList<RuleSummary> Rules);

internal sealed record RuleSummary(string Rule, string Severity, string Field, long Count, IReadOnlyList<IssueExample> Examples);

internal sealed record IssueExample(string Sheet, int Row, string? Value, string? RepeatsSheet, int? RepeatsRow);

internal sealed record QualityIssue(
    long Id, string Sheet, int Row, string Rule, string Severity, string Field, string? Value, string? RepeatsSheet, int? RepeatsRow);

internal sealed record IssuePage(IReadOnlyList<QualityIssue> Issues, long? Next);

// The rows of ingest.import_batch and the staging tables.
internal sealed class ImportStore(
    NpgsqlDataSource dataSource, IOptions<DatabaseOptions> database, IOptions<ImportOptions> imports, IOptions<EventOptions> events)
{
    private TimeSpan RetryDelay => database.Value.PasswordRefreshInterval;

    public async Task CreateAsync(Guid id, string profile, string kind, string fileName, string? sha256, long? bytes, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenWithRetryAsync(RetryDelay, cancellationToken);
        await using var command = new NpgsqlCommand("""
            INSERT INTO ingest.import_batch (id, profile, kind, file_name, file_sha256, file_bytes, status)
            VALUES ($1, $2, $3, $4, $5, $6, 'queued')
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        command.Parameters.Add(new NpgsqlParameter { Value = profile });
        command.Parameters.Add(new NpgsqlParameter { Value = kind });
        command.Parameters.Add(new NpgsqlParameter { Value = fileName });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)sha256 ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)bytes ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Bigint });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<ImportBatch?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenWithRetryAsync(RetryDelay, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT id, profile, kind, file_name, file_sha256, file_bytes, status, row_count,
                   accepted_rows, error_rows, warning_rows, error, created_at, started_at, finished_at
            FROM ingest.import_batch WHERE id = $1
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new ImportBatch(
            reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetInt64(5), reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetInt64(7),
            reader.IsDBNull(8) ? null : reader.GetInt64(8),
            reader.IsDBNull(9) ? null : reader.GetInt64(9),
            reader.IsDBNull(10) ? null : reader.GetInt64(10),
            reader.IsDBNull(11) ? null : reader.GetString(11),
            reader.GetFieldValue<DateTimeOffset>(12),
            reader.IsDBNull(13) ? null : reader.GetFieldValue<DateTimeOffset>(13),
            reader.IsDBNull(14) ? null : reader.GetFieldValue<DateTimeOffset>(14));
    }

    // The report of a batch: per rule, severity and field, the count and the first examples,
    // and the accepted rows per kind (ADR 0016).
    public async Task<QualityReport> GetReportAsync(ImportBatch batch, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenWithRetryAsync(RetryDelay, cancellationToken);
        var rules = new List<RuleSummary>();
        await using (var command = new NpgsqlCommand("""
            SELECT g.rule, g.severity, g.field, g.count, e.sheets, e.rows, e.values, e.repeats_sheets, e.repeats_rows
            FROM (
                SELECT rule, severity, field, count(*) AS count
                FROM ingest.quality_issue WHERE batch_id = $1
                GROUP BY rule, severity, field
            ) g
            CROSS JOIN LATERAL (
                SELECT array_agg(x.source_sheet ORDER BY x.id) AS sheets, array_agg(x.source_row ORDER BY x.id) AS rows,
                       array_agg(x.value ORDER BY x.id) AS values,
                       array_agg(x.repeats_sheet ORDER BY x.id) AS repeats_sheets, array_agg(x.repeats_row ORDER BY x.id) AS repeats_rows
                FROM (
                    SELECT q.id, q.source_sheet, q.source_row, q.value, q.repeats_sheet, q.repeats_row
                    FROM ingest.quality_issue q
                    WHERE q.batch_id = $1 AND q.rule = g.rule AND q.severity = g.severity AND q.field = g.field
                    ORDER BY q.id LIMIT 5
                ) x
            ) e
            ORDER BY g.severity, g.count DESC, g.rule, g.field
            """, connection))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = batch.Id });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var sheets = reader.GetFieldValue<string[]>(4);
                var rows = reader.GetFieldValue<int[]>(5);
                var values = reader.GetFieldValue<string?[]>(6);
                var repeatsSheets = reader.GetFieldValue<string?[]>(7);
                var repeatsRows = reader.GetFieldValue<int?[]>(8);
                rules.Add(new RuleSummary(
                    reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3),
                    [.. sheets.Select((sheet, i) => new IssueExample(sheet, rows[i], values[i], repeatsSheets[i], repeatsRows[i]))]));
            }
        }

        var kinds = new Dictionary<string, long>(StringComparer.Ordinal);
        await using (var command = new NpgsqlCommand(
            "SELECT kind, count(*) FROM ingest.sales_line WHERE batch_id = $1 GROUP BY kind ORDER BY kind", connection))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = batch.Id });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                kinds[reader.GetString(0)] = reader.GetInt64(1);
            }
        }

        return new QualityReport(batch.Id, batch.Status, batch.RowCount, batch.AcceptedRows, batch.ErrorRows, batch.WarningRows, kinds, rules);
    }

    // One page of a batch's issues, in the order they were found; after is the last id seen.
    public async Task<IssuePage> GetIssuesAsync(
        Guid batchId, string? rule, string? severity, string? field, long after, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenWithRetryAsync(RetryDelay, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT id, source_sheet, source_row, rule, severity, field, value, repeats_sheet, repeats_row
            FROM ingest.quality_issue
            WHERE batch_id = $1 AND id > $2
              AND ($3::text IS NULL OR rule = $3) AND ($4::text IS NULL OR severity = $4) AND ($5::text IS NULL OR field = $5)
            ORDER BY id
            LIMIT $6
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = batchId });
        command.Parameters.Add(new NpgsqlParameter { Value = after });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)rule ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)severity ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)field ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = limit + 1 });
        var issues = new List<QualityIssue>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            issues.Add(new QualityIssue(
                reader.GetInt64(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3), reader.GetString(4),
                reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetInt32(8)));
        }

        // One more than asked for says whether there is a next page.
        var hasMore = issues.Count > limit;
        if (hasMore)
        {
            issues.RemoveAt(issues.Count - 1);
        }

        return new IssuePage(issues, hasMore ? issues[^1].Id : null);
    }

    // Also records the store and the import's trace, which the events' publish spans continue.
    public async Task MarkRunningAsync(Guid id, string? store, string? traceparent, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenWithRetryAsync(RetryDelay, cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE ingest.import_batch SET status = 'running', started_at = now(), store = $2, traceparent = $3 WHERE id = $1", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)store ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)traceparent ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // Writes every row with binary COPY, checks them, and marks the batch succeeded, in one transaction:
    // a failure leaves no rows of the batch behind. BEGIN and COMMIT are plain commands so that
    // every step, the final flush to disk included, gets the long CopyTimeout; Npgsql rolls an
    // open transaction back when the connection goes back to the pool.
    public async Task<long> StageAsync(
        Guid id,
        ImportKind kind,
        ValueFormats formats,
        string store,
        IAsyncEnumerable<StagedRow> rows,
        Func<NpgsqlConnection, CancellationToken, Task>? beforeCommit,
        CancellationToken cancellationToken)
    {
        var timeout = imports.Value.CopyTimeout;
        await using var connection = await dataSource.OpenWithRetryAsync(RetryDelay, cancellationToken);
        await ExecuteAsync(connection, "BEGIN", timeout, cancellationToken);

        long count;
        var columns = string.Join(", ", kind.Fields);
        await using (var writer = await connection.BeginBinaryImportAsync(
            $"COPY {kind.Table} (batch_id, source_sheet, source_row, {columns}) FROM STDIN (FORMAT BINARY)", cancellationToken))
        {
            writer.Timeout = timeout;
            await foreach (var row in rows.WithCancellation(cancellationToken))
            {
                await writer.StartRowAsync(cancellationToken);
                await writer.WriteAsync(id, NpgsqlDbType.Uuid, cancellationToken);
                await writer.WriteAsync(row.Sheet, NpgsqlDbType.Text, cancellationToken);
                await writer.WriteAsync(row.Row, NpgsqlDbType.Integer, cancellationToken);
                foreach (var value in row.Values)
                {
                    if (value is null)
                    {
                        await writer.WriteNullAsync(cancellationToken);
                    }
                    else
                    {
                        await writer.WriteAsync(value, NpgsqlDbType.Text, cancellationToken);
                    }
                }
            }

            count = (long)await writer.CompleteAsync(cancellationToken);
        }

        // clock_timestamp(), not now(): inside a transaction now() is when it began.
        await using (var command = new NpgsqlCommand("""
            UPDATE ingest.import_batch SET status = 'succeeded', row_count = $2, error = NULL, finished_at = clock_timestamp()
            WHERE id = $1
            """, connection))
        {
            command.CommandTimeout = (int)timeout.TotalSeconds;
            command.Parameters.Add(new NpgsqlParameter { Value = id });
            command.Parameters.Add(new NpgsqlParameter { Value = count });
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        // The report and the typed rows commit with the staged rows, or not at all (ADR 0016).
        if (kind == ImportKind.Sales)
        {
            await QualityCheck.RunAsync(connection, id, formats, store, timeout, cancellationToken);
            // The outbox of ADR 0017: the days this import touched, and their stock.
            await DailyTotals.UpdateAfterImportAsync(
                connection, id, store, generatedStock: store == events.Value.GeneratedStockStore, timeout, cancellationToken);
        }

        if (beforeCommit is not null)
        {
            await beforeCommit(connection, cancellationToken);
        }

        await ExecuteAsync(connection, "COMMIT", timeout, cancellationToken);
        return count;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, TimeSpan timeout, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = (int)timeout.TotalSeconds };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task MarkFailedAsync(Guid id, string error, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenWithRetryAsync(RetryDelay, cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE ingest.import_batch SET status = 'failed', error = $2, finished_at = now() WHERE id = $1", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        command.Parameters.Add(new NpgsqlParameter { Value = error });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<DateTimeOffset?> GetWatermarkAsync(string source, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenWithRetryAsync(RetryDelay, cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT changed_after FROM ingest.source_watermark WHERE source = $1", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = source });
        return await command.ExecuteScalarAsync(cancellationToken) is DateTime at ? new DateTimeOffset(at, TimeSpan.Zero) : null;
    }

    // Inside the staging transaction of a pull: records what was read and moves the watermark
    // forward, never back (ADR 0015).
    public static async Task RecordPullAsync(
        NpgsqlConnection connection, Guid id, string source, string firstUrl, string sha256, long bytes, DateTimeOffset? latestChange,
        CancellationToken cancellationToken)
    {
        await using (var batch = new NpgsqlCommand(
            "UPDATE ingest.import_batch SET file_name = $2, file_sha256 = $3, file_bytes = $4 WHERE id = $1", connection))
        {
            batch.Parameters.Add(new NpgsqlParameter { Value = id });
            batch.Parameters.Add(new NpgsqlParameter { Value = firstUrl });
            batch.Parameters.Add(new NpgsqlParameter { Value = sha256 });
            batch.Parameters.Add(new NpgsqlParameter { Value = bytes });
            await batch.ExecuteNonQueryAsync(cancellationToken);
        }

        if (latestChange is not { } at)
        {
            return;
        }

        await using var watermark = new NpgsqlCommand("""
            INSERT INTO ingest.source_watermark (source, changed_after, batch_id) VALUES ($1, $2, $3)
            ON CONFLICT (source) DO UPDATE
            SET changed_after = excluded.changed_after, batch_id = excluded.batch_id, updated_at = clock_timestamp()
            WHERE ingest.source_watermark.changed_after < excluded.changed_after
            """, connection);
        watermark.Parameters.Add(new NpgsqlParameter { Value = source });
        watermark.Parameters.Add(new NpgsqlParameter { Value = at.UtcDateTime, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        watermark.Parameters.Add(new NpgsqlParameter { Value = id });
        await watermark.ExecuteNonQueryAsync(cancellationToken);
    }

    // At start: the files of unfinished batches were on the old pod's emptyDir and are gone.
    public async Task<int> FailUnfinishedAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenWithRetryAsync(RetryDelay, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE ingest.import_batch
            SET status = 'failed', finished_at = now(),
                error = 'The service restarted before this import finished. Upload the file again.'
            WHERE status IN ('queued', 'running')
            """, connection);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
