# Noctua Documentation Index

> **Naming:** **Noctua** is the product and tool name. **`cqrslens`** is the codename, GitHub repository ([`AbdullahHakima/cqrslens`](https://github.com/AbdullahHakima/cqrslens)), NuGet package ID (`CqrsLens`), and CLI executable (`cqrslens`).

## Getting Started & Reference

| Document | Purpose |
| --- | --- |
| [README](../README.md) | Project overview, quick start, SampleShop visuals, architecture checks, CI snippet, and MCP summary |
| [CLI & Detection Reference](cli-reference.md) | Complete CLI flags, exit codes, HTML/JSON modes, custom markers/wrappers, MediatR/Mediator/Wolverine support, and full detector reference |
| [Configuration](configuration.md) | `.cqrslens.json` schema settings, `include`/`exclude` globs, layer overrides, and per-rule severity configuration |
| [Modeling & Closed-Loop TDD](modeling.md) | Step-by-step walkthrough of `--proposal`, `--impact`, `--draft-slice`, `--slice-design`, `--tdd-check`, and MCP prompts |

## CI, Baselines & Analysis Internals

| Document | Purpose |
| --- | --- |
| [CI Integration](ci.md) | GitHub Action inputs, SARIF 2.1.0, workflow annotations, job summaries, and sticky PR diff comments |
| [Baselines](baseline.md) | Incremental `--strict` adoption using `--write-baseline` and `--baseline` |
| [Analysis Backends](analysis-backends.md) | Architecture and parity guarantees of the default `text` scanner vs. opt-in `--analysis roslyn` |
| [Profiling, Benchmarks & Case Study](benchmarks.md) | `--profile` breakdowns, `scripts/benchmark.ps1` results, and the El-Hakim production backend scan |

## Architecture, Formal Guarantees & Validation

| Document | Purpose |
| --- | --- |
| [Internal Architecture](architecture.md) | Four-layer solution structure (`Core <- Analysis <- Reporting <- Cli`), scan pipeline, and correctness policy |
| [Invariants & Formal Proofs](INVARIANTS_AND_PROOFS.md) | 23 provable invariants (`INV-1.1`..`INV-7.7`) and 40 counterexamples backed by property tests |
| [Real-World Validation](validation.md) | Pinned 4-repository public corpus, Mermaid `12.2.0` render check, and known static-analysis limits |
| [Hardcore Legacy & Enterprise Validation](hardcore-legacy-validation.md) | 10-repository stress gauntlet (`.NET Framework 4.x`, `nopCommerce`, `dotnet/eShop`, `eShopOnContainers`, `Wolverine`, Blazor, gRPC, non-EF stores) |
| [Competitive Analysis & Security Audit](competitive-analysis-and-security-audit.md) | Feature grounding, security hardening (`McpPathGuard`, `SafeXmlLoader`, CSP), and ecosystem comparison |

## Sample Outputs

- **Bundled SampleShop**: [`sample-output/ARCHITECTURE.md`](sample-output/ARCHITECTURE.md)
- **El-Hakim Production API**: [`elhakim-output/ARCHITECTURE.md`](elhakim-output/ARCHITECTURE.md) · [`elhakim-output/ARCHITECTURE.html`](elhakim-output/ARCHITECTURE.html)
- **Open-Source Real-World Reports**:
  - [`jasontaylor-ARCHITECTURE.md`](sample-output/real-world/jasontaylor-ARCHITECTURE.md)
  - [`ardalis-ARCHITECTURE.md`](sample-output/real-world/ardalis-ARCHITECTURE.md)
  - [`kgrzybek-ddd-ARCHITECTURE.md`](sample-output/real-world/kgrzybek-ddd-ARCHITECTURE.md)
  - [`mediator-ARCHITECTURE.md`](sample-output/real-world/mediator-ARCHITECTURE.md)

## Archived Development Notes

Historical phase fix notes preserved from early development:
- [`FIX_NOTES.md`](archive/fix-notes/FIX_NOTES.md) — Phase 1 performance (`PropertyRegex` backtracking fix)
- [`FIX_NOTES2.md`](archive/fix-notes/FIX_NOTES2.md) — Phase 2 accuracy (`IdentifiedCommand` / `MultipleHandlers` fix)
- [`FIX_NOTES3.md`](archive/fix-notes/FIX_NOTES3.md) — Phase 3 non-CQRS and framework polish
- [`FIX_NOTES4.md`](archive/fix-notes/FIX_NOTES4.md) — Phase 4 flow graph and call-site tracking
- [`FIX_NOTES5.md`](archive/fix-notes/FIX_NOTES5.md) — Phase 5 reporting and diagram readability upgrades
