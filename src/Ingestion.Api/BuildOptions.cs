namespace TraceStock.Ingestion.Api;

// Which build is serving; the Helm chart sets Build__Version to the image tag.
internal sealed class BuildOptions
{
    public const string SectionName = "Build";

    public string Version { get; init; } = "unknown";
}
