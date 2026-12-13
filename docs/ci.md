# CI integration

CqrsLens can produce the human report, an architecture diff against a base scan,
a sticky pull request comment, a SARIF file, GitHub Actions annotations, and a
job summary in a single scan. The same switches work locally, so CI can be
debugged with the installed tool.

## GitHub Action

### Read-only pull request workflow

Save this as `.github/workflows/architecture.yml` in the repository you want to
scan. Open a PR, then check the **Review project dependencies** run summary or
download the `cqrslens-architecture-diff` artifact. No baseline, secrets or
comment permissions are required. Findings are advisory by default.

```yaml
name: Review project dependencies
on:
  pull_request:

permissions:
  contents: read

jobs:
  architecture:
    runs-on: ubuntu-latest
    timeout-minutes: 15
    steps:
      - name: Check out the base commit
        uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1
        with:
          ref: ${{ github.event.pull_request.base.sha }}
          path: base
          persist-credentials: false

      - name: Check out the proposed commit
        uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1
        with:
          ref: ${{ github.event.pull_request.head.sha }}
          path: head
          persist-credentials: false

      - name: Compare the two folders
        uses: AbdullahHakima/cqrslens@0404d3175259d623d114ed207fb3155aa945593c
        with:
          version: 'source'
          path: head
          diff-base: base
          diff-output: cqrslens-diff.md
          comment-pr: 'false'
          annotations: 'false'
          sarif-output: ''
```

The two folders contain the event's exact base and head commits, not a moving
branch or GitHub's test merge. Keep the folders separate and scan equivalent
roots. To scan a subtree, keep the checkouts as shown and set `path: head/src`
and `diff-base: base/src` in the final step. The `head/` prefix in the report
is the checkout directory.

The Action builds only its own CLI from the pinned revision with locked
dependencies. It reads the PR as source. Keep `version: 'source'` here: the
published v1.1.0 package predates cycle attribution, slice and TDD checks.
The workflow uses `pull_request` with read-only access, including for forks.
It does **not** post a comment. Do not switch to `pull_request_target` to
obtain write access.

The `cqrslens-architecture-report` and `cqrslens-architecture-diff` artifacts
remain available even on a strict check failure. Review existing errors and
consider a [baseline](baseline.md) before setting `strict: 'true'`. A diff
alone does not limit strict checks to new errors.

### Example PR comment

[See the generated comment](sample-output/pr-cycle.md#added-project-references-on-cycles)
for a three-project example. The PR adds **App → Orders**. The return path
**Orders → Billing → App** was already present on the base branch. A reviewer
can point to the one new reference instead of asking the author to untangle
all three projects:

> Adding Orders to App closes a loop through Billing. Can we move the contract
> App needs into a project that doesn't depend on App?

The read-only workflow shows the same [Markdown](sample-output/pr-cycle.md)
that the optional comment step would post. See [how to read the paths](#review-project-references-that-close-loops)
for cases involving multiple new references or incomplete scans.

<details>
<summary>Reproduce the example locally (Bash)</summary>

Use the [source CLI](../README.md#quick-start) at the revision pinned above.
These are static project manifests, not a buildable solution. A fixed timestamp
makes the output reproducible. The source build still reports version 1.1.0.

```bash
review=$(mktemp -d)
mkdir "$review/base"
printf '%s\n' '<Project />' > "$review/base/App.csproj"
printf '%s\n' '<Project><ItemGroup><ProjectReference Include="$(SolutionDir)Billing.csproj" /></ItemGroup></Project>' > "$review/base/Orders.csproj"
printf '%s\n' '<Project><ItemGroup><ProjectReference Include="App.csproj" /></ItemGroup></Project>' > "$review/base/Billing.csproj"
printf '%s\n' '<Solution><Project Path="App.csproj"/><Project Path="Orders.csproj"/><Project Path="Billing.csproj"/></Solution>' > "$review/base/Shop.slnx"
cp -R "$review/base" "$review/head"
printf '%s\n' '<Project><ItemGroup><ProjectReference Include="Orders.csproj" /></ItemGroup></Project>' > "$review/head/App.csproj"

cqrslens "$review/head" --diff "$review/base" --ci-root "$review" \
  --generated-at 2026-12-13T00:00:00Z --diff-output "$review/cqrslens-diff.md" \
  -o "$review/ARCHITECTURE.md"
cat "$review/cqrslens-diff.md"
```

</details>

### Pull request architecture diff comments

In a trusted workflow only, set `comment-pr: 'true'` and grant
`pull-requests: write` to post or update a sticky PR comment marked with
`<!-- cqrslens-architecture-diff -->`:

- When `diff-base` is omitted on a `pull_request` workflow, the Action fetches
  `origin/$GITHUB_BASE_REF` into a temporary worktree and runs `--diff` against
  the base branch automatically for folder inputs. For a solution or project
  file, supply `diff-base` explicitly (see [matching worktrees](#compare-the-same-solution-in-two-worktrees)).
- You can also pass an explicit `diff-base` path (either a base `ARCHITECTURE.json`
  file, a matching solution/project file or a base checkout folder) and `diff-output` path (defaults to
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
Security for private repositories. A nonempty `sarif-output`
also produces a `cqrslens-sarif` artifact even when code scanning upload is disabled.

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
  `ARCHITECTURE.json` report, corresponding checkout folder or matching solution/project file.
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

### Compare the same solution in two worktrees

For a solution or project scan, compare the same input on each branch. For
example, with `Shop.slnx` at the root of both checkouts:

```bash
git worktree add --detach ../shop-base origin/main
cqrslens Shop.slnx --diff ../shop-base --diff-output changes.md --strict
# Equivalently, name the corresponding file for a single selection:
cqrslens Shop.slnx --diff ../shop-base/Shop.slnx --diff-output changes.md --strict
```

For `.sln`, `.slnx` or `.slnf`, the CLI reads **each checkout's membership**.
An unrelated project elsewhere in the base folder is not a removal. A project
that the base solution lists but the head solution omits still appears as removed,
even when its files remain on disk.

- Point `--diff` at the base equivalent of the scan root (the common folder of
  the selected file and its projects). The relative path of the selected file
  must match. For example, use `cqrslens src/Shop/Shop.csproj --diff ../shop-base/src/Shop`.
- For multiple solutions, use a base folder containing **all** matching files.
  A missing file, missing listed project or mismatched scope stops the CLI with
  exit code `1` before it writes reports or a baseline. If a renamed solution
  or changed layout moves the common scan root, the CLI won't guess how to
  remap project paths. Compare equivalent full folders on both sides instead.
- Folder-to-folder comparisons are unchanged. Saved JSON snapshots do not record
  which solution selected the projects. Generate the base snapshot from the same
  selection; the CLI cannot verify that match.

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
