using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Xunit;

namespace TraceStock.Erp.Mock.Tests;

public sealed class SapTests(MockErpFactory factory) : IClassFixture<MockErpFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Orders_NeedBasicAuth()
    {
        var anonymous = await _client.GetAsync(MockErpFactory.OrdersPath, Cancel);
        var wrong = await SendAsync(MockErpFactory.OrdersPath, MockErpFactory.SapUser, "wrong");

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.StartsWith("Basic realm=", anonymous.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
    }

    [Fact]
    public async Task Orders_PageWithNextAndCarryTheSampleAsOdataV2()
    {
        var orders = new List<JsonElement>();
        string? url = MockErpFactory.OrdersPath + "?$expand=to_Item&$format=json";
        var pages = 0;
        while (url is not null)
        {
            using var page = await GetAsync(url);
            pages++;
            var d = page.RootElement.GetProperty("d");
            orders.AddRange(d.GetProperty("results").EnumerateArray().Select(e => e.Clone()));
            url = d.TryGetProperty("__next", out var next) ? next.GetString() : null;
        }

        Assert.Equal(3, pages);
        Assert.Equal(49, orders.Count);
        Assert.Equal(688, orders.Sum(o => o.GetProperty("to_Item").GetProperty("results").GetArrayLength()));

        var first = orders[0];
        Assert.Equal("536365", first.GetProperty("SalesOrder").GetString());
        // OData v2 JSON: Edm.DateTime as /Date(ms)/, Edm.Decimal as a string.
        Assert.Equal("/Date(1291161600000)/", first.GetProperty("SalesOrderDate").GetString());
        Assert.Equal("/Date(1291191960000+0000)/", first.GetProperty("LastChangeDateTime").GetString());
        var item = first.GetProperty("to_Item").GetProperty("results")[0];
        Assert.Equal("10", item.GetProperty("SalesOrderItem").GetString());
        Assert.Equal("85123A", item.GetProperty("Material").GetString());
        Assert.Equal("6.000", item.GetProperty("RequestedQuantity").GetString());
        Assert.Equal("15.300", item.GetProperty("NetAmount").GetString());
        Assert.All(orders.SelectMany(o => o.GetProperty("to_Item").GetProperty("results").EnumerateArray()),
            i => Assert.True(i.GetProperty("SalesOrderItemText").GetString()!.Length <= 40));
    }

    [Fact]
    public async Task Orders_FilterOnLastChangeDateTimeAndDeferItemsWithoutExpand()
    {
        var filter = Uri.EscapeDataString("LastChangeDateTime gt datetimeoffset'2010-12-01T11:00:00Z'");

        using var page = await GetAsync($"{MockErpFactory.OrdersPath}?$filter={filter}");

        var results = page.RootElement.GetProperty("d").GetProperty("results");
        Assert.NotEqual(0, results.GetArrayLength());
        Assert.All(results.EnumerateArray(), o => Assert.True(
            long.Parse(o.GetProperty("LastChangeDateTime").GetString()!["/Date(".Length..^"+0000)/".Length], System.Globalization.CultureInfo.InvariantCulture)
                > 1291201200000));
        Assert.True(results[0].GetProperty("to_Item").TryGetProperty("__deferred", out _));
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync($"{MockErpFactory.OrdersPath}?$filter=SoldToParty eq '17850'",
            MockErpFactory.SapUser, MockErpFactory.SapPassword)).StatusCode);
    }

    private async Task<HttpResponseMessage> SendAsync(string url, string user, string password)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
        return await _client.SendAsync(request, Cancel);
    }

    private async Task<JsonDocument> GetAsync(string url)
    {
        var response = await SendAsync(url, MockErpFactory.SapUser, MockErpFactory.SapPassword);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel));
    }
}
