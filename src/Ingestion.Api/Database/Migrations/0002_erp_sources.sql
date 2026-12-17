-- The REST connector (ADR 0015): ERP lines carry a net amount (SAP has no unit price), and a
-- pull's checksum and size are known only when it ends, so they may be empty until then.

ALTER TABLE ingest.sales_row ADD COLUMN net_amount text;

ALTER TABLE ingest.import_batch ALTER COLUMN file_sha256 DROP NOT NULL;
ALTER TABLE ingest.import_batch ALTER COLUMN file_bytes DROP NOT NULL;

-- Per source, the latest change time staged so far. It moves only with a successful pull, in
-- the same transaction, and the next pull asks only for documents changed after it.
CREATE TABLE ingest.source_watermark (
    source text PRIMARY KEY,
    changed_after timestamptz NOT NULL,
    batch_id uuid NOT NULL REFERENCES ingest.import_batch,
    updated_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
