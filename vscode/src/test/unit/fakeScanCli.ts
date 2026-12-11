import { mkdtempSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import type { CliCommand } from '../../cli/args';
import { FixtureDir } from './fixtures';

/**
 * A stand-in for `cqrslens <target> ...` that serves the jt-clean fixtures. The target name selects a behaviour:
 * `/ok` succeeds, `/no-git` fails only the hotspot run, `/empty` exits 3 (no projects), `/slow` never finishes.
 */
export function fakeScanCli(): CliCommand {
  const dir = mkdtempSync(join(tmpdir(), 'noctua-fake-scan-'));
  const script = join(dir, 'fake-scan.js');
  const report = JSON.stringify(join(FixtureDir, 'jt-clean.report.json'));
  const hotspots = JSON.stringify(join(FixtureDir, 'jt-clean.hotspots.json'));
  writeFileSync(
    script,
    `const fs = require('fs');
const args = process.argv.slice(2);
const target = args[0];
if (target === '/slow') setInterval(() => {}, 1000);
else if (target === '/empty') { process.stderr.write('error: no projects found under /empty\\n'); process.exit(3); }
else if (args.includes('--hotspots')) {
  if (target === '/no-git') { process.stderr.write('error: unexpected\\n'); process.exit(5); }
  process.stdout.write(fs.readFileSync(${hotspots}, 'utf8'));
} else {
  fs.copyFileSync(${report}, args[args.indexOf('-o') + 1]);
  process.stdout.write('Scanned 13 project(s)\\n');
}
`,
  );
  return { command: process.execPath, prefixArgs: [script], display: 'fake-cqrslens' };
}
