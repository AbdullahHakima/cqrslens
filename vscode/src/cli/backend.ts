import type { CliCommand } from './args';
import { runCli, type CliResult, type RunOptions } from './runner';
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
 * Prefers `cqrslens --serve`. Falls back to one-shot runs for good when the CLI has no `--serve`, and for the current run when the server
 * fails (the next run starts a new server). Cancellation, timeouts and CLI failures are passed through unchanged.
 */
export function createBackend(cli: CliCommand, mode: ServerMode, log: (line: string) => void): CliBackend {
  let serve = mode === 'auto' ? new ServeClient(cli, log) : undefined;
  let lastRunVia: 'serve' | 'one-shot' | undefined;
  const oneShot = async (args: readonly string[], options?: RunOptions): Promise<CliResult> => {
    lastRunVia = 'one-shot';
    return runCli(cli, args, options);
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
