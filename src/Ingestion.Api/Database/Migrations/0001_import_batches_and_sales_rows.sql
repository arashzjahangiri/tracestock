-- Staging of uploaded files, kept as text (ADR 0014, decision 1). Typing and the
-- data-quality report are task 6. The schema ingest exists already: CloudNativePG
-- creates it, owned by the role ingestion, which may not create schemas itself.

CREATE TABLE ingest.import_batch (
    id uuid PRIMARY KEY,
    profile text NOT NULL,
    kind text NOT NULL,
    file_name text NOT NULL,
    file_sha256 text NOT NULL,
    file_bytes bigint NOT NULL,
    status text NOT NULL CHECK (status IN ('queued', 'running', 'succeeded', 'failed')),
    row_count bigint,
    error text,
    created_at timestamptz NOT NULL DEFAULT now(),
    started_at timestamptz,
    finished_at timestamptz
);

-- One row per data row of the file. Every value is the cell's text, or NULL when the
-- cell is empty; nothing is parsed here.
CREATE TABLE ingest.sales_row (
    batch_id uuid NOT NULL REFERENCES ingest.import_batch ON DELETE CASCADE,
    source_sheet text NOT NULL,
    source_row integer NOT NULL,
    order_id text,
    sku text,
    description text,
    quantity text,
    ordered_at text,
    unit_price text,
    customer_id text,
    country text,
    PRIMARY KEY (batch_id, source_sheet, source_row)
);
