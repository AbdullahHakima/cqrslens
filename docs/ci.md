# CI integration

CqrsLens can produce the human report, an architecture diff against a base scan,
a sticky pull request comment, a SARIF file, GitHub Actions annotations, and a
job summary in a single scan. The same switches work locally, so CI can be
debugged with the installed tool.

## GitHub Action

```yaml
permissions:
  contents: read
  pull-requests: write     # only needed for comment-pr
  security-events: write   # only needed for upload-sarif

steps:
  - uses: actions/checkout@v4

  - uses: AbdullahHakima/cqrslens@main  # Pin a reviewed commit SHA in production
    with:
      path: src
      output: ARCHITECTURE.md
      format: md
      strict: 'true'
      baseline: cqrslens-baseline.json
      config: .cqrslens.json
      comment-pr: 'true'
      sarif-output: cqrslens-results.sarif
      upload-sarif: 'true'
      annotations: 'true'
```

By default the Action builds its own CLI from the selected Action revision with locked dependencies.
Only the tool is built. The scanned project is read as source.
Set `version` to a published NuGet version to override that default. The v1.1.0
package predates slice and TDD checks. The Action passes paths relative to
the repository root. It uploads `cqrslens-architecture-report`,
`cqrslens-architecture-diff` (when a diff is generated), and `cqrslens-sarif`
artifacts even when the strict check fails.

### Pull request architecture diff comments

Set `comment-pr: 'true'` (with `pull-requests: write` permission) to post or
update a sticky pull request comment marked with
`<!-- cqrslens-architecture-diff -->`:

- When `diff-base` is omitted on a `pull_request` workflow, the Action fetches
  `origin/$GITHUB_BASE_REF` into a temporary worktree and runs `--diff` against
  the base branch automatically.
- You can also pass an explicit `diff-base` path (either a base `ARCHITECTURE.json`
  file or a base checkout folder) and `diff-output` path (defaults to
  `cqrslens-diff.md`).
- Subsequent pushes to the same pull request update the existing CqrsLens comment
  in place rather than creating duplicate comments.

### Inputs

| Input | Default | Meaning |
| --- | --- | --- |
| `path` | `.` | Folder to scan. |
| `output` | `ARCHITECTURE.md` | Markdown/HTML/JSON report path. |
| `format` | `md` | `md`, `html`, or `json`. |
| `render` | empty | `mermaid` or `svg` for HTML diagrams; empty uses config, then `mermaid`. |
| `watermark` | empty | Optional custom watermark stamp embedded in console and generated reports. |
| `strict` | `false` | Fail on architecture-check errors; with `baseline`, only new errors. |
| `markers` | empty | Comma-separated custom request markers. |
| `handler-markers` | empty | Comma-separated handler roots for external wrapper interfaces. |
| `analysis` | empty | `text` or `roslyn`; empty uses config, then text. |
| `config` | empty | `.cqrslens.json` path; empty auto-discovers at the scan root. |
| `baseline` | empty | Baseline file for known/new matching. |
| `diff-base` | empty | Base `ARCHITECTURE.json` file or folder to diff against; auto-scanned on PRs when `comment-pr: 'true'`. |
| `diff-output` | empty | Diff report file path (`cqrslens-diff.md` when diffing is active, or `.json`). |
| `comment-pr` | `false` | Post or update a sticky pull request comment with the architecture diff. |
| `github-token` | `${{ github.token }}` | GitHub token used when `comment-pr` is `true`. |
| `sarif-output` | `cqrslens-results.sarif` | SARIF path; empty disables SARIF. |
| `upload-sarif` | `false` | Upload SARIF to GitHub code scanning. |
| `annotations` | `true` | Emit file/line annotations for new findings. |
| `slice-design` | empty | Verify a slice contract or directory. |
| `tdd-check` | empty | Check the TDD phase of a contract or directory. |
| `test-results` | empty | TRX results for the TDD check. |
| `version` | `source` | Build the selected Action revision or supply an exact NuGet version. |

Outputs: `report-path`, `sarif-path`, and `diff-path`.

### SARIF upload and permissions

`upload-sarif: 'true'` uses `github/codeql-action/upload-sarif` and requires
`security-events: write`. GitHub code scanning may require GitHub Advanced
Security for private repositories. The SARIF artifact is still produced when
upload is disabled, so another tool can consume it.

## CLI

```bash
# Optional: export a base snapshot once (or pass a base checkout folder directly to --diff)
cqrslens src -o base-architecture.json

# Scan current branch and emit report + diff + SARIF + summary + annotations
cqrslens src \
  --config .cqrslens.json \
  --baseline cqrslens-baseline.json \
  --diff base-architecture.json \
  --diff-output cqrslens-diff.md \
  --strict \
  --sarif cqrslens-results.sarif \
  --summary cqrslens-summary.md \
  --github-annotations \
  --ci-root "$GITHUB_WORKSPACE" \
  -o ARCHITECTURE.md
```

- `--diff PATH_OR_JSON` compares the current scan against a base
  `ARCHITECTURE.json` report or a base solution folder.
- `--diff-output FILE` writes the architecture diff report as PR-comment-ready
  Markdown (with `<!-- cqrslens-architecture-diff -->` and a Mermaid CQRS delta
  diagram) or as structured JSON when `FILE` ends with `.json`.
- Schema 2 includes endpoint changes in `hasChanges`, `summary.endpoints` and `endpoints`.
  Use `--legacy-diff-json` with a JSON diff output for consumers that require the original schema 1.
- `--sarif FILE` writes SARIF 2.1.0 alongside the normal report. Results include
  rule metadata, source locations, stable fingerprints and `baselineState`
  (`new` / `unchanged`) when a baseline is present.
- `--summary FILE` writes a compact Markdown summary (including the architecture
  diff headline when `--diff` is active). The Action appends the diff or summary
  to `$GITHUB_STEP_SUMMARY`; when using the CLI directly, append it yourself.
- `--github-annotations` emits workflow commands for new findings. Known
  baseline findings are omitted.
- `--ci-root DIR` rebases source paths from the scan root to the repository root,
  so `path: src` produces annotations, diff locations, and SARIF URIs like
  `src/Features/PingCommand.cs`.

Scan diagnostics remain in the full report and the summary. Strict checks still
skip when a scan is incomplete or ambiguous; new error annotations may still be
useful, but `--strict` will not fail on low-confidence data.

### Review project references that close loops

Compare matching folders in two checkouts. For example:

```bash
cqrslens src --diff ../base/src --diff-output review.md --strict
```

Under **Added project references on cycles**, read the added edge and follow the
return path. For example, an added `App → Orders` with a return path
`Orders → Billing → App` forms a loop. The report prefers a route made entirely
of unchanged edges, even over a shorter new one. **Uses other added references**
means the return path needs at least one more addition. **Already cyclic** means
the endpoints belonged to the same cyclic group in the base scan.

The table covers groups with active (not baselined) project cycle findings and
shows at most 20 added edges, sorted by relative project paths. It uses the
resolved graph rather than counting check messages. When a new cycle finding
lacks reliable edge evidence, the diff explains why instead of guessing.
Use complete, unfiltered folder scans with matching roots: solution scopes,
unresolved or conditional references, and snapshots without resolved target
paths cannot establish the same comparison.

This review aid changes only human-readable output. It does not change findings,
`--strict` exit codes, baselines, either diff JSON schema, or JSON `hasChanges`.

### Projects with the same name

Cycle checks follow explicit `ProjectReference` paths within the scan. Unique project
names keep their existing cycle labels and baseline keys. Namesakes use their
scan-relative `.csproj` paths instead. Review newly identified cycles before
updating a baseline: an old name-only label cannot safely identify a namesake.

JSON snapshots add an optional `projects[].path` to schema v1. A path change is
reported as a removal and addition; the diff does not infer renames. Unique names
still match old snapshots without paths. If a name occurs more than once in either checkout, a diff
needs distinct relative paths to match that name across both scans. Regenerate
an ambiguous legacy snapshot from the **base** checkout with `--format json`,
using the same scan root in both checkouts.

## Supported runtimes for building and testing CqrsLens itself

- The product targets `net8.0`. The CLI tool uses `RollForward=LatestMajor`, so the packed tool runs on .NET 8, 9 or 10
  (the `runtime-compat` CI job installs and runs it on each).
- The test project also targets `net8.0` and sets `RollForward=Major`: it runs on .NET 8 when an 8.0 runtime is
  installed, and otherwise on the next installed major runtime. A machine with only the .NET 10 SDK can build and run
  the whole suite: `dotnet test CqrsLens.sln -c Release`.
- CI checks both: the `build` job on .NET 8, and the `tests-on-dotnet10-only` job on a runner where only .NET 10 is on
  the `DOTNET_ROOT` (the job fails if an 8.0 runtime is visible).
- Why not multi-target the tests (`net8.0;net10.0`)? It doubles test time for every contributor and still compiles the
  product for net8.0 only, so it would test the same binaries twice. Roll-forward exercises the real case, the net8.0
  build running on a newer runtime.


## VS Code extension job

The `vscode-extension` job tests the extension in [`vscode/`](../vscode/): unit tests in Node, integration tests in a real VS Code under
`xvfb-run`, then it packages a `.vsix`, installs it into a clean extensions folder, runs the integration tests against the installed copy, and
uploads the `.vsix` as a build artifact. It never publishes to the Marketplace.
