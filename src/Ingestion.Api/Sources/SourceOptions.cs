namespace TraceStock.Ingestion.Api.Sources;

// An ERP the connector pulls from, under Imports:Sources:{name} (ADR 0015). The logins come from
// environment variables that the chart fills from a Secret.
internal sealed class SourceOptions
{
    public SourceType Type { get; set; }

    // The store the pulled sales belong to; events are keyed <store>/<sku> (ADR 0017).
    public string Store { get; set; } = "";

    // Business Central: https://api.businesscentral.dynamics.com. SAP: the host before /sap/opu/odata.
    public Uri? BaseUrl { get; set; }

    // Business Central only.
    public Uri? TokenUrl { get; set; }

    public string Tenant { get; set; } = "";

    public string Environment { get; set; } = "production";

    public Guid CompanyId { get; set; }

    public string Scope { get; set; } = "https://api.businesscentral.dynamics.com/.default";

    public string ClientId { get; set; } = "";

    public string ClientSecret { get; set; } = "";

    // SAP only.
    public string User { get; set; } = "";

    public string Password { get; set; } = "";

    // Documents a page asked of Business Central (Prefer: odata.maxpagesize); SAP pages itself.
    public int PageSize { get; set; } = 1000;
}

internal enum SourceType
{
    BusinessCentral,
    SapSalesOrders,
}
