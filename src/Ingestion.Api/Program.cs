using System.Diagnostics;
using Microsoft.Extensions.Options;
using TraceStock.Ingestion.Api;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.Services.Configure<BuildOptions>(builder.Configuration.GetSection(BuildOptions.SectionName));

var app = builder.Build();
app.MapDefaultEndpoints();

// Skeleton endpoint that proves the pipeline end to end: the version names the build serving it,
// and the trace ID links the response to its trace in Grafana. Feature F2 replaces it.
app.MapGet("/hello", (IOptions<BuildOptions> build) => new HelloResponse(
    "Hello from TraceStock ingestion",
    build.Value.Version,
    Activity.Current?.TraceId.ToString()));

app.Run();

internal sealed record HelloResponse(string Message, string Version, string? TraceId);

public partial class Program;
