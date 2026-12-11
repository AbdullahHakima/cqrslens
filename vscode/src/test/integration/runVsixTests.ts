import { spawnSync } from 'node:child_process';
import { mkdtempSync, readdirSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import * as path from 'node:path';
import { downloadAndUnzipVSCode, resolveCliArgsFromVSCodeExecutablePath, runTests } from '@vscode/test-electron';

/**
 * Package smoke test: installs the built .vsix into a clean extensions folder and runs the integration suite against the
 * installed copy, not the source tree. The development path is an empty placeholder extension that only hosts the tests.
 * NOCTUA_VSIX picks the package (default: the newest noctua-vscode-*.vsix in ../../cqrslens-artifacts).
 */
async function main(): Promise<void> {
  const extensionRoot = path.resolve(__dirname, '..', '..', '..');
  const repoRoot = path.resolve(extensionRoot, '..');
  const artifacts = path.resolve(repoRoot, '..', 'cqrslens-artifacts');
  const vsix =
    process.env['NOCTUA_VSIX'] ??
    path.join(
      artifacts,
      readdirSync(artifacts)
        .filter((f) => /^noctua-vscode-.*\.vsix$/.test(f))
        .sort()
        .pop() ?? 'missing.vsix',
    );
  const workspace = process.env['NOCTUA_TEST_WORKSPACE'] ?? path.join(repoRoot, 'samples', 'SampleShop');
  const cliPath = process.env['NOCTUA_CLI_PATH'] ?? path.join(repoRoot, 'src', 'CqrsLens.Cli', 'bin', 'Release', 'net8.0', 'cqrslens.dll');

  const executable = await downloadAndUnzipVSCode(process.env['NOCTUA_VSCODE_VERSION'] ?? 'stable');
  const extensionsDir = mkdtempSync(path.join(tmpdir(), 'noctua-vsix-ext-'));
  const [cli, ...cliArgs] = resolveCliArgsFromVSCodeExecutablePath(executable);
  const install = spawnSync(cli!, [...cliArgs, `--extensions-dir=${extensionsDir}`, '--install-extension', vsix], { encoding: 'utf8' });
  process.stdout.write(install.stdout);
  if (install.status !== 0) throw new Error(`Installing ${vsix} failed: ${install.stderr}`);

  const host = mkdtempSync(path.join(tmpdir(), 'noctua-vsix-host-'));
  writeFileSync(
    path.join(host, 'package.json'),
    JSON.stringify({ name: 'noctua-vsix-test-host', publisher: 'cqrslens', version: '0.0.0', engines: { vscode: '*' } }),
  );
  await runTests({
    vscodeExecutablePath: executable,
    extensionDevelopmentPath: host,
    extensionTestsPath: path.join(__dirname, 'index'),
    extensionTestsEnv: {
      NOCTUA_CLI_PATH: cliPath,
      NOCTUA_TEST_WORKSPACE: workspace,
      NOCTUA_EXPECT_INSTALLED_FROM: extensionsDir,
      ...(process.env['DOTNET_ROOT'] ? { DOTNET_ROOT: process.env['DOTNET_ROOT'] } : {}),
    },
    launchArgs: [
      workspace,
      `--extensions-dir=${extensionsDir}`,
      '--disable-workspace-trust',
      '--skip-welcome',
      '--skip-release-notes',
      `--user-data-dir=${path.join(extensionRoot, '.vscode-test', 'user-data-vsix')}`,
    ],
  });
  console.log(`VSIX smoke test passed: ${vsix}`);
}

main().catch((error: unknown) => {
  console.error(error);
  process.exit(1);
});
