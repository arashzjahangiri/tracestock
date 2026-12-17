namespace TraceStock.Erp.Mock;

// Configuration section "Erp". The logins are test values that protect only sample data; the
// chart sets them and puts the same values in the Secret the connector reads (ADR 0015).
public sealed class ErpOptions
{
    public const string SectionName = "Erp";

    public BusinessCentralOptions BusinessCentral { get; set; } = new();

    public SapOptions Sap { get; set; } = new();
}

public sealed class BusinessCentralOptions
{
    public string Tenant { get; set; } = "tracestock-test";

    public string Environment { get; set; } = "production";

    public Guid CompanyId { get; set; } = Guid.Parse("7a6ad5f9-5c74-4d7c-9f34-1f2b8d0e0c15");

    public string ClientId { get; set; } = "";

    public string ClientSecret { get; set; } = "";

    // The most a page may hold; Business Central online's limit.
    public int MaxPageSize { get; set; } = 20_000;
}

public sealed class SapOptions
{
    public string User { get; set; } = "";

    public string Password { get; set; } = "";

    // Orders per page before __next. SAP's own default is not published; see ADR 0015.
    public int PageSize { get; set; } = 100;
}
