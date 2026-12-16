using System.Globalization;
using System.Text;
using ExcelDataReader;
using Sylvan.Data.Csv;

namespace TraceStock.Ingestion.Api.Imports;

// One data row of a file: where it came from, and the text of each field of the kind, in the
// kind's order. A value is null when the cell is empty or the field is not mapped.
internal sealed record StagedRow(string Sheet, int Row, string?[] Values);

// The file does not match its profile. The message is shown to the caller as it is.
internal sealed class ImportFileException(string message) : Exception(message);

// Streams the rows of a CSV or Excel file as text (ADR 0014, decision 4). Nothing is typed:
// a number or a date in Excel becomes its invariant text, so task 6 sees what the file held.
internal static class FileRowReader
{
    // ExcelDataReader's net8.0 build needs the Windows code pages even for .xlsx, and CSV
    // profiles may name one, such as windows-1252. Registered here so the reader never depends
    // on whoever ran first.
    static FileRowReader() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static IEnumerable<StagedRow> Read(string path, ImportProfile profile, ImportKind kind) =>
        profile.Format switch
        {
            FileFormat.Csv => ReadCsv(path, profile, kind),
            FileFormat.Excel => ReadExcel(path, profile, kind),
            _ => throw new ImportFileException($"Unknown format {profile.Format}."),
        };

    private static IEnumerable<StagedRow> ReadCsv(string path, ImportProfile profile, ImportKind kind)
    {
        using var text = new StreamReader(path, Encoding.GetEncoding(profile.Encoding), detectEncodingFromByteOrderMarks: true);
        for (var skipped = 1; skipped < profile.HeaderRow; skipped++)
        {
            if (text.ReadLine() is null)
            {
                throw new ImportFileException($"The file has fewer than {profile.HeaderRow} rows.");
            }
        }

        using var csv = CsvDataReader.Create(text, new CsvDataReaderOptions
        {
            HasHeaders = true,
            Delimiter = profile.Delimiter,
        });

        var headers = Enumerable.Range(0, csv.FieldCount).Select(csv.GetName).ToList();
        var ordinals = MapColumns(headers, profile, kind, sheet: null);
        var row = profile.HeaderRow;
        while (csv.Read())
        {
            row++;
            // A row may have more or fewer cells than the header; it is kept as it is.
            var cells = new string?[csv.RowFieldCount];
            for (var i = 0; i < cells.Length; i++)
            {
                cells[i] = Normalize(csv.GetString(i));
            }

            if (Array.TrueForAll(cells, c => c is null))
            {
                continue;
            }

            yield return new StagedRow("", row, Project(cells, ordinals));
        }
    }

    private static IEnumerable<StagedRow> ReadExcel(string path, ImportProfile profile, ImportKind kind)
    {
        using var stream = File.OpenRead(path);
        IExcelDataReader excel;
        try
        {
            excel = ExcelReaderFactory.CreateReader(stream);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            throw new ImportFileException($"The file is not an Excel workbook: {e.Message}");
        }

        using (excel)
        {
            var wanted = profile.Sheets.Count > 0 ? new HashSet<string>(profile.Sheets, StringComparer.Ordinal) : null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            do
            {
                var sheet = excel.Name ?? "";
                if (wanted is not null && !wanted.Contains(sheet))
                {
                    continue;
                }

                seen.Add(sheet);
                var row = 0;
                List<string> headers = [];
                while (row < profile.HeaderRow && excel.Read())
                {
                    row++;
                    headers = [.. Enumerable.Range(0, excel.FieldCount).Select(i => Cell(excel.GetValue(i)) ?? "")];
                }

                if (row < profile.HeaderRow)
                {
                    throw new ImportFileException($"Sheet '{sheet}' has fewer than {profile.HeaderRow} rows.");
                }

                var ordinals = MapColumns(headers, profile, kind, sheet);
                while (excel.Read())
                {
                    row++;
                    var cells = new string?[excel.FieldCount];
                    for (var i = 0; i < cells.Length; i++)
                    {
                        cells[i] = Cell(excel.GetValue(i));
                    }

                    if (Array.TrueForAll(cells, c => c is null))
                    {
                        continue;
                    }

                    yield return new StagedRow(sheet, row, Project(cells, ordinals));
                }
            }
            while (excel.NextResult());

            if (wanted is not null && wanted.Except(seen).ToList() is { Count: > 0 } missing)
            {
                throw new ImportFileException($"The workbook has no sheet {string.Join(", ", missing.Select(s => $"'{s}'"))}.");
            }
        }
    }

    // For each field of the kind, the column that holds it, or -1 when the profile maps none.
    private static int[] MapColumns(List<string> headers, ImportProfile profile, ImportKind kind, string? sheet)
    {
        var ordinals = new int[kind.Fields.Count];
        for (var f = 0; f < ordinals.Length; f++)
        {
            ordinals[f] = -1;
            if (!profile.Columns.TryGetValue(kind.Fields[f], out var header))
            {
                continue;
            }

            ordinals[f] = headers.FindIndex(h => string.Equals(h.Trim(), header.Trim(), StringComparison.OrdinalIgnoreCase));
            if (ordinals[f] < 0)
            {
                var where = sheet is null ? "the file" : $"sheet '{sheet}'";
                throw new ImportFileException(
                    $"Column '{header}' (field {kind.Fields[f]}) is not in the header row of {where}. "
                    + $"Found: {string.Join(", ", headers.Where(h => h.Length > 0).Select(h => $"'{h}'"))}.");
            }
        }

        return ordinals;
    }

    private static string?[] Project(string?[] cells, int[] ordinals) =>
        Array.ConvertAll(ordinals, o => o >= 0 && o < cells.Length ? cells[o] : null);

    private static string? Normalize(string text) => text.Length == 0 ? null : text;

    private static string? Cell(object? value) => value switch
    {
        null or DBNull => null,
        string s => Normalize(s),
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        DateTime t => t.ToString(t.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        TimeSpan s => s.ToString("c", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };
}
