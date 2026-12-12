import { spawn } from 'node:child_process';
import { CliNotFoundError, describeExitCode, type CliCommand } from './args';
import type { SourceOverlays } from './overlays';

export interface CliResult {
  readonly exitCode: number;
  readonly stdout: string;
  readonly stderr: string;
}

export class CliCancelledError extends Error {
  constructor() {
    super('The scan was cancelled.');
    this.name = 'CliCancelledError';
  }
}

export class CliTimeoutError extends Error {
  constructor(readonly seconds: number) {
    super(`The CLI did not finish within ${seconds} s.`);
    this.name = 'CliTimeoutError';
  }
}

export class CliFailedError extends Error {
  constructor(
    readonly exitCode: number,
    readonly stderr: string,
  ) {
    const detail = lastLine(stderr);
    super(`cqrslens failed (${describeExitCode(exitCode)})${detail ? `: ${detail}` : '.'}`);
    this.name = 'CliFailedError';
  }
}

export interface RunOptions {
  readonly cwd?: string;
  readonly signal?: AbortSignal;
  readonly timeoutMs?: number;
  /** Exit codes treated as success. Default: 0 only. */
  readonly okExitCodes?: readonly number[];
  readonly env?: NodeJS.ProcessEnv;
  /** Unsaved editor buffers to scan instead of the disk files. Sent with a `--serve` run, or as `--overlays FILE` one-shot (cli/backend.ts). */
  readonly overlays?: SourceOverlays | undefined;
}

const MaxCapture = 4 * 1024 * 1024;
const KillGraceMs = 2000;

function lastLine(text: string): string {
  const lines = text
    .split(/\r?\n/)
    .map((l) => l.trim())
    .filter((l) => l.length > 0);
  return lines[lines.length - 1] ?? '';
}

/**
 * Runs the CLI once. Rejects with {@link CliNotFoundError} when it cannot be started, {@link CliCancelledError} when the signal fires,
 * {@link CliTimeoutError} after the timeout, and {@link CliFailedError} for an unexpected exit code. The child is always killed on cancel or timeout.
 */
export function runCli(cli: CliCommand, args: readonly string[], options: RunOptions = {}): Promise<CliResult> {
  return new Promise<CliResult>((resolvePromise, reject) => {
    if (options.signal?.aborted) {
      reject(new CliCancelledError());
      return;
    }
    const child = spawn(cli.command, [...cli.prefixArgs, ...args], {
      cwd: options.cwd,
      env: options.env ?? process.env,
      windowsHide: true,
      stdio: ['ignore', 'pipe', 'pipe'],
    });
    let stdout = '';
    let stderr = '';
    let settled = false;
    let stopReason: 'cancel' | 'timeout' | undefined;
    let killTimer: NodeJS.Timeout | undefined;

    const finish = (action: () => void): void => {
      if (settled) return;
      settled = true;
      if (timer !== undefined) clearTimeout(timer);
      if (killTimer !== undefined) clearTimeout(killTimer);
      options.signal?.removeEventListener('abort', onAbort);
      action();
    };
    const stop = (reason: 'cancel' | 'timeout'): void => {
      if (stopReason !== undefined) return;
      stopReason = reason;
      child.kill('SIGTERM');
      killTimer = setTimeout(() => child.kill('SIGKILL'), KillGraceMs);
    };
    const onAbort = (): void => stop('cancel');
    options.signal?.addEventListener('abort', onAbort);
    const timer = options.timeoutMs !== undefined ? setTimeout(() => stop('timeout'), options.timeoutMs) : undefined;

    child.stdout.setEncoding('utf8');
    child.stderr.setEncoding('utf8');
    child.stdout.on('data', (chunk: string) => {
      if (stdout.length < MaxCapture) stdout += chunk;
    });
    child.stderr.on('data', (chunk: string) => {
      if (stderr.length < MaxCapture) stderr += chunk;
    });
    child.on('error', (error: NodeJS.ErrnoException) => {
      finish(() => {
        if (error.code === 'ENOENT') {
          const what = cli.command === 'dotnet' ? 'The dotnet executable was not found on PATH (set DOTNET_ROOT or put dotnet on PATH).' : `${cli.display} was not found.`;
          reject(new CliNotFoundError(cli.display, what));
        } else reject(error);
      });
    });
    child.on('close', (code: number | null) => {
      finish(() => {
        if (stopReason === 'cancel') reject(new CliCancelledError());
        else if (stopReason === 'timeout') reject(new CliTimeoutError(Math.round((options.timeoutMs ?? 0) / 1000)));
        else {
          const exitCode = code ?? -1;
          if ((options.okExitCodes ?? [0]).includes(exitCode)) resolvePromise({ exitCode, stdout, stderr });
          else reject(new CliFailedError(exitCode, stderr.length > 0 ? stderr : stdout));
        }
      });
    });
  });
}
