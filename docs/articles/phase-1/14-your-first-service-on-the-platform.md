# 14. Your First Service on the Platform: .NET, Health Probes and Hardened Pods

*Part 14 of the series "Building a Production-Grade Platform on Your Laptop". What a service needs so the platform can run it safely: a version and a trace ID in every answer, health endpoints that the cluster can ask, and a pod that is allowed to do almost nothing. With the real code of the project's first .NET service.*

**Note:** this article shows the service as it was at the end of Phase 1, at commit `010b8af`. Later work added a database, imports and Kafka, so the code on `main` is larger and some settings differ. For example, the pod now mounts a service account token, because it reads its database password from a Secret.

## The service is the smallest part

Thirteen articles in, we have a cluster, GitOps, HTTPS, observability, a private registry and build machines. All of it exists to run services, and this article finally looks at one. It is deliberately small. TraceStock's ingestion API will one day import sales and stock data. Today it has one business endpoint, `GET /hello`, which answers with a message, the version of the build that is serving it, and a trace ID. The code is about twenty lines. What makes it interesting is the contract between those twenty lines and the platform around them:

- **The service tells the platform how it feels.** Two health endpoints let Kubernetes decide when to send traffic and when to restart it.
- **The service tells you who it is.** The version and the trace ID connect a response to a build in Git and to a trace in Grafana.
- **The platform tells the service what it may not do.** The pod runs as an ordinary user, cannot write to its own files, cannot gain new powers and cannot talk to the Kubernetes API.

## Where the service lives

The service and everything that belongs to it sit in five places:

```text
src/ServiceDefaults           shared setup for every .NET service
src/Ingestion.Api             the service itself
tests/Ingestion.Api.Tests     its tests
deploy/helm/ingestion-api     its Helm chart
deploy/gitops/apps/ingestion-api.yaml   its Argo CD Application
```

`ServiceDefaults` comes from the template of **.NET Aspire**, Microsoft's tooling for distributed .NET applications: every service calls one method and gets the same telemetry, health checks and HTTP settings, so the next TraceStock services behave exactly like this one.

## The code, line by line

Here is the whole of `src/Ingestion.Api/Program.cs`:

```csharp
using System.Diagnostics;
using Microsoft.Extensions.Options;
using TraceStock.Ingestion.Api;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.Services.Configure<BuildOptions>(builder.Configuration.GetSection(BuildOptions.SectionName));

var app = builder.Build();
app.MapDefaultEndpoints();

// Skeleton endpoint that proves the pipeline end to end: the version names the build serving it,
// and the trace ID links the response to its trace in Grafana. Feature F2 replaces it.
app.MapGet("/hello", (IOptions<BuildOptions> build) => new HelloResponse(
    "Hello from TraceStock ingestion",
    build.Value.Version,
    Activity.Current?.TraceId.ToString()));

app.Run();

internal sealed record HelloResponse(string Message, string Version, string? TraceId);

public partial class Program;
```

- **`WebApplication.CreateBuilder(args)`** is the standard start of an ASP.NET Core minimal API. It reads configuration from `appsettings.json`, then environment variables, then the command line; later sources win.
- **`builder.AddServiceDefaults()`** adds the shared setup from `ServiceDefaults`: OpenTelemetry, health checks and retry settings for outgoing HTTP calls. We read it in the next section.
- **`Configure<BuildOptions>(...GetSection(...))`** binds the configuration section `Build` to a small typed class, `BuildOptions`. This is the **options pattern**.
- **`app.MapDefaultEndpoints()`** adds the two health endpoints, `/health` and `/alive`.
- **`app.MapGet("/hello", ...)`** is the business endpoint. ASP.NET passes it the options object, and it returns a record that ASP.NET turns into JSON.
- **`build.Value.Version`** is the build's version. In the cluster, it is the image tag, as we will see.
- **`Activity.Current?.TraceId`** is the ID of the trace that the current request belongs to. In .NET, an **`Activity`** is the built-in type for one step of a trace, called a **span** in OpenTelemetry (Article 11). ASP.NET starts one for every request, so the endpoint only has to read its ID. The `?.` means "if there is no current activity, return null instead of failing".
- **`record HelloResponse(...)`** declares the response shape in one line. The JSON names come out in camel case: `message`, `version`, `traceId`.
- **`public partial class Program;`** looks odd, but it has one job: it makes the `Program` class public, so the test project can name it when it starts the application in memory.

The options class, `BuildOptions.cs`, is just as short:

```csharp
// Which build is serving; the Helm chart sets Build__Version to the image tag.
internal sealed class BuildOptions
{
    public const string SectionName = "Build";

    public string Version { get; init; } = "unknown";
}
```

- **`SectionName = "Build"`** names the configuration section, so the string appears in one place.
- **`Version`** defaults to `"unknown"`. If configuration is missing entirely, the service still starts and says honestly that it does not know.

And the default configuration, `appsettings.json`:

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "Microsoft.AspNetCore": "Warning"
    }
  },
  "AllowedHosts": "*",
  "Build": {
    "Version": "local"
  }
}
```

- **`"Microsoft.AspNetCore": "Warning"`** silences ASP.NET's own per-request log lines. Article 11 told the story: the health probes alone produced about 1,700 log lines per hour before this line existed.
- **`"Build": { "Version": "local" }`** is the version when you run the service on your own machine. The cluster replaces it with an environment variable.

### Why the answer carries a version and a trace ID

The **version** answers "which build is serving me?". After a release, you call `/hello` and see the new tag, or you know the deployment has not finished. The **trace ID** answers "what happened to this request?": paste it into Grafana, and Tempo shows the trace of that exact call (Article 11). Together they let you check the whole platform from the outside, with one request.

## The shared defaults

Here is the part of `src/ServiceDefaults/Extensions.cs` that sets up the health checks:

```csharp
public const string HealthEndpointPath = "/health";
public const string AlivenessEndpointPath = "/alive";

public static TBuilder AddDefaultHealthChecks<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
{
    builder.Services.AddHealthChecks()
        .AddCheck("self", () => HealthCheckResult.Healthy(), ["live"]);

    return builder;
}

// Mapped in every environment: Kubernetes probes need them, and they return only a status word.
public static WebApplication MapDefaultEndpoints(this WebApplication app)
{
    app.MapHealthChecks(HealthEndpointPath);
    app.MapHealthChecks(AlivenessEndpointPath, new HealthCheckOptions
    {
        Predicate = check => check.Tags.Contains("live")
    });

    return app;
}
```

- **`AddHealthChecks()`** turns on ASP.NET Core's health check system. A **health check** is a small function that returns Healthy, Degraded or Unhealthy.
- **`.AddCheck("self", ...)`** registers one check, named `self`, that always returns Healthy. If the process can run this function and answer HTTP, it is alive. That is all it tests.
- **`["live"]`** gives the check a **tag**, a label used to select checks later.
- **`MapHealthChecks("/health")`** runs **every** registered check and answers `Healthy` with status 200, or `Unhealthy` with status 503 if any check fails.
- **`MapHealthChecks("/alive", ... Predicate ...)`** runs **only the checks tagged `live`**.
- **The comment** records a deliberate choice: the endpoints are mapped in every environment, production included, because Kubernetes needs them there. That is safe because they answer with a single word and reveal nothing about the service's internals.

Today both endpoints run the same single check, so they always agree. The split is there for the future: when the service gets a database, its check belongs **without** the `live` tag. Then `/health` fails when the database is unreachable, while `/alive` keeps passing. The next section explains why.

The rest of the file configures OpenTelemetry, which Article 11 explained. One part touches this article:

```csharp
.AddAspNetCoreInstrumentation(aspNetCore =>
    aspNetCore.Filter = context =>
        !context.Request.Path.StartsWithSegments(HealthEndpointPath)
        && !context.Request.Path.StartsWithSegments(AlivenessEndpointPath))
```

- **`Filter`** decides which requests get a trace. Probe calls to `/health` and `/alive` are left out, so Tempo is not filled with thousands of identical traces of Kubernetes asking "are you there?".

## Two endpoints, three kinds of probe

Article 2 introduced probes: Kubernetes calls an endpoint of the container on a schedule, and acts on the answer. There are three kinds, and each asks a different question:

- **Readiness**: "Can you take traffic now?" If not, the pod is removed from its Service, so no requests reach it. Nothing is restarted.
- **Liveness**: "Are you still working?" If not, several times in a row, the kubelet (the Kubernetes agent on each node) kills the container and starts it again.
- **Startup**: "Have you finished starting?" Until it succeeds once, the other two probes are not run. It exists for programs that take a long time to start.

Here is how our chart maps them, from `templates/deployment.yaml`:

```yaml
          readinessProbe:
            httpGet:
              path: /health
              port: http
          livenessProbe:
            httpGet:
              path: /alive
              port: http
```

- **`readinessProbe` → `/health`**: all checks. If a dependency of the service is down, the pod stops receiving traffic, which is right: it could not serve the requests anyway.
- **`livenessProbe` → `/alive`**: only the `self` check. A restart cures a stuck process, not somebody else's outage. If liveness depended on the database, a database failure would make Kubernetes restart every pod of the service again and again, each coming back to the same broken database.
- **`httpGet`** means a probe passes if the answer has an HTTP status from 200 to 399. Our endpoints answer 200 or 503, so the status code alone carries the result.
- **`port: http`** refers to the container port by its name, defined a few lines above as `containerPort: 8080`. If the port number ever changes, the probes follow.

```mermaid
flowchart LR
    kubelet["Kubelet"] -->|"readiness"| health["/health<br/>every check"]
    kubelet -->|"liveness"| alive["/alive<br/>checks tagged live"]
    health -->|"fails"| out["Pod removed from the Service<br/>(no traffic, no restart)"]
    alive -->|"fails 3 times"| restart["Container restarted"]
```

The chart sets no timings, so Kubernetes uses its defaults: a probe every 10 seconds, a timeout of 1 second, and three failures in a row before acting.

**There is no startup probe**, and that is a choice, not an oversight. This service opens its port within seconds. In Article 2 we watched a new pod fail exactly one readiness check, with `connection refused`, before it became ready. With the defaults, the liveness probe would need three failures, about 30 seconds, before it restarted the container, so a normal start is not at risk. The exception is a machine under heavy load: on the slow-disk laptop, while tests and a build ran, a node briefly stopped answering and this pod was restarted a few times before it settled. Articles 11 and 12 tell how Grafana and Harbor's database needed more patient probes for the same reason. A service that loads a large model or warms a cache for minutes would need a startup probe, or its liveness probe would kill it in the middle of starting.

The defaults are not sacred, though. Article 12 showed a 1-second timeout killing Harbor's healthy database on a slow disk. Our endpoints do no I/O, so 1 second is generous for them; a check that reads from a disk or a network needs more room.

## A pod that may do almost nothing

A container is a normal Linux process with a restricted view of the machine (Article 1), and the defaults are generous: it may run as root, write anywhere in its file system and keep a set of special Linux powers. Our service needs none of that, so the chart takes it all away. Here are the security lines of `templates/deployment.yaml`:

```yaml
    spec:
      automountServiceAccountToken: false
      securityContext:
        runAsNonRoot: true
        seccompProfile:
          type: RuntimeDefault
      containers:
        - name: api
          # ...
          securityContext:
            allowPrivilegeEscalation: false
            readOnlyRootFilesystem: true
            capabilities:
              drop: ["ALL"]
          volumeMounts:
            - name: tmp
              mountPath: /tmp
      volumes:
        - name: tmp
          emptyDir: {}
```

There are two `securityContext` blocks: the first applies to the whole **pod**, the second to one **container**.

- **`automountServiceAccountToken: false`**. Every pod runs under a **service account**, an identity inside Kubernetes. By default, Kubernetes puts a token for that identity into every container, as a file. Any code in the container can use it to call the Kubernetes API. Our service never talks to the API, so the token would only be useful to an attacker who got code execution in the pod. With this line, the file is simply not there.
- **`runAsNonRoot: true`**. The kubelet refuses to start the container if its user is root (user number 0). Our image already runs as a non-root user: the chiseled .NET base images use user 1654 (Article 1). This line turns that fact into a rule. If someone ever changed the base image to one that runs as root, the pod would fail to start with a clear error, instead of quietly running as root.
- **`seccompProfile: type: RuntimeDefault`**. **Seccomp** (secure computing mode) is a Linux kernel feature that filters **system calls**, the requests a program makes to the kernel, such as "open a file" or "load a kernel module". `RuntimeDefault` applies the container runtime's standard filter, which blocks a list of rarely needed and dangerous calls. Unless the cluster is configured otherwise, Kubernetes runs containers with no filter at all.
- **`allowPrivilegeEscalation: false`**. A Linux process can sometimes gain more rights than its parent, for example by running a program marked **setuid**, which always runs as its owner. This flag sets the kernel's "no new privileges" bit, so nothing the process starts can ever have more rights than it does.
- **`readOnlyRootFilesystem: true`**. The container's own files, the ones that came from the image, become read-only. An attacker cannot drop a tool into `/usr/bin` or change the application's DLLs. It also catches bugs: code that writes files where it should not fails at once, during development, instead of silently filling the container's disk.
- **`capabilities: drop: ["ALL"]`**. Linux splits root's powers into about forty **capabilities**, such as `NET_BIND_SERVICE` (listen on ports below 1024) or `CHOWN` (change file owners). Containers get a default set of them. Our service listens on port 8080, above 1024, and needs none, so we drop every one.
- **`volumeMounts` and `volumes` with `emptyDir`**. Many programs expect to write temporary files to `/tmp`. With a read-only root file system, that would fail. An **`emptyDir`** volume is an empty folder that Kubernetes creates when the pod starts and deletes when the pod goes away. Mounted at `/tmp`, it gives the service exactly one writable place, and nothing written there outlives the pod.

The resource settings come from `values.yaml` and complete the picture:

```yaml
resources:
  requests:
    cpu: 50m
    memory: 96Mi
  limits:
    memory: 256Mi
```

- **`requests`** reserve 50 millicores of CPU and 96 MiB of memory, so the scheduler only places the pod where that much is free (Article 2).
- **`limits.memory: 256Mi`** caps memory. A memory leak ends in a restart of this one container, instead of the whole laptop running out of memory.
- **No CPU limit**, on purpose: a CPU limit slows a service down even when the machine has idle CPU.

None of these settings adds a feature. Each one removes something the service does not use. That is the idea behind all of them, called **least privilege**: if an attacker ever takes over the process, they inherit only what the process had, and here that is very little. The image does its part too: the chiseled base contains no shell and no package manager, so even a successful attacker finds almost no tools (Article 1).

ADR 0007 records why the chart is written by hand instead of being generated from the Aspire project: every one of these fields is visible in a file, and reviewed like code. A generator would have hidden them, and the hardening would have needed overrides anyway.

## The chart and the Application for this service

Articles 7 and 8 used this chart and its Application to explain Helm and Argo CD. Here we only look at what is specific to this service. The `env` block of the Deployment connects it to the platform:

```yaml
          env:
            - name: OTEL_EXPORTER_OTLP_ENDPOINT
              value: {{ .Values.otel.endpoint | quote }}
            - name: OTEL_EXPORTER_OTLP_PROTOCOL
              value: http/protobuf
            - name: OTEL_SERVICE_NAME
              value: {{ .Values.otel.serviceName | quote }}
            - name: Build__Version
              value: {{ .Values.image.tag | quote }}
```

- **`OTEL_EXPORTER_OTLP_ENDPOINT`** is the OpenTelemetry Collector's address, `http://otel-collector.observability:4318`. `ServiceDefaults` turns on the exporter only when this variable is set, so outside the cluster the service sends telemetry nowhere.
- **`OTEL_EXPORTER_OTLP_PROTOCOL`** matches port 4318, the Collector's HTTP port, and **`OTEL_SERVICE_NAME`** is the name the service's signals carry in Grafana.
- **`Build__Version`** sets the configuration key `Build:Version`: .NET reads a double underscore in a variable name as one level of nesting, because not every system allows a colon there. The value is the image tag, so the tag Kubernetes pulled, the version labels and the answer of `/hello` all come from one line in `values.yaml`.

The Application, `deploy/gitops/apps/ingestion-api.yaml`, has three details that matter for a service:

- **`argocd.argoproj.io/sync-wave: "10"`**: the service is installed after the whole platform. It needs Harbor for its image and the Collector for its telemetry, and both are in earlier waves.
- **`destination.namespace: tracestock`** with **`CreateNamespace=true`**: the service lives in its own namespace, apart from the platform, and Argo CD creates it on a fresh cluster.
- **`selfHeal: true`**: if someone edits the Deployment by hand, for example to remove a security setting while debugging, Argo CD puts it back. The hardening in Git is the hardening in the cluster.

## The tests

The tests in `tests/Ingestion.Api.Tests/HelloEndpointTests.cs` use `WebApplicationFactory`, which starts the application in memory with an HTTP client and no network. They check the platform contract:

- `/hello` returns the message, the version `local` and a trace ID of 32 hexadecimal characters.
- Setting `Build:Version` to `sha-1234567-r9` changes the version in the answer, the same way the chart's environment variable does.
- `/health` and `/alive` both answer 200 with the word `Healthy`. If someone removed an endpoint, the probes in the cluster would get 404: without `/health` every pod would stay unready, and without `/alive` it would be restarted again and again. This test fails first.

The release pipeline runs these tests before it builds anything (Article 15).

## What happens, step by step

Here is what happens from a new tag in `values.yaml` to a pod that receives traffic:

1. Argo CD sees a new commit and renders the chart. The image tag, the version labels and `Build__Version` have all changed.
2. It applies the Deployment. The Deployment's pod template has changed, so Kubernetes creates a new ReplicaSet and one new pod, and keeps the old pod running.
3. The kubelet checks the image's user against `runAsNonRoot`, sets up the seccomp filter, drops all capabilities, mounts the root file system read-only and `/tmp` as an empty folder. No service account token is mounted.
4. The container starts. .NET reads `appsettings.json`, then the environment, so `Build:Version` becomes the image tag.
5. The kubelet starts calling `/health` and `/alive` every 10 seconds. The first readiness call may fail with `connection refused`, because the port is not open yet. The pod gets no traffic.
6. The next readiness call returns `Healthy`. The pod is added to the Service, and Traefik can route to it.
7. Kubernetes stops the old pod. From now on, `/hello` answers with the new version and a fresh trace ID for every call.
8. Probe calls are answered, but neither traced nor logged, so the telemetry stores contain only real requests.

## What went wrong while building this project

**A `Bad Gateway` right after a successful rollout.** The end-to-end demo script waits for `kubectl rollout status` to report that the new version is ready, then calls `/hello`. Once, that call failed with `Bad Gateway`. Kubernetes had done its job: the new pod was ready and the old one was being stopped. But for a moment, the ingress could still route a request to the old pod. "Rollout finished" means the Deployment is done, not that every router in front of it has caught up. The fix is in `deploy/k3d/demo.ps1`, which now asks until the new build answers:

```powershell
# Traefik can still route to the old pod for a moment after the rollout, so retry until the new build answers.
$hello = Wait-Until -TimeoutSeconds 30 -What "/hello to serve $tag" {
    $response = Get-Hello
    if ($response.version -eq $tag) { $response }
}
```

- **`Wait-Until`** runs the block repeatedly until it returns something, and fails after 30 seconds.
- **The condition is the version**, not just a successful answer. A 200 from the old pod does not count. This is the version field from the start of the article, earning its place.

**Probe calls drowned the logs.** Before `appsettings.json` lowered ASP.NET's log level, every probe call wrote four log lines, about 1,700 lines an hour from one idle service (Article 11). The lesson for a service author: probes are traffic too, and they arrive whether anyone uses the service or not. Keep them out of logs and traces, as `appsettings.json` and the `Filter` above do.

## Try it yourself

You need the .NET 10 SDK for the first part. Check out the version this article shows with `git switch --detach 010b8af`, and go back later with `git switch main`. Run the service on your own machine, from the repository root:

```bash
dotnet run --project src/Ingestion.Api --urls http://127.0.0.1:5089
```

The log shows `Now listening on: http://127.0.0.1:5089` and `Hosting environment: Production`. The first start also builds the project, so it can take a minute or two. In a second terminal:

```bash
curl -i http://127.0.0.1:5089/health
curl http://127.0.0.1:5089/alive
curl http://127.0.0.1:5089/hello
```

Here is the real output, shortened:

```text
HTTP/1.1 200 OK
Content-Type: text/plain
Cache-Control: no-store, no-cache

Healthy
Healthy
{"message":"Hello from TraceStock ingestion","version":"local","traceId":"9b3fcbf7966768c7538077219e39b004"}
```

- The health calls return status 200 and one word. The word has no newline after it, so in your terminal the next `Healthy` or your prompt continues on the same line. ASP.NET also marks the answer as not cacheable, so a health result is never served from a cache.
- `/hello` returns the version `local`, from `appsettings.json`, and a new trace ID on every call. No Collector is configured, so nothing is exported, and the service does not complain.
- Stop the service, then start it again with `Build__Version=test-1` set in the environment. `/hello` now reports `test-1`: the same mechanism the chart uses. In bash: `Build__Version=test-1 dotnet run --project src/Ingestion.Api --urls http://127.0.0.1:5089`. In PowerShell: `$env:Build__Version = 'test-1'` before `dotnet run`, and `Remove-Item Env:Build__Version` afterwards.

Run the tests:

```bash
dotnet test --solution TraceStock.slnx
```

See the hardened settings exactly as the cluster receives them, without a cluster:

```bash
helm template ingestion-api deploy/helm/ingestion-api | grep -B2 -A8 securityContext
```

This uses `helm` on your machine. Without it, run the same render with the toolbox in PowerShell: `. deploy/k3d/common.ps1`, then `Invoke-Tool helm @('template', 'ingestion-api', '/work/deploy/helm/ingestion-api') | Select-String -Context 2,8 securityContext`. `Select-String` is PowerShell's `grep`.

If the platform is running, check the real pod with the toolbox (Article 3):

```powershell
. deploy/k3d/common.ps1
Invoke-Tool kubectl @('-n', 'tracestock', 'get', 'pods', '-o', 'wide')
Invoke-Tool kubectl @('-n', 'tracestock', 'describe', 'deployment', 'ingestion-api')
```

- `get pods` shows `1/1` in the `READY` column once the readiness probe passes.
- `describe deployment` lists both probes with the default timings filled in, and the `/tmp` volume.

## Summary

- The ingestion API is about twenty lines of **minimal API** code. `/hello` returns a **version** and a **trace ID**, which connect every answer to a build and to a trace.
- The version comes from **configuration**: `appsettings.json` on your machine, the **`Build__Version`** environment variable, set to the image tag, in the cluster.
- **`ServiceDefaults`** gives every service the same OpenTelemetry setup and two health endpoints. **`/health`** runs every check, **`/alive`** only those tagged `live`.
- **Readiness** uses `/health` and controls traffic. **Liveness** uses `/alive` and controls restarts, so a failing dependency never causes a restart loop. A **startup** probe is only needed for slow starters, and this service is not one.
- The pod is **hardened** by removing what it does not use: no API token, no root, a **seccomp** filter, no privilege escalation, a **read-only root file system** with one `emptyDir` at `/tmp`, and **no capabilities**. A memory limit and requests complete it.
- Argo CD deploys the chart in **wave 10**, into its own namespace, with **self-heal**, so the hardening in Git is always the hardening in the cluster.
- "Rollout finished" does not mean every router has caught up. **Check the version**, not just the status code.

## Next

We have a service, a chart and an Application, but one line in `values.yaml` is still a promise: the image tag. Something has to build that image, test it, push it to Harbor, sign it and write the tag into Git. In the next article we build that pipeline: how the .NET SDK builds a container image without Docker, how Cosign signs it with our own key, and how a one-line commit, not a command against the cluster, deploys it.
