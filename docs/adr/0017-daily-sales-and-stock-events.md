# 17. Ingestion publishes daily sales and stock per store and SKU to Kafka through an outbox

- Status: Accepted (decisions approved on 2026-12-17; results are added when task 7 ends)
- Date: 2026-12-17
- Related: [ADR 0012](0012-data-platform-cloudnativepg-and-strimzi.md), [ADR 0013](0013-python-services-and-the-f1-dataset.md), [ADR 0016](0016-data-quality-report.md), [ARCHITECTURE.md §6](../../ARCHITECTURE.md#6-kafka-topics-and-partitioning), [Phase 2 plan](../plans/phase-2.md) (task 7)

## Context

Task 7 publishes `sales.recorded` and `stock.changed` to Kafka, keyed by store and SKU. It is done when the events of each SKU land in order and one trace covers an import up to Kafka. The backtest (task 9) and the Phase 3 agents replay these topics.

Facts checked on 2026-12-17:

- **ARCHITECTURE.md** names both topics, has the Ingestion API produce both, keys them by store and SKU, keeps events for replay, and promises an outbox and idempotent consumers.
- **Kafka** (ADR 0012) is one KRaft broker with a 5 GiB volume, every replication factor 1, and no topics yet. The Strimzi Topic Operator runs, so topics can be `KafkaTopic` resources in Git.
- **The F1 data has no stores**: it is one UK wholesaler. Its stock exists only as generated data: `gen.opening_stock` (4,943 SKUs, as of 2009-12-01) and `gen.receipt` (69,114 receipts on 67,544 SKU-days), written by the datasets Job (ADR 0013) in the database `app`. The role `ingestion` cannot read the schema `gen` yet.
- **The size of F1**, measured in the cluster after task 6: 1,033,036 accepted lines become 542,585 totals per SKU and day (Europe/London days), of which 532,680 have positive sales of product codes. There are 5,304 SKUs and 604 days. Daily totals are about half as many events as lines, not far fewer, because most SKUs sell to one or two customers a day.
- **Confluent.Kafka** ([producer config](https://github.com/confluentinc/confluent-kafka-dotnet/blob/master/src/Confluent.Kafka/Config_gen.cs)): with `EnableIdempotence`, the producer delivers messages exactly once and in the original produce order. It sets `acks=all`, unlimited retries and at most 5 requests in flight by itself.
- **OpenTelemetry.Instrumentation.ConfluentKafka** is at stability "Development" and makes one span per message: about a million spans per F1 import.
- **CloudEvents' Kafka binding** ([spec](https://github.com/cloudevents/spec/blob/main/cloudevents/bindings/kafka-protocol-binding.md)) allows structured mode: the whole event, attributes and data, is the message value, with `content-type: application/cloudevents+json; charset=UTF-8`. The `partitionkey` extension may become the message key, and stays in the event.

## Decisions

Each was chosen from an inside-the-box and an outside-the-box option on 2026-12-17.

1. **An outbox in PostgreSQL** (inside the box): the import's transaction updates daily tables in `ingest`, and a publisher in Ingestion.Api sends the rows that changed and marks them sent. Nothing is lost if the pod stops between the commit and Kafka. Rejected: Debezium change data capture, which needs no publishing code but costs Kafka Connect (0.5–1 GB) and a replication slot; and publishing straight after the commit, which loses events when the pod stops in between.
2. **The store is configured per source** (inside the box): each file profile and ERP source names its store, and the Kafka key is `<store>/<sku>`. F1's profile uses one store, `f1-uk`. Rejected: F1's 43 countries as stores, since countries are not stores and the generated stock has no country.
3. **JSON in a CloudEvents envelope** (inside the box): JSON Schema files in the repo, checked by contract tests. Rejected: Avro or Protobuf with a schema registry such as Apicurio, which enforces compatibility but adds a service (about 300 MB) and a code-generation step.
4. **Ingestion.Api publishes stock too** (inside the box): it reads `gen.opening_stock` and `gen.receipt`, adds the sales, and publishes stock on hand. Rejected: the datasets Job publishing stock, a second producer against ARCHITECTURE.md; and receipts only, which leaves every consumer to work out stock on hand.
5. **Daily totals per store, SKU and day** (outside the box, confirmed with the measured sizes above): `sales.recorded` carries a day's totals, the grain the forecast uses, and a late file publishes that day again with its new totals. Order and customer detail stay in `ingest.sales_line`. Rejected: one event per sales line (1,033,036 for F1), each a fact that never changes, which consumers would have to add up.
6. **One span per published chunk** (inside the box): the publisher sends a chunk of up to 1,000 events from one import under one span, a child of that import's trace, and each message carries the span's `traceparent`. Rejected: the contrib instrumentation, with one span per message.
7. **The event id is a hash of its content** (outside the box): the same store, SKU, day and totals give the same id, so idempotent consumers drop a copy. Rejected: refusing a file whose SHA-256 was imported before, which misses documents an ERP sends again; and doing nothing now.

## Design details

These follow from the decisions; they are not separate choices.

- **Days** are local dates in the import's time zone: the profile's `TimeZone` (F1: Europe/London), and UTC for ERP sources.
- **`ingest.daily_sales`** (migration `0004`): one row per store, SKU and day, with
  - `sold`: the sum of positive quantities on sale lines;
  - `returned`: the quantity on cancellation lines (`C…`), as a positive number;
  - `written_off`: negative quantities on lines that are not cancellations (the 3,457 F1 warnings of ADR 0016), as a positive number;
  - `net_amount`: quantity × unit price, or the ERP's net amount, over the sale lines;
  - `lines`: how many accepted lines went into the totals;
  - `content_hash`, `published_hash`, and `batch_id`, the import that last changed the row.

  Adjustments (`A…`) are left out: they are bookkeeping, not goods.
- **Totals count each sale once across imports**: after a batch is checked, the days it touches are summed again from every accepted line of that store, and lines identical in every mapped value count once. Uploading the same file again therefore leaves every total, and its hash, unchanged, and nothing is published. Within one import, identical lines are already duplicates (ADR 0016).
- **`ingest.daily_stock`** (migration `0004`): one row per store, SKU and day on which stock changed, with `received`, `sold`, `on_hand` at the end of the day, and the same hash and batch columns. For the store configured with generated stock (`f1-uk`), the first row is the opening stock on its `as_of` day. Each later day adds that day's receipts and subtracts its `sold`, as the generator of ADR 0013 did. A changed sales day is computed again with every later day of that SKU, so on hand stays right. The rows are also computed again when a newer `gen.run` appears.
- **Permissions**: the datasets Job's `schema.sql`, run by `gen`'s owner `app`, grants `ingestion` `USAGE` on `gen` and `SELECT` on its tables, and nothing more. The publisher treats a missing `gen` as "no generated stock".
- **The publisher** is a hosted service in Ingestion.Api. It wakes when an import in its own pod commits, and every 30 seconds, which also covers imports another pod made. It holds an advisory lock so that only one pod publishes. It reads rows whose `content_hash` differs from `published_hash`, chunk by chunk and in day order for each SKU. It reads with keyset paging over the primary key, so a batch's rows are read once however many chunks they make. Once Kafka confirms a chunk, it sets `published_hash` on those rows. If it stops between Kafka's confirmation and that update, the chunk is sent again with the same ids: delivery is at least once, and consumers drop copies.
- **Order per SKU**: a key always maps to the same partition, the idempotent producer keeps the produce order, and the publisher produces each key's days in ascending order. A revised earlier day is published after later days; consumers keep the newest event per store, SKU and day.
- **Topics**: `sales.recorded` and `stock.changed` are `KafkaTopic` resources next to the Kafka cluster, each with 6 partitions, replication 1, `retention.ms: -1` and `cleanup.policy: delete`, because replay needs the full history. F1 makes about 543,000 sales and 550,000–600,000 stock events, a few hundred megabytes.
- **Events**, in structured mode, keyed `<store>/<sku>`:

  ```json
  {
    "specversion": "1.0",
    "id": "<sha-256 of store, sku, day and the totals>",
    "source": "/tracestock/ingestion-api",
    "type": "tracestock.sales.recorded.v1",
    "subject": "f1-uk/85123A/2010-12-01",
    "time": "<when the totals changed>",
    "datacontenttype": "application/json",
    "dataschema": "<repo path of the schema>",
    "partitionkey": "f1-uk/85123A",
    "traceparent": "<the chunk span>",
    "data": { "store": "f1-uk", "sku": "85123A", "day": "2010-12-01", "sold": 52, "returned": 0, "writtenOff": 0, "netAmount": 132.6, "lines": 7 }
  }
  ```

  `tracestock.stock.changed.v1` carries `store`, `sku`, `day`, `received`, `sold` and `onHand`. The schemas live in `contracts/events/`. The Kafka header `traceparent` repeats the attribute for tools that read only headers.
- **Tracing**: `ingest.import_batch` keeps the import's `traceparent`. A publish span is a child of that import's trace, so one trace shows upload, import, check and publish.
- **Tests**: PostgreSQL and Kafka in Testcontainers, covering:
  - the events of a small file, checked against their schemas;
  - order per key;
  - a file uploaded twice publishes nothing the second time;
  - a late file republishes its day and the stock days after it;
  - a stopped publisher resumes without losing a day.

  The F1 test, when the workbook is present, compares the event counts with the numbers above.

## Consequences

- `sales.recorded` is a stream of revisions: the newest event for a store, SKU and day is the truth. Consumers must keep the latest per day, not add events up.
- An ERP document corrected at the source arrives as a different line and is counted as well. Corrections need the document's identity, which neither connector keeps yet.
- Stock exists only for the store with generated stock. Real stock from an ERP is a later task.
- Ingestion.Api gains a Kafka client and reads one more schema. The publisher adds work after each import, outside the import's own time.
- Kafka keeps the history forever on a 5 GiB volume. F1 uses a small part of it; the volume is watched in Grafana.
