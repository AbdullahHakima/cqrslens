import * as vscode from 'vscode';
import { CliNotFoundError } from '../cli/args';
import { CliCancelledError } from '../cli/runner';
import type { ScanState } from '../session';

/** Status bar item: shows the scan state; while scanning, clicking it cancels. */
export class ScanStatusBar {
  private readonly item = vscode.window.createStatusBarItem('noctua.status', vscode.StatusBarAlignment.Left, 50);

  constructor() {
    this.item.name = 'Noctua scan';
    this.show({ kind: 'idle' });
    this.item.show();
  }

  show(state: ScanState): void {
    this.item.backgroundColor = undefined;
    switch (state.kind) {
      case 'idle':
        this.item.text = '$(eye) Noctua';
        this.item.tooltip = 'Noctua: scan the workspace';
        this.item.command = 'noctua.scan';
        break;
      case 'scanning':
        this.item.text = '$(sync~spin) Noctua: scanning…';
        this.item.tooltip = `Scanning ${state.target}. Click to cancel.`;
        this.item.command = 'noctua.cancelScan';
        break;
      case 'ready': {
        const { report } = state.result;
        const errors = report.checks.filter((c) => c.severity === 'error' && !c.known).length;
        const warnings = report.checks.filter((c) => c.severity === 'warning' && !c.known).length;
        const incomplete = !report.canRunStrictChecks;
        this.item.text = `${incomplete ? '$(warning)' : '$(eye)'} Noctua: ${report.requests.length} slices · ${errors}E ${warnings}W`;
        this.item.tooltip = [
          `Scanned ${state.result.target} in ${(state.result.elapsedMs / 1000).toFixed(1)} s (${report.scanner ?? 'text'} analysis).`,
          incomplete ? 'The scan was incomplete, so the CLI refused to run strict checks. See the Noctua output.' : undefined,
          'Click to rescan.',
        ]
          .filter((line) => line !== undefined)
          .join('\n');
        if (incomplete) this.item.backgroundColor = new vscode.ThemeColor('statusBarItem.warningBackground');
        this.item.command = 'noctua.scan';
        break;
      }
      case 'failed': {
        const error = state.error;
        if (error instanceof CliCancelledError) this.item.text = '$(circle-slash) Noctua: cancelled';
        else if (error instanceof CliNotFoundError) this.item.text = '$(error) Noctua: CLI not found';
        else this.item.text = '$(error) Noctua: scan failed';
        this.item.tooltip = `${error.message}\nClick to scan again.`;
        if (!(error instanceof CliCancelledError)) this.item.backgroundColor = new vscode.ThemeColor('statusBarItem.errorBackground');
        this.item.command = 'noctua.scan';
        break;
      }
    }
  }

  get text(): string {
    return this.item.text;
  }

  dispose(): void {
    this.item.dispose();
  }
}
