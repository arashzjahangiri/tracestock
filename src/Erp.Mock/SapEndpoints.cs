using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace TraceStock.Erp.Mock;

// SAP S/4HANA API_SALES_ORDER_SRV in OData v2 JSON, as its EDMX and the OData v2 format describe
// it (ADR 0015): basic auth, d.results with __next, decimals as strings, dates as /Date(ms)/.
public static partial class SapEndpoints
{
    private const string ServicePath = "/sap/opu/odata/sap/API_SALES_ORDER_SRV";

    public static IEndpointRouteBuilder MapSap(this IEndpointRouteBuilder app)
    {
        app.MapGet(ServicePath + "/A_SalesOrder", ListOrders);
        return app;
    }

    private static IResult ListOrders(HttpRequest request, IOptions<ErpOptions> options)
    {
        var sap = options.Value.Sap;
        if (!IsAuthorized(request.Headers.Authorization.ToString(), sap))
        {
            request.HttpContext.Response.Headers.WWWAuthenticate = "Basic realm=\"SAP NetWeaver Application Server [S4H/100]\"";
            return Results.Text("Logon failed", "text/plain", statusCode: StatusCodes.Status401Unauthorized);
        }

        var query = request.Query;
        DateTimeOffset? after = null;
        var inclusive = false;
        if (query["$filter"].ToString() is { Length: > 0 } filter)
        {
            var match = ChangeFilter().Match(filter);
            if (!match.Success || !DateTimeOffset.TryParse(match.Groups[2].Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
            {
                return Error(400, "This mock filters only on LastChangeDateTime gt|ge datetimeoffset'<datetime>'.");
            }

            after = at;
            inclusive = match.Groups[1].Value == "ge";
        }

        var expandItems = query["$expand"].ToString().Split(',').Contains("to_Item");
        var skip = int.TryParse(query["$skiptoken"], CultureInfo.InvariantCulture, out var token) ? token : 0;
        var selected = SampleData.Invoices.Where(i => after is null || (inclusive ? i.At >= after : i.At > after)).ToList();
        var page = selected.Skip(skip).Take(sap.PageSize).ToList();

        var service = $"{request.Scheme}://{request.Host}{request.PathBase}{ServicePath}";
        var results = new JsonObject { ["results"] = new JsonArray([.. page.Select(i => Order(i, service, expandItems))]) };
        if (skip + page.Count < selected.Count)
        {
            var next = query.Where(q => q.Key != "$skiptoken").Select(q => $"{q.Key}={Uri.EscapeDataString(q.Value.ToString())}")
                .Append($"$skiptoken={skip + page.Count}");
            results["__next"] = $"{service}/A_SalesOrder?{string.Join('&', next)}";
        }

        return Results.Json(new JsonObject { ["d"] = results });
    }

    private static JsonObject Order(Invoice invoice, string service, bool expandItems)
    {
        var uri = $"{service}/A_SalesOrder('{invoice.Number}')";
        var order = new JsonObject
        {
            ["__metadata"] = new JsonObject { ["id"] = uri, ["uri"] = uri, ["type"] = "API_SALES_ORDER_SRV.A_SalesOrderType" },
            ["SalesOrder"] = invoice.Number,
            ["SalesOrderType"] = invoice.IsCancellation ? "RE" : "OR",
            ["SoldToParty"] = invoice.Customer ?? "",
            ["SalesOrderDate"] = Date(invoice.At.UtcDateTime.Date),
            ["CreationDate"] = Date(invoice.At.UtcDateTime.Date),
            ["LastChangeDateTime"] = $"/Date({invoice.At.ToUnixTimeMilliseconds()}+0000)/",
            ["TotalNetAmount"] = Decimal(invoice.Lines.Sum(l => l.NetAmount)),
            ["TransactionCurrency"] = "GBP",
        };
        order["to_Item"] = expandItems
            ? new JsonObject
            {
                ["results"] = new JsonArray([.. invoice.Lines.Select((line, i) =>
                {
                    var item = ((i + 1) * 10).ToString(CultureInfo.InvariantCulture);
                    var itemUri = $"{service}/A_SalesOrderItem(SalesOrder='{invoice.Number}',SalesOrderItem='{item}')";
                    return new JsonObject
                    {
                        ["__metadata"] = new JsonObject { ["id"] = itemUri, ["uri"] = itemUri, ["type"] = "API_SALES_ORDER_SRV.A_SalesOrderItemType" },
                        ["SalesOrder"] = invoice.Number,
                        ["SalesOrderItem"] = item,
                        ["Material"] = Truncate(line.StockCode, 40),
                        ["SalesOrderItemText"] = Truncate(line.Description ?? "", 40),
                        ["RequestedQuantity"] = Decimal(line.Quantity),
                        ["RequestedQuantityUnit"] = "PC",
                        ["NetAmount"] = Decimal(line.NetAmount),
                        ["TransactionCurrency"] = "GBP",
                    };
                })]),
            }
            : new JsonObject { ["__deferred"] = new JsonObject { ["uri"] = uri + "/to_Item" } };
        return order;
    }

    // Edm.DateTime: milliseconds since 1970 at midnight UTC for a date.
    private static string Date(DateTime date) =>
        $"/Date({new DateTimeOffset(date, TimeSpan.Zero).ToUnixTimeMilliseconds()})/";

    // Edm.Decimal with scale 3, as a JSON string.
    private static string Decimal(decimal value) => value.ToString("F3", CultureInfo.InvariantCulture);

    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];

    private static bool IsAuthorized(string header, SapOptions sap)
    {
        if (!header.StartsWith("Basic ", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            var expected = Encoding.UTF8.GetBytes($"{sap.User}:{sap.Password}");
            return CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(header["Basic ".Length..]), expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static IResult Error(int status, string message) =>
        Results.Json(new JsonObject
        {
            ["error"] = new JsonObject
            {
                ["code"] = "/IWBEP/CM_MGW_RT/022",
                ["message"] = new JsonObject { ["lang"] = "en", ["value"] = message },
            },
        }, statusCode: status);

    [GeneratedRegex(@"^\s*LastChangeDateTime\s+(gt|ge)\s+datetimeoffset'([^']+)'\s*$")]
    private static partial Regex ChangeFilter();
}
