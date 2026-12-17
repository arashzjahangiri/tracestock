using System.Diagnostics;
using Microsoft.Extensions.Options;
using OpenTelemetry.Trace;
using TraceStock.Ingestion.Api;
using TraceStock.Ingestion.Api.Database;
using TraceStock.Ingestion.Api.Events;
using TraceStock.Ingestion.Api.Imports;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.Services.Configure<BuildOptions>(builder.Configuration.GetSection(BuildOptions.SectionName));

// The CSV/Excel connector (ADR 0014).
builder.AddIngestDatabase();
builder.Services.AddOptions<ImportOptions>().Bind(builder.Configuration.GetSection(ImportOptions.SectionName)).ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<ImportOptions>, ImportOptionsValidator>();
builder.Services.AddSingleton<ImportQueue>();
builder.Services.AddSingleton<ImportStore>();
builder.Services.AddHttpClient(TraceStock.Ingestion.Api.Sources.SourceHttp.ClientName);
builder.Services.AddHostedService<ImportWorker>();
// sales.recorded and stock.changed through the outbox (ADR 0017).
builder.Services.Configure<EventOptions>(builder.Configuration.GetSection(EventOptions.SectionName));
builder.Services.AddSingleton<EventSignal>();
builder.Services.AddHostedService<EventPublisher>();
builder.Services.ConfigureOpenTelemetryTracerProvider(tracing => tracing
    .AddSource(ImportWorker.ActivitySource.Name)
    .AddSource(EventPublisher.ActivitySource.Name)
    .AddSource("Npgsql"));
var maxUploadBytes = builder.Configuration.GetSection(ImportOptions.SectionName).Get<ImportOptions>()?.MaxUploadBytes
    ?? new ImportOptions().MaxUploadBytes;

var app = builder.Build();
app.MapDefaultEndpoints();
app.MapImports(maxUploadBytes);

// Skeleton endpoint that proves the pipeline end to end: the version names the build serving it,
// and the trace ID links the response to its trace in Grafana.
app.MapGet("/hello", (IOptions<BuildOptions> build) => new HelloResponse(
    "Hello from TraceStock ingestion",
    build.Value.Version,
    Activity.Current?.TraceId.ToString()));

app.Run();

internal sealed record HelloResponse(string Message, string Version, string? TraceId);

public partial class Program;
