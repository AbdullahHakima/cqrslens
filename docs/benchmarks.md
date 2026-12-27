# Profiling, Benchmarks & Production Case Study

> **Tool naming:** **Noctua** (codename & CLI command `cqrslens`).

## Stage Profiling (`--profile`)

Every analysis records wall time and allocated bytes for each pipeline stage. Pass `--profile` to print the breakdown to `stderr` without altering the generated report:

```bash
cqrslens samples/SampleShop --profile -o ARCHITECTURE.md
```

```text
Profile (text): 11 ms, 0.7 MB allocated
  Read sources                           ...
  Parse sources                          ...
  Scan shapes                            ...
  Scan: ApplyScan                        ...
  Scan: EF model                         ...
  Deep: handler slices                   ...
  Deep: api entrypoints                  ...
```

- `Scan:` and `Deep:` rows break down their parent phase and are **not** additive with the parent row.
- `--generated-at` pins the report timestamp and intentionally reports `0 ms` elapsed for byte-reproducible golden files while keeping allocation totals visible.

## Benchmark Harness (`scripts/benchmark.ps1`)

For repeatable warm and cold-process measurements, run [`scripts/benchmark.ps1`](../scripts/benchmark.ps1):

```powershell
# SampleShop, both scanners
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/benchmark.ps1

# Stable warm numbers plus five cold processes
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/benchmark.ps1 `
  -Mode both -Warmup 3 -Iterations 20 -Cold 5

# Deterministic 400-slice synthetic solution
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/benchmark.ps1 `
  -Generate 400 -Mode text -Iterations 10 -Cold 3
```

The script builds the Release harness once, writes timestamped JSON results under `artifacts/bench/results/`, and reports:
- **Warm**: one process with JIT and caches warmed, followed by `-Iterations` measured scans.
- **Cold process**: a fresh process per sample with no warmup, capturing first-call JIT overhead.
- `-Generate N` creates a deterministic 4-project synthetic solution under `artifacts/bench/synth-N` with requests, handlers, validators, notifications, endpoints, entities, and one `DbContext` (`-Force` regenerates it) and verifies shape-count consistency across runs.

You can also invoke the benchmark project directly in CI or a profiler:

```bash
dotnet run --project benchmarks/CqrsLens.Benchmarks -c Release -- \
  samples/SampleShop --mode both --warmup 3 --iterations 10

dotnet run --project benchmarks/CqrsLens.Benchmarks -c Release -- \
  --generate 400 --mode text --json
```

### Measure report generation

Use the Release build to time rendering without a filesystem scan. The harness constructs
one model before timing, with a different handler for each event. It measures the public
Mermaid map, Markdown report and HTML report separately.

```bash
dotnet build benchmarks/CqrsLens.Benchmarks -c Release
bench=benchmarks/CqrsLens.Benchmarks/bin/Release/net8.0/CqrsLens.Benchmarks.dll
dotnet "$bench" --render-notifications 1000 --warmup 2 --iterations 9 --json
```

At 1,000 events the full diagram exceeds the 400-edge display limit. The public map
still includes every edge. The reports show an omission notice and all 1,000 table rows.
Use `--render-notifications 100` to exercise a smaller, visible diagram.

For a separate scanner measurement, generate a fixed corpus once and reuse the same path.
After generation, run once with the cache disabled and once with the default cache enabled.
Both commands warm up the JIT before collecting measurements.

```bash
dotnet "$bench" --generate 1600 --generate-only
CQRSLENS_DISABLE_CACHE=1 dotnet "$bench" artifacts/bench/synth-1600 --mode both --warmup 2 --iterations 5 --json
dotnet "$bench" artifacts/bench/synth-1600 --mode both --warmup 2 --iterations 5 --json
```

Compare median elapsed time and allocated bytes under identical settings. Rendering timings
exclude scanning, CLI startup and disk writes.

### Representative Release Results

Measured in Release on one Windows machine (`.NET SDK 10.0.400`):

| Fixture | Mode | Warm median | Warm allocation | Cold process |
| --- | --- | ---: | ---: | ---: |
| SampleShop | text | 10.4 ms | 0.65 MB | 148 ms |
| SampleShop | roslyn | 28.9 ms | 1.56 MB | 805 ms |
| Synthetic 200 slices | text | 222.7 ms | 37.0 MB | 353 ms |
| Synthetic 400 slices | text | 319.3 ms | 74.1 MB | 559 ms |

On the 400-slice fixture, optimization passes lowered repeated warm medians from roughly `610 ms` / `190 MB` down to `270–400 ms` / `74–77 MB` (best observed median `272 ms`). Absolute numbers vary with hardware, GC state, and concurrent load; use the benchmark script rather than single ad-hoc runs.

---

## Production Case Study: El-Hakim Backend

To test Noctua (`cqrslens`) outside tidy toy samples, it was run against a real production API (the El-Hakim blog backend: **8 projects, 295 files**). See the full generated reports:
- Markdown: [`docs/elhakim-output/ARCHITECTURE.md`](elhakim-output/ARCHITECTURE.md)
- HTML portal: [`docs/elhakim-output/ARCHITECTURE.html`](elhakim-output/ARCHITECTURE.html)

| Metric | Count |
| --- | ---: |
| Projects | 8 |
| Requests (commands + queries) | 63 |
| Handlers | 63 |
| Validators | 9 |
| Pipeline behaviors | 1 |
| DbContexts | 1 (21 DbSets) |

### Key Findings Caught

- **Same-named command disambiguation**: Two separate features each defined a `TogglePostLikeCommand` (`Likes` and `Posts`). Noctua kept both contracts and handlers distinct:

| Request | Type | Response | Handler | Project |
| --- | --- | --- | --- | --- |
| TogglePostLikeCommand | Command | LikeStatusDto | TogglePostLikeCommandHandler | ElHakim.Application |
| TogglePostLikeCommand | Command | bool | TogglePostLikeCommandHandler | ElHakim.Application |

- **Actionable checks in 508 ms**: The scan finished in **508 ms** and surfaced **0 errors, 38 warnings** — 33 `CommandWithoutValidator` warnings, 1 `OrphanValidator`, and 4 `UnreachableRequest` warnings for requests with no production dispatch call site:

```text
- ⚠️ Warning CommandWithoutValidator — Command `ElHakim.Application.Features.Likes.Commands.TogglePostLike.TogglePostLikeCommand` has no validator.
- ⚠️ Warning CommandWithoutValidator — Command `ElHakim.Application.Features.Auth.Commands.RefreshToken.RefreshTokenCommand` has no validator.
```
