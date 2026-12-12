import { mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import * as path from 'node:path';
import * as vscode from 'vscode';
import { CliNotFoundError, impactArgs, resolveCli, sliceTraceArgs, type AnalysisMode, type ScanSettings } from './cli/args';
import { createBackend, type CliBackend, type ServerMode } from './cli/backend';
import { CliCancelledError } from './cli/runner';
import { locationRootFor } from './cli/target';
import { collectOverlays, isOverlayCandidate, type SourceOverlays } from './cli/overlays';
import { Debouncer, isRescanTrigger } from './rescanTrigger';
import type { SourceLocation } from './model/report';
import type { SliceNode } from './model/sliceTree';
import { runScan, type ScanResult, type ScanState } from './session';
import { publishDiagnostics } from './views/diagnosticsPublisher';
import { HandlerCodeLensProvider } from './views/handlerCodeLensProvider';
import { openLocation } from './views/locations';
import { SliceTreeProvider } from './views/sliceTreeProvider';
import { ScanStatusBar } from './views/statusBar';

export const InstallCommand = 'dotnet tool install -g CqrsLens';

/** Returned from `activate` so integration tests can drive and observe the extension. */
export interface NoctuaApi {
  scan(): Promise<ScanState>;
  readonly state: ScanState;
  readonly statusText: string;
  readonly tree: SliceTreeProvider;
  readonly treeView: vscode.TreeView<SliceNode>;
  /** How the last CLI run was executed. */
  readonly lastRunVia: 'serve' | 'one-shot' | undefined;
  /** Completed scans (successful or not), so tests can wait for a save-triggered rescan. */
  readonly scanCount: number;
}

interface Settings {
  readonly cliPath: string;
  readonly scan: ScanSettings;
  readonly solution: string | undefined;
  readonly timeoutMs: number;
  readonly serverMode: ServerMode;
  readonly rescanOnSave: boolean;
  readonly rescanOnSaveDelayMs: number;
  readonly rescanOnChange: boolean;
  readonly rescanOnChangeDelayMs: number;
}

function workspaceRoot(): string | undefined {
  return vscode.workspace.workspaceFolders?.[0]?.uri.fsPath;
}

function readSettings(): Settings {
  const config = vscode.workspace.getConfiguration('noctua');
  const root = workspaceRoot();
  const absolute = (value: string): string | undefined => {
    const trimmed = value.trim();
    if (trimmed.length === 0) return undefined;
    return path.isAbsolute(trimmed) || root === undefined ? trimmed : path.resolve(root, trimmed);
  };
  const analysis: AnalysisMode = config.get<string>('analysis') === 'roslyn' ? 'roslyn' : 'text';
  return {
    cliPath: config.get<string>('cliPath') ?? 'cqrslens',
    scan: { analysis, configFile: absolute(config.get<string>('configFile') ?? '') },
    solution: absolute(config.get<string>('solution') ?? ''),
    timeoutMs: Math.max(10, config.get<number>('timeoutSeconds') ?? 600) * 1000,
    serverMode: config.get<string>('serverMode') === 'off' ? 'off' : 'auto',
    rescanOnSave: config.get<boolean>('rescanOnSave') ?? true,
    rescanOnSaveDelayMs: Math.max(0, config.get<number>('rescanOnSaveDelayMs') ?? 600),
    rescanOnChange: config.get<boolean>('rescanOnChange') ?? true,
    rescanOnChangeDelayMs: Math.max(0, config.get<number>('rescanOnChangeDelayMs') ?? 1500),
  };
}

class Controller implements vscode.Disposable {
  private stateValue: ScanState = { kind: 'idle' };
  private running: AbortController | undefined;
  private current: Promise<ScanState> | undefined;
  readonly tree = new SliceTreeProvider();
  readonly treeView = vscode.window.createTreeView('noctua.slices', { treeDataProvider: this.tree, showCollapseAll: true });
  private readonly lenses = new HandlerCodeLensProvider();
  private readonly status = new ScanStatusBar();
  private readonly diagnostics = vscode.languages.createDiagnosticCollection('noctua');
  private readonly output = vscode.window.createOutputChannel('Noctua');
  private backend: { readonly key: string; readonly instance: CliBackend } | undefined;
  private scans = 0;
  private readonly saveRescan = new Debouncer(() => readSettings().rescanOnSaveDelayMs, () => void this.rescanLatest());
  private readonly changeRescan = new Debouncer(() => readSettings().rescanOnChangeDelayMs, () => void this.rescanLatest());
  /** Paths whose unsaved buffers the last scan used; closing one without saving must rescan from disk. */
  private overlaidPaths = new Set<string>();

  register(context: vscode.ExtensionContext): void {
    context.subscriptions.push(
      this,
      this.treeView,
      vscode.languages.registerCodeLensProvider({ language: 'csharp', scheme: 'file' }, this.lenses),
      vscode.commands.registerCommand('noctua.scan', () => this.scan()),
      vscode.commands.registerCommand('noctua.cancelScan', () => this.cancel()),
      vscode.commands.registerCommand('noctua.pickSolution', () => this.pickSolution()),
      vscode.commands.registerCommand('noctua.showSliceTrace', (arg?: SliceNode | string) => this.showSliceTrace(arg)),
      vscode.commands.registerCommand('noctua.showImpact', (arg?: SliceNode | string) => this.showImpact(arg)),
      vscode.commands.registerCommand('noctua.openLocation', (root: string, location: SourceLocation) => openLocation(root, location)),
      vscode.workspace.onDidSaveTextDocument((document) => this.onSaved(document)),
      vscode.workspace.onDidChangeTextDocument((event) => this.onChanged(event)),
      vscode.workspace.onDidCloseTextDocument((document) => this.onClosed(document)),
    );
  }

  get state(): ScanState {
    return this.stateValue;
  }

  get statusText(): string {
    return this.status.text;
  }

  private get lastResult(): ScanResult | undefined {
    const state = this.stateValue;
    return state.kind === 'ready' ? state.result : state.kind === 'failed' ? state.previous : undefined;
  }

  private setState(state: ScanState): void {
    this.stateValue = state;
    this.status.show(state);
    void vscode.commands.executeCommand('setContext', 'noctua.scanning', state.kind === 'scanning');
  }

  private log(line: string): void {
    this.output.appendLine(line);
  }

  private target(settings: Settings): string | undefined {
    return settings.solution ?? workspaceRoot();
  }

  /** The CLI backend for the current settings; rebuilt (and the old server stopped) when the CLI path or server mode changes. */
  private cliBackend(settings: Settings): { readonly backend: CliBackend; readonly display: string } {
    const cli = resolveCli(settings.cliPath, workspaceRoot());
    const key = `${cli.command}\u0000${cli.prefixArgs.join('\u0000')}\u0000${settings.serverMode}`;
    if (this.backend?.key !== key) {
      this.backend?.instance.dispose();
      this.backend = { key, instance: createBackend(cli, settings.serverMode, (line) => this.log(line)) };
    }
    return { backend: this.backend.instance, display: cli.display };
  }

  get lastRunVia(): 'serve' | 'one-shot' | undefined {
    return this.backend?.instance.lastRunVia;
  }

  get scanCount(): number {
    return this.scans;
  }

  /** Rescan on save: only after a first scan, only for scanned inputs under the scanned root, debounced. */
  private onSaved(document: vscode.TextDocument): void {
    if (document.uri.scheme !== 'file' || this.stateValue.kind === 'idle') return;
    const settings = readSettings();
    if (!settings.rescanOnSave) return;
    const target = this.target(settings);
    if (target === undefined || !isRescanTrigger(document.uri.fsPath, locationRootFor(target))) return;
    // The save covers any pending edit rescan.
    this.changeRescan.cancel();
    this.saveRescan.schedule();
  }

  /** Rescan as the user types (debounced): only after a first scan, only for `.cs` buffers under the scanned root. Reverts count too. */
  private onChanged(event: vscode.TextDocumentChangeEvent): void {
    const document = event.document;
    if (event.contentChanges.length === 0 || document.uri.scheme !== 'file' || this.stateValue.kind === 'idle') return;
    const settings = readSettings();
    if (!settings.rescanOnChange) return;
    const target = this.target(settings);
    if (target === undefined || !isOverlayCandidate(document.uri.fsPath, locationRootFor(target))) return;
    if (this.saveRescan.pending) return;
    this.changeRescan.schedule();
  }

  /** A buffer the last scan used was closed without saving: the views must fall back to the disk content. */
  private onClosed(document: vscode.TextDocument): void {
    if (document.uri.scheme !== 'file' || !this.overlaidPaths.has(document.uri.fsPath)) return;
    if (!readSettings().rescanOnChange) return;
    this.changeRescan.schedule();
  }

  /** Latest state wins: a save or edit during a scan cancels it and scans again. */
  private async rescanLatest(): Promise<void> {
    if (this.current !== undefined) {
      this.log('A file changed during the scan; restarting it.');
      this.cancel();
      await this.current;
    }
    await this.scan();
  }

  scan(): Promise<ScanState> {
    if (this.current !== undefined) return this.current;
    this.current = this.doScan().finally(() => {
      this.current = undefined;
    });
    return this.current;
  }

  private async doScan(): Promise<ScanState> {
    const settings = readSettings();
    const target = this.target(settings);
    const previous = this.lastResult;
    if (target === undefined) {
      void vscode.window.showWarningMessage('Noctua: open a folder or pick a solution before scanning.');
      return this.stateValue;
    }
    const controller = new AbortController();
    this.running = controller;
    this.setState({ kind: 'scanning', target });
    try {
      const { backend, display } = this.cliBackend(settings);
      const overlays = this.overlays(target);
      this.overlaidPaths = new Set(Object.keys(overlays ?? {}));
      const result = await runScan({
        overlays,
        run: (args, options) => backend.run(args, options),
        display,
        target,
        settings: settings.scan,
        timeoutMs: settings.timeoutMs,
        signal: controller.signal,
        log: (line) => this.log(line),
      });
      this.apply(result);
      this.setState({ kind: 'ready', result });
    } catch (error) {
      const failure = error instanceof Error ? error : new Error(String(error));
      this.setState({ kind: 'failed', error: failure, previous });
      this.report(failure);
    } finally {
      this.running = undefined;
      this.scans++;
    }
    return this.stateValue;
  }

  /** The unsaved `.cs` buffers under the scanned root (docs/design/unsaved-buffers.md). */
  private overlays(target: string): SourceOverlays | undefined {
    const documents = vscode.workspace.textDocuments.map((d) => ({ scheme: d.uri.scheme, fsPath: d.uri.fsPath, isDirty: d.isDirty, getText: () => d.getText() }));
    return collectOverlays(documents, locationRootFor(target));
  }

  private apply(result: ScanResult): void {
    this.tree.update(result);
    this.lenses.update(result);
    const unlocated = publishDiagnostics(this.diagnostics, result);
    this.log(
      `Scan finished: ${result.report.requests.length} requests, ${result.report.checks.length} check findings` +
        (unlocated > 0 ? `, ${unlocated} without a source location (not shown in Problems)` : '') +
        (result.hotspots === undefined ? ', hotspots unavailable' : `, hotspots from ${result.hotspots.churnSource}`) +
        '.',
    );
    if (!result.report.canRunStrictChecks) {
      this.log('The scan was incomplete (for example unresolved or skipped files), so the CLI refused to run strict checks.');
    }
  }

  private report(error: Error): void {
    this.log(`Error: ${error.message}`);
    if (error instanceof CliCancelledError) return;
    if (error instanceof CliNotFoundError) {
      void vscode.window
        .showErrorMessage(`Noctua could not start the cqrslens CLI. ${error.message} Install it with "${InstallCommand}" or set noctua.cliPath.`, 'Open settings', 'Copy install command')
        .then((choice) => {
          if (choice === 'Open settings') void vscode.commands.executeCommand('workbench.action.openSettings', 'noctua.cliPath');
          if (choice === 'Copy install command') void vscode.env.clipboard.writeText(InstallCommand);
        });
      return;
    }
    void vscode.window.showErrorMessage(`Noctua: ${error.message}`, 'Show output').then((choice) => {
      if (choice === 'Show output') this.output.show();
    });
  }

  cancel(): void {
    this.running?.abort();
  }

  private async pickSolution(): Promise<void> {
    const files = await vscode.workspace.findFiles('**/*.{sln,slnx}', '**/{node_modules,bin,obj,.git}/**', 500);
    const root = workspaceRoot();
    type Pick = vscode.QuickPickItem & { readonly value: string };
    const items: Pick[] = [
      { label: '$(folder) Workspace folder', description: 'scan the folder, no solution', value: '' },
      ...files
        .map((uri) => uri.fsPath)
        .sort()
        .map((file) => ({ label: path.basename(file), description: root ? path.relative(root, path.dirname(file)) || '.' : path.dirname(file), value: file })),
    ];
    const choice = await vscode.window.showQuickPick(items, { placeHolder: 'Pick the solution Noctua scans' });
    if (choice === undefined) return;
    const stored = choice.value === '' || root === undefined ? choice.value : path.relative(root, choice.value);
    await vscode.workspace.getConfiguration('noctua').update('solution', stored, vscode.ConfigurationTarget.Workspace);
    await this.scan();
  }

  private async ensureResult(): Promise<ScanResult | undefined> {
    if (this.lastResult !== undefined) return this.lastResult;
    await this.scan();
    return this.lastResult;
  }

  private async showSliceTrace(arg?: SliceNode | string): Promise<void> {
    let request = typeof arg === 'string' ? arg : arg?.fullName;
    if (request === undefined) {
      const result = await this.ensureResult();
      if (result === undefined) return;
      const pick = await vscode.window.showQuickPick(
        result.report.requests.map((r) => ({ label: r.name, description: r.kind, detail: r.fullName })),
        { placeHolder: 'Slice to trace', matchOnDetail: true },
      );
      request = pick?.detail;
    }
    if (request !== undefined) await this.renderMarkdown('slice trace', (target, out, settings) => sliceTraceArgs(target, request, out, settings));
  }

  private async showImpact(arg?: SliceNode | string): Promise<void> {
    let impactTarget = typeof arg === 'string' ? arg : arg?.fullName;
    if (impactTarget === undefined) {
      const result = await this.ensureResult();
      if (result === undefined) return;
      const items = [
        ...result.report.requests.map((r) => ({ label: r.name, description: r.kind, detail: r.fullName })),
        ...result.report.handlers.map((h) => ({ label: h.name, description: 'handler', detail: h.fullName })),
      ];
      const pick = await vscode.window.showQuickPick(items, { placeHolder: 'Impact of changing… (or press Escape to type a project, entity or DbContext)', matchOnDetail: true });
      impactTarget = pick?.detail ?? (await vscode.window.showInputBox({ prompt: 'Impact target: a type, project, entity or DbContext name' }));
    }
    if (impactTarget !== undefined && impactTarget.trim().length > 0) {
      const value = impactTarget.trim();
      await this.renderMarkdown('impact', (target, out, settings) => impactArgs(target, value, out, settings));
    }
  }

  private async renderMarkdown(what: string, build: (target: string, out: string, settings: ScanSettings) => string[]): Promise<void> {
    const settings = readSettings();
    const target = this.target(settings);
    if (target === undefined) return;
    const dir = await mkdtemp(path.join(tmpdir(), 'noctua-md-'));
    const out = path.join(dir, `noctua-${what.replace(/\s+/g, '-')}.md`);
    try {
      const { backend, display } = this.cliBackend(settings);
      const args = build(target, out, settings.scan);
      this.log(`$ ${display} ${args.join(' ')}`);
      await vscode.window.withProgress(
        { location: vscode.ProgressLocation.Notification, title: `Noctua: building ${what}…`, cancellable: true },
        async (_progress, token) => {
          const controller = new AbortController();
          token.onCancellationRequested(() => controller.abort());
          await backend.run(args, { signal: controller.signal, timeoutMs: settings.timeoutMs, overlays: this.overlays(target) });
        },
      );
      await vscode.commands.executeCommand('markdown.showPreview', vscode.Uri.file(out));
    } catch (error) {
      this.report(error instanceof Error ? error : new Error(String(error)));
      await rm(dir, { recursive: true, force: true });
    }
  }

  dispose(): void {
    this.saveRescan.cancel();
    this.changeRescan.cancel();
    this.running?.abort();
    this.backend?.instance.dispose();
    this.tree.dispose();
    this.lenses.dispose();
    this.status.dispose();
    this.diagnostics.dispose();
    this.output.dispose();
  }
}

export function activate(context: vscode.ExtensionContext): NoctuaApi {
  const controller = new Controller();
  controller.register(context);
  return {
    scan: () => controller.scan(),
    get state() {
      return controller.state;
    },
    get statusText() {
      return controller.statusText;
    },
    tree: controller.tree,
    treeView: controller.treeView,
    get lastRunVia() {
      return controller.lastRunVia;
    },
    get scanCount() {
      return controller.scanCount;
    },
  };
}

export function deactivate(): void {
  // Disposables registered on the context are cleaned up by VS Code.
}
