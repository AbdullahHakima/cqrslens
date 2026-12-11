import * as path from 'node:path';
import * as vscode from 'vscode';
import { planComponentLenses, planHandlerLenses, type HandlerLensSpec } from '../model/codeLens';
import type { ScanResult } from '../session';
import { locationRange, locationUri } from './locations';

export class HandlerCodeLensProvider implements vscode.CodeLensProvider {
  private readonly changed = new vscode.EventEmitter<void>();
  readonly onDidChangeCodeLenses = this.changed.event;
  private byFile = new Map<string, HandlerLensSpec[]>();

  update(result: ScanResult | undefined): void {
    this.byFile = new Map();
    if (result !== undefined) {
      for (const spec of [...planHandlerLenses(result.report, result.hotspots), ...planComponentLenses(result.report)]) {
        const key = normalise(locationUri(result.locationRoot, spec.location).fsPath);
        const list = this.byFile.get(key) ?? [];
        list.push(spec);
        this.byFile.set(key, list);
      }
    }
    this.changed.fire();
  }

  provideCodeLenses(document: vscode.TextDocument): vscode.CodeLens[] {
    const specs = this.byFile.get(normalise(document.uri.fsPath)) ?? [];
    return specs
      .filter((spec) => spec.location.line <= document.lineCount)
      .map(
        (spec) =>
          new vscode.CodeLens(
            locationRange(spec.location),
            spec.requestFullName !== undefined
              ? { title: spec.title, tooltip: spec.tooltip, command: 'noctua.showSliceTrace', arguments: [spec.requestFullName] }
              : { title: spec.title, tooltip: spec.tooltip, command: '' },
          ),
      );
  }

  dispose(): void {
    this.changed.dispose();
  }
}

function normalise(fsPath: string): string {
  const resolved = path.resolve(fsPath);
  return process.platform === 'win32' ? resolved.toLowerCase() : resolved;
}
