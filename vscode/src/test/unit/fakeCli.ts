import { chmodSync, mkdtempSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import type { CliCommand } from '../../cli/args';

/**
 * A stand-in for cqrslens: a Node script that behaves according to its first argument.
 * `ok` echoes its arguments as JSON, `fail` exits 2 with a stderr message, `sleep` never exits on its own.
 */
export function fakeCli(): CliCommand {
  const dir = mkdtempSync(join(tmpdir(), 'noctua-fake-cli-'));
  const script = join(dir, 'fake-cqrslens.js');
  writeFileSync(
    script,
    [
      "const mode = process.argv[2];",
      "if (mode === 'ok') { process.stdout.write(JSON.stringify(process.argv.slice(3))); process.exit(0); }",
      "if (mode === 'fail') { process.stderr.write('warming up\\nerror: path not found: /nope\\n'); process.exit(2); }",
      "if (mode === 'strict') { process.exit(4); }",
      "if (mode === 'sleep') { setInterval(() => {}, 1000); }",
    ].join('\n'),
  );
  chmodSync(script, 0o755);
  return { command: process.execPath, prefixArgs: [script], display: 'fake-cqrslens' };
}
