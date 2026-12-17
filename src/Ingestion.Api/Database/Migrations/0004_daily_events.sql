-- Daily sales and stock per store and SKU, the outbox of sales.recorded and stock.changed
-- (ADR 0017). The import's transaction writes them; the event publisher sends the rows whose
-- content_hash differs from published_hash, and then sets published_hash.

-- The store a batch belongs to, and its trace, which the publish spans continue.
ALTER TABLE ingest.import_batch
    ADD COLUMN store text,
    ADD COLUMN traceparent text;

-- The store and the local day of each accepted line. Lines checked before this migration have
-- neither and are left out of the daily totals.
ALTER TABLE ingest.sales_line
    ADD COLUMN store text,
    ADD COLUMN day date;

CREATE INDEX sales_line_store_sku_day ON ingest.sales_line (store, sku, day);

CREATE TABLE ingest.daily_sales (
    store text NOT NULL,
    sku text NOT NULL,
    day date NOT NULL,
    sold numeric NOT NULL,
    returned numeric NOT NULL,
    written_off numeric NOT NULL,
    net_amount numeric NOT NULL,
    lines integer NOT NULL,
    content_hash text NOT NULL,
    published_hash text,
    batch_id uuid REFERENCES ingest.import_batch ON DELETE SET NULL,
    changed_at timestamptz NOT NULL,
    PRIMARY KEY (store, sku, day)
);

CREATE INDEX daily_sales_unpublished ON ingest.daily_sales (changed_at)
    WHERE published_hash IS DISTINCT FROM content_hash;

CREATE TABLE ingest.daily_stock (
    store text NOT NULL,
    sku text NOT NULL,
    day date NOT NULL,
    received numeric NOT NULL,
    sold numeric NOT NULL,
    on_hand numeric NOT NULL,
    content_hash text NOT NULL,
    published_hash text,
    batch_id uuid REFERENCES ingest.import_batch ON DELETE SET NULL,
    changed_at timestamptz NOT NULL,
    PRIMARY KEY (store, sku, day)
);

CREATE INDEX daily_stock_unpublished ON ingest.daily_stock (changed_at)
    WHERE published_hash IS DISTINCT FROM content_hash;

-- Which run of the generated stock (gen.run) the store's daily_stock was computed from.
CREATE TABLE ingest.stock_source (
    store text PRIMARY KEY,
    gen_run text NOT NULL,
    updated_at timestamptz NOT NULL
);
