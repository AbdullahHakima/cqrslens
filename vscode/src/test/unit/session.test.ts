import { strict as assert } from 'node:assert';
import { describe, it } from 'node:test';
import { CliCancelledError, CliFailedError, runCli } from '../../cli/runner';
import { runScan, type ScanRequest } from '../../session';
import { fakeScanCli } from './fakeScanCli';

function request(target: string, log: string[], signal = new AbortController().signal): ScanRequest {
  const cli = fakeScanCli();
  return {
    run: (args, options) => runCli(cli, args, options),
    display: cli.display,
    target,
    settings: { analysis: 'text', configFile: undefined },
    timeoutMs: 10_000,
    signal,
    log: (line) => log.push(line),
  };
}

describe('runScan', () => {
  it('returns the parsed report and hotspots', async () => {
    const log: string[] = [];
    const result = await runScan(request('/ok', log));
    assert.equal(result.report.requests.length, 11);
    assert.equal(result.hotspots?.hotspots.length, 11);
    assert.equal(result.locationRoot, '/ok');
    assert.ok(log.some((l) => l.includes('--format json -o')));
  });

  it('still succeeds when only hotspots fail, and logs why', async () => {
    const log: string[] = [];
    const result = await runScan(request('/no-git', log));
    assert.equal(result.hotspots, undefined);
    assert.equal(result.report.requests.length, 11);
    assert.ok(log.some((l) => l.startsWith('Hotspots unavailable: cqrslens failed (unexpected failure)')));
  });

  it('fails with the CLI meaning when the scan fails', async () => {
    await assert.rejects(runScan(request('/empty', [])), (error: unknown) => {
      assert.ok(error instanceof CliFailedError);
      assert.match(error.message, /no projects found/);
      return true;
    });
  });

  it('cancels both child processes', async () => {
    const controller = new AbortController();
    const started = Date.now();
    const run = runScan(request('/slow', [], controller.signal));
    setTimeout(() => controller.abort(), 150);
    await assert.rejects(run, CliCancelledError);
    assert.ok(Date.now() - started < 5000);
  });
});
