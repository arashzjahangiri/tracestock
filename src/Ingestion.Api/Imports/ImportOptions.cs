using TraceStock.Ingestion.Api.Sources;

namespace TraceStock.Ingestion.Api.Imports;

// Configuration section "Imports": where uploads wait, how large they may be, and the named
// mapping profiles a caller picks from (ADR 0014, decision 2).
internal sealed class ImportOptions
{
    public const string SectionName = "Imports";

    // Uploads wait here until the worker has staged them; the chart mounts an emptyDir.
    public string Directory { get; set; } = Path.Combine(Path.GetTempPath(), "imports");

    public long MaxUploadBytes { get; set; } = 256L * 1024 * 1024;

    // How long the database may take to finish one COPY, after the last row is sent. Npgsql's
    // default, the 30 s command timeout, was too short for the F1 workbook's million rows on the
    // MacBook Pro 2011's disk.
    public TimeSpan CopyTimeout { get; set; } = TimeSpan.FromMinutes(15);

    public Dictionary<string, ImportProfile> Profiles { get; set; } = new(StringComparer.Ordinal);

    // ERPs to pull from (ADR 0015); each pull stages sales lines.
    public Dictionary<string, SourceOptions> Sources { get; set; } = new(StringComparer.Ordinal);
}

internal enum FileFormat
{
    Csv,
    Excel,
}

internal sealed class ImportProfile
{
    public FileFormat Format { get; set; }

    // Which staging table the rows go to; see ImportKind.
    public string Kind { get; set; } = ImportKind.Sales.Name;

    // The store the file's sales belong to; events are keyed <store>/<sku> (ADR 0017).
    public string Store { get; set; } = "";

    // CSV only. Null detects one of , ; tab | from the header row.
    public char? Delimiter { get; set; }

    // CSV only, as Encoding.GetEncoding understands it.
    public string Encoding { get; set; } = "utf-8";

    // Excel only. Empty reads every sheet.
    public List<string> Sheets { get; set; } = [];

    // The row that holds the headers, counted from 1. Rows above it are ignored.
    public int HeaderRow { get; set; } = 1;

    // How the data-quality check reads the staged text (ADR 0016, decision 6).
    public DateFormat DateFormat { get; set; } = DateFormat.DateTime;

    public NumberFormat NumberFormat { get; set; } = NumberFormat.Decimal;

    // The zone of times written without one, as an IANA name such as Europe/London.
    public string TimeZone { get; set; } = "UTC";

    // Field of the kind → header in the file, matched without regard to case.
    public Dictionary<string, string> Columns { get; set; } = new(StringComparer.Ordinal);
}
