using System.Text.RegularExpressions;
using TraceStock.Ingestion.Api.Imports;
using TraceStock.Ingestion.Api.Sources;
using Xunit;

namespace TraceStock.Ingestion.Api.Tests;

// The format patterns are PostgreSQL regular expressions; these use only [0-9], literals and
// grouping, which .NET reads the same way, so their shape is checked here without a database.
public sealed class ValueFormatsTests
{
    [Theory]
    [InlineData("6")]
    [InlineData("-12")]
    [InlineData("2.55")]
    [InlineData("0.123")]
    [InlineData("15.300")]
    [InlineData("-53594.36")]
    public void Decimal_AcceptsPlainNumbers(string value) => Assert.Matches(ValueFormats.DecimalPattern, value);

    [Theory]
    [InlineData("1e5")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("6,5")]
    [InlineData("+3")]
    [InlineData(".5")]
    [InlineData("5.")]
    [InlineData("twenty")]
    public void Decimal_RefusesWhatPostgresWouldStillRead(string value) => Assert.DoesNotMatch(ValueFormats.DecimalPattern, value);

    [Theory]
    [InlineData("2010-12-01")]
    [InlineData("2010-12-01 08:26")]
    [InlineData("2010-12-01 08:26:00")]
    [InlineData("2010-12-01T08:26:00Z")]
    [InlineData("2010-12-01T08:26:00.0000000Z")]
    [InlineData("2010-12-01T08:26:00+01:00")]
    public void DateTime_AcceptsIsoShapes(string value) => Assert.Matches(ValueFormats.DateTimePattern, value);

    [Theory]
    [InlineData("01/12/2010")]
    [InlineData("12/01/2010 08:26")]
    [InlineData("2010-12-01T08:26:00 +0000")]
    [InlineData("2010-12-1")]
    [InlineData("/Date(1291161600000)/")]
    public void DateTime_RefusesAmbiguousOrOtherShapes(string value) => Assert.DoesNotMatch(ValueFormats.DateTimePattern, value);

    [Theory]
    [InlineData("/Date(1291161600000)/")]
    [InlineData("/Date(1291191960000+0000)/")]
    [InlineData("/Date(-5)/")]
    public void ODataV2Date_AcceptsSapDates(string value) => Assert.Matches(ValueFormats.ODataV2DatePattern, value);

    [Theory]
    [InlineData("Date(1291161600000)")]
    [InlineData("/Date(abc)/")]
    [InlineData("2010-12-01")]
    public void ODataV2Date_RefusesOtherShapes(string value) => Assert.DoesNotMatch(ValueFormats.ODataV2DatePattern, value);

    [Fact]
    public void Sources_HaveTheirApisFormats()
    {
        Assert.Equal(new ValueFormats(DateFormat.DateTime, NumberFormat.Decimal, "UTC"), ValueFormats.For(SourceType.BusinessCentral));
        Assert.Equal(new ValueFormats(DateFormat.ODataV2Date, NumberFormat.Decimal, "UTC"), ValueFormats.For(SourceType.SapSalesOrders));
    }

    [Fact]
    public void Profile_WithUnknownTimeZone_IsRefusedAtStart()
    {
        var options = new ImportOptions();
        options.Profiles["bad"] = new ImportProfile { Store = "s", TimeZone = "Mars/Olympus_Mons", Columns = { ["sku"] = "sku" } };
        options.Profiles["good"] = new ImportProfile { Store = "s", TimeZone = "Europe/London", Columns = { ["sku"] = "sku" } };

        var result = new ImportOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Equal(["Profile bad: unknown time zone 'Mars/Olympus_Mons'."], result.Failures);
    }

    [Fact]
    public void DateValue_ReadsTimesWithoutZoneInTheImportsZone()
    {
        var sql = new ValueFormats(DateFormat.DateTime, NumberFormat.Decimal, "Europe/London").DateValue("v", "$2");

        Assert.Contains("AT TIME ZONE $2", sql, StringComparison.Ordinal);
        Assert.Matches(new Regex(@"\(Z\|\[\+-\]\[0-9\]\{2\}:\[0-9\]\{2\}\)\$"), sql);
    }

    [Theory]
    [InlineData("")]
    [InlineData("f1/uk")]
    [InlineData("store with spaces")]
    public void Profile_WithAStoreThatCannotBeAKey_IsRefusedAtStart(string store)
    {
        var options = new ImportOptions();
        options.Profiles["p"] = new ImportProfile { Store = store, Columns = { ["sku"] = "sku" } };

        var result = new ImportOptionsValidator().Validate(null, options);

        Assert.Equal([$"Profile p: Store must be letters, digits, '.', '_' or '-' ('{store}')."], result.Failures);
    }
}
