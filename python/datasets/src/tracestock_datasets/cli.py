"""Entry point of the F1 load Job: fetch, load raw, generate. Each step is skipped when the database
already holds its result for the same input, so a re-run of the Job costs seconds."""

import sys
import time

import psycopg

from tracestock_datasets import config, fetch, generate, load, read


def _log(message: str, started: float) -> None:
    print(f"[{time.monotonic() - started:6.1f}s] {message}", flush=True)


def run(settings: config.Settings) -> str:
    started = time.monotonic()
    with psycopg.connect(settings.database_url) as conn:
        load.ensure_schema(conn)
        raw_done = load.raw_is_loaded(conn, settings.dataset_sha256)
        tables_hash = load.generated_hash(conn, settings.dataset_sha256, settings.generator)
        # A changed generator rule keeps the settings, so only a matching expected hash proves "current".
        current = tables_hash and (settings.expected_tables_sha256 in (None, tables_hash))
        if raw_done and current:
            _log(f"Raw and generated tables are current (tables SHA-256 {tables_hash})", started)
            return tables_hash

        workbook = fetch.fetch_workbook(settings.dataset_url, settings.dataset_sha256, settings.cache_dir)
        _log(f"Workbook ready: {workbook.name}", started)
        raw = read.to_typed(read.read_text(workbook))
        _log(f"Read {raw.height} rows", started)
        if not raw_done:
            load.load_raw(conn, raw, settings.dataset_url, settings.dataset_sha256)
            _log("Loaded raw.online_retail_ii", started)

        tables = generate.generate(raw, settings.generator)
        tables_hash = generate.tables_sha256(tables)
        sizes = ", ".join(f"{name} {frame.height}" for name, frame in tables.items())
        _log(f"Generated {sizes}; tables SHA-256 {tables_hash}", started)
        if settings.expected_tables_sha256 and tables_hash != settings.expected_tables_sha256:
            sys.exit(f"Generated tables SHA-256 {tables_hash} differs from the expected {settings.expected_tables_sha256}")
        load.load_generated(conn, tables, settings.dataset_sha256, settings.generator, tables_hash)
        _log("Loaded gen tables", started)
    return tables_hash


def main() -> None:
    run(config.from_env())


if __name__ == "__main__":
    main()
