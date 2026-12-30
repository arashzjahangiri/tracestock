# 11. Observability 101: Metrics, Logs and Traces with OpenTelemetry

*Part 11 of the series "Building a Production-Grade Platform on Your Laptop". How a service reports what it is doing in one open standard, how one collector sends each kind of record to its own store, and how a trace ID in a response leads you straight to that request in Grafana.*

## "It is slow" is not a bug report

A user tells you that the service was slow at about ten past three. On your laptop you would attach a debugger. On a cluster you cannot: the request is over, and the pod that served it may already be gone.

So the service has to leave records behind, all the time, in a place you can search later. Being able to understand what a running system did from the records it leaves is called **observability**. This article builds it for our platform.

## Three signals

The records come in three kinds, usually called the **three signals**. Each one answers a different question.

- **Metrics** are numbers over time: requests per second, the share that failed, memory in use. They answer "how many, how fast, how often?". They are cheap to store, and they tell you **that** something is wrong, but rarely **why**.
- **Logs** are text events: "Application started", "Order 42 rejected: unknown product". They answer "what exactly happened?". You already write these in every service with `ILogger`.
- **Traces** follow one request on its journey. They answer "where did this request spend its time?".

A **span** is one step of work with a start time and a duration, such as "handle `GET /hello`" or "call the database". Spans nest like frames on a call stack. All the spans of one request form a **trace**, identified by a **trace ID**: a 32-character hexadecimal string such as `c2ea337fde9f1ecfb030d6d1fcaabaa1`. When one service calls another, it passes the trace ID in an HTTP header, so both services' spans join the same trace.

The trace ID also connects the signals. A log line written during a request carries its trace ID, so you can jump from a slow trace to its logs, or from an error in the logs to its trace.

## OpenTelemetry: one standard for all three

Every monitoring product used to have its own library and format, so switching products meant changing every service. **OpenTelemetry**, or **OTel**, is an open standard that fixes this. It has three parts:

- **SDKs**, libraries for each language (including .NET), that produce metrics, logs and traces in one way.
- **OTLP**, the OpenTelemetry Protocol: one wire format for sending all three signals. It runs over gRPC on port 4317, or over plain HTTP on port 4318.
- The **Collector**, a separate program that receives OTLP, processes it, and forwards each signal to wherever it should be stored.

The Collector is the key idea for a platform. Every service sends everything to one address, the Collector's. Which database stores the traces, on the laptop or at a cloud vendor, is the Collector's business. To change a store, you change one file, not every service.

## The stack in this project

OpenTelemetry produces and moves the records. It does not store them or show them. For that, the project uses four open-source tools, all running in the `observability` namespace:

- **Tempo** stores traces.
- **Loki** stores logs.
- **Prometheus** stores metrics.
- **Grafana** is the web interface that queries all three.

Here is how the records flow:

```mermaid
flowchart LR
    api["ingestion-api<br/>(OTel SDK)"] -->|"OTLP over HTTP<br/>port 4318"| col["OTel Collector<br/>otel-collector.observability"]
    col -->|"traces"| tempo["Tempo"]
    col -->|"logs"| loki["Loki"]
    col -->|"metrics"| prom["Prometheus"]
    tempo --> graf["Grafana<br/>grafana.localhost:9443"]
    loki --> graf
    prom --> graf
```

Each part is a Helm chart from its project's public repository, installed by Argo CD with the two-source pattern of Article 7: the chart comes from the public repository, and the values file comes from our Git repository. The Application files live in `deploy/gitops/apps/`, and the values in `deploy/gitops/platform/observability/`:

- **`kube-prometheus-stack`** version 94.5.0 installs Prometheus and Grafana together, in sync wave 2.
- **`loki`** version 21.6.6, wave 2.
- **`tempo`** version 3.2.1, wave 2.
- **`opentelemetry-collector`** version 0.184.3, in wave 3, because it sends to the stores of wave 2 (Article 8 explained waves).

This stack is the platform's biggest memory user, about 1.4 GB of the 2.4 GB all pods used at the end of Phase 1, so every store below runs as one pod with short retention. Let us read the four values files.

## The Collector, line by line

This is `deploy/gitops/platform/observability/otel-collector.yaml`, shortened only at the end:

```yaml
# One OTLP endpoint for every service: traces to Tempo, logs to Loki, metrics to Prometheus.
# Services send to otel-collector.observability:4317 (gRPC) or :4318 (HTTP).
mode: deployment
fullnameOverride: otel-collector

image:
  repository: otel/opentelemetry-collector-contrib

config:
  receivers:
    jaeger: null
    zipkin: null
    prometheus: null
    otlp:
      protocols:
        grpc:
          endpoint: 0.0.0.0:4317
        http:
          endpoint: 0.0.0.0:4318
  exporters:
    otlp_grpc/tempo:
      endpoint: tempo.observability:4317
      tls:
        insecure: true
    otlp_http/loki:
      endpoint: http://loki.observability:3100/otlp
    prometheusremotewrite:
      endpoint: http://kps-prometheus.observability:9090/api/v1/write
      resource_to_telemetry_conversion:
        enabled: true
  service:
    pipelines:
      traces:
        receivers: [otlp]
        processors: [memory_limiter, batch]
        exporters: [otlp_grpc/tempo]
      logs:
        receivers: [otlp]
        processors: [memory_limiter, batch]
        exporters: [otlp_http/loki]
      metrics:
        receivers: [otlp]
        processors: [memory_limiter, batch]
        exporters: [prometheusremotewrite]

ports:
  jaeger-compact:
    enabled: false
  # ... the other Jaeger and Zipkin ports, also disabled
```

- **The comments** name the one address every service uses: a Service name plus a namespace, as in Article 2.
- **`mode: deployment`** runs the Collector as an ordinary Deployment: one central pod that services send to.
- **`fullnameOverride: otel-collector`** fixes the Service name, so the address is exactly `otel-collector`.
- **`image.repository`** chooses the **contrib** build of the Collector, the build that includes the Prometheus remote-write exporter used below.
- **`config`** is the Collector's own configuration. Helm merges it into the chart's default configuration.
- **`jaeger: null`**, **`zipkin: null`** and **`prometheus: null`** delete three receivers from those defaults. In Helm values, `null` means "remove this key". We send only OTLP, so there is no reason to listen for older formats.
- **`otlp`** is the receiver we keep: **`grpc`** on 4317 and **`http`** on 4318. **`0.0.0.0`** means "on every network interface of the pod", so other pods can reach it.
- **`exporters`** are the destinations. In a name like **`otlp_grpc/tempo`**, the exporter type comes before the slash and a name we choose comes after it.
- **`otlp_grpc/tempo`** sends traces to Tempo over gRPC. **`tls.insecure: true`** means unencrypted; the traffic never leaves the cluster.
- **`otlp_http/loki`** sends logs to Loki, which accepts OTLP natively on the path `/otlp`.
- **`prometheusremotewrite`** pushes metrics to Prometheus with its own push protocol, **remote write**. `kps-prometheus` is the Prometheus Service, named after the release `kps` below.
- **`resource_to_telemetry_conversion.enabled: true`** copies the **resource attributes**, which describe who sent the data (for example `service.name = ingestion-api`), onto every metric as labels. Without it you could not filter metrics by service.
- **`service.pipelines`** ties it together. A **pipeline** is one route: receivers, then processors, then exporters. There is one per signal, and they differ only in their exporter. This block is the whole routing table of the platform.
- **`memory_limiter`** and **`batch`** are **processors** from the chart's defaults. The first makes the Collector refuse data instead of running out of memory; the second groups records into fewer, larger requests.
- **`ports`** turns off the Service ports of the receivers we deleted.

## Tempo, line by line

Tempo's values in `tempo.yaml` are the shortest:

```yaml
# Tempo as one pod with local storage. Services send traces through the OTel Collector over OTLP.
# The chart's default Jaeger receivers stay on, because its Service template needs them.
tempo:
  reportingEnabled: false
  retention: 72h
  receivers:
    otlp:
      protocols:
        grpc:
          endpoint: 0.0.0.0:4317
        http:
          endpoint: 0.0.0.0:4318

persistence:
  enabled: true
  size: 5Gi
```

- **The first comment** says this chart runs Tempo as one pod that keeps traces on its own disk. Large systems split Tempo into many parts with object storage.
- **The second comment** records a trap: the chart's Service template expects its default Jaeger receivers, so, unlike in the Collector, we leave them on.
- **`reportingEnabled: false`** stops Tempo from sending anonymous usage statistics to its makers.
- **`retention: 72h`** keeps traces for three days. This is a laptop, not an archive.
- **`receivers.otlp`** opens the two OTLP ports. The Collector sends to 4317.
- **`persistence`** gives Tempo a 5 GB disk, so traces survive a pod restart.

## Loki, line by line

`loki.yaml` is longer, but most of it switches parts off:

```yaml
# Loki as one pod with filesystem storage. Logs arrive over OTLP at /otlp.
deploymentMode: Monolithic

loki:
  auth_enabled: false
  commonConfig:
    replication_factor: 1
  storage:
    type: filesystem
  schemaConfig:
    configs:
      - from: "2026-01-01"
        store: tsdb
        object_store: filesystem
        schema: v13
        index:
          prefix: index_
          period: 24h
  limits_config:
    retention_period: 72h

singleBinary:
  replicas: 1
  persistence:
    size: 5Gi

# Simple-scalable targets are off in Monolithic mode.
read:
  replicas: 0
write:
  replicas: 0
backend:
  replicas: 0

gateway:
  enabled: false
# ... chunksCache, resultsCache, lokiCanary and test, also disabled
```

- **`deploymentMode: Monolithic`** runs all of Loki in one process instead of separate readers and writers.
- **`auth_enabled: false`** turns off **multi-tenancy**, where every request must name its tenant (roughly, its customer). One laptop has one tenant.
- **`replication_factor: 1`** keeps one copy of each log line, since there is one pod.
- **`storage.type: filesystem`** stores logs on the pod's disk instead of in object storage such as S3.
- **`schemaConfig`** describes the layout on disk: **`from`** is the date it starts, **`tsdb`** and **`v13`** are the index format and schema version, and **`period: 24h`** starts a new index every day. To change the layout later, you add a second entry with a later `from` date, so old data stays readable.
- **`retention_period: 72h`** sets the same three days as Tempo.
- **`singleBinary`** is the one pod, with a 5 GB disk.
- **`read`**, **`write`** and **`backend`** with **`replicas: 0`** switch off the pods of the split mode.
- **`gateway`**, the caches, **`lokiCanary`** and **`test`** are extras for larger installations, all off.

## Prometheus and Grafana, line by line

`kube-prometheus-stack` is a large chart that installs Prometheus, Grafana and the exporters that describe Kubernetes itself. Here is our `kube-prometheus-stack.yaml`, shortened in the middle:

```yaml
# Prometheus, Grafana, kube-state-metrics and node-exporter. Release name and fullname are `kps`.
fullnameOverride: kps

alertmanager:
  enabled: false

# k3s runs these inside the k3s server process, so there is nothing separate to scrape.
kubeEtcd:
  enabled: false
# ... kubeControllerManager, kubeScheduler, kubeProxy: also disabled

prometheus:
  prometheusSpec:
    retention: 3d
    # The OTel Collector pushes OTLP metrics here.
    enableRemoteWriteReceiver: true
    # Pick up ServiceMonitors and PodMonitors from every release, not only this one.
    serviceMonitorSelectorNilUsesHelmValues: false
    podMonitorSelectorNilUsesHelmValues: false
    ruleSelectorNilUsesHelmValues: false
```

- **The first comment** lists what the chart installs. **kube-state-metrics** turns the state of Kubernetes objects (ready pods, container restarts) into metrics, and **node-exporter** does the same for the machine.
- **`fullnameOverride: kps`** gives every object the prefix `kps`, hence `kps-prometheus` in the Collector.
- **`alertmanager.enabled: false`** leaves out the part that sends alerts by mail or chat. Nobody is on call for a laptop.
- **`kubeEtcd`** and the three lines after it are off because k3s runs those parts inside its single server process. The chart would look for separate pods and report them as down.
- **`retention: 3d`** keeps metrics for three days, like the other stores.
- **`enableRemoteWriteReceiver: true`** is the important line. Prometheus normally **pulls** metrics: every few seconds it reads an HTTP endpoint on each target. This setting also lets it accept **pushed** metrics on `/api/v1/write`, which is how the Collector delivers ours.
- **The three `...NilUsesHelmValues: false` lines** widen what Prometheus looks for. A **ServiceMonitor** or **PodMonitor** is a small object that says "please scrape this Service" or "this pod". By default, Prometheus accepts only those from its own release; with these lines, it accepts them from every chart.

The rest of the file configures Grafana:

```yaml
grafana:
  # Fixed login from OpenTofu (deploy/tofu/grafana.tf) and a disk for sessions and UI-made dashboards.
  admin:
    existingSecret: grafana-admin
  persistence:
    enabled: true
    size: 1Gi
  ingress:
    enabled: true
    ingressClassName: traefik
    annotations:
      cert-manager.io/cluster-issuer: tracestock-ca
    hosts:
      - grafana.localhost
    tls:
      - secretName: grafana-tls
        hosts:
          - grafana.localhost
  additionalDataSources:
    - name: Loki
      uid: loki
      type: loki
      url: http://loki.observability:3100
      jsonData:
        derivedFields:
          - name: TraceID
            matcherType: label
            matcherRegex: trace_id
            datasourceUid: tempo
            url: "$${__value.raw}"
    - name: Tempo
      uid: tempo
      type: tempo
      url: http://tempo.observability:3200
      jsonData:
        tracesToLogsV2:
          datasourceUid: loki
          filterByTraceID: true
        serviceMap:
          datasourceUid: prometheus
```

- **`admin.existingSecret: grafana-admin`** uses the password OpenTofu generated once (Article 6), not a new one on every render (Article 7).
- **`persistence`** gives Grafana a 1 GB disk for login sessions and dashboards made in the web page.
- **`ingress`** publishes Grafana at `grafana.localhost` through Traefik, with an HTTPS certificate from our own CA, exactly as Article 10 showed.
- **`additionalDataSources`** is where Grafana learns about the stores. A **data source** is Grafana's connection to one store. The chart already adds Prometheus, with the identifier `prometheus`; we add two more.
- **`uid`** is a fixed identifier that other settings, and our scripts, use to point at a data source. The **`url`** values are the in-cluster Service addresses.
- **`derivedFields`** on Loki turns a value inside a log line into a link. **`matcherType: label`** with **`matcherRegex: trace_id`** takes the field `trace_id` from each line, and **`datasourceUid: tempo`** opens that trace in Tempo. **`url: "$${__value.raw}"`** is the query, the raw trace ID; the double `$$` stops Grafana from reading `${...}` as an environment variable.
- **`tracesToLogsV2`** on Tempo is the link back: while you look at a trace, Grafana offers a button that searches Loki for lines with the same trace ID.
- **`serviceMap.datasourceUid: prometheus`** tells Grafana where to read metrics for its service map, a drawing of which service calls which.

These two links are what make three separate stores feel like one tool.

## How the .NET service sends telemetry

Article 14 builds the service itself, so here we look only at the telemetry part. It has three pieces: configuration from the chart, setup code shared by every service, and one line in the endpoint.

The chart's `values.yaml` holds the settings, and `templates/deployment.yaml` turns them into environment variables:

```yaml
env:
  - name: OTEL_EXPORTER_OTLP_ENDPOINT
    value: {{ .Values.otel.endpoint | quote }}
  - name: OTEL_EXPORTER_OTLP_PROTOCOL
    value: http/protobuf
  - name: OTEL_SERVICE_NAME
    value: {{ .Values.otel.serviceName | quote }}
```

- **`OTEL_EXPORTER_OTLP_ENDPOINT`** is the Collector's address, `http://otel-collector.observability:4318` from the values file.
- **`OTEL_EXPORTER_OTLP_PROTOCOL: http/protobuf`** selects OTLP over HTTP, which matches port 4318.
- **`OTEL_SERVICE_NAME`**, here `ingestion-api`, becomes the `service.name` resource attribute on every record. It is the name you search for in Grafana.

These names are part of the OpenTelemetry standard, and every OTel SDK reads them, so the endpoint lives in the chart and not in the code.

The setup code is in `src/ServiceDefaults/Extensions.cs`, a shared library every TraceStock service calls with `builder.AddServiceDefaults()`. The telemetry part:

```csharp
builder.Logging.AddOpenTelemetry(logging =>
{
    logging.IncludeFormattedMessage = true;
    logging.IncludeScopes = true;
});

var openTelemetry = builder.Services.AddOpenTelemetry()
    .WithMetrics(metrics => metrics
        .AddAspNetCoreInstrumentation()
        .AddHttpClientInstrumentation()
        .AddRuntimeInstrumentation())
    .WithTracing(tracing => tracing
        .AddSource(builder.Environment.ApplicationName)
        .AddAspNetCoreInstrumentation(aspNetCore =>
            aspNetCore.Filter = context =>
                !context.Request.Path.StartsWithSegments(HealthEndpointPath)
                && !context.Request.Path.StartsWithSegments(AlivenessEndpointPath))
        .AddHttpClientInstrumentation());

// In the cluster the Helm chart sets OTEL_EXPORTER_OTLP_ENDPOINT to the OTel Collector.
if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
{
    openTelemetry.UseOtlpExporter();
}
```

- **`builder.Logging.AddOpenTelemetry`** sends everything you write with `ILogger` through OpenTelemetry, so it reaches Loki. **`IncludeFormattedMessage`** sends the finished message text, and **`IncludeScopes`** adds logging scopes as attributes.
- **`WithMetrics`** turns on ready-made metrics, called **instrumentation**, for incoming requests, outgoing `HttpClient` calls and the .NET runtime (garbage collection, thread pool).
- **`WithTracing`** does the same for spans. **`AddSource`** also collects spans our own code creates.
- **`Filter`** leaves out `/health` and `/alive`, the endpoints Kubernetes probes (Article 2). Otherwise every probe would become a trace.
- **`UseOtlpExporter()`** sends all three signals to the endpoint in the environment. The `if` lets a developer run the service locally with no Collector.

The OpenTelemetry packages are at version 1.21.0, pinned in `Directory.Packages.props`.

Finally, the endpoint in `src/Ingestion.Api/Program.cs` returns the trace ID:

```csharp
app.MapGet("/hello", (IOptions<BuildOptions> build) => new HelloResponse(
    "Hello from TraceStock ingestion",
    build.Value.Version,
    Activity.Current?.TraceId.ToString()));
```

- **`Activity`** is .NET's built-in type for a span; OpenTelemetry in .NET is built on it.
- **`Activity.Current`** is the span of the current request, started by the ASP.NET Core instrumentation.
- **`TraceId.ToString()`** gives the 32-character trace ID, or null (`?.`) if there is no span.

This is the promise from Article 2: the `traceId` in the response is the key to this exact request in Tempo.

## What happens, step by step

Here is one call to `/hello`, from the request to the screen:

```mermaid
sequenceDiagram
    participant U as curl
    participant A as ingestion-api
    participant C as OTel Collector
    participant T as Tempo
    participant G as Grafana
    U->>A: GET /hello
    A->>A: start span, new trace ID
    A-->>U: JSON with traceId
    A->>C: span, in a batch (OTLP/HTTP)
    C->>T: span (OTLP/gRPC)
    U->>G: Explore: search trace ID
    G->>T: query
    T-->>G: the trace
```

1. **The request arrives** through Traefik, as in Article 2.
2. **The ASP.NET Core instrumentation starts a span** named `GET /hello` with a new trace ID, because none came with the request.
3. **Our handler reads the trace ID** and puts it in the JSON response.
4. **The span closes** with its duration, method, route and status code. The request metrics are updated too.
5. **The SDK sends the span in the background**, in a batch, to the Collector on port 4318. The user never waits for telemetry.
6. **The Collector's traces pipeline** sends it on to Tempo on port 4317. Logs and metrics take their own pipelines to Loki and Prometheus.
7. **You search for the trace ID in Grafana**, which asks Tempo and shows the span on a timeline.
8. **Log lines written during the request** carry the same `trace_id`, so Grafana can find them in Loki.

## Grafana: data sources and Explore

Open `https://grafana.localhost:9443` and log in as `admin`. The password is printed by `pwsh deploy/k3d/credentials.ps1 grafana`, which reads it from the `grafana-admin` Secret.

Under **Connections, Data sources** you see the three stores. **Explore** is the page for ad-hoc questions: you choose a data source at the top, write a query in its language, and run it.

- **Tempo** accepts a trace ID directly, or a **TraceQL** query that searches by attributes. Paste the `traceId` from a `/hello` response to get its trace.
- **Loki** uses **LogQL**. Every query starts with a **stream selector** in curly braces: `{service_name="ingestion-api"}`. Loki turns `service.name` into the label `service_name`, because labels cannot contain dots. A log line with a `trace_id` shows a link to Tempo.
- **Prometheus** uses **PromQL**. The **Metrics browser** lists the metric names that exist; our service's HTTP metrics start with `http_server`.

## What went wrong while building this project

**"No data" in Grafana Explore.** Opening Explore showed "No data", and it looked as if the telemetry never arrived. Nothing was broken. Explore opens with an **empty query**, and an empty query asks for nothing. Every data source needs a query: a trace ID in Tempo, a stream selector such as `{service_name="ingestion-api"}` in Loki, a metric name in Prometheus. Before you debug a pipeline, make sure you have actually asked it a question.

**About 1,700 useless log lines per hour.** The first version of the service, committed on 8 December, had no `appsettings.json`, so every log category was written at `Information`. Kubernetes calls `/health` and `/alive` every 10 seconds, and for each call ASP.NET Core wrote four lines: "Request starting", "Executing endpoint", "Executed endpoint" and "Request finished". The project's notes put it at about 1,700 lines per hour from one idle service, all of it shipped into Loki, burying the real log lines.

The traces were already clean, because of the `Filter` above. The logs needed one setting. The commit "Add appsettings with framework log level", later the same day, added `src/Ingestion.Api/appsettings.json`:

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "Microsoft.AspNetCore": "Warning"
    }
  },
  "AllowedHosts": "*"
}
```

- **`"Default": "Information"`** keeps our own log lines at `Information`.
- **`"Microsoft.AspNetCore": "Warning"`** raises the bar for every category starting with `Microsoft.AspNetCore`, where the four request lines come from. They are `Information`, so they are dropped; framework warnings and errors still come through.

After the next deploy, Loki received zero lines per minute from the probes. Nothing was lost: request timings live in the traces and metrics. (The file has since gained more sections, such as `Build`, explained in Article 14.)

**Grafana restarted in a loop after a reboot.** On the laptop with a spinning hard disk, Grafana sat in `CrashLoopBackOff` after a restart, and `up.ps1` stopped with "Apps not ready". Its log showed a normal start, still busy with database migrations and plugin loading, and then it was gone. `kubectl describe pod` explained why: `Liveness probe failed: connection refused`, then `Container grafana failed liveness probe, will be restarted`. The chart waits 60 seconds and then allows 10 failed checks, 10 seconds apart. That is under three minutes, and on a slow disk, with every other pod starting at the same time, Grafana needed longer before it listened on port 3000. Every restart began the slow start from zero. Commit `4dd3cfe` adds this to the `grafana:` block of `kube-prometheus-stack.yaml`:

```yaml
  livenessProbe:
    failureThreshold: 30
```

Helm merges this into the chart's own probe, so the path, the 60 second delay and the 10 second interval stay. Only the number of failures allowed changes, which gives about six minutes. Article 12 shows the same lesson with Harbor's database: **a liveness probe must allow for the slowest start you will really see**, or it causes the outage it is meant to fix.

## Try it yourself

With the platform running, call the service and keep its trace ID:

```bash
curl http://ingestion.localhost:9080/hello
```

Copy the `traceId` from the answer. Then get Grafana's password:

```bash
pwsh deploy/k3d/credentials.ps1 grafana
```

It runs `kubectl` in the toolbox container to read the `grafana-admin` Secret, so on a slow disk it can take a minute.

Ask Tempo for the trace through Grafana, the same way the project's demo script `deploy/k3d/demo.ps1` checks it (replace the two placeholders):

```bash
curl -s --resolve grafana.localhost:9443:127.0.0.1 -u admin:<password> \
  https://grafana.localhost:9443/api/datasources/proxy/uid/tempo/api/v2/traces/<traceId>
```

- **`--resolve`** sends the name to 127.0.0.1, where the cluster's HTTPS port listens. On Windows, add `--ssl-no-revoke` (Article 10).
- **`/api/datasources/proxy/uid/tempo`** asks Grafana to forward the request to the data source with uid `tempo`, using Grafana's login.
- The answer is the trace as JSON, with your `GET /hello` span inside. If it is only `{"trace":{},"metrics":{}}`, the spans have not arrived yet: they are sent in batches, so wait a few seconds and ask again.
- Inside the JSON, `traceId` looks different from the ID you pasted, for example `PwdzH6lnwds3qnGAeJanjQ==`. It is the same 16 bytes, written in base64 instead of hex.

Then do the same in the web page: in **Explore**, paste the trace ID into **Tempo**; run `{service_name="ingestion-api"}` in **Loki** (and once with an empty query, to see "No data" for yourself); look for `http_server` names in the **Prometheus** Metrics browser.

Finally, check that the probes no longer flood the logs. Look at the last ten minutes of a pod that started earlier than that; the probes ran about 120 times in that window:

```bash
kubectl -n tracestock logs deploy/ingestion-api --since=10m
```

You see no request lines from the probes. You do see a few lines like `info: Polly[3] Execution attempt ... Result: '200'`, about one a minute. They come from the service's own exports to the Collector: the shared service defaults add a retry handler (the Polly library) to every HTTP client, the exporter's client included, and it logs each attempt at `Information`. Adding `"Polly": "Warning"` to `appsettings.json` would hide them the same way.

## Summary

- **Observability** rests on three **signals**: **metrics** (numbers over time), **logs** (text events) and **traces** (one request's journey, made of **spans**).
- **OpenTelemetry** is the open standard for all three. Services speak **OTLP** to one **Collector**, which routes each signal to its store through its own **pipeline**.
- **Tempo** stores traces, **Loki** logs, **Prometheus** metrics (pushed with **remote write**), and **Grafana** queries all three. Each runs as one pod with three days of retention.
- Grafana's **data sources** for Loki and Tempo are linked both ways by the **trace ID**, so you can jump from a log line to its trace and back.
- The .NET service reads its Collector address from standard **`OTEL_*` environment variables** set by its chart, and returns the **trace ID** in its response.
- **Explore** needs a query for every data source; an empty query shows "No data".
- Health probes should not write logs or traces: a **trace filter** and the log level **`Microsoft.AspNetCore: Warning`** keep them out.

## Next

Our service runs from an image, and that image has to come from somewhere. Until now it came from `harbor.localhost:9443`, without a word about what lives at that address. In the next article we install our own container registry, Harbor, inside the cluster, and see how it scans every image for known vulnerabilities, records what is inside it as a software bill of materials, and refuses to serve images that fail its checks.
