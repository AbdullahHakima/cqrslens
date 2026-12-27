#!/usr/bin/env python3
"""Text vs Roslyn parity across repos (P7.5).

Usage: parity-check.py <cli.dll> <out-dir> <repo>...

Scans each repo in text and Roslyn mode (JSON) and compares what both modes report: requests, handlers, notifications and their
handlers, validators, behaviors, DbContexts and DbSets, the EF Core model per DbContext (entities with their table, view, SQL query flag, ownership, key and
base entity; properties; relationships), diagnostics and checks by code, failure paths per request, component
metrics by name, and the workspace topology (solution roles, units, links, systems, refused links). Prints one line per repo ("identical" or the differing fields with both counts) and writes the per-field detail to
<out-dir>/<repo>.parity.json. Exit code 0 always; this is a report, not a gate.
"""
import json, os, subprocess, sys, time
from collections import Counter

def scan(cli, repo, mode, out):
    started = time.perf_counter()
    p = subprocess.run(["dotnet", cli, repo, "--analysis", mode, "--format", "json", "-o", out, "--no-banner",
                        "--generated-at", "2026-12-11T00:00:00Z"], capture_output=True, text=True)
    elapsed = time.perf_counter() - started
    if not os.path.exists(out): return None, elapsed, p.returncode
    return json.load(open(out)), elapsed, p.returncode

def facts(r):
    f = {}
    f["requests"] = sorted(x.get("fullName") or x["name"] for x in r.get("requests", []))
    f["handlers"] = sorted(x.get("fullName") or x.get("name") for x in r.get("handlers", []))
    f["notifications"] = sorted(x.get("fullName") or x["name"] for x in r.get("notifications", []))
    f["notificationHandlers"] = sorted(x.get("fullName") or x.get("name") for x in r.get("notificationHandlers", []))
    f["validators"] = sorted(x.get("fullName") or x.get("name") for x in r.get("validators", []))
    f["behaviors"] = sorted(json.dumps(x.get("name")) for x in r.get("pipelineBehaviors", r.get("behaviors", [])))
    f["dbContexts"] = sorted(f'{c.get("fullName") or c["name"]}:{len(c.get("dbSets", []))}' for c in r.get("dbContexts", []))
    contexts = [(f'{c.get("project")}|{c.get("fullName") or c["name"]}', c) for c in r.get("dbContexts", [])]
    f["efEntities"] = sorted(f'{k}|{e["fullName"]}|{e.get("table")}|{e.get("view")}|{e.get("hasSqlQuery")}'
                             f'|{e.get("ownership")}|{e.get("keyless")}|{e.get("baseEntity")}'
                             for k, c in contexts for e in c.get("entities", []))
    f["efProperties"] = sorted(f'{k}|{e["fullName"]}.{p["name"]}:{p.get("type")}|{"PK" if p.get("isKey") else ""}{"FK" if p.get("isForeignKey") else ""}'
                               f'|{p.get("targetEntity")}|{p.get("mappedFrom")}' for k, c in contexts for e in c.get("entities", []) for p in e.get("properties", []))
    f["efRelationships"] = sorted(f'{k}|{x["principalEntity"]}->{x["dependentEntity"]}|{x.get("principalNavigation")}|{x.get("dependentNavigation")}'
                                  f'|{x.get("foreignKey")}|{x.get("kind")}|{x.get("isRequired")}|{x.get("configuredBy")}' for k, c in contexts for x in c.get("relationships", []))
    f["diagnostics"] = sorted(f'{d.get("code")}' for d in r.get("diagnostics", []))
    f["checks"] = sorted(f'{c.get("code") or c.get("ruleId")}' for c in r.get("checks", r.get("findings", [])))
    f["failurePaths"] = sorted(f'{q["name"]}|{p.get("failure")}|{p.get("origin")}|{p.get("via")}' for q in r.get("requests", []) for p in q.get("failurePaths", []))
    f["componentMetrics"] = sorted(x.get("fullName") or x.get("name") for x in r.get("componentMetrics", []))
    ws = r.get("workspace") or {}
    f["workspaceSolutions"] = sorted(f'{s["path"]}|{s["role"]}|{s.get("unit")}|{",".join(s.get("of") or [])}' for s in ws.get("solutions", []))
    f["workspaceUnits"] = sorted(f'{u["name"]}|{u["kind"]}|{",".join(u.get("hosts", []))}|{len(u.get("projects", []))}' for u in ws.get("units", []))
    f["workspaceLinks"] = sorted(f'{l["kind"]}|{l["fromProject"]}->{l["toProject"]}|{l["label"]}|{(l.get("location") or {}).get("file")}' for l in ws.get("links", []))
    f["workspaceSystems"] = sorted(f'{",".join(x["units"])}|{x.get("distributed")}' for x in ws.get("systems", []))
    f["workspaceRefused"] = sorted(f'{k}:{v}' for k, v in (ws.get("refusedLinks") or {}).items())
    return f

def main():
    cli, out_dir, repos = sys.argv[1], sys.argv[2], sys.argv[3:]
    os.makedirs(out_dir, exist_ok=True)
    for repo in repos:
        name = os.path.basename(repo.rstrip("/"))
        t, tt, tc = scan(cli, repo, "text", os.path.join(out_dir, f"{name}.text.json"))
        r, rt, rc = scan(cli, repo, "roslyn", os.path.join(out_dir, f"{name}.roslyn.json"))
        if t is None or r is None:
            print(f"{name:<20} scan failed (text exit {tc}, roslyn exit {rc})", flush=True); continue
        ft, fr = facts(t), facts(r)
        detail, deltas = {}, []
        for key in ft:
            a, b = Counter(ft[key]), Counter(fr[key])
            if a != b:
                detail[key] = {"textOnly": sorted((a - b).elements()), "roslynOnly": sorted((b - a).elements())}
                deltas.append(f"{key} {sum(a.values())}/{sum(b.values())}")
        json.dump(detail, open(os.path.join(out_dir, f"{name}.parity.json"), "w"), indent=2)
        summary = "identical" if not deltas else "; ".join(deltas)
        print(f"{name:<20} text {tt:5.1f}s roslyn {rt:5.1f}s  {summary}", flush=True)

main()
