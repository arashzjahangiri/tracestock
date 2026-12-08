using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace TraceStock.Ingestion.Api.Tests;

public sealed class HelloEndpointTests(WebApplicationFactory<Program> factory)
    : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Hello_ReturnsMessageAndTraceId()
    {
        var response = await _client.GetFromJsonAsync<HelloResponse>("/hello", TestContext.Current.CancellationToken);

        Assert.NotNull(response);
        Assert.Equal("Hello from TraceStock ingestion", response.Message);
        Assert.Matches("^[0-9a-f]{32}$", response.TraceId);
    }

    [Theory]
    [InlineData(Extensions.HealthEndpointPath)]
    [InlineData(Extensions.AlivenessEndpointPath)]
    public async Task HealthEndpoints_AreMappedOutsideDevelopment(string path)
    {
        var response = await _client.GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }
}
