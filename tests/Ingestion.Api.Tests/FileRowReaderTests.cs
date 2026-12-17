using TraceStock.Ingestion.Api.Imports;
using Xunit;

namespace TraceStock.Ingestion.Api.Tests;

public sealed class FileRowReaderTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("ingest-tests-").FullName;

    // The Online Retail II columns, as the profile online-retail-ii maps them.
    private static readonly object?[] RetailHeaders =
        ["Invoice", "StockCode", "Description", "Quantity", "InvoiceDate", "Price", "Customer ID", "Country"];

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void Csv_MapsHeadersWithoutRegardToCaseAndKeepsText()
    {
        var path = Write("sales.csv", """
            ORDER_ID,Sku,extra,quantity,unit_price
            536365,85123A,x,6,2.55
            C536379,D,,-1,
            """);

        var rows = FileRowReader.Read(path, Csv(), ImportKind.Sales).ToList();

        Assert.Equal(2, rows.Count);
        Assert.Equal(new StagedRow("", 2, ["536365", "85123A", null, "6", null, "2.55", null, null, null]), rows[0], RowComparer.Instance);
        // Empty cells and fields the profile does not map are null; nothing is parsed.
        Assert.Equal(new StagedRow("", 3, ["C536379", "D", null, "-1", null, null, null, null, null]), rows[1], RowComparer.Instance);
    }

    [Fact]
    public void Csv_DetectsTheDelimiterSkipsRowsAboveTheHeaderAndBlankRows()
    {
        var path = Write("sales.csv", """
            Export of 2026-12-16
            (internal)
            order_id;sku;quantity
            1;"A;B";3

            2;"multi
            line";4
            """);
        var profile = Csv();
        profile.Delimiter = null;
        profile.HeaderRow = 3;
        profile.Columns.Remove("unit_price");

        var rows = FileRowReader.Read(path, profile, ImportKind.Sales).ToList();

        Assert.Equal(["1", "2"], rows.Select(r => r.Values[0]));
        Assert.Equal("A;B", rows[0].Values[1]);
        Assert.Equal("multi\nline", rows[1].Values[1]?.ReplaceLineEndings("\n"));
        Assert.Equal(4, rows[0].Row);
    }

    [Fact]
    public void Csv_MissingColumn_NamesTheColumnAndWhatWasFound()
    {
        var path = Write("sales.csv", "order_id,qty\n1,2\n");
        var profile = Csv();
        profile.Columns.Remove("sku");
        profile.Columns.Remove("unit_price");

        var error = Assert.Throws<ImportFileException>(() => FileRowReader.Read(path, profile, ImportKind.Sales).ToList());

        Assert.Contains("'quantity' (field quantity)", error.Message, StringComparison.Ordinal);
        Assert.Contains("Found: 'order_id', 'qty'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Excel_ReadsTheProfileSheetsAsInvariantText()
    {
        var path = Write("retail.xlsx", TestWorkbook.Create(
            ("Year 2009-2010",
            [
                RetailHeaders,
                ["489434", "85048", "15CM CHRISTMAS GLASS BALL 20 LIGHTS", 12, new DateTime(2009, 12, 1, 7, 45, 0), 6.95, 13085, "United Kingdom"],
                null,
                ["C489449", "22087", "PAPER BUNTING WHITE LACE", -12, new DateTime(2009, 12, 1, 10, 33, 0), 2.95, null, "Australia"],
            ]),
            ("Notes", [["not data"]]),
            ("Year 2010-2011", [RetailHeaders, ["536365", "85123A", null, 6, new DateTime(2010, 12, 1), 2.55, 17850, "United Kingdom"]])));

        var rows = FileRowReader.Read(path, RetailProfile(), ImportKind.Sales).ToList();

        Assert.Equal(3, rows.Count);
        Assert.Equal(
            new StagedRow("Year 2009-2010", 2, ["489434", "85048", "15CM CHRISTMAS GLASS BALL 20 LIGHTS", "12", "2009-12-01 07:45:00", "6.95", "13085", "United Kingdom", null]),
            rows[0], RowComparer.Instance);
        // Row 3 is missing in the sheet, so the next row keeps its number as Excel shows it.
        Assert.Equal(new StagedRow("Year 2009-2010", 4, ["C489449", "22087", "PAPER BUNTING WHITE LACE", "-12", "2009-12-01 10:33:00", "2.95", null, "Australia", null]), rows[1], RowComparer.Instance);
        Assert.Equal(new StagedRow("Year 2010-2011", 2, ["536365", "85123A", null, "6", "2010-12-01", "2.55", "17850", "United Kingdom", null]), rows[2], RowComparer.Instance);
    }

    [Fact]
    public void Excel_MissingSheet_IsAnError()
    {
        var path = Write("retail.xlsx", TestWorkbook.Create(("Year 2009-2010", [RetailHeaders])));

        var error = Assert.Throws<ImportFileException>(() => FileRowReader.Read(path, RetailProfile(), ImportKind.Sales).ToList());

        Assert.Equal("The workbook has no sheet 'Year 2010-2011'.", error.Message);
    }

    [Fact]
    public void Excel_NotAWorkbook_IsAnError()
    {
        var path = Write("retail.xlsx", "order_id,sku\n1,2\n");

        Assert.Throws<ImportFileException>(() => FileRowReader.Read(path, RetailProfile(), ImportKind.Sales).ToList());
    }

    internal static ImportProfile Csv() => new()
    {
        Format = FileFormat.Csv,
        Store = "test",
        Delimiter = ',',
        Columns = new()
        {
            ["order_id"] = "order_id", ["sku"] = "sku", ["quantity"] = "quantity", ["unit_price"] = "unit_price",
        },
    };

    internal static ImportProfile RetailProfile() => new()
    {
        Format = FileFormat.Excel,
        Store = "f1-uk",
        Sheets = ["Year 2009-2010", "Year 2010-2011"],
        Columns = new()
        {
            ["order_id"] = "Invoice", ["sku"] = "StockCode", ["description"] = "Description", ["quantity"] = "Quantity",
            ["ordered_at"] = "InvoiceDate", ["unit_price"] = "Price", ["customer_id"] = "Customer ID", ["country"] = "Country",
        },
    };

    private string Write(string name, string content) => Write(name, System.Text.Encoding.UTF8.GetBytes(content));

    private string Write(string name, byte[] content)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    private sealed class RowComparer : IEqualityComparer<StagedRow>
    {
        public static RowComparer Instance { get; } = new();

        public bool Equals(StagedRow? x, StagedRow? y) =>
            x is not null && y is not null && x.Sheet == y.Sheet && x.Row == y.Row && x.Values.SequenceEqual(y.Values);

        public int GetHashCode(StagedRow obj) => HashCode.Combine(obj.Sheet, obj.Row);
    }
}
