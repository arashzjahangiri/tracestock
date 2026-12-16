"""Writes the raw and generated tables. Each step replaces its tables in one transaction, and is
skipped when the database already holds the result of the same input."""

import json
from importlib.resources import files

import polars as pl
import psycopg

from tracestock_datasets.config import GeneratorSettings

RAW_COLUMNS = [
    "source_sheet", "source_row", "invoice", "stock_code", "description",
    "quantity", "invoice_date", "price", "customer_id", "country",
]  # fmt: skip
GEN_TABLES = ["supplier", "sku_supply", "opening_stock", "receipt"]  # in foreign-key order


def ensure_schema(conn: psycopg.Connection) -> None:
    conn.execute(files("tracestock_datasets").joinpath("schema.sql").read_text())
    conn.commit()


def raw_is_loaded(conn: psycopg.Connection, source_sha256: str) -> bool:
    last = conn.execute("SELECT source_sha256, row_count FROM raw.load_run ORDER BY id DESC LIMIT 1").fetchone()
    count = conn.execute("SELECT count(*) FROM raw.online_retail_ii").fetchone()[0]
    return last is not None and last[0] == source_sha256 and last[1] == count


def load_raw(conn: psycopg.Connection, raw: pl.DataFrame, source_url: str, source_sha256: str) -> None:
    with conn.transaction():
        conn.execute("TRUNCATE raw.online_retail_ii")
        _copy(conn, "raw.online_retail_ii", raw.select(RAW_COLUMNS))
        conn.execute(
            "INSERT INTO raw.load_run (source_url, source_sha256, row_count) VALUES (%s, %s, %s)",
            (source_url, source_sha256, raw.height),
        )


def generated_hash(conn: psycopg.Connection, source_sha256: str, settings: GeneratorSettings) -> str | None:
    """The tables hash of the last run, if it used the same input and settings."""
    row = conn.execute(
        "SELECT tables_sha256 FROM gen.run WHERE source_sha256 = %s AND settings = %s::jsonb ORDER BY id DESC LIMIT 1",
        (source_sha256, json.dumps(settings.as_dict())),
    ).fetchone()
    return row[0] if row else None


def load_generated(
    conn: psycopg.Connection, tables: dict[str, pl.DataFrame], source_sha256: str, settings: GeneratorSettings, sha256: str
) -> None:
    with conn.transaction():
        conn.execute(f"TRUNCATE {', '.join(f'gen.{name}' for name in GEN_TABLES)}")
        for name in GEN_TABLES:
            _copy(conn, f"gen.{name}", tables[name])
        conn.execute(
            "INSERT INTO gen.run (source_sha256, settings, tables_sha256) VALUES (%s, %s::jsonb, %s)",
            (source_sha256, json.dumps(settings.as_dict()), sha256),
        )


def _copy(conn: psycopg.Connection, table: str, frame: pl.DataFrame) -> None:
    with conn.cursor().copy(f"COPY {table} ({', '.join(frame.columns)}) FROM STDIN") as copy:
        for row in frame.iter_rows():
            copy.write_row(row)
