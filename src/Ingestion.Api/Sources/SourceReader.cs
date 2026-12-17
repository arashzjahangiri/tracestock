using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TraceStock.Ingestion.Api.Imports;

namespace TraceStock.Ingestion.Api.Sources;

// What a pull saw, filled while its rows are read: the URL it started from, every page body's
// SHA-256 and size, and the latest change time, which becomes the source's watermark.
internal sealed class PullRecord : IDisposable
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    public string FirstUrl { get; set; } = "";

    public long Bytes { get; private set; }

    public DateTimeOffset? LatestChange { get; private set; }

    public void AddPage(byte[] body)
    {
        _hash.AppendData(body);
        Bytes += body.Length;
    }

    public void SawChange(DateTimeOffset at)
    {
        if (LatestChange is null || at > LatestChange)
        {
            LatestChange = at;
        }
    }

    public string Sha256() => Convert.ToHexStringLower(_hash.GetCurrentHash());

    public void Dispose() => _hash.Dispose();
}

// The source answered something the connector cannot use. The message is shown to the caller.
internal sealed class SourceException(string message) : Exception(message);

// Reads sales lines from an ERP, page by page, as the ERP sent each value (ADR 0015, decision 4).
internal abstract partial class SourceReader(HttpClient http, SourceOptions source)
{
    protected HttpClient Http { get; } = http;

    protected SourceOptions Source { get; } = source;

    public static SourceReader Create(HttpClient http, SourceOptions source) => source.Type switch
    {
        SourceType.BusinessCentral => new BusinessCentralReader(http, source),
        SourceType.SapSalesOrders => new SapSalesOrderReader(http, source),
        _ => throw new SourceException($"Unknown source type {source.Type}."),
    };

    public abstract IAsyncEnumerable<StagedRow> ReadAsync(DateTimeOffset? changedAfter, PullRecord record, CancellationToken cancellationToken);

    // Fetches one page; a failure carries the status and the start of the body.
    protected async Task<JsonDocument> GetPageAsync(HttpRequestMessage request, PullRecord record, CancellationToken cancellationToken)
    {
        using var response = await Http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new SourceException($"{request.Method} {request.RequestUri} answered {(int)response.StatusCode}: {Start(body)}");
        }

        record.AddPage(body);
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException e)
        {
            throw new SourceException($"{request.RequestUri} did not answer JSON: {e.Message}");
        }
    }

    protected static string Start(byte[] body) => Encoding.UTF8.GetString(body, 0, Math.Min(body.Length, 300));

    // The value as the ERP sent it: a string's text, a number's digits; empty or null is NULL,
    // as an empty cell is in a file (ADR 0014).
    protected static string? Text(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value))
        {
            return null;
        }

        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => value.GetRawText(),
        };
        return string.IsNullOrEmpty(text) ? null : text;
    }

    // A time in a filter: UTC, to the 100 ns PostgreSQL and both ERPs keep, whatever the culture.
    protected static string Iso(DateTimeOffset at) =>
        at.UtcDateTime.ToString("yyyy-MM-dd'T'HH':'mm':'ss'.'fffffff'Z'", CultureInfo.InvariantCulture);

    protected static string?[] Row(ImportKind kind, IReadOnlyDictionary<string, string?> values) =>
        [.. kind.Fields.Select(f => values.TryGetValue(f, out var v) ? v : null)];

    [GeneratedRegex(@"^/Date\((-?\d+)([+-]\d{4})?\)/$")]
    protected static partial Regex SapDate();
}

// Business Central API v2.0: salesInvoices with their lines, OData v4 (ADR 0015).
internal sealed class BusinessCentralReader(HttpClient http, SourceOptions source) : SourceReader(http, source)
{
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public override async IAsyncEnumerable<StagedRow> ReadAsync(
        DateTimeOffset? changedAfter, PullRecord record, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var query = "$expand=salesInvoiceLines";
        if (changedAfter is { } after)
        {
            query += "&$filter=" + Uri.EscapeDataString($"lastModifiedDateTime gt {Iso(after)}");
        }

        string? url = $"{Source.BaseUrl!.AbsoluteUri.TrimEnd('/')}/v2.0/{Source.Tenant}/{Source.Environment}/api/v2.0/companies({Source.CompanyId})/salesInvoices?{query}";
        record.FirstUrl = url;
        var row = 0;
        while (url is not null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(cancellationToken));
            request.Headers.Add("Prefer", $"odata.maxpagesize={Source.PageSize}");
            using var page = await GetPageAsync(request, record, cancellationToken);
            if (!page.RootElement.TryGetProperty("value", out var invoices) || invoices.ValueKind != JsonValueKind.Array)
            {
                throw new SourceException($"{url} answered without a value array.");
            }

            foreach (var invoice in invoices.EnumerateArray())
            {
                if (Text(invoice, "lastModifiedDateTime") is { } changed
                    && DateTimeOffset.TryParse(changed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
                {
                    record.SawChange(at);
                }

                if (!invoice.TryGetProperty("salesInvoiceLines", out var lines))
                {
                    continue;
                }

                foreach (var line in lines.EnumerateArray())
                {
                    yield return new StagedRow("salesInvoices", ++row, Row(ImportKind.Sales, new Dictionary<string, string?>
                    {
                        ["order_id"] = Text(invoice, "number"),
                        ["sku"] = Text(line, "lineObjectNumber"),
                        ["description"] = Text(line, "description"),
                        ["quantity"] = Text(line, "quantity"),
                        ["ordered_at"] = Text(invoice, "invoiceDate"),
                        ["unit_price"] = Text(line, "unitPrice"),
                        ["net_amount"] = Text(line, "netAmount"),
                        ["customer_id"] = Text(invoice, "customerNumber"),
                        ["country"] = Text(invoice, "sellToCountry"),
                    }));
                }
            }

            // Followed as given, without changing it (server-driven paging).
            url = page.RootElement.TryGetProperty("@odata.nextLink", out var next) ? next.GetString() : null;
        }
    }

    // Client credentials, as Microsoft Entra ID issues them; reused until a minute before expiry.
    private async Task<string> TokenAsync(CancellationToken cancellationToken)
    {
        if (_token is not null && DateTimeOffset.UtcNow < _tokenExpires)
        {
            return _token;
        }

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = Source.ClientId,
            ["client_secret"] = Source.ClientSecret,
            ["scope"] = Source.Scope,
        });
        using var response = await Http.PostAsync(Source.TokenUrl, form, cancellationToken);
        var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new SourceException($"The token endpoint answered {(int)response.StatusCode}: {Start(body)}");
        }

        using var json = JsonDocument.Parse(body);
        _token = json.RootElement.GetProperty("access_token").GetString();
        _tokenExpires = DateTimeOffset.UtcNow.AddSeconds(json.RootElement.GetProperty("expires_in").GetInt32() - 60);
        return _token!;
    }
}

// SAP S/4HANA API_SALES_ORDER_SRV: A_SalesOrder with to_Item, OData v2 (ADR 0015).
internal sealed class SapSalesOrderReader(HttpClient http, SourceOptions source) : SourceReader(http, source)
{
    public override async IAsyncEnumerable<StagedRow> ReadAsync(
        DateTimeOffset? changedAfter, PullRecord record, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var query = "$expand=to_Item&$format=json";
        if (changedAfter is { } after)
        {
            query += "&$filter=" + Uri.EscapeDataString($"LastChangeDateTime gt datetimeoffset'{Iso(after)}'");
        }

        string? url = $"{Source.BaseUrl!.AbsoluteUri.TrimEnd('/')}/sap/opu/odata/sap/API_SALES_ORDER_SRV/A_SalesOrder?{query}";
        record.FirstUrl = url;
        var login = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Source.User}:{Source.Password}"));
        var row = 0;
        while (url is not null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", login);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var page = await GetPageAsync(request, record, cancellationToken);
            if (!page.RootElement.TryGetProperty("d", out var d) || !d.TryGetProperty("results", out var orders))
            {
                throw new SourceException($"{url} answered without d.results.");
            }

            foreach (var order in orders.EnumerateArray())
            {
                if (Text(order, "LastChangeDateTime") is { } changed && SapDate().Match(changed) is { Success: true } match)
                {
                    record.SawChange(DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)));
                }

                if (!order.TryGetProperty("to_Item", out var items) || !items.TryGetProperty("results", out var lines))
                {
                    continue;
                }

                foreach (var line in lines.EnumerateArray())
                {
                    yield return new StagedRow("A_SalesOrder", ++row, Row(ImportKind.Sales, new Dictionary<string, string?>
                    {
                        ["order_id"] = Text(order, "SalesOrder"),
                        ["sku"] = Text(line, "Material"),
                        ["description"] = Text(line, "SalesOrderItemText"),
                        ["quantity"] = Text(line, "RequestedQuantity"),
                        ["ordered_at"] = Text(order, "SalesOrderDate"),
                        ["net_amount"] = Text(line, "NetAmount"),
                        ["customer_id"] = Text(order, "SoldToParty"),
                    }));
                }
            }

            url = d.TryGetProperty("__next", out var next) ? next.GetString() : null;
        }
    }
}
