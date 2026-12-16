using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using TraceStock.Ingestion.Api.Database;

namespace TraceStock.Ingestion.Api.Imports;

internal sealed record ImportBatch(
    Guid Id,
    string Profile,
    string Kind,
    string FileName,
    string FileSha256,
    long FileBytes,
    string Status,
    long? RowCount,
    string? Error,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt);

// The rows of ingest.import_batch and the staging tables.
internal sealed class ImportStore(NpgsqlDataSource dataSource, IOptions<DatabaseOptions> database, IOptions<ImportOptions> imports)
{
    private TimeSpan RetryDelay => database.Value.PasswordRefreshInterval;

    public async Task CreateAsync(Guid id, string profile, string kind, string fileName, string sha256, long bytes, CancellationToken cancellationToken)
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
        command.Parameters.Add(new NpgsqlParameter { Value = sha256 });
        command.Parameters.Add(new NpgsqlParameter { Value = bytes });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<ImportBatch?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenWithRetryAsync(RetryDelay, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT id, profile, kind, file_name, file_sha256, file_bytes, status, row_count, error,
                   created_at, started_at, finished_at
            FROM ingest.import_batch WHERE id = $1
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new ImportBatch(
            reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
            reader.GetInt64(5), reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetInt64(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.GetFieldValue<DateTimeOffset>(9),
            reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10),
            reader.IsDBNull(11) ? null : reader.GetFieldValue<DateTimeOffset>(11));
    }

    public async Task MarkRunningAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenWithRetryAsync(RetryDelay, cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE ingest.import_batch SET status = 'running', started_at = now() WHERE id = $1", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // Writes every row with binary COPY and marks the batch succeeded, in one transaction:
    // a failure leaves no rows of the batch behind. BEGIN and COMMIT are plain commands so that
    // every step, the final flush to disk included, gets the long CopyTimeout; Npgsql rolls an
    // open transaction back when the connection goes back to the pool.
    public async Task<long> StageAsync(Guid id, ImportKind kind, IEnumerable<StagedRow> rows, CancellationToken cancellationToken)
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
            foreach (var row in rows)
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
