import * as path from 'node:path';
import * as vscode from 'vscode';
import type { SourceLocation } from '../model/report';

export function locationUri(root: string, location: SourceLocation): vscode.Uri {
  return vscode.Uri.file(path.resolve(root, ...location.file.split('/')));
}

export function locationRange(location: SourceLocation): vscode.Range {
  const position = new vscode.Position(location.line - 1, location.column - 1);
  return new vscode.Range(position, position);
}

/** Opens a report location, used by tree items. */
export async function openLocation(root: string, location: SourceLocation): Promise<void> {
  const range = locationRange(location);
  await vscode.window.showTextDocument(locationUri(root, location), { selection: range, preview: true });
}
