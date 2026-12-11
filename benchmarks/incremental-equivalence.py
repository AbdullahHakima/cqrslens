#!/usr/bin/env python3
"""Incremental vs cold equivalence on real repos (P6.2, docs/design/incremental-rescans.md).

Usage: incremental-equivalence.py <cli.dll> <repo> [--analysis text|roslyn] [--formats json,agent,md]

One `cqrslens --serve` process (the incremental side) scans the repo, then the script applies a sequence of edits and, after each,
compares that server's reports byte for byte with the reports of a fresh process that has never scanned the repo (the cold side).
The edits touch files the report names: a comment, a new member, a renamed type, a new file with a service-calling class, an
emptied file, an unsaved-buffer overlay, and finally restoring everything. Every touched file is restored byte for byte at the end.
Exit code 0 when every step matches; prints the timing of each incremental run.
"""
import json, os, re, subprocess, sys, tempfile, time

GENERATED_AT = "2026-12-11T00:00:00Z"

class Server:
    def __init__(self, cli, env=None):
        self.p = subprocess.Popen(["dotnet", cli, "--serve"], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, env=env)
        self.next = 0
    def run(self, args, overlays=None):
        self.next += 1
        params = {"args": args}
        if overlays: params["overlays"] = overlays
        self.p.stdin.write(json.dumps({"jsonrpc": "2.0", "id": self.next, "method": "run", "params": params}) + "\n"); self.p.stdin.flush()
        response = json.loads(self.p.stdout.readline())
        result = response.get("result")
        if result is None or result["exitCode"] != 0: raise SystemExit(f"run failed: {response}")
        return result
    def close(self):
        self.p.stdin.write(json.dumps({"jsonrpc": "2.0", "id": 0, "method": "shutdown"}) + "\n"); self.p.stdin.flush(); self.p.wait(60)

def located_files(report, repo):
    files = []
    for key in ("handlers", "componentMetrics", "notificationHandlers", "validators", "dbContexts", "requests"):
        for item in report.get(key, []):
            loc = item.get("location")
            if loc and loc.get("file", "").endswith(".cs"):
                path = os.path.join(repo, loc["file"])
                if path not in files and os.path.exists(path): files.append(path)
    return files

def main():
    args = sys.argv[1:]
    analysis = "text"; formats = ["json", "agent", "md"]
    if "--analysis" in args: i = args.index("--analysis"); analysis = args[i + 1]; del args[i:i + 2]
    if "--formats" in args: i = args.index("--formats"); formats = args[i + 1].split(","); del args[i:i + 2]
    cli, repo = args[0], os.path.abspath(args[1])
    out_dir = tempfile.mkdtemp(prefix="incr-equiv-")
    def scan_args(fmt, side):
        return [repo, "--analysis", analysis, "--format", fmt, "-o", os.path.join(out_dir, f"{side}.{fmt}"), "--no-banner", "--generated-at", GENERATED_AT]
    def read(fmt, side): return open(os.path.join(out_dir, f"{side}.{fmt}"), "rb").read()

    incremental = Server(cli)
    incremental.run(scan_args("json", "inc"))
    report = json.load(open(os.path.join(out_dir, "inc.json")))
    files = located_files(report, repo)
    if len(files) < 3: raise SystemExit("the report locates fewer than 3 files")
    a, b, c = files[0], files[len(files) // 2], files[-1]
    originals = {p: open(p, "rb").read() for p in (a, b, c)}
    new_file = os.path.join(os.path.dirname(a), "NoctuaIncrementalProbe.cs")
    services = [e for e in report.get("serviceCallEdges", []) if e.get("to")]
    service = services[0]["to"].split(".")[-1] if services else "IDisposable"

    def write(path, data): open(path, "wb").write(data)
    def first_class_name(text):
        m = re.search(rb"\b(?:class|record|struct)\s+([A-Za-z_]\w*)", text)
        return m.group(1) if m else None
    def add_member(path):
        text = open(path, "rb").read()
        m = re.search(rb"\b(?:class|record|struct)\s+[A-Za-z_]\w*[^{;]*\{", text)
        if m: write(path, text[:m.end()] + b"\n    public int NoctuaProbeMember() => throw new System.InvalidOperationException();\n" + text[m.end():])
    def rename(path):
        text = open(path, "rb").read(); name = first_class_name(text)
        if name: write(path, re.sub(rb"\b" + name + rb"\b", name + b"Renamed", text, count=1))

    steps = [
        ("comment appended", lambda: write(a, originals[a] + b"\n// noctua incremental probe\n"), None),
        ("member added", lambda: add_member(b), None),
        ("type renamed", lambda: rename(c), None),
        ("new file with a service-calling class", lambda: write(new_file, (
            "namespace NoctuaProbe;\n"
            f"public sealed class NoctuaProbeService({service} dependency)\n{{\n"
            "    public object Use() => dependency;\n}\n").encode()), None),
        ("file emptied", lambda: write(a, b""), None),
        ("unsaved buffer overlay", lambda: None, {b: originals[b].decode("utf-8-sig") + "\npublic sealed class NoctuaOverlayProbe { }\n"}),
        ("everything restored", lambda: [write(p, data) for p, data in originals.items()] + [os.path.exists(new_file) and os.remove(new_file)], None),
    ]
    failures = 0
    try:
        for name, apply, overlays in steps:
            apply()
            started = time.perf_counter()
            elapsed = incremental.run(scan_args(formats[0], "inc"), overlays)["elapsedMs"]
            wall = round((time.perf_counter() - started) * 1000)
            for fmt in formats[1:]: incremental.run(scan_args(fmt, "inc"), overlays)
            cold = Server(cli)
            for fmt in formats: cold.run(scan_args(fmt, "cold"), overlays)
            cold.close()
            mismatched = [fmt for fmt in formats if read(fmt, "inc") != read(fmt, "cold")]
            failures += len(mismatched)
            print(f"{'MISMATCH ' + ','.join(mismatched) if mismatched else 'ok':<14} {name:<40} incremental {elapsed} ms (wall {wall} ms)", flush=True)
            if mismatched:
                for fmt in mismatched:
                    os.replace(os.path.join(out_dir, f"inc.{fmt}"), os.path.join(out_dir, f"{name.replace(' ', '-')}.inc.{fmt}"))
                    os.replace(os.path.join(out_dir, f"cold.{fmt}"), os.path.join(out_dir, f"{name.replace(' ', '-')}.cold.{fmt}"))
    finally:
        for p, data in originals.items(): write(p, data)
        if os.path.exists(new_file): os.remove(new_file)
        incremental.close()
    print(f"{'PASS' if failures == 0 else 'FAIL'} ({analysis}, {repo}); outputs in {out_dir}")
    sys.exit(1 if failures else 0)

main()
