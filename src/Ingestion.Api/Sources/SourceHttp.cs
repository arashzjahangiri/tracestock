namespace TraceStock.Ingestion.Api.Sources;

// The HttpClient of ERP pulls. It gets the standard resilience handler of ServiceDefaults
// (retries with backoff, Retry-After, timeouts), like every client of the service.
internal static class SourceHttp
{
    public const string ClientName = "erp-sources";
}
