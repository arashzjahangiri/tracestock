-- raw: the workbook as delivered, errors kept for the data-quality report (Phase 2 decision 3).
CREATE SCHEMA IF NOT EXISTS raw;

CREATE TABLE IF NOT EXISTS raw.online_retail_ii (
    source_sheet text NOT NULL,
    source_row integer NOT NULL,
    invoice text NOT NULL,
    stock_code text NOT NULL,
    description text,
    quantity integer NOT NULL,
    invoice_date timestamp NOT NULL,  -- the shop's local time, as in the workbook
    price numeric(10, 3) NOT NULL,
    customer_id integer,
    country text NOT NULL,
    PRIMARY KEY (source_sheet, source_row, invoice_date)
);
SELECT create_hypertable('raw.online_retail_ii', by_range('invoice_date', INTERVAL '30 days'), if_not_exists => TRUE);

CREATE TABLE IF NOT EXISTS raw.load_run (
    id bigserial PRIMARY KEY,
    source_url text NOT NULL,
    source_sha256 text NOT NULL,
    row_count integer NOT NULL,
    loaded_at timestamptz NOT NULL DEFAULT now()
);

-- gen: what the dataset lacks, generated from a seed (Phase 2 decision 2).
CREATE SCHEMA IF NOT EXISTS gen;

CREATE TABLE IF NOT EXISTS gen.supplier (
    supplier_id text PRIMARY KEY,
    mean_lead_time_days integer NOT NULL
);

CREATE TABLE IF NOT EXISTS gen.sku_supply (
    stock_code text PRIMARY KEY,
    supplier_id text NOT NULL REFERENCES gen.supplier,
    lead_time_days integer NOT NULL
);

CREATE TABLE IF NOT EXISTS gen.opening_stock (
    stock_code text PRIMARY KEY REFERENCES gen.sku_supply,
    as_of date NOT NULL,
    quantity bigint NOT NULL
);

CREATE TABLE IF NOT EXISTS gen.receipt (
    stock_code text NOT NULL REFERENCES gen.sku_supply,
    ordered_on date NOT NULL,
    received_on date NOT NULL,
    quantity bigint NOT NULL,
    expedited boolean NOT NULL
);
CREATE INDEX IF NOT EXISTS receipt_stock_code_received_on ON gen.receipt (stock_code, received_on);

CREATE TABLE IF NOT EXISTS gen.run (
    id bigserial PRIMARY KEY,
    source_sha256 text NOT NULL,
    settings jsonb NOT NULL,
    tables_sha256 text NOT NULL,
    generated_at timestamptz NOT NULL DEFAULT now()
);

-- Ingestion.Api reads the generated stock to publish stock.changed (ADR 0017), and nothing
-- else: USAGE on gen and SELECT on its tables. The role exists only where CloudNativePG made it.
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ingestion') THEN
        GRANT USAGE ON SCHEMA gen TO ingestion;
        GRANT SELECT ON ALL TABLES IN SCHEMA gen TO ingestion;
    END IF;
END
$$;
