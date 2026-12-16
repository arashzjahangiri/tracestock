using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace TraceStock.Ingestion.Api.Tests;

public sealed class HelloEndpointTests(HelloEndpointTests.NoDatabaseFactory factory)
    : IClassFixture<HelloEndpointTests.NoDatabaseFactory>
{
    // No database runs here: the import worker keeps retrying in the background, which these
    // endpoints do not need.
    public sealed class NoDatabaseFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder) =>
            builder.UseSetting("Database:ConnectionString", "Host=localhost;Port=1;Username=ingestion");
    }

    private readonly WebApplicationFactory<Program> _factory = factory;
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Hello_ReturnsMessageVersionAndTraceId()
    {
        var response = await _client.GetFromJsonAsync<HelloResponse>("/hello", TestContext.Current.CancellationToken);

        Assert.NotNull(response);
        Assert.Equal("Hello from TraceStock ingestion", response.Message);
        Assert.Equal("local", response.Version);
        Assert.Matches("^[0-9a-f]{32}$", response.TraceId);
    }

    [Fact]
    public async Task Hello_ReturnsVersionFromConfiguration()
    {
        using var client = _factory
            .WithWebHostBuilder(host => host.UseSetting("Build:Version", "sha-1234567-r9"))
            .CreateClient();

        var response = await client.GetFromJsonAsync<HelloResponse>("/hello", TestContext.Current.CancellationToken);

        Assert.Equal("sha-1234567-r9", response?.Version);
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
