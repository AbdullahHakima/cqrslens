import { mkdtemp, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { isAbsolute, join, relative } from 'node:path';

/** Unsaved editor buffers: absolute path → buffer text (docs/design/unsaved-buffers.md). */
export type SourceOverlays = Readonly<Record<string, string>>;

/** The minimal view of an open editor document that overlay collection needs. */
export interface OpenDocument {
  readonly scheme: string;
  readonly fsPath: string;
  readonly isDirty: boolean;
  getText(): string;
}

/** Whether an unsaved buffer of `file` is sent as an overlay for a scan of `root`: a `.cs` file inside the root, outside bin/obj. */
export function isOverlayCandidate(file: string, root: string): boolean {
  const rel = relative(root, file);
  if (rel.length === 0 || rel.startsWith('..') || isAbsolute(rel)) return false;
  const parts = rel.split(/[\\/]/).map((p) => p.toLowerCase());
  if (parts.some((p) => p === 'bin' || p === 'obj' || p === '.git' || p === 'node_modules')) return false;
  return (parts[parts.length - 1] ?? '').endsWith('.cs');
}

/** The dirty `file:` documents that a scan of `root` should see instead of their disk content; `undefined` when there are none. */
export function collectOverlays(documents: readonly OpenDocument[], root: string): SourceOverlays | undefined {
  const overlays: Record<string, string> = {};
  let count = 0;
  for (const document of documents) {
    if (document.scheme !== 'file' || !document.isDirty || !isOverlayCandidate(document.fsPath, root)) continue;
    overlays[document.fsPath] = document.getText();
    count++;
  }
  return count > 0 ? overlays : undefined;
}

export function hasOverlays(overlays: SourceOverlays | undefined): overlays is SourceOverlays {
  return overlays !== undefined && Object.keys(overlays).length > 0;
}

/**
 * Writes overlays to a private temp file for a one-shot `cqrslens --overlays FILE` run. Call `dispose()` when the run is over;
 * it removes the file and its folder.
 */
export async function writeOverlayFile(overlays: SourceOverlays): Promise<{ readonly path: string; dispose(): Promise<void> }> {
  const dir = await mkdtemp(join(tmpdir(), 'noctua-overlays-'));
  const path = join(dir, 'overlays.json');
  await writeFile(path, JSON.stringify(overlays), { encoding: 'utf8', mode: 0o600 });
  return { path, dispose: () => rm(dir, { recursive: true, force: true }) };
}
