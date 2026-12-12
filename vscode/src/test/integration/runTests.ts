import { mkdirSync, writeFileSync } from 'node:fs';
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
  const screenshot = process.env['NOCTUA_SCREENSHOT'];
  const userData = path.join(extensionRoot, '.vscode-test', screenshot ? 'user-data-screenshot' : 'user-data');
  if (screenshot) {
    // A maximised window with no welcome page, so the capture shows the extension and nothing else.
    mkdirSync(path.join(userData, 'User'), { recursive: true });
    writeFileSync(
      path.join(userData, 'User', 'settings.json'),
      JSON.stringify({ 'window.newWindowDimensions': 'maximized', 'workbench.startupEditor': 'none', 'workbench.tips.enabled': false, 'editor.minimap.enabled': false, 'chat.disableAIFeatures': true }),
    );
  }
  await runTests({
    version: process.env['NOCTUA_VSCODE_VERSION'] ?? 'stable',
    extensionDevelopmentPath: extensionRoot,
    extensionTestsPath: path.join(__dirname, 'index'),
    extensionTestsEnv: { ...(screenshot ? { NOCTUA_SCREENSHOT: screenshot, NOCTUA_SCREENSHOT_REQUEST: process.env['NOCTUA_SCREENSHOT_REQUEST'] ?? '', DISPLAY: process.env['DISPLAY'] ?? '' } : {}), NOCTUA_CLI_PATH: cliPath, NOCTUA_TEST_WORKSPACE: workspace, ...(process.env['DOTNET_ROOT'] ? { DOTNET_ROOT: process.env['DOTNET_ROOT'] } : {}) },
    // `--disable-extensions` raises an "extensions are temporarily disabled" toast that would land in the capture; an empty
    // extensions folder isolates the screenshot run the same way without it.
    launchArgs: [
      workspace,
      screenshot ? `--extensions-dir=${path.join(extensionRoot, '.vscode-test', 'extensions-screenshot')}` : '--disable-extensions',
      '--disable-workspace-trust',
      '--skip-welcome',
      '--skip-release-notes',
      `--user-data-dir=${userData}`,
    ],
  });
}

main().catch((error: unknown) => {
  console.error(error);
  process.exit(1);
});
