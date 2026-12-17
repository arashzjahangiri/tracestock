-- The data-quality report (ADR 0016): every problem found in a batch, and the batch's accepted
-- rows parsed to real types. Both are written in the transaction that stages the batch.

ALTER TABLE ingest.import_batch
    ADD COLUMN accepted_rows bigint,
    ADD COLUMN error_rows bigint,
    ADD COLUMN warning_rows bigint;

-- One row per problem. field is the staged column, or 'row' for a duplicate; value is the
-- staged text; a duplicate also names the row it repeats.
CREATE TABLE ingest.quality_issue (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    batch_id uuid NOT NULL REFERENCES ingest.import_batch ON DELETE CASCADE,
    source_sheet text NOT NULL,
    source_row integer NOT NULL,
    rule text NOT NULL,
    severity text NOT NULL CHECK (severity IN ('error', 'warning')),
    field text NOT NULL,
    value text,
    repeats_sheet text,
    repeats_row integer
);

CREATE INDEX quality_issue_row ON ingest.quality_issue (batch_id, source_sheet, source_row);
CREATE INDEX quality_issue_rule ON ingest.quality_issue (batch_id, rule, severity, field, id);

-- Rows without errors, typed. Task 7 publishes from here and never reads the staged text.
CREATE TABLE ingest.sales_line (
    batch_id uuid NOT NULL REFERENCES ingest.import_batch ON DELETE CASCADE,
    source_sheet text NOT NULL,
    source_row integer NOT NULL,
    order_id text NOT NULL,
    sku text NOT NULL,
    description text,
    quantity numeric NOT NULL,
    ordered_at timestamptz NOT NULL,
    unit_price numeric,
    net_amount numeric,
    customer_id text,
    country text,
    kind text NOT NULL CHECK (kind IN ('sale', 'cancellation', 'adjustment')),
    PRIMARY KEY (batch_id, source_sheet, source_row)
);
