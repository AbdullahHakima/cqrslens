import { mkdtempSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import type { CliCommand } from '../../cli/args';

const ServeScript = `
const args = process.argv.slice(2);
const fs = require('fs');
// One-shot runs echo the content of --overlays FILE (and its path, so tests can check it is removed).
const oneShotOverlays = (a) => { const i = a.indexOf('--overlays'); return i < 0 ? undefined : { file: a[i + 1], content: JSON.parse(fs.readFileSync(a[i + 1], 'utf8')) }; };
const echo = (a, overlays) => JSON.stringify({ pid: process.pid, args: a, overlays: overlays ?? oneShotOverlays(a) });
if (args[0] !== '--serve') { process.stdout.write(echo(args)); process.exit(0); }
const send = (m) => process.stdout.write(JSON.stringify({ jsonrpc: '2.0', ...m }) + '\\n');
const running = new Set();
require('readline').createInterface({ input: process.stdin }).on('line', (line) => {
  const m = JSON.parse(line);
  if (m.method === 'initialize') send({ id: m.id, result: { protocol: 1, capabilities: { overlays: CAPABLE } } });
  else if (m.method === 'run') {
    const target = m.params.args[0];
    if (target === '/slow') running.add(m.id);
    else if (target === '/stuck') { /* ignores cancel */ }
    else if (target === '/crash') process.exit(7);
    else if (target === '/fail') send({ id: m.id, result: { exitCode: 2, stdout: '', stderr: 'error: path not found: /fail\\n' } });
    else send({ id: m.id, result: { exitCode: 0, stdout: echo(m.params.args, m.params.overlays), stderr: '' } });
  } else if (m.method === '$/cancelRequest') {
    if (running.delete(m.params.id)) send({ id: m.params.id, error: { code: -32800, message: 'Cancelled.' } });
  } else if (m.method === 'shutdown') process.exit(0);
});
`;

const OldCliScript = `
const args = process.argv.slice(2);
if (args.includes('--serve')) { process.stderr.write("error: unknown option '--serve'\\n"); process.exit(1); }
if (args.includes('--overlays')) { process.stderr.write("error: unknown option '--overlays'\\n"); process.exit(1); }
process.stdout.write(JSON.stringify({ pid: process.pid, args }));
`;

function script(name: string, body: string): CliCommand {
  const dir = mkdtempSync(join(tmpdir(), 'noctua-fake-serve-'));
  const path = join(dir, name);
  writeFileSync(path, body);
  return { command: process.execPath, prefixArgs: [path], display: name };
}

/** A fake `cqrslens` that speaks the --serve protocol; run targets `/slow`, `/stuck`, `/crash` and `/fail` select behaviours. */
export const fakeServeCli = (): CliCommand => script('fake-serve.js', ServeScript.replace('CAPABLE', 'true'));

const RejectOverlays = `if (process.argv.includes('--overlays')) { process.stderr.write("error: unknown option '--overlays'\\n"); process.exit(1); }\n`;

/** A fake 0.2.0 `cqrslens`: speaks --serve without the overlays capability and rejects `--overlays` one-shot. */
export const fakeServeCliWithoutOverlays = (): CliCommand => script('fake-serve-02.js', RejectOverlays + ServeScript.replace('CAPABLE', 'false'));

/** A fake older `cqrslens` that rejects --serve (and --overlays) with a usage error. */
export const fakeOldCli = (): CliCommand => script('fake-old.js', OldCliScript);
