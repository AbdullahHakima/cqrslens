import { spawn, type ChildProcessWithoutNullStreams } from 'node:child_process';
import { createInterface } from 'node:readline';
import { CliNotFoundError, type CliCommand } from './args';
import { hasOverlays } from './overlays';
import { CliCancelledError, CliFailedError, CliTimeoutError, type CliResult, type RunOptions } from './runner';

/** The CLI does not support `--serve` (an older version), so the caller should use one-shot runs. */
export class ServeUnsupportedError extends Error {
  constructor(detail: string) {
    super(`cqrslens --serve is not available: ${detail}`);
    this.name = 'ServeUnsupportedError';
  }
}

/** The server died or broke the protocol; the run may be retried one-shot, and the next run starts a new server. */
export class ServeFailedError extends Error {
  constructor(detail: string) {
    super(`cqrslens --serve failed: ${detail}`);
    this.name = 'ServeFailedError';
  }
}

interface Pending {
  readonly resolve: (value: unknown) => void;
  readonly reject: (error: Error) => void;
}

const RequestCancelled = -32800;
const InitializeTimeoutMs = 15_000;
/** How long a cancelled run may take to answer before the server is killed. */
export const CancelGraceMs = 5_000;

/**
 * Client for `cqrslens --serve` (docs/design/serve-mode.md): starts the server on first use, sends each CLI invocation as a `run`
 * request, cancels with `$/cancelRequest`, and kills the server when a cancel is not answered within {@link CancelGraceMs}.
 */
export class ServeClient {
  private child: ChildProcessWithoutNullStreams | undefined;
  private starting: Promise<void> | undefined;
  private nextId = 1;
  private readonly pending = new Map<number, Pending>();
  private stderrTail = '';
  private overlaysCapability = false;

  constructor(
    private readonly cli: CliCommand,
    private readonly log: (line: string) => void = () => undefined,
    private readonly cancelGraceMs: number = CancelGraceMs,
  ) {}

  /** Whether the running server accepts `run` overlays (`initialize` capability `overlays`); known after the first run. */
  get supportsOverlays(): boolean {
    return this.overlaysCapability;
  }

  get running(): boolean {
    return this.child !== undefined;
  }

  async run(args: readonly string[], options: RunOptions = {}): Promise<CliResult> {
    if (options.signal?.aborted) throw new CliCancelledError();
    await this.start();
    const id = this.nextId++;
    // A server without the capability would ignore the field, so callers check supportsOverlays first (cli/backend.ts).
    const overlays = this.overlaysCapability && hasOverlays(options.overlays) ? options.overlays : undefined;
    const response = this.request(id, 'run', overlays === undefined ? { args } : { args, overlays });
    let timer: NodeJS.Timeout | undefined;
    let killTimer: NodeJS.Timeout | undefined;
    let stopReason: 'cancel' | 'timeout' | undefined;
    const stop = (reason: 'cancel' | 'timeout'): void => {
      if (stopReason !== undefined) return;
      stopReason = reason;
      this.notify('$/cancelRequest', { id });
      killTimer = setTimeout(() => {
        this.log(`cqrslens --serve did not answer a cancel within ${this.cancelGraceMs} ms; restarting it.`);
        this.kill(new ServeFailedError('cancel was not answered'));
      }, this.cancelGraceMs);
    };
    const onAbort = (): void => stop('cancel');
    options.signal?.addEventListener('abort', onAbort);
    if (options.timeoutMs !== undefined) timer = setTimeout(() => stop('timeout'), options.timeoutMs);
    try {
      const result = (await response) as { exitCode: number; stdout: string; stderr: string };
      if (stopReason === 'timeout') throw new CliTimeoutError(Math.round((options.timeoutMs ?? 0) / 1000));
      if (stopReason === 'cancel') throw new CliCancelledError();
      if (!(options.okExitCodes ?? [0]).includes(result.exitCode)) {
        throw new CliFailedError(result.exitCode, result.stderr.length > 0 ? result.stderr : result.stdout);
      }
      return { exitCode: result.exitCode, stdout: result.stdout, stderr: result.stderr };
    } catch (error) {
      if (stopReason === 'timeout') throw new CliTimeoutError(Math.round((options.timeoutMs ?? 0) / 1000));
      if (stopReason === 'cancel') throw new CliCancelledError();
      throw error;
    } finally {
      if (timer !== undefined) clearTimeout(timer);
      if (killTimer !== undefined) clearTimeout(killTimer);
      options.signal?.removeEventListener('abort', onAbort);
    }
  }

  private start(): Promise<void> {
    if (this.child !== undefined && this.starting === undefined) return Promise.resolve();
    this.starting ??= this.spawnServer().finally(() => {
      this.starting = undefined;
    });
    return this.starting;
  }

  private spawnServer(): Promise<void> {
    return new Promise<void>((resolve, reject) => {
      const child = spawn(this.cli.command, [...this.cli.prefixArgs, '--serve'], { windowsHide: true, stdio: ['pipe', 'pipe', 'pipe'] });
      this.child = child;
      this.stderrTail = '';
      let initialized = false;
      child.stderr.setEncoding('utf8');
      child.stderr.on('data', (chunk: string) => {
        this.stderrTail = (this.stderrTail + chunk).slice(-4000);
      });
      // A replaced (killed) server may still emit lines and exit events; only the current one may settle requests.
      createInterface({ input: child.stdout }).on('line', (line) => {
        if (this.child === child) this.onLine(line);
      });
      child.on('error', (error: NodeJS.ErrnoException) => {
        if (this.child !== child) return;
        this.child = undefined;
        const failure =
          error.code === 'ENOENT'
            ? new CliNotFoundError(this.cli.display, this.cli.command === 'dotnet' ? 'The dotnet executable was not found on PATH (set DOTNET_ROOT or put dotnet on PATH).' : `${this.cli.display} was not found.`)
            : new ServeFailedError(error.message);
        this.failAll(failure);
        if (!initialized) reject(failure);
      });
      child.on('exit', (code) => {
        if (this.child !== child) return;
        this.child = undefined;
        const detail = lastLine(this.stderrTail);
        // An older CLI rejects the unknown option with a usage error (exit 1) before speaking the protocol.
        const failure = !initialized && code === 1 ? new ServeUnsupportedError(detail || 'usage error') : new ServeFailedError(`exited with code ${code}${detail ? `: ${detail}` : ''}`);
        this.failAll(failure);
        if (!initialized) reject(failure);
      });
      child.stdin.on('error', () => undefined);
      const timeout = setTimeout(() => this.kill(new ServeFailedError('no answer to initialize')), InitializeTimeoutMs);
      this.request(this.nextId++, 'initialize', {})
        .then((result) => {
          clearTimeout(timeout);
          const protocol = (result as { protocol?: unknown } | null)?.protocol;
          if (protocol !== 1) {
            const failure = new ServeUnsupportedError(`protocol ${String(protocol)} is not supported`);
            this.kill(failure);
            reject(failure);
            return;
          }
          initialized = true;
          this.overlaysCapability = (result as { capabilities?: { overlays?: unknown } }).capabilities?.overlays === true;
          this.log(`cqrslens --serve started (pid ${child.pid ?? '?'}).`);
          resolve();
        })
        .catch((error: Error) => {
          clearTimeout(timeout);
          reject(error);
        });
    });
  }

  private request(id: number, method: string, params: unknown): Promise<unknown> {
    return new Promise((resolve, reject) => {
      this.pending.set(id, { resolve, reject });
      this.write({ jsonrpc: '2.0', id, method, params });
    });
  }

  private notify(method: string, params: unknown): void {
    this.write({ jsonrpc: '2.0', method, params });
  }

  private write(message: unknown): void {
    this.child?.stdin.write(`${JSON.stringify(message)}\n`);
  }

  private onLine(line: string): void {
    let message: { id?: unknown; result?: unknown; error?: { code?: unknown; message?: unknown } };
    try {
      message = JSON.parse(line) as typeof message;
    } catch {
      this.log(`cqrslens --serve wrote a non-JSON line; restarting it: ${line.slice(0, 200)}`);
      this.kill(new ServeFailedError('protocol error'));
      return;
    }
    if (typeof message.id !== 'number') return;
    const waiter = this.pending.get(message.id);
    if (waiter === undefined) return;
    this.pending.delete(message.id);
    if (message.error !== undefined) {
      if (message.error.code === RequestCancelled) waiter.reject(new CliCancelledError());
      else waiter.reject(new ServeFailedError(String(message.error.message ?? 'error')));
    } else waiter.resolve(message.result);
  }

  private failAll(error: Error): void {
    const waiters = [...this.pending.values()];
    this.pending.clear();
    for (const waiter of waiters) waiter.reject(error);
  }

  private kill(reason: Error): void {
    const child = this.child;
    this.child = undefined;
    this.failAll(reason);
    child?.kill('SIGKILL');
  }

  /** Asks the server to shut down; it also exits when its stdin closes. */
  dispose(): void {
    const child = this.child;
    if (child === undefined) return;
    this.notify('shutdown', {});
    child.stdin.end();
    this.child = undefined;
    this.failAll(new CliCancelledError());
    setTimeout(() => child.kill('SIGKILL'), 2000).unref();
  }
}

function lastLine(text: string): string {
  const lines = text
    .split(/\r?\n/)
    .map((l) => l.trim())
    .filter((l) => l.length > 0);
  return lines[lines.length - 1] ?? '';
}
