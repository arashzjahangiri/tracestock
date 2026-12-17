using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Sylvan.Data.Csv;

namespace TraceStock.Erp.Mock;

// One F1 invoice: a Business Central sales invoice and an SAP sales order at once (ADR 0015).
// Its time is both the order time and the last change time.
public sealed record Invoice(string Number, DateTimeOffset At, string? Customer, string Country, IReadOnlyList<InvoiceLine> Lines)
{
    public Guid Id { get; } = StableGuid("invoice:" + Number);

    // An F1 cancellation is a separate invoice whose number starts with C.
    public bool IsCancellation => Number.StartsWith('C');

    public static Guid StableGuid(string name) => new(SHA256.HashData(Encoding.UTF8.GetBytes(name)).AsSpan(0, 16));
}

public sealed record InvoiceLine(string StockCode, string? Description, decimal Quantity, decimal Price)
{
    public decimal NetAmount => Quantity * Price;
}

// The embedded sample of the F1 data, nothing cleaned (Data/README.md).
public static class SampleData
{
    public static IReadOnlyList<Invoice> Invoices { get; } = Load();

    private static List<Invoice> Load()
    {
        using var stream = typeof(SampleData).Assembly.GetManifestResourceStream("online-retail-ii-sample.csv")!;
        using var text = new StreamReader(stream);
        using var csv = CsvDataReader.Create(text, new CsvDataReaderOptions { Delimiter = ',' });

        var invoices = new List<Invoice>();
        var byNumber = new Dictionary<string, (Invoice Invoice, List<InvoiceLine> Lines)>(StringComparer.Ordinal);
        while (csv.Read())
        {
            var number = csv.GetString(0);
            if (!byNumber.TryGetValue(number, out var entry))
            {
                var at = DateTimeOffset.ParseExact(csv.GetString(4), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
                var customer = csv.GetString(6);
                var lines = new List<InvoiceLine>();
                entry = (new Invoice(number, at, customer.Length == 0 ? null : customer, csv.GetString(7), lines), lines);
                byNumber[number] = entry;
                invoices.Add(entry.Invoice);
            }

            var description = csv.GetString(2);
            entry.Lines.Add(new InvoiceLine(
                csv.GetString(1),
                description.Length == 0 ? null : description,
                decimal.Parse(csv.GetString(3), CultureInfo.InvariantCulture),
                decimal.Parse(csv.GetString(5), CultureInfo.InvariantCulture)));
        }

        // As an ERP lists documents by change: oldest first, number breaking ties.
        return [.. invoices.OrderBy(i => i.At).ThenBy(i => i.Number, StringComparer.Ordinal)];
    }
}
