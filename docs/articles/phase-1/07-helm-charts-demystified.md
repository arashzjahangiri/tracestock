# 7. Helm Charts Demystified: Templates, Values and Helpers

*Part 7 of the series "Building a Production-Grade Platform on Your Laptop". What a Helm chart is, how a few settings become complete Kubernetes files, and how to check the result before it reaches a cluster. Explained with the real chart of a running service.*

## The problem Helm solves

In Article 2 we read the Deployment, Service and Ingress of our ingestion service: about 90 lines of YAML. Now think about what changes over the life of that service.

Every release changes the image tag. A test environment might want one replica and a production environment three. The host name differs per environment. The same labels must appear on every object, spelled exactly the same way, or the Service stops finding its pods. With plain YAML, each of these differences means another copy of the files, and every copy is a chance for one of them to drift away from the others.

Backend developers solved this problem long ago in another area: web pages. You do not write one HTML file per customer. You write a **template**, such as a Razor view or a Jinja page, and fill it with data. **Helm** applies the same idea to Kubernetes. It is a template engine that produces YAML, plus a package format, called a **chart**, for sharing those templates.

That gives Helm two roles, and this project uses both. We write our **own chart** for our service. And we install **other people's charts**, because almost every tool in the platform, from Argo CD to Grafana, is published as a Helm chart.

## How a chart turns settings into YAML

The core of Helm is one step, called **rendering**. Helm takes the templates in a chart, fills in the values, and prints plain Kubernetes YAML.

```mermaid
flowchart LR
    values["values.yaml<br/>(the settings)"] --> render{"helm template<br/>(render)"}
    templates["templates/*.yaml<br/>(YAML with gaps)"] --> render
    helpers["_helpers.tpl<br/>(shared snippets)"] --> render
    overrides["--set or extra files<br/>(per environment)"] --> render
    render --> yaml["Plain Kubernetes YAML"]
    yaml --> cluster["Cluster<br/>(applied by Argo CD)"]
```

Everything else in Helm is built around this step. Once you see that a chart is just a machine for producing YAML, the rest becomes easy to follow.

## The anatomy of a chart

A chart is a folder with a fixed layout. Here is the chart of our service, `deploy/helm/ingestion-api`:

```text
ingestion-api/
├── Chart.yaml            the chart's name and version
├── values.yaml           the default settings
└── templates/
    ├── _helpers.tpl      shared snippets, used by the other templates
    ├── deployment.yaml   the Deployment, with gaps
    ├── service.yaml      the Service, with gaps
    └── ingress.yaml      the Ingress, with gaps
```

Every file in `templates/` is rendered. Files whose names start with an underscore, such as `_helpers.tpl`, are an exception: they produce no output of their own and only hold snippets for the others.

### Chart.yaml

```yaml
apiVersion: v2
name: ingestion-api
description: TraceStock ingestion API (feature F2); a skeleton until the import endpoints land.
type: application
version: 0.1.0
```

- **`apiVersion: v2`** is the chart format of Helm 3 and later. (This project uses Helm 4.3.)
- **`name`** is the chart's name. Templates can read it as `.Chart.Name`, and ours uses it to name every object.
- **`description`** is one line for humans.
- **`type: application`** means the chart installs something. The other type, `library`, only provides helpers to other charts.
- **`version: 0.1.0`** is the version of the **chart itself**, the packaging. It is not the version of the application inside. Published charts raise it with every change. Ours is never published, so it stays at 0.1.0. The application's version lives in the image tag instead, as we will see.

### values.yaml

The values file holds every setting that may change, with its default. Here is ours:

```yaml
image:
  repository: harbor.localhost:9443/tracestock/ingestion-api
  # The CI release workflow updates this tag (task 9).
  tag: sha-19a47b2-r9

replicas: 1

ingress:
  host: ingestion.localhost

otel:
  endpoint: http://otel-collector.observability:4318
  serviceName: ingestion-api

resources:
  requests:
    cpu: 50m
    memory: 96Mi
  limits:
    memory: 256Mi
```

- **`image.repository`** and **`image.tag`** together name the image to run. They are separate because they change at different speeds: the repository never changes, while the tag changes with every release.
- **The comment** warns humans that a machine edits the next line. We come back to it later.
- **`replicas`** is the number of pods.
- **`ingress.host`** is the host name the Ingress answers to.
- **`otel`** holds the telemetry settings of Article 11.
- **`resources`** holds the CPU and memory requests and limits from Article 2, as one block.

Values are organised as a tree, and templates read them by path: `.Values.image.tag`, `.Values.ingress.host`. Grouping related settings, as `image` and `otel` are grouped here, keeps a growing file readable.

## Templates: YAML with gaps

A template is a YAML file with gaps written in double curly braces, `{{ }}`. Helm's template language comes from the Go programming language, but you only need a handful of its features. Here is the start of `templates/deployment.yaml`:

```yaml
apiVersion: apps/v1
kind: Deployment
metadata:
  name: {{ .Chart.Name }}
  labels:
    {{- include "ingestion-api.labels" . | nindent 4 }}
spec:
  replicas: {{ .Values.replicas }}
  selector:
    matchLabels:
      {{- include "ingestion-api.selectorLabels" . | nindent 6 }}
```

- **`{{ .Chart.Name }}`** is replaced by the chart's name, `ingestion-api`. The dot at the start means "the current context": everything Helm knows while rendering. `.Chart` is the content of `Chart.yaml`, and `.Values` is the content of the values.
- **`{{ .Values.replicas }}`** is replaced by `1`, from the values file.
- **`include "ingestion-api.labels" .`** inserts a snippet defined in `_helpers.tpl`. The `.` at the end passes the current context to the snippet, so the snippet can read the values too.
- **`| nindent 4`** is a **pipe**: the output of the left side becomes the input of the right side, like the pipe in a shell. `nindent 4` starts a new line and indents every line by four spaces. YAML depends on indentation, so this matters: the labels must line up exactly under `labels:`.
- **`{{-`** with a dash removes the whitespace and line break before the gap. Without it, the output would contain an empty line where the template line was.

A little further down, the container section shows three more features:

```yaml
      containers:
        - name: api
          image: "{{ .Values.image.repository }}:{{ .Values.image.tag }}"
          env:
            - name: Build__Version
              value: {{ .Values.image.tag | quote }}
          resources:
            {{- toYaml .Values.resources | nindent 12 }}
```

- **`image: "{{ ... }}:{{ ... }}"`** joins two values with a colon, to produce the full image name.
- **`{{ .Values.image.tag | quote }}`** puts the value in quotes. This avoids a classic YAML trap: a tag such as `1.10` or `true` would otherwise be read as a number or a boolean, not as text.
- **`toYaml .Values.resources | nindent 12`** copies a whole block from the values into the output, converted back to YAML and indented by twelve spaces. The template does not need to know which fields the block contains. If someone adds a CPU limit to the values, the template passes it through unchanged.

The Service and the Ingress templates use the same few features. Once you can read these lines, you can read most charts.

## Helpers: write it once

The labels appear on the Deployment, on its pods, on the Service and on the Ingress. If each template spelled them out, a typo in one place would quietly break the link between objects. So the chart defines them once, in `templates/_helpers.tpl`:

```text
{{/* Selector labels: stable for the life of the Deployment, so only the name. */}}
{{- define "ingestion-api.selectorLabels" -}}
app.kubernetes.io/name: {{ .Chart.Name }}
{{- end }}

{{/* Common labels for every resource of the chart. */}}
{{- define "ingestion-api.labels" -}}
{{ include "ingestion-api.selectorLabels" . }}
app.kubernetes.io/part-of: tracestock
app.kubernetes.io/version: {{ .Values.image.tag | quote }}
{{- end }}
```

- **`{{/* ... */}}`** is a comment. It never appears in the output.
- **`define "ingestion-api.selectorLabels"`** starts a named snippet, and **`end`** closes it. Names are prefixed with the chart's name by convention, because snippets are shared between a chart and the charts inside it, and two charts could otherwise both define `labels`.
- **The selector labels** contain only the name. As Article 2 explained, a Deployment's selector can never change after creation, so it must not include anything that changes, such as the version.
- **The common labels** include the selector labels, and add `part-of` and `version`. Including one snippet in another keeps the name label in exactly one place.

Every template uses `labels` for its metadata, and the Deployment and Service use `selectorLabels` to find pods. If the naming scheme ever changes, it changes in one file.

## Rendering: see the output before the cluster does

Because a chart is a machine that produces YAML, you can run that machine on your own computer and look at the result. That is the single most useful habit with Helm:

```bash
helm template ingestion-api deploy/helm/ingestion-api
```

- **`helm template`** renders the chart and prints the YAML. It needs no cluster, and it changes nothing.
- **`ingestion-api`** is the release name, which some charts use in object names.
- The last argument is the chart folder.

The full output is the YAML we read in Article 2. To see what a different setting would do, override values on the command line:

```bash
helm template demo deploy/helm/ingestion-api --set replicas=3 --set image.tag=sha-test
```

Here are the lines of the real output that changed:

```text
  replicas: 3
          image: "harbor.localhost:9443/tracestock/ingestion-api:sha-test"
    app.kubernetes.io/version: "sha-test"
```

- **`--set replicas=3`** overrides one value. Paths use dots, as in `image.tag`.
- One change to `image.tag` reached three places at once: the image, the version label on every object, and the `Build__Version` environment variable. That is the point of templates.
- For more than a couple of overrides, put them in a file and pass `-f my-values.yaml`. Later files override earlier ones, and `--set` overrides all files.

Helm also has a built-in checker:

```bash
helm lint deploy/helm/ingestion-api
```

```text
==> Linting deploy/helm/ingestion-api
[INFO] Chart.yaml: icon is recommended

1 chart(s) linted, 0 chart(s) failed
```

`helm lint` renders the chart and checks it for common mistakes: missing fields, invalid YAML, broken templates. The one note here is harmless: an icon only matters for charts shown in a public catalogue.

## Releases, and who installs the chart

With the plain Helm command line, you install a chart into a cluster with `helm install`, and Helm records it as a **release**: a named installation with a history. `helm upgrade` moves a release to new values, and `helm rollback` returns to an earlier version from that history.

This project uses that mechanism only for the bootstrap: OpenTofu installs Argo CD and its root application as two Helm releases (Article 6). Everything else is installed by Argo CD, and Argo CD uses Helm differently. It only **renders** the chart, like `helm template`, and then applies the resulting YAML itself, comparing it with the cluster as it does for any other files. That is why `helm list --all-namespaces` shows only four releases: those two, plus `traefik` and `traefik-crd`, which k3s installs for itself. Our service and the rest of the platform are not among them. The history and rollback come from Git instead (Article 8).

## Using someone else's chart

Most of the platform consists of charts written by others. Here is how the monitoring stack is installed. This is an Argo CD Application, which Article 8 explains fully; for now, look at the `sources` part:

```yaml
spec:
  sources:
    - repoURL: https://prometheus-community.github.io/helm-charts
      chart: kube-prometheus-stack
      targetRevision: 94.5.0
      helm:
        releaseName: kps
        valueFiles:
          - $values/deploy/gitops/platform/observability/kube-prometheus-stack.yaml
    - repoURL: git@github.com:arashzjahangiri/tracestock.git
      targetRevision: main
      ref: values
```

- **`repoURL`** with **`chart`** names a chart in a public **chart repository**: a web server that hosts packaged charts and an index of them.
- **`targetRevision: 94.5.0`** pins the chart's version. An unpinned chart can change under you on any day.
- **`releaseName: kps`** is the release name, which this chart uses as a prefix for object names. A short name keeps those names readable.
- **`valueFiles`** passes our settings to the chart. The path starts with **`$values`**, which refers to the second source below it.
- **The second source** is our own Git repository, given the name `values` by **`ref: values`**. It provides no files to install, only the values file.

This pattern keeps a clean separation. The chart's code comes from its authors, at a pinned version. Our decisions, all of them, live in one values file in our repository, where they are reviewed like any other change.

## How a release changes exactly one line

Here is the payoff of putting the image tag in `values.yaml`. When the build pipeline (Article 15) has built and signed a new image, it deploys it by editing one line. This is the step in `.github/workflows/release.yml`:

```bash
sed -i "s/^  tag: .*/  tag: $tag/" "$CHART_VALUES"
```

- **`sed -i`** edits a file in place.
- **`s/^  tag: .*/  tag: $tag/`** replaces the line that starts with two spaces and `tag:` with the same line holding the new tag. The two spaces make it match `image.tag`, not some other `tag` key.
- **`$CHART_VALUES`** is the path of our values file.

The pipeline then commits the change. Here is a real commit made by the pipeline, shown with `git show`:

```text
f0b47a9 github-actions[bot] Deploy ingestion-api sha-19a47b2-r9

 deploy/helm/ingestion-api/values.yaml | 2 +-

   image:
     repository: harbor.localhost:9443/tracestock/ingestion-api
     # The CI release workflow updates this tag (task 9).
-    tag: sha-75ba3be-r8
+    tag: sha-19a47b2-r9
```

One line changed in one file. Argo CD notices the commit, renders the chart with the new value, and the image, the version labels and the version variable all change together.

```mermaid
flowchart LR
    ci["Release pipeline"] -->|"sed: change tag"| values["values.yaml in Git"]
    values -->|"new commit"| argo["Argo CD"]
    argo -->|"helm template"| yaml["Rendered YAML<br/>(new image, new labels)"]
    yaml -->|"apply the difference"| k8s["Rolling update<br/>in the cluster"]
```

## What went wrong while building this project

**A chart that gave a different answer each time.** The Grafana chart has a convenient feature: if you do not provide an admin password, it generates a random one while rendering. That is harmless with `helm install`, which renders once. Argo CD, however, renders charts again and again, for example whenever its cache expires or someone asks it to refresh. Each render produced a new random password. Argo CD saw that the Secret in the cluster no longer matched the rendered one and applied the new password. The Grafana pod carries a checksum of that Secret, so the pod was replaced, and everybody was logged out.

The project measured the damage: Grafana's Deployment reached **revision 17 in one day**, all without a single real change. The Harbor chart had the same flaw with its internal secrets. The fix, shown in Article 6, is to create the passwords once with OpenTofu and tell each chart to use that existing Secret. Since then, forcing a full refresh leaves Grafana on the same revision.

The rule we took from it applies to every chart you write or use: **rendering must be deterministic**. The same values must always produce the same YAML. Anything random, and anything based on the current time, belongs outside the chart.

**Labels in one place, not four.** The `ingestion-api.selectorLabels` helper exists for the reason given in Article 2: a Deployment's selector cannot change. Putting the version label into the selector would make every second release fail. Keeping the selector labels in their own helper, with a comment that says why, protects the next person who edits the chart from that mistake.

## Try it yourself

Helm can create a starter chart for you, which is a good way to see a larger set of features. No cluster is needed. Run the commands in the toolbox shell from Article 4, unless you have installed `helm` yourself:

```bash
helm create mychart
helm template demo mychart
helm template demo mychart --set replicaCount=2 | grep replicas
helm lint mychart
```

- **`helm create mychart`** writes a complete example chart, with a Deployment, Service, Ingress, helpers and comments, into the folder `mychart`.
- **`helm template demo mychart`** renders it with the default values. Read the output next to the templates to see where each line comes from.
- **`--set replicaCount=2`** overrides one value. The starter chart calls it `replicaCount`; open `mychart/values.yaml` to see the names.
- **`helm lint`** checks the chart. It ends with `1 chart(s) linted, 0 chart(s) failed`; the `[INFO] Chart.yaml: icon is recommended` line above it is advice, not an error.

A good exercise is to delete most of the starter chart until it looks like ours: three templates and one helper file. You will understand every remaining line.

## Summary

- **Helm** is a template engine for Kubernetes YAML and a package format, the **chart**.
- A chart has **`Chart.yaml`** (the chart's identity), **`values.yaml`** (the settings) and **`templates/`** (YAML with gaps).
- Templates read **`.Values`** and **`.Chart`**, use **pipes** such as `quote`, `toYaml` and `nindent`, and share snippets through **helpers** defined with `define` and used with `include`.
- **`helm template`** renders a chart without a cluster. Look at the output before the cluster does, and check charts with **`helm lint`**.
- In this project, Argo CD **renders** charts and applies the YAML itself, and a release is a **one-line change** to `values.yaml`.
- Other people's charts are used at a **pinned version**, with **our values** kept in our repository.
- **Rendering must be deterministic**: the same values must always produce the same YAML.

## Next

We have mentioned Argo CD in every article so far. In the next article it gets its own: how it watches a Git repository, why the platform is organised as an "app of apps" with sync waves, and what really happens in the minute between a commit and a running pod.
