import * as path from 'node:path';
import { runTests } from '@vscode/test-electron';

/**
 * Runs the integration suite in a real VS Code (downloaded into .vscode-test/). Headless on Linux under xvfb-run.
 * NOCTUA_TEST_WORKSPACE picks the workspace (default: samples/SampleShop in this repo);
 * NOCTUA_CLI_PATH picks the CLI (default: the Release build of src/CqrsLens.Cli).
 */
async function main(): Promise<void> {
  const extensionRoot = path.resolve(__dirname, '..', '..', '..');
  const repoRoot = path.resolve(extensionRoot, '..');
  const workspace = process.env['NOCTUA_TEST_WORKSPACE'] ?? path.join(repoRoot, 'samples', 'SampleShop');
  const cliPath = process.env['NOCTUA_CLI_PATH'] ?? path.join(repoRoot, 'src', 'CqrsLens.Cli', 'bin', 'Release', 'net8.0', 'cqrslens.dll');
  const userData = path.join(extensionRoot, '.vscode-test', 'user-data');
  await runTests({
    version: process.env['NOCTUA_VSCODE_VERSION'] ?? 'stable',
    extensionDevelopmentPath: extensionRoot,
    extensionTestsPath: path.join(__dirname, 'index'),
    extensionTestsEnv: { NOCTUA_CLI_PATH: cliPath, NOCTUA_TEST_WORKSPACE: workspace, ...(process.env['DOTNET_ROOT'] ? { DOTNET_ROOT: process.env['DOTNET_ROOT'] } : {}) },
    launchArgs: [workspace, '--disable-extensions', '--disable-workspace-trust', '--skip-welcome', '--skip-release-notes', `--user-data-dir=${userData}`],
  });
}

main().catch((error: unknown) => {
  console.error(error);
  process.exit(1);
});
