import type { CliCommand } from './args';
import { hasOverlays, writeOverlayFile } from './overlays';
import { CliFailedError, runCli, type CliResult, type RunOptions } from './runner';
import { ServeClient, ServeFailedError, ServeUnsupportedError } from './serveClient';

export type ServerMode = 'auto' | 'off';

/** How the extension runs CLI invocations: through a warm `--serve` process when possible, otherwise one process per run. */
export interface CliBackend {
  run(args: readonly string[], options?: RunOptions): Promise<CliResult>;
  /** How the last run was executed. */
  readonly lastRunVia: 'serve' | 'one-shot' | undefined;
  dispose(): void;
}

/**
 * Unsaved buffers (`RunOptions.overlays`) go in the `run` request, or one-shot as a temp `--overlays FILE`. A CLI that predates overlays
 * (0.2.0 and older) scans the saved files instead: its server lacks the capability, and its one-shot parser rejects `--overlays`, after
 * which the run is retried without it and overlays are not sent again.
 *
 * Prefers `cqrslens --serve`. Falls back to one-shot runs for good when the CLI has no `--serve`, and for the current run when the server
 * fails (the next run starts a new server). Cancellation, timeouts and CLI failures are passed through unchanged.
 */
export function createBackend(cli: CliCommand, mode: ServerMode, log: (line: string) => void): CliBackend {
  let serve = mode === 'auto' ? new ServeClient(cli, log) : undefined;
  let lastRunVia: 'serve' | 'one-shot' | undefined;
  let oneShotOverlays = true;
  let warnedNoOverlays = false;
  const warnNoOverlays = (): void => {
    if (warnedNoOverlays) return;
    warnedNoOverlays = true;
    log('This cqrslens version cannot scan unsaved buffers; scanning the saved files. Update the CLI to scan unsaved edits.');
  };
  const oneShot = async (args: readonly string[], options?: RunOptions): Promise<CliResult> => {
    lastRunVia = 'one-shot';
    if (!hasOverlays(options?.overlays)) return runCli(cli, args, options);
    if (!oneShotOverlays) {
      warnNoOverlays();
      return runCli(cli, args, options);
    }
    const file = await writeOverlayFile(options.overlays);
    try {
      return await runCli(cli, [...args, '--overlays', file.path], options);
    } catch (error) {
      if (error instanceof CliFailedError && error.exitCode === 1 && error.stderr.includes('--overlays')) {
        oneShotOverlays = false;
        warnNoOverlays();
        return runCli(cli, args, options);
      }
      throw error;
    } finally {
      await file.dispose();
    }
  };
  return {
    get lastRunVia() {
      return lastRunVia;
    },
    async run(args, options) {
      if (serve === undefined) return oneShot(args, options);
      try {
        const result = await serve.run(args, options);
        lastRunVia = 'serve';
        if (hasOverlays(options?.overlays) && !serve.supportsOverlays) warnNoOverlays();
        return result;
      } catch (error) {
        if (error instanceof ServeUnsupportedError) {
          log(`${error.message}. Using one-shot runs.`);
          serve.dispose();
          serve = undefined;
          return oneShot(args, options);
        }
        if (error instanceof ServeFailedError && !options?.signal?.aborted) {
          log(`${error.message}. Retrying this run one-shot.`);
          return oneShot(args, options);
        }
        throw error;
      }
    },
    dispose() {
      serve?.dispose();
    },
  };
}
