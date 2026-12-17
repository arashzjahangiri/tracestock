using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace TraceStock.Erp.Mock.Tests;

// The mock with test logins and small pages, so paging shows in a few documents.
public sealed class MockErpFactory : WebApplicationFactory<Program>
{
    public const string Tenant = "tracestock-test";
    public const string Environment = "production";
    public const string CompanyId = "7a6ad5f9-5c74-4d7c-9f34-1f2b8d0e0c15";
    public const string ClientId = "test-client";
    public const string ClientSecret = "test-only-secret";
    public const string SapUser = "TEST_USER";
    public const string SapPassword = "test-only-password";

    public const string InvoicesPath = $"/v2.0/{Tenant}/{Environment}/api/v2.0/companies({CompanyId})/salesInvoices";
    public const string OrdersPath = "/sap/opu/odata/sap/API_SALES_ORDER_SRV/A_SalesOrder";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Erp:BusinessCentral:ClientId", ClientId);
        builder.UseSetting("Erp:BusinessCentral:ClientSecret", ClientSecret);
        builder.UseSetting("Erp:Sap:User", SapUser);
        builder.UseSetting("Erp:Sap:Password", SapPassword);
        builder.UseSetting("Erp:Sap:PageSize", "20");
    }
}
