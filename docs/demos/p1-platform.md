# P1 demo: from a push to a traced, signed service

About 5 minutes with talking; the script itself takes about 2.5 minutes. One command runs the whole loop and checks every stage; you show each stage in the browser while it runs. The same command is the end-to-end test of the platform.

```mermaid
flowchart LR
    gh["GitHub<br/>release.yml"] --> runner["In-cluster runner<br/>test, build, push, sign"]
    runner --> harbor[("Harbor<br/>scan, SBOM, signature")]
    runner --> git["Deploy commit<br/>values.yaml tag"]
    git --> argo["Argo CD<br/>rollout"]
    harbor --> argo
    argo --> api["/hello<br/>serves the new build"]
    api --> tempo["Grafana / Tempo<br/>the request's trace"]
```

## Before the demo

1. `pwsh deploy/k3d/up.ps1`: the cluster is healthy (seconds) or comes back (about a minute).
2. `pwsh deploy/k3d/credentials.ps1`: log in to the three UIs and keep one tab each.
   - Argo CD: http://argocd.localhost:9080 (Applications, tile view)
   - Harbor: https://harbor.localhost:9443 (Projects → tracestock → ingestion-api)
   - Grafana: https://grafana.localhost:9443 (Explore → Tempo)
3. One more tab: GitHub → Actions → Release.
4. `gh auth status` shows you are logged in.

## Run

```powershell
pwsh deploy/k3d/demo.ps1
```

| Step | The script prints | Show on screen |
|---|---|---|
| 1/7 Platform | all apps Synced and Healthy; the build `/hello` serves now | Argo CD: every tile green. http://ingestion.localhost:9080/hello shows `version` |
| 2/7 Release | the run starts | GitHub Actions: the new "Release" run |
| 3/7 CI | test, build, push, sign on `tracestock-k3d` | The run's steps; mention the runner is an unprivileged pod in the cluster |
| 4/7 Git | the new tag from the bot's deploy commit | GitHub: the commit "Deploy ingestion-api sha-…" |
| 5/7 Harbor | signature, SBOM, scan result | Harbor: the new tag with `signature.cosign` and `sbom.harbor`; the Vulnerabilities tab |
| 6/7 Argo CD | rollout done; `/hello` serves the new build | Argo CD: `ingestion-api` → the new ReplicaSet; refresh `/hello` |
| 7/7 Tempo | span count and a Grafana link | Open the link: the `GET /hello` trace; then "Logs for this trace" |

The run ends with the time taken and the old and new build tag. It stops at the first failure and says which stage failed.

## Talking points

- **Nothing manual between push and production:** Git is the only source of truth (ADR 0002); the release changes the cluster by committing to Git, never by touching the cluster (ADR 0008).
- **Supply chain:** Harbor refuses to serve an image that is unsigned or has a Critical finding; show Projects → tracestock → Configuration (ADR 0008, 0009).
- **Rebuilt from scratch in about 6 minutes:** `pwsh deploy/k3d/up.ps1 -Recreate` (ADR 0005, 0006).
- **Observability:** one trace ID links the response, the trace and the log lines (feature C8's base).

## After the demo

`git pull`: the release added a deploy commit to `main`.
