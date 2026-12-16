using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using Npgsql;
using TraceStock.Ingestion.Api.Database;

namespace TraceStock.Ingestion.Api.Imports;

// An accepted upload waiting for the worker. Parent is the request that queued it, so the
// import's own trace links back to it (ADR 0014, design details).
internal sealed record QueuedImport(Guid Id, string Path, ImportProfile Profile, ImportKind Kind, ActivityContext Parent);

internal sealed class ImportQueue
{
    private readonly Channel<QueuedImport> _channel = Channel.CreateUnbounded<QueuedImport>(
        new UnboundedChannelOptions { SingleReader = true });

    // Set once the migrations ran and unfinished batches were failed; until then the
    // endpoints answer 503.
    private volatile bool _isReady;

    public bool IsReady
    {
        get => _isReady;
        set => _isReady = value;
    }

    public ChannelReader<QueuedImport> Reader => _channel.Reader;

    public void Enqueue(QueuedImport import)
    {
        if (!_channel.Writer.TryWrite(import))
        {
            throw new InvalidOperationException("The import queue is closed.");
        }
    }
}

// Prepares the database, then stages one queued file at a time. The service runs one replica.
internal sealed class ImportWorker(
    ImportQueue queue,
    ImportStore store,
    Migrator migrator,
    IOptions<DatabaseOptions> database,
    ILogger<ImportWorker> logger) : BackgroundService
{
    public static readonly ActivitySource ActivitySource = new("TraceStock.Ingestion.Api.Imports");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await PrepareAsync(stoppingToken);
        await foreach (var import in queue.Reader.ReadAllAsync(stoppingToken))
        {
            await RunAsync(import, stoppingToken);
        }
    }

    // The database may start after this pod; keep trying instead of crashing.
    private async Task PrepareAsync(CancellationToken stoppingToken)
    {
        while (true)
        {
            try
            {
                await migrator.MigrateAsync(stoppingToken);
                var failed = await store.FailUnfinishedAsync(stoppingToken);
                if (failed > 0)
                {
                    LogFailedUnfinished(failed);
                }

                queue.IsReady = true;
                return;
            }
            catch (Exception e) when (e is NpgsqlException or TimeoutException or InvalidOperationException or HttpRequestException)
            {
                LogNotReady(e);
                await Task.Delay(database.Value.PasswordRefreshInterval / 4, stoppingToken);
            }
        }
    }

    private async Task RunAsync(QueuedImport import, CancellationToken stoppingToken)
    {
        using var activity = ActivitySource.StartActivity(
            ActivityKind.Internal, parentContext: default, links: [new ActivityLink(import.Parent)], name: "import");
        activity?.SetTag("tracestock.import.id", import.Id);
        activity?.SetTag("tracestock.import.kind", import.Kind.Name);
        try
        {
            await store.MarkRunningAsync(import.Id, stoppingToken);
            var rows = await store.StageAsync(
                import.Id, import.Kind, FileRowReader.Read(import.Path, import.Profile, import.Kind), stoppingToken);
            activity?.SetTag("tracestock.import.rows", rows);
            LogStaged(import.Id, rows);
        }
        catch (Exception e) when (e is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            // A file that does not match its profile is the caller's to fix, so its message is
            // shown as it is. Anything else is logged with its stack and named by its type.
            var error = e is ImportFileException ? e.Message : $"{e.GetType().Name}: {e.Message}";
            activity?.SetStatus(ActivityStatusCode.Error, error);
            LogFailed(e, import.Id);
            await store.MarkFailedAsync(import.Id, error, CancellationToken.None);
        }
        finally
        {
            File.Delete(import.Path);
        }
    }

    private static readonly Action<ILogger, Exception?> NotReady = LoggerMessage.Define(
        LogLevel.Warning, new EventId(1, "DatabaseNotReady"), "The import database is not ready yet; retrying");

    private static readonly Action<ILogger, int, Exception?> FailedUnfinished = LoggerMessage.Define<int>(
        LogLevel.Warning, new EventId(2, "UnfinishedImportsFailed"), "Marked {Count} unfinished imports failed after a restart");

    private static readonly Action<ILogger, Guid, long, Exception?> Staged = LoggerMessage.Define<Guid, long>(
        LogLevel.Information, new EventId(3, "ImportStaged"), "Import {Id} staged {Rows} rows");

    private static readonly Action<ILogger, Guid, Exception?> Failed = LoggerMessage.Define<Guid>(
        LogLevel.Warning, new EventId(4, "ImportFailed"), "Import {Id} failed");

    private void LogNotReady(Exception e) => NotReady(logger, e);

    private void LogFailedUnfinished(int count) => FailedUnfinished(logger, count, null);

    private void LogStaged(Guid id, long rows) => Staged(logger, id, rows, null);

    private void LogFailed(Exception e, Guid id) => Failed(logger, id, e);
}
