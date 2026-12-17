# 15. The REST connector pulls ERP sales incrementally, against a mock ERP

- Status: Accepted (decisions approved on 2026-12-17; results added the same day)
- Date: 2026-12-17
- Related: [ADR 0008](0008-ci-cd-pipeline.md), [ADR 0013](0013-python-services-and-the-f1-dataset.md), [ADR 0014](0014-csv-excel-connector.md), [Phase 2 plan](../plans/phase-2.md) (task 5, feature F2)

## Context

Task 5 adds the second connector to `src/Ingestion.Api`: sales pulled from an ERP over REST, from a mock ERP that answers in the Dynamics (Business Central) and SAP formats. It is done when integration tests with Testcontainers pass. The CSV/Excel connector (ADR 0014) already stages rows as text in `ingest.sales_row`, per batch, through an asynchronous import.

Facts checked on 2026-12-17:

- **Business Central API v2.0** (Microsoft Learn, resource pages `salesInvoice` and `salesInvoiceLine`, [server-driven paging](https://learn.microsoft.com/en-us/dynamics365/business-central/dev-itpro/webservices/server-driven-paging-in-odata-web-services), [operational limits](https://learn.microsoft.com/en-us/dynamics365/business-central/dev-itpro/administration/operational-limits-online)):
  - OData v4 JSON: rows in `value`; a partial page ends with `@odata.nextLink`. Pages hold at most 20,000 entities; a client asks for smaller ones with `Prefer: odata.maxpagesize`.
  - Endpoints: `https://api.businesscentral.dynamics.com/v2.0/{tenant}/{environment}/api/v2.0/companies({id})/salesInvoices`.
  - `salesInvoice` has `number`, `invoiceDate` (date), `postingDate`, `customerNumber`, `status`, and `lastModifiedDateTime` (read-only). `salesInvoiceLine` has `sequence`, `lineType`, `lineObjectNumber`, `description`, `quantity`, `unitPrice`, `netAmount` (decimals), but **no** `lastModifiedDateTime`: changes are found on the invoice, and lines come with `$expand=salesInvoiceLines`.
  - Dates and times travel as OData v4 `Edm.Date` and `Edm.DateTimeOffset` text (ISO 8601, such as `2010-12-01` and `2010-12-01T08:26:00Z`); the invoice also has `sellToCountry` and `currencyCode`.
  - Business Central online accepts only Microsoft Entra ID tokens (OAuth2 client credentials for services, scope `https://api.businesscentral.dynamics.com/.default`), sent as `Authorization: Bearer`; basic auth is on-premises only.
- **SAP S/4HANA `API_SALES_ORDER_SRV`** (OData v2; field types from the service's EDMX as downloaded from the SAP Business Accelerator Hub, the [OData v2 JSON format](https://www.odata.org/documentation/odata-version-2-0/json-format/)):
  - JSON envelope `{"d": {"results": [...]}}`; a partial page carries `__next`. `Edm.Decimal` and `Edm.Int64` are JSON strings; `Edm.DateTime` is `"/Date(<ms>)/"`.
  - `A_SalesOrder` (key `SalesOrder`, string 10): `SoldToParty`, `SalesOrderDate` and `CreationDate` (`Edm.DateTime`), `LastChangeDateTime` (`Edm.DateTimeOffset`), `TotalNetAmount` (decimal 16,3), `TransactionCurrency`. Items through `to_Item`.
  - `A_SalesOrderItem` (keys `SalesOrder`, `SalesOrderItem` string 6): `Material` (40), `SalesOrderItemText` (40), `RequestedQuantity` (decimal 15,3), `RequestedQuantityUnit`, `NetAmount` (decimal 16,3). There is no unit price, only the line's net amount.
  - Not confirmed from SAP's own pages, which need a browser: SAP Gateway's own page size, and the exact JSON form of `Edm.DateTimeOffset`. The mock follows the common Gateway form `"/Date(<ms>+0000)/"`.

## Decisions

Each was chosen from an inside-the-box and an outside-the-box option on 2026-12-17.

1. **A hand-written mock ERP** (inside the box): a small ASP.NET Core project `src/Erp.Mock` whose minimal-API endpoints copy both wire formats, including paging, the change filter, SAP's dates and decimal strings. Rejected: Microsoft.AspNetCore.OData (OData v4 only, so SAP would still be hand-written, and a heavy dependency), and recorded responses on WireMock.Net (static: no real paging or change filter).
2. **An embedded sample of the F1 data** (inside the box): a few hundred real rows of the Online Retail II dataset (UCI, CC BY 4.0, attribution kept) embedded in the mock, with their errors (cancellations, missing customers). It needs no database, so it works the same in tests and in the cluster, and its rows can be compared with the file path. Rejected: reading the full `raw.online_retail_ii` table, which needs one more database role and loaded data in every test.
3. **An on-demand, incremental pull** (inside the box): `POST /imports/sources/{name}` answers `202 Accepted` with a batch, as a file import does; the worker follows the ERP's paging and asks only for documents changed after the source's watermark, the latest change time of the last successful pull. Same batches, statuses and staging tables as files. Rejected: a scheduled sync, which adds a scheduler and overlap rules for no gain in this phase.
4. **Values as the ERP sent them** (inside the box), the rule of ADR 0014: SAP's `"/Date(1291161600000)/"` and `"6.000"` are staged as that text; task 6 parses each source's format. The connector parses only the change times, to compute the watermark. Rejected: normalising at the connector, where a parsing mistake would lose the original value.
5. **Real sign-in flows with test logins**: the mock issues tokens on an Entra-style token endpoint (`/{tenant}/oauth2/v2.0/token`, client credentials) for the Business Central side and checks basic auth on the SAP side. Its logins are fixed test values, marked as such in its chart, protecting only sample data. The connector reads each source's login from a Secret, so a real ERP later needs only a real Secret. Rejected: random logins made by an Argo CD hook Job (one more Job and image for sample data), and no sign-in (the deployed path would never exercise auth).
6. **The mock runs in the cluster too** (outside the box): its own chart `deploy/helm/erp-mock` and Argo CD app in `tracestock`, built and signed by `release.yml`, so the demo pulls from it. The connector's integration tests run it in-process, with PostgreSQL in Testcontainers as in ADR 0014. Rejected: the mock in tests only, which leaves the deployed connector unexercised.

## Design details

These follow from the decisions; they are not separate choices.

- **Sources** are configured like file profiles, under `Imports:Sources:{name}`: the type (`BusinessCentral` or `SapSalesOrders`), the base URL, and for Business Central the token URL, tenant and scope. The client ID and secret, or user and password, come from environment variables that the chart fills from a Secret. Field mapping is fixed per type in code, since each type is one published API.
- **Mapping to `ingest.sales_row`**, one row per line:

  | Field | Business Central | SAP |
  |---|---|---|
  | `order_id` | invoice `number` | `SalesOrder` |
  | `sku` | line `lineObjectNumber` | `Material` |
  | `description` | line `description` | `SalesOrderItemText` |
  | `quantity` | line `quantity` | `RequestedQuantity` |
  | `ordered_at` | invoice `invoiceDate` | `SalesOrderDate` |
  | `unit_price` | line `unitPrice` | (none) |
  | `net_amount` (new) | line `netAmount` | `NetAmount` |
  | `customer_id` | invoice `customerNumber` | `SoldToParty` |
  | `country` | invoice `sellToCountry` | (none) |

  Migration `0002` adds the column `net_amount`, and lets a batch's checksum and size be empty until its pull ends. `source_sheet` holds the entity set (`salesInvoices`, `A_SalesOrder`) and `source_row` the line's position in the pull.
- **Watermarks** live in `ingest.source_watermark` and move forward in the same transaction that stages the batch, so a failed pull changes nothing. The filter is `gt` the watermark, its time always written in UTC with the invariant culture (a test on a machine with a Danish locale found `11.58.00` instead of `11:58:00`). A document changed in the same instant as the watermark, after the pull, would be missed. That is accepted for now and written here.
- **Paging**: the connector follows `@odata.nextLink` or `__next` unchanged until there is none, asking Business Central for 1,000 documents a page. HTTP calls use the standard resilience handler of ServiceDefaults (retries with backoff, honouring `Retry-After`, timeouts).
- **Batches** of a pull record the source name as `profile`, the first page's URL as `file_name`, and the SHA-256 and byte count of every page body read, so a pull can be audited like a file.
- **Logins**: the mock's chart holds the test logins in the Secret `erp-mock-logins`, in Git and marked test-only; Ingestion.Api's sources read the same Secret through environment variables. The connector checks at start-up that every configured source has its URLs and logins, so a missing one stops the service rather than its first pull.
- **Tests**: `tests/Erp.Mock.Tests` checks both wire formats. `tests/Ingestion.Api.Tests` runs the mock in-process (an extern alias, since both services have a `Program` class) and routes the sources' HttpClient to it: a full pull, a second pull with nothing new, a pull after an existing watermark, and a refused login that leaves the watermark.
- **The mock's data**: each F1 invoice becomes one Business Central sales invoice and one SAP sales order with the same lines. The invoice time is the change time. Cancellations (numbers starting with `C`) keep their number and negative quantities. Customer IDs, missing in the F1 data, stay missing.
- **Release**: `release.yml` builds `ingestion-api` and `erp-mock` one after the other (matrix with `max-parallel: 1`, to spare the in-cluster runner and Harbor), each committing its own chart tag. `images.ps1` heals a missing `erp-mock` image without changes: it already maps chart `erp-mock` to `src/Erp.Mock`. The rollout takes two commits: the first adds the chart with no image tag, and the release run builds the first image; the second adds the Argo CD app and Ingestion.Api's sources, so no pod waits for an image or a Secret that does not exist yet. The mock serves SAP pages of 100 orders, as SAP's own default is not published.

## Consequences

- A second .NET image to build, scan and sign on every release, and one more small pod.
- The mock imitates the formats as far as the published documents say; a real tenant may differ in details (SAP's page size, extra fields). Real ERPs are not part of this phase.
- Task 6 receives two more value formats to parse (OData v4 JSON numbers and ISO dates; OData v2 strings and `/Date()/`).

## Results

Measured on 2026-12-17 on the MacBook Pro 2011 with Kubuntu:

- 32 tests pass: 7 for the mock's two wire formats, and 25 in Ingestion.Api, of which 11 use PostgreSQL in Testcontainers; 4 of these pull from the mock running in-process. GitHub's `dotnet.yml` passed for `06e2821`.
- The tests found one bug before the first commit: the watermark's time in the filter was formatted with the machine's culture, and this machine's `en_DK` wrote `11.58.00`, so the mock refused the filter. Filter times are now written with the invariant culture.
- The mock's image is 74 MB and used 28 MB of memory serving the sample.
- Release run 50042966744 built, scanned and signed both images one after the other (`sha-06e2821-r17`); its first attempts failed only on the cluster's state after a reboot (see the Phase 2 plan's risks).
- In the cluster, through `ingestion.localhost`: a pull from `dynamics` (Business Central format) staged 688 rows from 245,686 bytes of pages, one from `sap` 688 rows from 388,099 bytes; a second `dynamics` pull asked only for changes after 11:58, the watermark, and staged 0 rows. Migration 0002 ran on the cluster's existing 3.2 million staged rows without trouble.
