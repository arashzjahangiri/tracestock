using TraceStock.Ingestion.Api.Database;
using TraceStock.Ingestion.Api.Imports;
using Xunit;

namespace TraceStock.Ingestion.Api.Tests;

public sealed class SecretPasswordReaderTests
{
    private static readonly SecretReference Secret = new() { Namespace = FakeKubernetes.Namespace, Name = FakeKubernetes.SecretName };

    [Fact]
    public async Task ReadsThePasswordOfTheNamedSecret()
    {
        using var api = new FakeKubernetes { Password = "first" };
        var reader = new SecretPasswordReader(api.CreateClient(), Secret);

        Assert.Equal("first", await reader.ReadAsync(TestContext.Current.CancellationToken));
        api.Password = "rotated";
        Assert.Equal("rotated", await reader.ReadAsync(TestContext.Current.CancellationToken));
        Assert.All(api.Requests, path => Assert.Equal("/api/v1/namespaces/tracestock-data/secrets/pg-ingestion-password", path));
    }

    [Fact]
    public async Task ASecretWithoutPassword_IsAnError()
    {
        using var api = new FakeKubernetes { Password = null };
        var reader = new SecretPasswordReader(api.CreateClient(), Secret);

        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadAsync(TestContext.Current.CancellationToken).AsTask());
    }
}

public sealed class ImportOptionsValidatorTests
{
    [Fact]
    public void TheShippedProfiles_AreValid()
    {
        var options = new ImportOptions
        {
            Profiles = new() { ["csv"] = FileRowReaderTests.Csv(), ["excel"] = FileRowReaderTests.RetailProfile() },
        };

        Assert.True(new ImportOptionsValidator().Validate(null, options).Succeeded);
    }

    [Fact]
    public void UnknownFieldKindAndEncoding_AreReported()
    {
        var csv = FileRowReaderTests.Csv();
        csv.Columns["price"] = "Price";
        csv.Encoding = "no-such-encoding";
        var options = new ImportOptions
        {
            Profiles = new() { ["csv"] = csv, ["stock"] = new ImportProfile { Kind = "stock", Columns = new() { ["sku"] = "SKU" } } },
        };

        var result = new ImportOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains("'price' is not a field of sales", StringComparison.Ordinal));
        Assert.Contains(result.Failures!, f => f.Contains("unknown encoding 'no-such-encoding'", StringComparison.Ordinal));
        Assert.Contains(result.Failures!, f => f.Contains("unknown kind 'stock'", StringComparison.Ordinal));
    }
}
