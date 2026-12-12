import { strict as assert } from 'node:assert';
import { rmSync, writeFileSync } from 'node:fs';
import * as path from 'node:path';
import * as vscode from 'vscode';
import type { NoctuaApi } from '../../extension';
import type { SliceNode } from '../../model/sliceTree';

const ExtensionId = 'cqrslens.noctua-vscode';

function cliPath(): string {
  const value = process.env['NOCTUA_CLI_PATH'];
  assert.ok(value, 'NOCTUA_CLI_PATH is not set');
  return value;
}

async function setCli(value: string): Promise<void> {
  await vscode.workspace.getConfiguration('noctua').update('cliPath', value, vscode.ConfigurationTarget.Global);
}

function walk(nodes: readonly SliceNode[], visit: (node: SliceNode) => void): void {
  for (const node of nodes) {
    visit(node);
    walk(node.children, visit);
  }
}

describe('Noctua extension in VS Code', function () {
  let api: NoctuaApi;

  before(async () => {
    const extension = vscode.extensions.getExtension<NoctuaApi>(ExtensionId);
    assert.ok(extension, `${ExtensionId} is not loaded`);
    const installedFrom = process.env['NOCTUA_EXPECT_INSTALLED_FROM'];
    if (installedFrom !== undefined) assert.ok(extension.extensionPath.startsWith(installedFrom), `running from ${extension.extensionPath}, not the installed .vsix`);
    api = await extension.activate();
    await setCli(cliPath());
  });

  it('registers the commands', async () => {
    const commands = await vscode.commands.getCommands(true);
    for (const id of ['noctua.scan', 'noctua.pickSolution', 'noctua.showSliceTrace', 'noctua.showImpact', 'noctua.cancelScan']) {
      assert.ok(commands.includes(id), `${id} missing`);
    }
  });

  it('reports a missing CLI cleanly and keeps working afterwards', async () => {
    await setCli('noctua-definitely-missing-cli');
    const state = await api.scan();
    assert.equal(state.kind, 'failed');
    assert.equal(state.kind === 'failed' && state.error.name, 'CliNotFoundError');
    assert.equal(api.statusText, '$(error) Noctua: CLI not found');
    await setCli(cliPath());
  });

  it('scans the workspace and fills the slice tree with navigable items', async () => {
    const state = await api.scan();
    assert.equal(state.kind, 'ready', state.kind === 'failed' ? state.error.message : '');
    if (state.kind !== 'ready') return;
    const report = state.result.report;
    const expected = process.env['NOCTUA_EXPECT_REQUESTS'];
    if (expected !== undefined) assert.equal(report.requests.length, Number(expected));
    assert.ok(report.requests.length > 0);

    const roots = api.tree.getChildren();
    assert.ok(roots.length > 0);
    let requests = 0;
    let handlersWithLocation = 0;
    walk(roots, (node) => {
      if (node.kind === 'request') requests++;
      if (node.kind === 'handler' && node.location) handlersWithLocation++;
    });
    assert.equal(requests, report.requests.length);
    assert.ok(handlersWithLocation > 0);
    assert.match(api.statusText, new RegExp(`Noctua: ${report.requests.length} slices`));

    // Clicking a handler runs its tree item command and opens the file at the handler line.
    let handler: SliceNode | undefined;
    walk(roots, (node) => {
      if (!handler && node.kind === 'handler' && node.location) handler = node;
    });
    assert.ok(handler?.location);
    await api.treeView.reveal(handler, { select: true, expand: true });
    assert.deepEqual(api.treeView.selection.map((n) => n.label), [handler.label]);
    const item = api.tree.getTreeItem(handler);
    assert.equal(item.command?.command, 'noctua.openLocation');
    await vscode.commands.executeCommand(item.command.command, ...(item.command.arguments ?? []));
    const editor = vscode.window.activeTextEditor;
    assert.ok(editor);
    assert.equal(path.basename(editor.document.uri.fsPath), path.basename(handler.location.file));
    assert.equal(editor.selection.active.line, handler.location.line - 1);
  });

  it('publishes architecture checks to the Problems panel', async () => {
    assert.equal(api.state.kind, 'ready');
    if (api.state.kind !== 'ready') return;
    const located = [...api.state.result.report.checks, ...api.state.result.report.diagnostics].filter((c) => c.location).length;
    const published = vscode.languages
      .getDiagnostics()
      .flatMap(([, list]) => list)
      .filter((d) => d.source === 'noctua');
    assert.equal(published.length, located);
    if (located > 0) assert.ok(published.every((d) => typeof d.code === 'string' && !d.message.includes('`')));
  });

  it('shows a CodeLens with metrics on a handler', async () => {
    assert.equal(api.state.kind, 'ready');
    if (api.state.kind !== 'ready') return;
    const result = api.state.result;
    const handler = result.report.handlers.find((h) => h.location && h.metrics);
    assert.ok(handler?.location);
    const uri = vscode.Uri.file(path.resolve(result.locationRoot, ...handler.location.file.split('/')));
    await vscode.window.showTextDocument(uri);
    const lenses = await vscode.commands.executeCommand<vscode.CodeLens[]>('vscode.executeCodeLensProvider', uri);
    const titles = lenses.map((l) => l.command?.title ?? '');
    assert.ok(
      titles.some((t) => t.includes(`${handler.metrics?.lines} lines`)),
      `no metrics lens in [${titles.join(' / ')}]`,
    );
  });

  it('shows a CodeLens with kind and metrics on a DbContext, service or entity', async () => {
    assert.equal(api.state.kind, 'ready');
    if (api.state.kind !== 'ready') return;
    const result = api.state.result;
    const component = result.report.components.find((c) => c.location);
    assert.ok(component?.location, 'the scan measured no components');
    const uri = vscode.Uri.file(path.resolve(result.locationRoot, ...component.location.file.split('/')));
    await vscode.window.showTextDocument(uri);
    const lenses = await vscode.commands.executeCommand<vscode.CodeLens[]>('vscode.executeCodeLensProvider', uri);
    const lens = lenses.find((l) => l.range.start.line === component.location!.line - 1 && (l.command?.title ?? '').includes(`${component.metrics.lines} lines`));
    assert.ok(lens, `no component lens in [${lenses.map((l) => l.command?.title ?? '').join(' / ')}]`);
    assert.match(lens.command?.title ?? '', /^(DbContext|Controller|Endpoint class|Aggregate root|Entity|Service) · /);
  });

  it('opens the slice trace and impact reports as Markdown previews', async () => {
    assert.equal(api.state.kind, 'ready');
    if (api.state.kind !== 'ready') return;
    const request = api.state.result.report.requests.find((r) => r.handlers.length > 0);
    assert.ok(request);
    const previewTabs = (name: string): number =>
      vscode.window.tabGroups.all.flatMap((g) => g.tabs).filter((t) => t.label.includes(name)).length;
    const waitForTab = async (name: string): Promise<boolean> => {
      for (let i = 0; i < 50 && previewTabs(name) === 0; i++) await new Promise((r) => setTimeout(r, 100));
      return previewTabs(name) > 0;
    };
    const labels = (): string => vscode.window.tabGroups.all.flatMap((g) => g.tabs).map((t) => t.label).join(' / ');
    await vscode.commands.executeCommand('noctua.showSliceTrace', request.fullName);
    assert.ok(await waitForTab('noctua-slice-trace'), `no slice trace preview tab in [${labels()}]`);
    await vscode.commands.executeCommand('noctua.showImpact', request.handlers[0]);
    assert.ok(await waitForTab('noctua-impact'), `no impact preview tab in [${labels()}]`);
  });

  it('scans a picked solution and resolves locations against its folder', async () => {
    const solutions = await vscode.workspace.findFiles('*.{sln,slnx}');
    if (solutions.length === 0) return;
    const solution = solutions[0]!.fsPath;
    const config = vscode.workspace.getConfiguration('noctua');
    await config.update('solution', solution, vscode.ConfigurationTarget.Global);
    try {
      const state = await api.scan();
      assert.equal(state.kind, 'ready', state.kind === 'failed' ? state.error.message : '');
      if (state.kind === 'ready') {
        assert.equal(state.result.target, solution);
        assert.equal(state.result.locationRoot, path.dirname(solution));
      }
    } finally {
      await config.update('solution', undefined, vscode.ConfigurationTarget.Global);
    }
  });

  it('runs scans through a warm cqrslens --serve, and one-shot when serverMode is off', async () => {
    assert.equal((await api.scan()).kind, 'ready');
    assert.equal(api.lastRunVia, 'serve');
    const config = vscode.workspace.getConfiguration('noctua');
    await config.update('serverMode', 'off', vscode.ConfigurationTarget.Global);
    try {
      assert.equal((await api.scan()).kind, 'ready');
      assert.equal(api.lastRunVia, 'one-shot');
    } finally {
      await config.update('serverMode', undefined, vscode.ConfigurationTarget.Global);
    }
  });

  it('rescans by itself after a scanned file is saved', async () => {
    assert.equal((await api.scan()).kind, 'ready');
    if (api.state.kind !== 'ready') return;
    const result = api.state.result;
    const anchor = result.report.requests.find((r) => r.location)?.location;
    assert.ok(anchor);
    const probe = path.join(result.locationRoot, path.dirname(anchor.file), 'NoctuaSaveProbe.cs');
    writeFileSync(probe, 'namespace NoctuaProbe;\n');
    try {
      const document = await vscode.workspace.openTextDocument(probe);
      const edit = new vscode.WorkspaceEdit();
      edit.insert(document.uri, new vscode.Position(1, 0), 'public sealed record NoctuaSaveProbeQuery : MediatR.IRequest<int>;\n');
      assert.ok(await vscode.workspace.applyEdit(edit));
      const before = api.scanCount;
      assert.ok(await document.save());
      for (let i = 0; i < 300 && api.scanCount === before; i++) await new Promise((r) => setTimeout(r, 100));
      assert.ok(api.scanCount > before, 'no rescan after save');
      assert.equal(api.state.kind, 'ready');
      if (api.state.kind === 'ready') assert.ok(api.state.result.report.requests.some((r) => r.name === 'NoctuaSaveProbeQuery'));
      await vscode.commands.executeCommand('workbench.action.closeActiveEditor');
    } finally {
      rmSync(probe, { force: true });
      await api.scan();
    }
  });

  it('scans unsaved edits as you type, one-shot too, and falls back to the disk after a revert', async () => {
    assert.equal((await api.scan()).kind, 'ready');
    if (api.state.kind !== 'ready') return;
    const result = api.state.result;
    const anchor = result.report.requests.find((r) => r.location)?.location;
    assert.ok(anchor);
    const probe = path.join(result.locationRoot, path.dirname(anchor.file), 'NoctuaDirtyProbe.cs');
    writeFileSync(probe, 'namespace NoctuaProbe;\n');
    const config = vscode.workspace.getConfiguration('noctua');
    await config.update('rescanOnChangeDelayMs', 200, vscode.ConfigurationTarget.Global);
    const sees = (): boolean => api.state.kind === 'ready' && api.state.result.report.requests.some((r) => r.name === 'NoctuaDirtyProbeQuery');
    const waitForRescan = async (before: number, why: string): Promise<void> => {
      for (let i = 0; i < 300 && (api.scanCount === before || api.state.kind === 'scanning'); i++) await new Promise((r) => setTimeout(r, 100));
      assert.ok(api.scanCount > before, why);
      // A newer change may restart the scan; wait for the last one to settle.
      for (let i = 0; i < 300 && api.state.kind === 'scanning'; i++) await new Promise((r) => setTimeout(r, 100));
    };
    try {
      const document = await vscode.workspace.openTextDocument(probe);
      await vscode.window.showTextDocument(document);
      const edit = new vscode.WorkspaceEdit();
      edit.insert(document.uri, new vscode.Position(1, 0), 'public sealed record NoctuaDirtyProbeQuery : MediatR.IRequest<int>;\n');
      let before = api.scanCount;
      assert.ok(await vscode.workspace.applyEdit(edit));
      assert.ok(document.isDirty);
      await waitForRescan(before, 'no rescan after an unsaved edit');
      assert.ok(sees(), 'the rescan did not see the unsaved buffer');
      assert.equal(api.lastRunVia, 'serve');

      await config.update('serverMode', 'off', vscode.ConfigurationTarget.Global);
      try {
        assert.equal((await api.scan()).kind, 'ready');
        assert.equal(api.lastRunVia, 'one-shot');
        assert.ok(sees(), 'the one-shot scan did not see the unsaved buffer');
      } finally {
        await config.update('serverMode', undefined, vscode.ConfigurationTarget.Global);
      }

      before = api.scanCount;
      await vscode.commands.executeCommand('workbench.action.files.revert');
      assert.ok(!document.isDirty);
      await waitForRescan(before, 'no rescan after a revert');
      assert.ok(!sees(), 'the reverted buffer is still scanned');
      await vscode.commands.executeCommand('workbench.action.closeActiveEditor');
    } finally {
      await config.update('rescanOnChangeDelayMs', undefined, vscode.ConfigurationTarget.Global);
      rmSync(probe, { force: true });
      await api.scan();
    }
  });

  it('cancels a running scan from the cancel command', async () => {
    const running = api.scan();
    await vscode.commands.executeCommand('noctua.cancelScan');
    const state = await running;
    // A very fast machine may finish before the cancel lands; both outcomes leave a usable state.
    assert.ok(state.kind === 'ready' || (state.kind === 'failed' && state.error.name === 'CliCancelledError'), state.kind);
    if (state.kind === 'failed') assert.equal(api.statusText, '$(circle-slash) Noctua: cancelled');
    assert.equal((await api.scan()).kind, 'ready');
  });
});
