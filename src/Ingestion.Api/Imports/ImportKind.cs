namespace TraceStock.Ingestion.Api.Imports;

// A kind of data and its staging table. Every field is a text column of that table, in this
// order. Later kinds (stock, task 5) add their own table in a migration and an entry here.
internal sealed record ImportKind(string Name, string Table, IReadOnlyList<string> Fields)
{
    public static ImportKind Sales { get; } = new("sales", "ingest.sales_row",
    [
        "order_id", "sku", "description", "quantity", "ordered_at", "unit_price", "customer_id", "country", "net_amount",
    ]);

    public static IReadOnlyList<ImportKind> All { get; } = [Sales];

    public static ImportKind? Find(string name) => All.FirstOrDefault(k => k.Name == name);
}
