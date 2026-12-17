using Npgsql;

namespace TraceStock.Ingestion.Api.Imports;

// The data-quality check of one sales batch (ADR 0016). It runs in the staging transaction:
// first every problem goes to ingest.quality_issue, then the rows without an error go, typed,
// to ingest.sales_line, and the batch gets its counts. Set-based SQL, one pass per step.
internal static class QualityCheck
{
    public const string MissingValue = "missing_value";
    public const string WrongValue = "wrong_value";
    public const string Duplicate = "duplicate";
    public const string UntrimmedValue = "untrimmed_value";
    public const string NegativeQuantity = "negative_quantity";

    public static async Task RunAsync(
        NpgsqlConnection connection, Guid batchId, ValueFormats formats, string store, TimeSpan timeout, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, IssuesSql(formats), batchId, timeout, cancellationToken);
        await ExecuteAsync(connection, DuplicatesSql, batchId, timeout, cancellationToken);
        await ExecuteAsync(connection, LinesSql(formats), batchId, timeout, cancellationToken, formats.TimeZone, store);
        await ExecuteAsync(connection, CountsSql, batchId, timeout, cancellationToken);
    }

    private static string Missing(string column) => $"(r.{column} IS NULL OR btrim(r.{column}) = '')";

    private static string Present(string column) => $"NOT {Missing(column)}";

    // Every rule but duplicates, one row per problem. Each line of the VALUES list is a rule on a
    // field; hit says whether this row breaks it.
    private static string IssuesSql(ValueFormats f) => $"""
        INSERT INTO ingest.quality_issue (batch_id, source_sheet, source_row, rule, severity, field, value)
        SELECT r.batch_id, r.source_sheet, r.source_row, i.rule, i.severity, i.field, i.value
        FROM ingest.sales_row r
        CROSS JOIN LATERAL (VALUES
            ('{MissingValue}', 'error', 'order_id', r.order_id, {Missing("order_id")}),
            ('{MissingValue}', 'error', 'sku', r.sku, {Missing("sku")}),
            ('{MissingValue}', 'error', 'quantity', r.quantity, {Missing("quantity")}),
            ('{MissingValue}', 'error', 'ordered_at', r.ordered_at, {Missing("ordered_at")}),
            ('{MissingValue}', 'error', 'unit_price', r.unit_price, {Missing("unit_price")} AND {Missing("net_amount")}),
            ('{WrongValue}', 'error', 'quantity', r.quantity, {Present("quantity")} AND NOT {f.NumberValid("btrim(r.quantity)")}),
            ('{WrongValue}', 'error', 'ordered_at', r.ordered_at, {Present("ordered_at")} AND NOT {f.DateValid("btrim(r.ordered_at)")}),
            ('{WrongValue}', 'error', 'unit_price', r.unit_price, {Present("unit_price")} AND NOT {f.NumberValid("btrim(r.unit_price)")}),
            ('{WrongValue}', 'error', 'net_amount', r.net_amount, {Present("net_amount")} AND NOT {f.NumberValid("btrim(r.net_amount)")}),
            ('{MissingValue}', 'warning', 'customer_id', r.customer_id, {Missing("customer_id")}),
            ('{MissingValue}', 'warning', 'description', r.description, {Missing("description")}),
            ('{UntrimmedValue}', 'warning', 'sku', r.sku, {Present("sku")} AND r.sku <> btrim(r.sku)),
            ('{UntrimmedValue}', 'warning', 'order_id', r.order_id, {Present("order_id")} AND r.order_id <> btrim(r.order_id)),
            ('{NegativeQuantity}', 'warning', 'quantity', r.quantity,
                {Present("quantity")} AND {f.NumberValid("btrim(r.quantity)")} AND btrim(r.quantity) LIKE '-%'
                AND btrim(r.quantity) !~ '^-0+(\.0+)?$'
                AND coalesce(left(btrim(r.order_id), 1), '') NOT IN ('C', 'A'))
        ) AS i (rule, severity, field, value, hit)
        WHERE r.batch_id = $1 AND i.hit
        """;

    // Rows whose mapped values all equal an earlier row of the batch: lower sheet name, then lower
    // row number. PARTITION BY treats NULLs as equal, as an empty cell equals an empty cell.
    private const string DuplicatesSql = $"""
        INSERT INTO ingest.quality_issue (batch_id, source_sheet, source_row, rule, severity, field, repeats_sheet, repeats_row)
        SELECT d.batch_id, d.source_sheet, d.source_row, '{Duplicate}', 'error', 'row', d.first_sheet, d.first_row
        FROM (
            SELECT r.batch_id, r.source_sheet, r.source_row,
                   first_value(r.source_sheet) OVER w AS first_sheet,
                   first_value(r.source_row) OVER w AS first_row,
                   row_number() OVER w AS copy
            FROM ingest.sales_row r
            WHERE r.batch_id = $1
            WINDOW w AS (
                PARTITION BY r.order_id, r.sku, r.description, r.quantity, r.ordered_at, r.unit_price,
                             r.net_amount, r.customer_id, r.country
                ORDER BY r.source_sheet, r.source_row)
        ) d
        WHERE d.copy > 1
        """;

    // Rows without an error issue, parsed. $2 is the time zone of times written without one, and
    // of the local day the line falls on (ADR 0017); $3 is the store.
    private static string LinesSql(ValueFormats f) => $"""
        INSERT INTO ingest.sales_line (batch_id, source_sheet, source_row, order_id, sku, description, quantity,
                                       ordered_at, unit_price, net_amount, customer_id, country, kind, store, day)
        SELECT t.*, $3, (t.ordered_at AT TIME ZONE $2)::date
        FROM (
        SELECT r.batch_id, r.source_sheet, r.source_row,
               btrim(r.order_id) AS order_id, btrim(r.sku) AS sku, nullif(btrim(r.description), '') AS description,
               {f.NumberValue("btrim(r.quantity)")} AS quantity,
               {f.DateValue("btrim(r.ordered_at)", "$2")} AS ordered_at,
               CASE WHEN {Missing("unit_price")} THEN NULL ELSE {f.NumberValue("btrim(r.unit_price)")} END AS unit_price,
               CASE WHEN {Missing("net_amount")} THEN NULL ELSE {f.NumberValue("btrim(r.net_amount)")} END AS net_amount,
               nullif(btrim(r.customer_id), '') AS customer_id, nullif(btrim(r.country), '') AS country,
               CASE left(btrim(r.order_id), 1) WHEN 'C' THEN 'cancellation' WHEN 'A' THEN 'adjustment' ELSE 'sale' END AS kind
        FROM ingest.sales_row r
        WHERE r.batch_id = $1
          AND NOT EXISTS (
              SELECT 1 FROM ingest.quality_issue q
              WHERE q.batch_id = $1 AND q.source_sheet = r.source_sheet AND q.source_row = r.source_row
                AND q.severity = 'error')
        ) t
        """;

    private const string CountsSql = """
        UPDATE ingest.import_batch SET
            accepted_rows = (SELECT count(*) FROM ingest.sales_line WHERE batch_id = $1),
            error_rows = (SELECT count(*) FROM (SELECT DISTINCT source_sheet, source_row FROM ingest.quality_issue
                                                WHERE batch_id = $1 AND severity = 'error') e),
            warning_rows = (SELECT count(*) FROM (SELECT DISTINCT source_sheet, source_row FROM ingest.quality_issue
                                                  WHERE batch_id = $1 AND severity = 'warning') w)
        WHERE id = $1
        """;

    private static async Task ExecuteAsync(
        NpgsqlConnection connection, string sql, Guid batchId, TimeSpan timeout, CancellationToken cancellationToken, params string[] texts)
    {
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = (int)timeout.TotalSeconds };
        command.Parameters.Add(new NpgsqlParameter { Value = batchId });
        foreach (var text in texts)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = text, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
