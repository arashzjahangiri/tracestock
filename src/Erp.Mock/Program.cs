using TraceStock.Erp.Mock;

// A mock ERP for the REST connector (ADR 0015): Business Central API v2.0 and SAP
// API_SALES_ORDER_SRV, both serving the same embedded sample of the F1 data.
var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.Services.Configure<ErpOptions>(builder.Configuration.GetSection(ErpOptions.SectionName));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<TokenStore>();

var app = builder.Build();
app.MapDefaultEndpoints();
app.MapBusinessCentral();
app.MapSap();
app.MapGet("/", () => Results.Text(
    $"TraceStock mock ERP: {SampleData.Invoices.Count} invoices, {SampleData.Invoices.Sum(i => i.Lines.Count)} lines. "
    + "Business Central: /v2.0/{tenant}/{environment}/api/v2.0/companies({id})/salesInvoices; "
    + "SAP: /sap/opu/odata/sap/API_SALES_ORDER_SRV/A_SalesOrder."));

app.Run();

public partial class Program;
