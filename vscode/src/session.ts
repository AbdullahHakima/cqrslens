import { mkdtemp, readFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { hotspotArgs, scanArgs, type ScanSettings } from './cli/args';
import type { SourceOverlays } from './cli/overlays';
import type { CliResult, RunOptions } from './cli/runner';
import { locationRootFor } from './cli/target';
import { parseHotspots, type HotspotSummary } from './model/hotspots';
import { parseReport, type ScanReport } from './model/report';

export type ScanState =
  | { readonly kind: 'idle' }
  | { readonly kind: 'scanning'; readonly target: string }
  | { readonly kind: 'ready'; readonly result: ScanResult }
  | { readonly kind: 'failed'; readonly error: Error; readonly previous: ScanResult | undefined };

export interface ScanResult {
  readonly target: string;
  /** Folder that report locations are relative to. */
  readonly locationRoot: string;
  readonly report: ScanReport;
  readonly hotspots: HotspotSummary | undefined;
  readonly elapsedMs: number;
}

/** Runs one CLI invocation: through `--serve` or a one-shot process (see cli/backend.ts). */
export type CliRun = (args: readonly string[], options: RunOptions) => Promise<CliResult>;

export interface ScanRequest {
  readonly run: CliRun;
  /** How the CLI is shown in the log. */
  readonly display: string;
  readonly target: string;
  readonly settings: ScanSettings;
  readonly timeoutMs: number;
  readonly signal: AbortSignal;
  readonly log: (line: string) => void;
  /** Unsaved buffers, sent with both runs so the hotspot run's scan is the same (cached) scan. */
  readonly overlays?: SourceOverlays | undefined;
}

/** Runs the scan and then hotspots (optional; failures there only drop the hotspot decoration). */
export async function runScan(request: ScanRequest): Promise<ScanResult> {
  const started = Date.now();
  const dir = await mkdtemp(join(tmpdir(), 'noctua-scan-'));
  try {
    const output = join(dir, 'report.json');
    const args = scanArgs(request.target, output, request.settings);
    const hArgs = hotspotArgs(request.target, request.settings);
    request.log(`$ ${request.display} ${args.join(' ')}`);
    request.log(`$ ${request.display} ${hArgs.join(' ')}`);
    // The scan is sent first: through --serve the two runs queue in this order, so the hotspot run's own scan is a cache hit.
    // Hotspots are decoration, so their failure is logged and never fails the scan.
    const overlayCount = request.overlays === undefined ? 0 : Object.keys(request.overlays).length;
    if (overlayCount > 0) request.log(`  with ${overlayCount} unsaved buffer(s): ${Object.keys(request.overlays ?? {}).join(', ')}`);
    const scanRun = request.run(args, { signal: request.signal, timeoutMs: request.timeoutMs, overlays: request.overlays });
    const hotspotAbort = new AbortController();
    const forwardAbort = (): void => hotspotAbort.abort();
    request.signal.addEventListener('abort', forwardAbort);
    const hotspotRun = request.run(hArgs, { signal: hotspotAbort.signal, timeoutMs: request.timeoutMs, overlays: request.overlays }).then(
      (result): HotspotSummary | undefined => {
        const parsed = parseHotspots(result.stdout);
        if (parsed === undefined) request.log('Hotspot output was not recognised; CodeLens shows no hotspot rank.');
        return parsed;
      },
      (error: unknown): HotspotSummary | undefined => {
        if (!hotspotAbort.signal.aborted) request.log(`Hotspots unavailable: ${(error as Error).message}`);
        return undefined;
      },
    );
    let report: ScanReport | undefined;
    try {
      const scan = await scanRun;
      if (scan.stdout.trim().length > 0) request.log(scan.stdout.trim());
      if (scan.stderr.trim().length > 0) request.log(scan.stderr.trim());
      report = parseReport(await readFile(output, 'utf8'));
    } finally {
      // Never leave the hotspot child running past a failed or cancelled scan.
      if (report === undefined) hotspotAbort.abort();
      await hotspotRun;
      request.signal.removeEventListener('abort', forwardAbort);
    }
    const hotspots = await hotspotRun;
    return { target: request.target, locationRoot: locationRootFor(request.target), report, hotspots, elapsedMs: Date.now() - started };
  } finally {
    await rm(dir, { recursive: true, force: true });
  }
}
