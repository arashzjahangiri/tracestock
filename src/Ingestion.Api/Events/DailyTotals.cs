using Npgsql;

namespace TraceStock.Ingestion.Api.Events;

// Keeps ingest.daily_sales and ingest.daily_stock, the outbox of ADR 0017. Runs inside the
// import's transaction after the quality check, so the days commit with the lines they come from.
// A row's content_hash changes only when its values do; the publisher sends rows whose
// published_hash differs.
internal static class DailyTotals
{
    // Days are summed again from every accepted line of the store, so an import touching a day
    // gives that day's full totals. Lines equal in every mapped value count once: a file uploaded
    // again, or a document an ERP sends again, changes nothing. Adjustments are bookkeeping and
    // left out.
    private const string SalesSql = """
        WITH touched AS (
            SELECT DISTINCT sku, day FROM ingest.sales_line WHERE batch_id = $1
        ),
        distinct_lines AS (
            SELECT DISTINCT l.order_id, l.sku, l.description, l.quantity, l.ordered_at, l.unit_price, l.net_amount,
                            l.customer_id, l.country, l.kind, l.day
            FROM ingest.sales_line l
            JOIN touched t ON t.sku = l.sku AND t.day = l.day
            WHERE l.store = $2 AND l.kind <> 'adjustment'
        ),
        totals AS (
            SELECT sku, day,
                   trim_scale(coalesce(sum(quantity) FILTER (WHERE kind = 'sale' AND quantity > 0), 0)) AS sold,
                   trim_scale(coalesce(-sum(quantity) FILTER (WHERE kind = 'cancellation'), 0)) AS returned,
                   trim_scale(coalesce(-sum(quantity) FILTER (WHERE kind = 'sale' AND quantity < 0), 0)) AS written_off,
                   trim_scale(coalesce(sum(coalesce(net_amount, quantity * unit_price)) FILTER (WHERE kind = 'sale'), 0)) AS net_amount,
                   count(*)::integer AS lines
            FROM distinct_lines
            GROUP BY sku, day
        )
        INSERT INTO ingest.daily_sales AS d (store, sku, day, sold, returned, written_off, net_amount, lines, content_hash, batch_id, changed_at)
        SELECT $2, sku, day, sold, returned, written_off, net_amount, lines,
               encode(sha256(convert_to(concat_ws('|', 'sales.recorded.v1', $2, sku, day, sold, returned, written_off, net_amount, lines), 'UTF8')), 'hex'),
               $1, clock_timestamp()
        FROM totals
        ON CONFLICT (store, sku, day) DO UPDATE SET
            sold = excluded.sold, returned = excluded.returned, written_off = excluded.written_off,
            net_amount = excluded.net_amount, lines = excluded.lines, content_hash = excluded.content_hash,
            batch_id = excluded.batch_id, changed_at = excluded.changed_at
        WHERE d.content_hash <> excluded.content_hash
        """;

    // Stock on hand per SKU and day, as the generator of ADR 0013 counts it: the opening stock on
    // its day, plus each day's receipts, minus each day's sold. Every day of a SKU is computed
    // again, so a changed day moves on hand of the days after it; unchanged rows keep their hash.
    // $3 true: every SKU with generated stock; false: those the batch $1 touched.
    private const string StockSql = """
        WITH opening AS (
            SELECT o.stock_code AS sku, o.as_of, o.quantity
            FROM gen.opening_stock o
            WHERE $3 OR o.stock_code IN (SELECT DISTINCT sku FROM ingest.sales_line WHERE batch_id = $1)
        ),
        changes AS (
            SELECT o.sku, o.as_of AS day, 0::numeric AS received, 0::numeric AS sold FROM opening o
            UNION ALL
            SELECT r.stock_code, r.received_on, r.quantity, 0 FROM gen.receipt r JOIN opening o ON o.sku = r.stock_code
            WHERE r.received_on >= o.as_of
            UNION ALL
            SELECT s.sku, s.day, 0, s.sold FROM ingest.daily_sales s JOIN opening o ON o.sku = s.sku
            WHERE s.store = $2 AND s.day >= o.as_of AND s.sold > 0
        ),
        days AS (
            SELECT sku, day, trim_scale(sum(received)) AS received, trim_scale(sum(sold)) AS sold FROM changes GROUP BY sku, day
        ),
        series AS (
            SELECT d.sku, d.day, d.received, d.sold,
                   trim_scale(o.quantity + sum(d.received - d.sold) OVER (PARTITION BY d.sku ORDER BY d.day)) AS on_hand
            FROM days d JOIN opening o ON o.sku = d.sku
        )
        INSERT INTO ingest.daily_stock AS d (store, sku, day, received, sold, on_hand, content_hash, batch_id, changed_at)
        SELECT $2, sku, day, received, sold, on_hand,
               encode(sha256(convert_to(concat_ws('|', 'stock.changed.v1', $2, sku, day, received, sold, on_hand), 'UTF8')), 'hex'),
               $1, clock_timestamp()
        FROM series
        ON CONFLICT (store, sku, day) DO UPDATE SET
            received = excluded.received, sold = excluded.sold, on_hand = excluded.on_hand,
            content_hash = excluded.content_hash, batch_id = excluded.batch_id, changed_at = excluded.changed_at
        WHERE d.content_hash <> excluded.content_hash
        """;

    // Whether the role may read gen.run, asked through the catalog, which every role may read: a
    // query on gen itself would fail without USAGE on the schema.
    private const string GenReadableSql = """
        SELECT EXISTS (
            SELECT 1 FROM pg_namespace n JOIN pg_class c ON c.relnamespace = n.oid
            WHERE n.nspname = 'gen' AND c.relname IN ('run', 'opening_stock', 'receipt')
            GROUP BY n.oid
            HAVING count(*) = 3 AND has_schema_privilege(n.oid, 'USAGE')
               AND bool_and(has_table_privilege(c.oid, 'SELECT')))
        """;

    private const string GenRunSql = "SELECT id || ':' || tables_sha256 FROM gen.run ORDER BY id DESC LIMIT 1";

    public static async Task UpdateAfterImportAsync(
        NpgsqlConnection connection, Guid batchId, string store, bool generatedStock, TimeSpan timeout, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, SalesSql, timeout, cancellationToken, batchId, store);
        if (!generatedStock)
        {
            return;
        }

        // The first import of the store computes every SKU, and records which run it used.
        var run = await CurrentGenRunAsync(connection, timeout, cancellationToken);
        if (run is null)
        {
            return;
        }

        var known = await StoredGenRunAsync(connection, store, timeout, cancellationToken);
        await ExecuteAsync(connection, StockSql, timeout, cancellationToken, batchId, store, known != run);
        await RecordGenRunAsync(connection, store, run, timeout, cancellationToken);
    }

    // When the generator ran again, every stock day of the store is computed again. Returns
    // whether it did.
    public static async Task<bool> RefreshGeneratedStockAsync(
        NpgsqlConnection connection, string store, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var run = await CurrentGenRunAsync(connection, timeout, cancellationToken);
        if (run is null || run == await StoredGenRunAsync(connection, store, timeout, cancellationToken))
        {
            return false;
        }

        await ExecuteAsync(connection, StockSql, timeout, cancellationToken, DBNull.Value, store, true);
        await RecordGenRunAsync(connection, store, run, timeout, cancellationToken);
        return true;
    }

    // The newest run of the generator, or null when the role may not read gen or it is empty.
    private static async Task<string?> CurrentGenRunAsync(NpgsqlConnection connection, TimeSpan timeout, CancellationToken cancellationToken)
    {
        await using (var readable = new NpgsqlCommand(GenReadableSql, connection) { CommandTimeout = (int)timeout.TotalSeconds })
        {
            if (await readable.ExecuteScalarAsync(cancellationToken) is not true)
            {
                return null;
            }
        }

        await using var command = new NpgsqlCommand(GenRunSql, connection) { CommandTimeout = (int)timeout.TotalSeconds };
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task<string?> StoredGenRunAsync(NpgsqlConnection connection, string store, TimeSpan timeout, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT gen_run FROM ingest.stock_source WHERE store = $1", connection)
        {
            CommandTimeout = (int)timeout.TotalSeconds,
        };
        command.Parameters.Add(new NpgsqlParameter { Value = store });
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static Task RecordGenRunAsync(NpgsqlConnection connection, string store, string run, TimeSpan timeout, CancellationToken cancellationToken) =>
        ExecuteAsync(connection, """
            INSERT INTO ingest.stock_source (store, gen_run, updated_at) VALUES ($1, $2, clock_timestamp())
            ON CONFLICT (store) DO UPDATE SET gen_run = excluded.gen_run, updated_at = excluded.updated_at
            """, timeout, cancellationToken, store, run);

    private static async Task ExecuteAsync(
        NpgsqlConnection connection, string sql, TimeSpan timeout, CancellationToken cancellationToken, params object[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = (int)timeout.TotalSeconds };
        foreach (var value in parameters)
        {
            command.Parameters.Add(value is DBNull
                ? new NpgsqlParameter { Value = value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid }
                : new NpgsqlParameter { Value = value });
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
