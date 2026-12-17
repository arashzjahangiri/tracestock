using TraceStock.Ingestion.Api.Sources;

namespace TraceStock.Ingestion.Api.Imports;

// How dates in the staged text are written (ADR 0016, decision 6).
internal enum DateFormat
{
    // yyyy-MM-dd, optionally with HH:mm[:ss[.fffffff]], a space or T between, and an optional
    // Z or ±hh:mm. Without a zone the time is read in the import's time zone.
    DateTime,

    // OData v2 (SAP): /Date(<ms since 1970, UTC>)/, optionally with an offset such as +0000.
    ODataV2Date,
}

// How numbers in the staged text are written.
internal enum NumberFormat
{
    // An optional minus, digits, and optionally a dot and digits. No exponent, no NaN.
    Decimal,
}

// The formats of one import. The patterns are PostgreSQL regular expressions; they check a
// value's shape before PostgreSQL's own, lenient, input functions see it.
internal sealed record ValueFormats(DateFormat Date, NumberFormat Number, string TimeZone)
{
    public static ValueFormats For(ImportProfile profile) => new(profile.DateFormat, profile.NumberFormat, profile.TimeZone);

    // Fixed per source type: each is one published API (ADR 0015).
    public static ValueFormats For(SourceType type) => type switch
    {
        SourceType.BusinessCentral => new(DateFormat.DateTime, NumberFormat.Decimal, "UTC"),
        SourceType.SapSalesOrders => new(DateFormat.ODataV2Date, NumberFormat.Decimal, "UTC"),
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    public const string DecimalPattern = @"^-?[0-9]+(\.[0-9]+)?$";

    public const string DateTimePattern =
        @"^[0-9]{4}-[0-9]{2}-[0-9]{2}([ T][0-9]{2}:[0-9]{2}(:[0-9]{2}(\.[0-9]{1,7})?)?(Z|[+-][0-9]{2}:[0-9]{2})?)?$";

    public const string ODataV2DatePattern = @"^/Date\(-?[0-9]+([+-][0-9]{4})?\)/$";

    // SQL that is true when the trimmed text v (not empty) is a valid number.
    public string NumberValid(string v) => Number switch
    {
        NumberFormat.Decimal => $"({v} ~ '{DecimalPattern}')",
        _ => throw new InvalidOperationException($"Unknown number format {Number}."),
    };

    // SQL that turns a valid number into numeric.
    public string NumberValue(string v) => Number switch
    {
        NumberFormat.Decimal => $"({v})::numeric",
        _ => throw new InvalidOperationException($"Unknown number format {Number}."),
    };

    // SQL that is true when the trimmed text v (not empty) is a valid date. The shape check comes
    // first, so pg_input_is_valid only has to reject dates such as 2010-13-45.
    public string DateValid(string v) => Date switch
    {
        DateFormat.DateTime => $"({v} ~ '{DateTimePattern}' AND pg_input_is_valid({v}, 'timestamptz'))",
        DateFormat.ODataV2Date => $"({v} ~ '{ODataV2DatePattern}')",
        _ => throw new InvalidOperationException($"Unknown date format {Date}."),
    };

    // SQL that turns a valid date into timestamptz; zone is the SQL for the time zone name.
    public string DateValue(string v, string zone) => Date switch
    {
        DateFormat.DateTime =>
            $"(CASE WHEN {v} ~ '(Z|[+-][0-9]{{2}}:[0-9]{{2}})$' THEN ({v})::timestamptz ELSE (({v})::timestamp AT TIME ZONE {zone}) END)",
        DateFormat.ODataV2Date => $"to_timestamp(substring({v} FROM '^/Date\\((-?[0-9]+)')::numeric / 1000)",
        _ => throw new InvalidOperationException($"Unknown date format {Date}."),
    };
}
