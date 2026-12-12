import { strict as assert } from 'node:assert';
import { mkdtempSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { describe, it } from 'node:test';
import { CliNotFoundError, describeExitCode, hotspotArgs, impactArgs, resolveCli, scanArgs, sliceTraceArgs } from '../../cli/args';
import { CliCancelledError, CliFailedError, CliTimeoutError, runCli } from '../../cli/runner';
import { fakeCli } from './fakeCli';

const text = { analysis: 'text', configFile: undefined } as const;

describe('CLI arguments', () => {
  it('scans to a JSON file without the banner', () => {
    assert.deepEqual(scanArgs('/w/App.slnx', '/tmp/r.json', text), ['/w/App.slnx', '--format', 'json', '-o', '/tmp/r.json', '--no-banner']);
  });

  it('passes roslyn mode and the config file to every command', () => {
    const s = { analysis: 'roslyn', configFile: '/w/.cqrslens.json' } as const;
    const tail = ['--no-banner', '--analysis', 'roslyn', '--config', '/w/.cqrslens.json'];
    assert.deepEqual(scanArgs('/w', '/o.json', s).slice(-5), tail);
    assert.deepEqual(hotspotArgs('/w', s), ['/w', '--hotspots', '--format', 'json', ...tail]);
    assert.deepEqual(sliceTraceArgs('/w', 'N.X', '/o.md', s), ['/w', '--slice', 'N.X', '--format', 'md', '-o', '/o.md', ...tail]);
    assert.deepEqual(impactArgs('/w', 'N.XHandler', '/o.md', s), ['/w', '--impact', 'N.XHandler', '--format', 'md', '-o', '/o.md', ...tail]);
  });

  it('describes the documented exit codes', () => {
    assert.equal(describeExitCode(3), 'no projects found');
    assert.equal(describeExitCode(42), 'exit code 42');
  });
});

describe('resolveCli', () => {
  it('starts a bare name directly so PATH lookup applies', () => {
    assert.deepEqual(resolveCli('cqrslens', '/w'), { command: 'cqrslens', prefixArgs: [], display: 'cqrslens' });
    assert.equal(resolveCli('  ', undefined).command, 'cqrslens');
  });

  it('runs a dll through dotnet, resolving relative paths against the workspace', () => {
    const dir = mkdtempSync(join(tmpdir(), 'noctua-dll-'));
    writeFileSync(join(dir, 'cqrslens.dll'), '');
    const cli = resolveCli('./cqrslens.dll', dir, {});
    assert.equal(cli.command, 'dotnet');
    assert.deepEqual(cli.prefixArgs, [join(dir, 'cqrslens.dll')]);
  });

  it('prefers the dotnet host under DOTNET_ROOT, for user-local installs missing from PATH', () => {
    const dir = mkdtempSync(join(tmpdir(), 'noctua-root-'));
    writeFileSync(join(dir, 'cqrslens.dll'), '');
    writeFileSync(join(dir, process.platform === 'win32' ? 'dotnet.exe' : 'dotnet'), '');
    assert.equal(resolveCli(join(dir, 'cqrslens.dll'), undefined, { DOTNET_ROOT: dir }).command, join(dir, process.platform === 'win32' ? 'dotnet.exe' : 'dotnet'));
    assert.equal(resolveCli(join(dir, 'cqrslens.dll'), undefined, { DOTNET_ROOT: join(dir, 'missing') }).command, 'dotnet');
  });

  it('reports a missing dll or executable path before spawning', () => {
    assert.throws(() => resolveCli('/nope/cqrslens.dll', undefined), CliNotFoundError);
    assert.throws(() => resolveCli('/nope/cqrslens', undefined), /does not exist/);
  });
});

describe('runCli', () => {
  const cli = fakeCli();

  it('returns stdout on success', async () => {
    const result = await runCli(cli, ['ok', 'a', 'b c']);
    assert.deepEqual(JSON.parse(result.stdout), ['a', 'b c']);
  });

  it('turns a failing exit code into a message with the CLI meaning and its last stderr line', async () => {
    await assert.rejects(runCli(cli, ['fail']), (error: unknown) => {
      assert.ok(error instanceof CliFailedError);
      assert.equal(error.exitCode, 2);
      assert.equal(error.message, 'cqrslens failed (path not found): error: path not found: /nope');
      return true;
    });
  });

  it('accepts extra exit codes when asked', async () => {
    assert.equal((await runCli(cli, ['strict'], { okExitCodes: [0, 4] })).exitCode, 4);
  });

  it('reports a missing executable as CliNotFoundError, not a raw spawn error', async () => {
    await assert.rejects(runCli({ command: 'noctua-no-such-cli', prefixArgs: [], display: 'noctua-no-such-cli' }, []), CliNotFoundError);
  });

  it('kills the process when cancelled', async () => {
    const controller = new AbortController();
    const started = Date.now();
    const run = runCli(cli, ['sleep'], { signal: controller.signal });
    setTimeout(() => controller.abort(), 100);
    await assert.rejects(run, CliCancelledError);
    assert.ok(Date.now() - started < 5000);
  });

  it('rejects immediately when already cancelled', async () => {
    const controller = new AbortController();
    controller.abort();
    await assert.rejects(runCli(cli, ['ok'], { signal: controller.signal }), CliCancelledError);
  });

  it('kills the process on timeout', async () => {
    await assert.rejects(runCli(cli, ['sleep'], { timeoutMs: 150 }), CliTimeoutError);
  });
});
