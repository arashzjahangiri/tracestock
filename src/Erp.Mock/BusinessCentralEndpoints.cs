using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace TraceStock.Erp.Mock;

// Business Central API v2.0 as its documents describe it (ADR 0015): an Entra-style token
// endpoint for client credentials, and salesInvoices in OData v4 JSON with server-driven paging.
public static partial class BusinessCentralEndpoints
{
    public const string Scope = "https://api.businesscentral.dynamics.com/.default";

    public static IEndpointRouteBuilder MapBusinessCentral(this IEndpointRouteBuilder app)
    {
        app.MapPost("/{tenant}/oauth2/v2.0/token", IssueToken).DisableAntiforgery();
        app.MapGet("/v2.0/{tenant}/{environment}/api/v2.0/companies({companyId})/salesInvoices", ListInvoices);
        return app;
    }

    private static async Task<IResult> IssueToken(string tenant, HttpRequest request, IOptions<ErpOptions> options, TokenStore tokens)
    {
        var bc = options.Value.BusinessCentral;
        if (!request.HasFormContentType)
        {
            return TokenError(400, "invalid_request", "The request body must be application/x-www-form-urlencoded.");
        }

        var form = await request.ReadFormAsync();
        if (tenant != bc.Tenant)
        {
            return TokenError(400, "invalid_tenant", $"Tenant '{tenant}' not found.");
        }

        if (form["grant_type"] != "client_credentials")
        {
            return TokenError(400, "unsupported_grant_type", "Only client_credentials is supported.");
        }

        if (form["client_id"] != bc.ClientId || !FixedTimeEquals(form["client_secret"].ToString(), bc.ClientSecret))
        {
            return TokenError(401, "invalid_client", "Invalid client secret provided.");
        }

        if (form["scope"] != Scope)
        {
            return TokenError(400, "invalid_scope", $"The scope must be {Scope}.");
        }

        var (token, lifetime) = tokens.Issue();
        return Results.Json(new JsonObject
        {
            ["token_type"] = "Bearer",
            ["expires_in"] = (int)lifetime.TotalSeconds,
            ["ext_expires_in"] = (int)lifetime.TotalSeconds,
            ["access_token"] = token,
        });
    }

    private static IResult ListInvoices(
        string tenant, string environment, string companyId, HttpRequest request, IOptions<ErpOptions> options, TokenStore tokens)
    {
        var bc = options.Value.BusinessCentral;
        var authorization = request.Headers.Authorization.ToString();
        if (!authorization.StartsWith("Bearer ", StringComparison.Ordinal) || !tokens.IsValid(authorization["Bearer ".Length..]))
        {
            return ApiError(401, "Authentication_InvalidCredentials", "The server has rejected the client credentials.");
        }

        if (tenant != bc.Tenant || environment != bc.Environment || !Guid.TryParse(companyId, out var company) || company != bc.CompanyId)
        {
            return ApiError(404, "BadRequest_NotFound", "The company or environment does not exist.");
        }

        var query = request.Query;
        DateTimeOffset? after = null;
        var inclusive = false;
        if (query["$filter"].ToString() is { Length: > 0 } filter)
        {
            var match = ChangeFilter().Match(filter);
            if (!match.Success || !DateTimeOffset.TryParse(match.Groups[2].Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
            {
                return ApiError(400, "BadRequest", "This mock filters only on lastModifiedDateTime gt|ge <datetime>.");
            }

            after = at;
            inclusive = match.Groups[1].Value == "ge";
        }

        var expandLines = query["$expand"].ToString().Split(',').Contains("salesInvoiceLines");
        var pageSize = bc.MaxPageSize;
        var preferred = MaxPageSize().Match(request.Headers["Prefer"].ToString());
        if (preferred.Success)
        {
            pageSize = Math.Clamp(int.Parse(preferred.Groups[1].Value, CultureInfo.InvariantCulture), 1, bc.MaxPageSize);
            request.HttpContext.Response.Headers["Preference-Applied"] = $"odata.maxpagesize={pageSize}";
        }

        var skip = int.TryParse(query["$skiptoken"], CultureInfo.InvariantCulture, out var token) ? token : 0;
        var selected = SampleData.Invoices.Where(i => after is null || (inclusive ? i.At >= after : i.At > after)).ToList();
        var page = selected.Skip(skip).Take(pageSize).ToList();

        var baseUrl = $"{request.Scheme}://{request.Host}{request.PathBase}{request.Path}";
        var body = new JsonObject
        {
            ["@odata.context"] = $"{request.Scheme}://{request.Host}/v2.0/{tenant}/{environment}/api/v2.0/$metadata#companies({company})/salesInvoices",
            ["value"] = new JsonArray([.. page.Select(i => Invoice(i, expandLines))]),
        };
        if (skip + page.Count < selected.Count)
        {
            var next = query.Where(q => q.Key != "$skiptoken").Select(q => $"{q.Key}={Uri.EscapeDataString(q.Value.ToString())}")
                .Append($"$skiptoken={skip + page.Count}");
            body["@odata.nextLink"] = $"{baseUrl}?{string.Join('&', next)}";
        }

        return Results.Json(body, contentType: "application/json; odata.metadata=minimal");
    }

    private static JsonObject Invoice(Invoice invoice, bool expandLines)
    {
        var json = new JsonObject
        {
            ["id"] = invoice.Id,
            ["number"] = invoice.Number,
            ["externalDocumentNumber"] = "",
            ["invoiceDate"] = invoice.At.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["postingDate"] = invoice.At.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["customerId"] = invoice.Customer is null ? Guid.Empty : Mock.Invoice.StableGuid("customer:" + invoice.Customer),
            ["customerNumber"] = invoice.Customer ?? "",
            ["sellToCountry"] = invoice.Country,
            ["currencyCode"] = "GBP",
            ["status"] = invoice.IsCancellation ? "Corrective" : "Paid",
            ["totalAmountExcludingTax"] = invoice.Lines.Sum(l => l.NetAmount),
            ["lastModifiedDateTime"] = invoice.At.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        };
        if (expandLines)
        {
            json["salesInvoiceLines"] = new JsonArray([.. invoice.Lines.Select((line, i) => new JsonObject
            {
                ["id"] = Mock.Invoice.StableGuid($"line:{invoice.Number}:{i}"),
                ["documentId"] = invoice.Id,
                ["sequence"] = (i + 1) * 10_000,
                ["itemId"] = Mock.Invoice.StableGuid("item:" + line.StockCode),
                ["lineType"] = "Item",
                ["lineObjectNumber"] = line.StockCode,
                ["description"] = line.Description ?? "",
                ["unitOfMeasureCode"] = "PCS",
                ["quantity"] = line.Quantity,
                ["unitPrice"] = line.Price,
                ["netAmount"] = line.NetAmount,
            })]);
        }

        return json;
    }

    private static IResult TokenError(int status, string error, string description) =>
        Results.Json(new JsonObject { ["error"] = error, ["error_description"] = description }, statusCode: status);

    private static IResult ApiError(int status, string code, string message) =>
        Results.Json(new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["message"] = message } }, statusCode: status);

    private static bool FixedTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(a), System.Text.Encoding.UTF8.GetBytes(b));

    [GeneratedRegex(@"^\s*lastModifiedDateTime\s+(gt|ge)\s+(\S+)\s*$")]
    private static partial Regex ChangeFilter();

    [GeneratedRegex(@"odata\.maxpagesize\s*=\s*(\d+)")]
    private static partial Regex MaxPageSize();
}

// Opaque access tokens, as many as asked for, each valid for an hour.
public sealed class TokenStore(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(3599);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _tokens = new(StringComparer.Ordinal);

    public (string Token, TimeSpan Lifetime) Issue()
    {
        var now = time.GetUtcNow();
        foreach (var expired in _tokens.Where(t => t.Value <= now))
        {
            _tokens.TryRemove(expired.Key, out _);
        }

        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        _tokens[token] = now + Lifetime;
        return (token, Lifetime);
    }

    public bool IsValid(string token) => _tokens.TryGetValue(token, out var expiry) && expiry > time.GetUtcNow();
}
