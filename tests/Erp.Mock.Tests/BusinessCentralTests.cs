using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Xunit;

namespace TraceStock.Erp.Mock.Tests;

public sealed class BusinessCentralTests(MockErpFactory factory) : IClassFixture<MockErpFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Token_IsIssuedForTheRightClientAndScopeOnly()
    {
        Assert.Equal(HttpStatusCode.OK, (await RequestTokenAsync(MockErpFactory.ClientSecret)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await RequestTokenAsync("wrong")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await RequestTokenAsync(MockErpFactory.ClientSecret, scope: "https://graph.microsoft.com/.default")).StatusCode);

        using var token = JsonDocument.Parse(await (await RequestTokenAsync(MockErpFactory.ClientSecret)).Content.ReadAsStringAsync(Cancel));
        Assert.Equal("Bearer", token.RootElement.GetProperty("token_type").GetString());
        Assert.Equal(3599, token.RootElement.GetProperty("expires_in").GetInt32());
    }

    [Fact]
    public async Task Invoices_NeedAValidToken()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, MockErpFactory.InvoicesPath);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "made-up");

        var response = await _client.SendAsync(request, Cancel);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Invoices_PageWithNextLinkAndCarryTheSampleAsOdataV4()
    {
        var token = await TokenAsync();
        var invoices = new List<JsonElement>();
        string? url = MockErpFactory.InvoicesPath + "?$expand=salesInvoiceLines";
        var pages = 0;
        while (url is not null)
        {
            using var page = await GetAsync(url, token, maxPageSize: 10);
            pages++;
            invoices.AddRange(page.RootElement.GetProperty("value").EnumerateArray().Select(e => e.Clone()));
            url = page.RootElement.TryGetProperty("@odata.nextLink", out var next) ? next.GetString() : null;
        }

        Assert.Equal(5, pages);
        Assert.Equal(49, invoices.Count);
        Assert.Equal(688, invoices.Sum(i => i.GetProperty("salesInvoiceLines").GetArrayLength()));

        var first = invoices[0];
        Assert.Equal("536365", first.GetProperty("number").GetString());
        Assert.Equal("2010-12-01", first.GetProperty("invoiceDate").GetString());
        Assert.Equal("2010-12-01T08:26:00Z", first.GetProperty("lastModifiedDateTime").GetString());
        Assert.Equal("17850", first.GetProperty("customerNumber").GetString());
        var line = first.GetProperty("salesInvoiceLines")[0];
        Assert.Equal("85123A", line.GetProperty("lineObjectNumber").GetString());
        // OData v4 JSON: decimals are numbers.
        Assert.Equal(JsonValueKind.Number, line.GetProperty("unitPrice").ValueKind);
        Assert.Equal("2.550", line.GetProperty("unitPrice").GetRawText());
        Assert.Equal("15.300", line.GetProperty("netAmount").GetRawText());

        Assert.Contains(invoices, i => i.GetProperty("customerNumber").GetString() == "");
        Assert.Contains(invoices, i => i.GetProperty("number").GetString()!.StartsWith('C') && i.GetProperty("status").GetString() == "Corrective");
    }

    [Fact]
    public async Task Invoices_FilterOnLastModifiedDateTimeAndRefuseOtherFilters()
    {
        var token = await TokenAsync();

        using var after = await GetAsync(MockErpFactory.InvoicesPath + "?$filter=" + Uri.EscapeDataString("lastModifiedDateTime gt 2010-12-01T11:00:00Z"), token);
        var times = after.RootElement.GetProperty("value").EnumerateArray().Select(i => i.GetProperty("lastModifiedDateTime").GetString()!).ToList();
        Assert.NotEmpty(times);
        Assert.All(times, t => Assert.True(string.CompareOrdinal(t, "2010-12-01T11:00:00Z") > 0, t));
        Assert.False(after.RootElement.GetProperty("value")[0].TryGetProperty("salesInvoiceLines", out _));

        using var request = new HttpRequestMessage(HttpMethod.Get, MockErpFactory.InvoicesPath + "?$filter=number eq '536365'");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.SendAsync(request, Cancel)).StatusCode);
    }

    private async Task<HttpResponseMessage> RequestTokenAsync(string secret, string scope = "https://api.businesscentral.dynamics.com/.default") =>
        await _client.PostAsync($"/{MockErpFactory.Tenant}/oauth2/v2.0/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = MockErpFactory.ClientId,
            ["client_secret"] = secret,
            ["scope"] = scope,
        }), Cancel);

    private async Task<string> TokenAsync()
    {
        using var token = JsonDocument.Parse(await (await RequestTokenAsync(MockErpFactory.ClientSecret)).Content.ReadAsStringAsync(Cancel));
        return token.RootElement.GetProperty("access_token").GetString()!;
    }

    private async Task<JsonDocument> GetAsync(string url, string token, int? maxPageSize = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (maxPageSize is { } size)
        {
            request.Headers.Add("Prefer", $"odata.maxpagesize={size}");
        }

        var response = await _client.SendAsync(request, Cancel);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        if (maxPageSize is { } applied)
        {
            Assert.Equal($"odata.maxpagesize={applied}", response.Headers.GetValues("Preference-Applied").Single());
        }

        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel));
    }
}
