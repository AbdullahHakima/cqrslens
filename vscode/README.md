# Noctua for VS Code

The Noctua (CqrsLens) slice map inside VS Code, from the `cqrslens` CLI. It does not build your solution.

- **Slices view** (activity bar → Noctua): commands, queries and other requests, plus events, each with its handlers, validators, endpoints and failure paths (raised by the handler, validators, pipeline behaviors, called services and domain methods, documented framework calls, or returned by the endpoint itself). Click any item to open its source.
- **Problems panel:** architecture checks, including custom rules from `.cqrslens.json`. Baselined findings show as information.
- **CodeLens on handlers:** failure paths (and how many are unmapped), size, dependencies, fan-out, cyclomatic complexity, and the slice's hotspot rank from git churn. Click it to open the slice trace.
- **CodeLens on services, entities, aggregate roots, endpoint classes, controllers and DbContexts:** the kind, size, constructor dependencies, fan-out and cyclomatic complexity. In Roslyn mode the fan-out also shows framework types, for example `fan-out 3 (+5 framework)`.
- **Commands:** `Noctua: Scan workspace`, `Noctua: Pick solution`, `Noctua: Show slice trace`, `Noctua: Show impact`, `Noctua: Cancel scan`.
- **Status bar:** scan state with slice and finding counts. Click it while scanning to cancel. An incomplete scan (one the CLI refuses to run strict checks on) is flagged.

## Requirements

The `cqrslens` CLI: `dotnet tool install -g CqrsLens`. If it is not on PATH, set `noctua.cliPath` to the executable or to a `cqrslens.dll`, which is run with `dotnet` (from `DOTNET_ROOT` when set).

## Settings

| Setting | Default | Meaning |
|---|---|---|
| `noctua.cliPath` | `cqrslens` | CLI executable or `cqrslens.dll`. |
| `noctua.analysis` | `text` | `text` or `roslyn`, passed as `--analysis`. |
| `noctua.configFile` | empty | `.cqrslens.json` passed as `--config`; empty uses the CLI's discovery. |
| `noctua.solution` | empty | `.sln`/`.slnx` to scan, set by **Pick solution**; empty scans the first workspace folder. |
| `noctua.timeoutSeconds` | `600` | Stop a CLI run after this long. |
| `noctua.serverMode` | `auto` | `auto` keeps one `cqrslens --serve` process so rescans reuse its cache (falls back to one process per run if the CLI has no `--serve`); `off` starts a process per run. |
| `noctua.rescanOnSave` | `true` | After a first scan, rescan when a scanned input under the scanned root is saved. |
| `noctua.rescanOnSaveDelayMs` | `600` | Debounce for save-triggered rescans. |
| `noctua.rescanOnChange` | `true` | After a first scan, rescan while you edit a `.cs` file under the scanned root, without saving. |
| `noctua.rescanOnChangeDelayMs` | `1500` | Debounce for edit-triggered rescans. |

Scans start on demand. After that, saving a scanned file (`.cs`, `.csproj`, `.props`, `.targets`, solution files, `.cqrslens.json`) rescans, debounced; a save during a scan restarts it. Scans see unsaved `.cs` editor buffers: each scan overlays the dirty buffers on the files on disk (through `--serve`, or a temporary `--overlays` file one-shot), and typing rescans after a pause; reverting or closing a buffer without saving rescans from disk. Unsaved `.razor`, `.cshtml` and project files are not overlaid, and a CLI older than 0.3.0 scans the saved files ([unsaved-buffers.md](https://github.com/AbdullahHakima/cqrslens/blob/main/docs/design/unsaved-buffers.md)). Rescans are warm through `cqrslens --serve` (see [serve-mode.md](https://github.com/AbdullahHakima/cqrslens/blob/main/docs/design/serve-mode.md)). The design is in [docs/design/vscode-extension.md](https://github.com/AbdullahHakima/cqrslens/blob/main/docs/design/vscode-extension.md).

## Development

```bash
npm ci
npm run test:unit                       # model, CLI and session layers, in plain Node
xvfb-run -a npm run test:integration    # real VS Code; needs the Release CLI build (dotnet build -c Release)
npm run package                         # writes the .vsix to ../../cqrslens-artifacts/
```

`NOCTUA_TEST_WORKSPACE` points the integration tests at another workspace (default `samples/SampleShop`), and `NOCTUA_EXPECT_REQUESTS` adds an exact request-count check.
