import { strict as assert } from 'node:assert';
import { describe, it } from 'node:test';
import { CliNotFoundError } from '../../cli/args';
import { createBackend } from '../../cli/backend';
import { CliCancelledError, CliFailedError, CliTimeoutError } from '../../cli/runner';
import { ServeClient, ServeFailedError, ServeUnsupportedError } from '../../cli/serveClient';
import { fakeOldCli, fakeServeCli } from './fakeServe';

const pidOf = (stdout: string): number => (JSON.parse(stdout) as { pid: number }).pid;

describe('ServeClient', () => {
  it('runs invocations in one long-lived process', async () => {
    const client = new ServeClient(fakeServeCli());
    try {
      const a = await client.run(['/ok', '--format', 'json']);
      const b = await client.run(['/ok']);
      assert.deepEqual((JSON.parse(a.stdout) as { args: string[] }).args, ['/ok', '--format', 'json']);
      assert.equal(pidOf(a.stdout), pidOf(b.stdout));
    } finally {
      client.dispose();
    }
  });

  it('maps a failing exit code like a one-shot run', async () => {
    const client = new ServeClient(fakeServeCli());
    try {
      await assert.rejects(client.run(['/fail']), (e: unknown) => e instanceof CliFailedError && e.message === 'cqrslens failed (path not found): error: path not found: /fail');
    } finally {
      client.dispose();
    }
  });

  it('cancels a running run with $/cancelRequest and keeps the server', async () => {
    const client = new ServeClient(fakeServeCli());
    try {
      const before = pidOf((await client.run(['/ok'])).stdout);
      const controller = new AbortController();
      const run = client.run(['/slow'], { signal: controller.signal });
      setTimeout(() => controller.abort(), 50);
      await assert.rejects(run, CliCancelledError);
      assert.equal(pidOf((await client.run(['/ok'])).stdout), before);
    } finally {
      client.dispose();
    }
  });

  it('kills and replaces a server that ignores a cancel', async () => {
    const client = new ServeClient(fakeServeCli(), () => undefined, 200);
    try {
      const before = pidOf((await client.run(['/ok'])).stdout);
      const controller = new AbortController();
      const run = client.run(['/stuck'], { signal: controller.signal });
      setTimeout(() => controller.abort(), 50);
      await assert.rejects(run, CliCancelledError);
      assert.notEqual(pidOf((await client.run(['/ok'])).stdout), before);
    } finally {
      client.dispose();
    }
  });

  it('times out a run', async () => {
    const client = new ServeClient(fakeServeCli());
    try {
      await assert.rejects(client.run(['/slow'], { timeoutMs: 100 }), CliTimeoutError);
    } finally {
      client.dispose();
    }
  });

  it('reports a crash as ServeFailedError and restarts on the next run', async () => {
    const client = new ServeClient(fakeServeCli());
    try {
      await assert.rejects(client.run(['/crash']), ServeFailedError);
      assert.equal((await client.run(['/ok'])).exitCode, 0);
    } finally {
      client.dispose();
    }
  });

  it('recognises a CLI without --serve', async () => {
    const client = new ServeClient(fakeOldCli());
    await assert.rejects(client.run(['/ok']), ServeUnsupportedError);
  });

  it('reports a missing executable as CliNotFoundError', async () => {
    const client = new ServeClient({ command: 'noctua-no-such-cli', prefixArgs: [], display: 'noctua-no-such-cli' });
    await assert.rejects(client.run(['/ok']), CliNotFoundError);
  });
});

describe('createBackend', () => {
  it('uses the server when the CLI supports it', async () => {
    const backend = createBackend(fakeServeCli(), 'auto', () => undefined);
    try {
      await backend.run(['/ok']);
      assert.equal(backend.lastRunVia, 'serve');
    } finally {
      backend.dispose();
    }
  });

  it('falls back to one-shot runs for good when the CLI has no --serve', async () => {
    const log: string[] = [];
    const backend = createBackend(fakeOldCli(), 'auto', (l) => log.push(l));
    const first = await backend.run(['/ok']);
    assert.equal(backend.lastRunVia, 'one-shot');
    assert.deepEqual((JSON.parse(first.stdout) as { args: string[] }).args, ['/ok']);
    await backend.run(['/ok']);
    assert.equal(log.filter((l) => l.includes('--serve is not available')).length, 1);
  });

  it('retries a run one-shot when the server crashes, then uses a new server', async () => {
    const backend = createBackend(fakeServeCli(), 'auto', () => undefined);
    try {
      // The one-shot retry of '/crash' is the fake's plain echo mode.
      assert.equal((await backend.run(['/crash'])).exitCode, 0);
      assert.equal(backend.lastRunVia, 'one-shot');
      await backend.run(['/ok']);
      assert.equal(backend.lastRunVia, 'serve');
    } finally {
      backend.dispose();
    }
  });

  it('never starts a server in off mode', async () => {
    const backend = createBackend(fakeServeCli(), 'off', () => undefined);
    await backend.run(['/ok']);
    assert.equal(backend.lastRunVia, 'one-shot');
  });

  it('passes cancellation through without a one-shot retry', async () => {
    const backend = createBackend(fakeServeCli(), 'auto', () => undefined);
    try {
      const controller = new AbortController();
      const run = backend.run(['/slow'], { signal: controller.signal });
      setTimeout(() => controller.abort(), 50);
      await assert.rejects(run, CliCancelledError);
      assert.equal(backend.lastRunVia, undefined);
    } finally {
      backend.dispose();
    }
  });
});
