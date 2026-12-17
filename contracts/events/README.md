# Event contracts

JSON Schemas of the events TraceStock publishes to Kafka. Each is a [CloudEvents 1.0](https://github.com/cloudevents/spec) event in structured mode: the whole event is the message value, with the header `content-type: application/cloudevents+json; charset=UTF-8`.

| Topic | Schema | Producer | Design |
|---|---|---|---|
| `sales.recorded` | [sales.recorded.v1](sales.recorded.v1.schema.json) | Ingestion.Api | [ADR 0017](../../docs/adr/0017-daily-sales-and-stock-events.md) |
| `stock.changed` | [stock.changed.v1](stock.changed.v1.schema.json) | Ingestion.Api | [ADR 0017](../../docs/adr/0017-daily-sales-and-stock-events.md) |

- Messages are keyed `<store>/<sku>`, so one SKU's events stay in order in one partition.
- Both topics carry daily figures. The newest event for a store, SKU and day wins; consumers keep the latest per day and never add events up.
- An event's `id` is a SHA-256 of its content, so a copy (an import sent again, or a chunk published twice) has the same id; consumers drop ids they have seen.
- `traceparent` (also a Kafka header) continues the trace of the import that changed the day.
- A breaking change gets a new type and schema (`v2`); Ingestion.Api's tests check every event it publishes against these files.
