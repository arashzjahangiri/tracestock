# 16. The data-quality report checks each import in SQL and keeps the accepted rows typed

- Status: Accepted (decisions approved on 2026-12-17; results are added when task 6 ends)
- Date: 2026-12-17
- Related: [ADR 0013](0013-python-services-and-the-f1-dataset.md), [ADR 0014](0014-csv-excel-connector.md), [ADR 0015](0015-rest-connector-and-mock-erp.md), [Phase 2 plan](../plans/phase-2.md) (task 6, feature F4)

## Context

Task 6 delivers feature F4: at import, a report lists missing, wrong and duplicate values from the real dataset. Both connectors stage every value as text in `ingest.sales_row`, exactly as the file or the ERP sent it (ADR 0014, ADR 0015); all parsing was left to this task. Task 7 then publishes `sales.recorded` events, which need typed, trustworthy rows.

Facts checked on 2026-12-17:

- **The F1 dataset's known errors**, counted when it was loaded raw (ADR 0013): 19,494 cancellations (invoice `C...`), 6 adjustments (`A...`), 243,007 rows without a customer, 4,382 without a description, 34,335 exact duplicate rows, 1,088 invoices (45,046 rows) present in both sheets, one stock code with a trailing space, prices with up to 3 decimals. These numbers are the report's test oracle.
- **The staged text formats** differ per source:
  - Files: Excel cells are written with the invariant culture (`2010-12-01 08:26:00`, or `2010-12-01` at midnight; numbers as shortest round-trip text, such as `2.55`), CSV cells as typed.
  - Business Central (OData v4): `invoiceDate` as `2010-12-01`, numbers as JSON number text (`2.550`).
  - SAP (OData v2): `SalesOrderDate` as `/Date(1291161600000)/`, decimals as strings (`6.000`).
- **PostgreSQL 18** has `pg_input_is_valid(text, type)` and `pg_input_error_info(text, type)`, which test a value without aborting the transaction ([PostgreSQL 18, 9.27.7](https://www.postgresql.org/docs/18/functions-info.html)). Its input functions are lenient, though: `numeric` accepts `NaN`, `Infinity` and `1e5`, and a date such as `01/02/2010` is read according to the `DateStyle` setting. A value's shape must therefore be checked against its declared format before it is cast.

## Decisions

Each was chosen from an inside-the-box and an outside-the-box option on 2026-12-17.

1. **Checks in SQL after staging** (inside the box): set-based SQL over the batch's rows in `ingest.sales_row`, one statement per kind of check, as ADR 0014 planned. Rejected: validating each row in C# while it streams into `COPY`, since duplicates need all rows at once anyway.
2. **A report and a typed table** (inside the box): accepted rows are also written, parsed, to `ingest.sales_line`, so task 7 publishes from typed data and the parsing rules live in one place. Rejected: a report only, which would make task 7 parse the text again.
3. **One stored row per problem** (inside the box): `ingest.quality_issue` holds every problem with its batch, sheet, row, field, rule and value, and the API sums it up per rule with a few examples. Any single bad row can be looked up later. Rejected: counts and a few examples only, which are smaller but lose the rest.
4. **Duplicates within one import** (inside the box): rows of one batch whose mapped values are all equal, also across sheets (the F1 overlap). The first copy is accepted; the others are reported and left out. Rejected: matching against earlier imports too, which needs a rule for "changed" versus "duplicate" that nothing requires yet.
5. **Fixed rules in code** (inside the box): the same severities for every customer. Errors keep a row out of `ingest.sales_line`; warnings keep it in. Cancellations and adjustments are not problems: they are accepted and marked, so demand can leave them out. Rejected: severities configured per profile or source, which nothing needs yet.
6. **Formats declared per source** (inside the box): each file profile, and each ERP source type in code, names its date and number formats from a fixed list; a value in another shape is reported as wrong. Rejected: guessing the format per column, which can read `01/02/2010` wrongly without anyone noticing.
7. **Automatically after staging** (inside the box): the check runs in the import itself, and a batch is `succeeded` only with its report and typed rows. Rejected: a separate call per import to start the check.

## Design details

These follow from the decisions; they are not separate choices.

- **Rules**, per row of the batch:

  | Rule | Severity | When |
  |---|---|---|
  | `missing_value` | error | `order_id`, `sku`, `quantity` or `ordered_at` is empty, or both `unit_price` and `net_amount` are |
  | `wrong_value` | error | a `quantity`, `ordered_at`, `unit_price` or `net_amount` does not match its declared format, or does not cast |
  | `duplicate` | error | all mapped values equal those of an earlier row of the batch; the issue names the row it repeats |
  | `missing_value` | warning | `customer_id` or `description` is empty |
  | `untrimmed_value` | warning | `sku` or `order_id` has spaces around it; the typed table keeps it trimmed |
  | `negative_quantity` | warning | a quantity below zero on a line that is neither a cancellation nor an adjustment |

  A row can have several issues; it is accepted when none is an error. "Earlier" means the lower sheet name, then the lower row number, which for F1 is the workbook order.
- **Formats** come from a fixed list in code, each a strict regular expression plus its conversion: `DateTime` (`yyyy-MM-dd` with an optional ` HH:mm:ss` or ISO `T...Z`), `ODataV2Date` (`/Date(ms)/`), and `Decimal` (optional minus, digits, optional dot and digits; no exponent, no `NaN`). A file profile gains `DateFormat`, `NumberFormat` and `TimeZone` (for times without a zone; `online-retail-ii` uses `Europe/London`); Business Central and SAP sources have theirs fixed in code.
- **`ingest.sales_line`** (migration `0003`) has the batch, sheet and row it came from, `order_id`, `sku`, `description`, `quantity numeric`, `ordered_at timestamptz`, `unit_price numeric`, `net_amount numeric`, `customer_id`, `country`, and `kind` (`sale`, `cancellation` for orders starting with `C`, `adjustment` for `A`). Codes that are not products (such as `POST` or `M`) are kept as they are; the demand rules of ADR 0013 leave them out later.
- **`ingest.quality_issue`** (migration `0003`) has the batch, sheet, row, `rule`, `severity`, `field`, the `value` as staged, and for a duplicate the row it repeats. An index on batch and rule serves the summary.
- **In the staging transaction**: the checks run in the hook that already moves an ERP source's watermark, just before `COMMIT`. A failed check therefore leaves no rows, no issues and no moved watermark, the same rule as a failed import. `ingest.import_batch` gains `accepted_rows`, `error_rows` and `warning_rows`.
- **API**: `GET /imports/{id}` also shows those counts. `GET /imports/{id}/report` lists, per rule, severity and field, the count and the first five examples. `GET /imports/{id}/issues?rule=&severity=&field=&after=&limit=` pages through every issue.
- **Tests**: unit tests for each format; integration tests in Testcontainers for each rule on small files and ERP pulls; and one test that imports the F1 workbook, skipped unless the file is present, compares the report with the ADR 0013 counts.

## Consequences

- An import takes longer: the checks read the batch's rows again inside the same transaction. That will be measured on F1.
- `ingest.quality_issue` grows with the data's problems: roughly 330,000 rows for F1 (243,007 missing customers, about 80,000 duplicates, 4,382 missing descriptions and a few others).
- A new file profile must name its formats; an import with a wrong format declared reports every value as wrong, which shows the mistake at once.
- Task 7 reads `ingest.sales_line` and never the staged text.
