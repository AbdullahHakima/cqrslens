import { spawnSync } from 'node:child_process';
import { strict as assert } from 'node:assert';
import * as path from 'node:path';
import * as vscode from 'vscode';
import type { NoctuaApi } from '../../extension';
import type { SliceNode } from '../../model/sliceTree';

const delay = (ms: number): Promise<void> => new Promise((r) => setTimeout(r, ms));

/** Not a test: stages the UI (slice tree, handler with CodeLens, Problems panel) and captures the X display with ffmpeg. */
describe('Noctua screenshot', () => {
  it('captures the extension in use', async () => {
    const output = process.env['NOCTUA_SCREENSHOT'];
    assert.ok(output);
    const extension = vscode.extensions.getExtension<NoctuaApi>('cqrslens.noctua-vscode');
    assert.ok(extension);
    const api = await extension.activate();
    await vscode.workspace.getConfiguration('noctua').update('cliPath', process.env['NOCTUA_CLI_PATH'], vscode.ConfigurationTarget.Global);
    const state = await api.scan();
    assert.equal(state.kind, 'ready');
    if (state.kind !== 'ready') return;

    const wanted = process.env['NOCTUA_SCREENSHOT_REQUEST'];
    const request = state.result.report.requests.find((r) => r.name === wanted) ?? state.result.report.requests[0];
    assert.ok(request);
    let handlerNode: SliceNode | undefined;
    const walk = (nodes: readonly SliceNode[]): void =>
      nodes.forEach((n) => {
        if (!handlerNode && n.kind === 'handler' && n.fullName === request.handlers[0]) handlerNode = n;
        walk(n.children);
      });
    walk(api.tree.getChildren());
    assert.ok(handlerNode?.location);

    await vscode.commands.executeCommand('workbench.view.extension.noctua');
    await api.treeView.reveal(handlerNode, { select: true, expand: true, focus: false });
    const uri = vscode.Uri.file(path.resolve(state.result.locationRoot, ...handlerNode.location.file.split('/')));
    const line = Math.max(0, handlerNode.location.line - 4);
    await vscode.window.showTextDocument(uri, { selection: new vscode.Range(line, 0, line, 0) });
    await vscode.commands.executeCommand('workbench.actions.view.problems');
    await vscode.commands.executeCommand('workbench.action.closeAuxiliaryBar');
    await vscode.commands.executeCommand('notifications.clearAll');
    await vscode.commands.executeCommand('workbench.action.focusActiveEditorGroup');
    await delay(4000);

    const display = process.env['DISPLAY'] ?? ':99';
    const size = process.env['NOCTUA_SCREEN_SIZE'] ?? '1600x1000';
    const result = spawnSync('ffmpeg', ['-y', '-loglevel', 'error', '-f', 'x11grab', '-draw_mouse', '0', '-video_size', size, '-i', display, '-frames:v', '1', output], { encoding: 'utf8' });
    assert.equal(result.status, 0, result.stderr);
  });
});
