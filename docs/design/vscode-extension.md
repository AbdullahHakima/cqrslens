# Design note: the Noctua VS Code extension (R10)

Status: accepted, December 2026. The MVP lives in `vscode/`.

## Goal

Bring the scan into the editor:

- a tree of slices: commands, queries and other requests, plus events, each with its handlers, validators and endpoints;
  clicking an item opens its source
- architecture checks (built-in and custom rules) in the Problems panel
- CodeLens on handlers: failure paths, metrics and hotspot rank
- commands: Scan workspace, Pick solution, Show slice trace, Show impact
- settings: CLI path, analysis mode (text or roslyn), config file
- a status bar item that shows the scan state, cancels a running scan, and reports a missing CLI clearly

The extension is read-only. It never edits source, never builds the user's code and never publishes anything.

## Decision: shell out to the CLI with `--format json`, not the MCP server

The brief prefers the MCP server if it is robust. Both options were checked against the code in `src/CqrsLens.Cli/Mcp/`.

| Question | MCP server (`cqrslens --mcp`) | CLI (`cqrslens <root> --format json -o file`) |
|---|---|---|
| Returns the full model the views need (requests, handlers with metrics and locations, validators, endpoints, failure paths, checks with locations)? | No. Every tool returns an agent-sized answer (overview, trace, check list, DNA). A new "dump the report" tool would be needed, which widens the agent-facing catalog for a non-agent client. | Yes. The JSON report (`schemaVersion: 1`) is the same contract `--diff` and CI already rely on. |
| Cancellation | None when this was decided. Since P7.4 (docs/hardening-2026-12.md) `McpServer.Run` reads stdin while a request runs and honours `notifications/cancelled` for a queued or running request, which then gets no response; requests still run one at a time. | Kill the child process. Nothing else is lost. |
| Concurrency | Sequential: a hotspot or impact request waits behind a running scan. | Independent processes. |
| Warm-cache rescans | Yes (`McpScanCache`, fingerprint-keyed). This is the MCP server's real advantage. | No; each scan starts cold. On jt-clean a text-mode scan takes about 1.5 s including .NET startup. |
| Failure surface | Process lifecycle, framing, restart policy and request correlation all have to be built and tested in the extension. | Exit codes are documented (`0` ok, `1` usage, `2` path not found, `3` no projects, `4` strict failure, `5` unexpected); stderr carries the message. |

So the CLI is the robust choice for the MVP. The MCP server stays the right interface for agents. If cold scans become a
problem on very large solutions, the follow-up is a long-lived CLI mode or an MCP tool with cancellation, not a change in
the extension's model layer: the extension parses the same JSON either way.

## How each feature maps onto the CLI

| Feature | CLI call | Notes |
|---|---|---|
| Scan | `cqrslens <root> --format json -o <tmp>.json --no-banner [--analysis roslyn] [--config <file>]` | `<root>` is the picked `.sln`/`.slnx` or the first workspace folder. The JSON goes to a temp file, so stdout noise never breaks parsing. |
| Hotspots for CodeLens | `cqrslens <root> --hotspots --format json --no-banner` | Run after the scan. A failure (no git, shallow clone) only removes the hotspot part of the lens. |
| Show slice trace | `cqrslens <root> --slice <request> --format md -o <tmp>.md` | Opened in the Markdown preview. |
| Show impact | `cqrslens <root> --impact <target> --format md -o <tmp>.md` | Target is chosen from the scanned requests, handlers and projects, or typed. |

The CLI path setting accepts an executable (`cqrslens`, the global tool) or a `cqrslens.dll`, which is run with `dotnet`.
When the executable cannot be started (`ENOENT`), the extension shows one error with an "Open settings" action and a link
to the install command, instead of a stack trace.

## Layers

- `src/model/`: pure TypeScript, no `vscode` import. It parses and validates the report (rejecting an unknown
  `schemaVersion`), builds the slice tree, maps checks to diagnostics, and formats CodeLens text. Unit tested with
  `node --test`.
- `src/cli/`: argument building (pure, unit tested) and a process runner with cancellation, timeout and exit-code mapping
  (tested against a fake CLI script).
- `src/extension.ts` and `src/views/`: the VS Code wiring. Covered by `@vscode/test-electron` integration tests under
  xvfb, which run the real extension against a fixture workspace.

## Paths

Report locations are relative to the scan root (the solution's folder when a solution is picked, otherwise the folder).
The model keeps them relative; the views resolve them against the root they scanned.

## Out of scope for the MVP

- Publishing to the Marketplace (explicitly excluded).
- Bundling the CLI inside the `.vsix`. The user installs the .NET tool; the extension finds it.
- Scan on save. The scan is on demand, so a large solution never scans in the background unasked.
