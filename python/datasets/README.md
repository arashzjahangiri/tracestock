# datasets

Loads feature F1, the [UCI Online Retail II](https://archive.ics.uci.edu/dataset/502/online+retail+ii) dataset, into PostgreSQL, and generates what the dataset lacks: suppliers, lead times, opening stock and receipts ([ADR 0013](../../docs/adr/0013-python-services-and-the-f1-dataset.md)).

- `raw.online_retail_ii`: all 1,067,371 rows as delivered, errors kept for the data-quality report (Phase 2 decision 3). Every cell is read as text and converted by the loader, which stops on any value that does not convert.
- `gen.*`: generated from a fixed seed. The rules are at the top of [generate.py](src/tracestock_datasets/generate.py). The same seed and settings give the same tables on every machine; the Job checks the result against `F1_EXPECTED_TABLES_SHA256`.

It runs as the Job in `deploy/gitops/platform/datasets/`. Every setting comes from that manifest's environment.

Tests: `uv run pytest` in `python/`.

## Dataset licence

Online Retail II is licensed under [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/). Citation: Chen, D. (2012). Online Retail II [Dataset]. UCI Machine Learning Repository. https://doi.org/10.24432/C5CG6D. The data is downloaded at run time; the only copy in this repository is the 688-row sample of the mock ERP, `src/Erp.Mock/Data` (ADR 0015).
