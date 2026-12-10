#!/usr/bin/env python3
"""Cold one-shot vs warm `cqrslens --serve` timings (docs/design/serve-mode.md).

Usage: serve-bench.py <cli.dll> <repo> [<repo> ...] [--analysis text|roslyn] [--repeat N]

For each repo it reports, in milliseconds (median of N):
  cold      a fresh one-shot process: `dotnet cqrslens.dll <repo> --format json -o <tmp>`
  first     the first run in a fresh --serve process (cold cache, but no process start)
  unchanged a repeat run with nothing changed (whole-result cache hit)
  edited    a run after appending a comment to one handler file (any scanned type's file when there is no handler) (per-file parse reuse; whole-program phases rerun)
The edited file is restored byte for byte afterwards.
"""
import json, os, statistics, subprocess, sys, tempfile, time

def median_ms(samples): return round(statistics.median(samples) * 1000)

def main():
    args = sys.argv[1:]
    analysis = "text"; repeat = 3
    if "--analysis" in args: i = args.index("--analysis"); analysis = args[i + 1]; del args[i:i + 2]
    if "--repeat" in args: i = args.index("--repeat"); repeat = int(args[i + 1]); del args[i:i + 2]
    cli, repos = args[0], args[1:]
    out = os.path.join(tempfile.mkdtemp(prefix="serve-bench-"), "report.json")
    print(f"| repo | mode | cold one-shot | serve first | serve unchanged | serve after 1 edit |")
    print(f"|---|---|---:|---:|---:|---:|")
    for repo in repos:
        scan = [repo, "--format", "json", "-o", out, "--no-banner", "--analysis", analysis]
        cold = []
        for _ in range(repeat):
            t = time.perf_counter(); subprocess.run(["dotnet", cli, *scan], check=True, capture_output=True); cold.append(time.perf_counter() - t)
        report = json.load(open(out))
        # A handler file when there is one (ABP has none), else any scanned type's file.
        candidates = [x for key in ("handlers", "notificationHandlers", "validators", "dbContexts", "endpoints") for x in report.get(key, [])]
        handler = next(h for h in candidates if h.get("location"))
        handler_path = os.path.join(repo, handler["location"]["file"])

        server = subprocess.Popen(["dotnet", cli, "--serve"], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)
        next_id = [0]
        def run():
            next_id[0] += 1
            t = time.perf_counter()
            server.stdin.write(json.dumps({"jsonrpc": "2.0", "id": next_id[0], "method": "run", "params": {"args": scan}}) + "\n"); server.stdin.flush()
            response = json.loads(server.stdout.readline())
            elapsed = time.perf_counter() - t
            assert response.get("result", {}).get("exitCode") == 0, response
            return elapsed
        first = run()
        unchanged = [run() for _ in range(repeat)]
        original = open(handler_path, "rb").read()
        edited = []
        try:
            for n in range(repeat):
                with open(handler_path, "ab") as f: f.write(f"\n// serve-bench edit {n}\n".encode())
                edited.append(run())
        finally:
            open(handler_path, "wb").write(original)
        server.stdin.write(json.dumps({"jsonrpc": "2.0", "id": 0, "method": "shutdown"}) + "\n"); server.stdin.flush(); server.wait(30)
        print(f"| {os.path.basename(repo.rstrip('/'))} | {analysis} | {median_ms(cold)} | {round(first * 1000)} | {median_ms(unchanged)} | {median_ms(edited)} |")

if __name__ == "__main__":
    main()
