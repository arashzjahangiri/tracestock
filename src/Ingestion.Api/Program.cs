using System.Diagnostics;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();

var app = builder.Build();
app.MapDefaultEndpoints();

// Skeleton endpoint that proves the pipeline end to end: the trace ID links this response
// to its trace in Grafana (Tempo). The real import endpoints (feature F2) replace it.
app.MapGet("/hello", () => new HelloResponse(
    "Hello from TraceStock ingestion",
    Activity.Current?.TraceId.ToString()));

app.Run();

internal sealed record HelloResponse(string Message, string? TraceId);

public partial class Program;
