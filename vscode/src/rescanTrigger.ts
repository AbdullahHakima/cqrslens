import { isAbsolute, relative } from 'node:path';

const TrackedExtensions = ['.cs', '.razor', '.cshtml', '.csproj', '.props', '.targets', '.sln', '.slnx', '.slnf'];
const TrackedNames = ['.cqrslens.json', 'cqrslens.json'];

/**
 * Whether saving `file` can change a scan of `root`: a scanned input type (the same set the CLI's cache tracks) inside the root.
 * Paths under bin/ and obj/ never count.
 */
export function isRescanTrigger(file: string, root: string): boolean {
  const rel = relative(root, file);
  if (rel.length === 0 || rel.startsWith('..') || isAbsolute(rel)) return false;
  const parts = rel.split(/[\\/]/).map((p) => p.toLowerCase());
  if (parts.some((p) => p === 'bin' || p === 'obj' || p === '.git' || p === 'node_modules')) return false;
  const name = parts[parts.length - 1] ?? '';
  return TrackedNames.includes(name) || TrackedExtensions.some((ext) => name.endsWith(ext));
}

/** Calls `action` once, `delayMs` after the last `schedule()`; `cancel()` drops a pending call. */
export class Debouncer {
  private timer: NodeJS.Timeout | undefined;

  constructor(
    private readonly delayMs: () => number,
    private readonly action: () => void,
  ) {}

  schedule(): void {
    if (this.timer !== undefined) clearTimeout(this.timer);
    this.timer = setTimeout(() => {
      this.timer = undefined;
      this.action();
    }, this.delayMs());
  }

  get pending(): boolean {
    return this.timer !== undefined;
  }

  cancel(): void {
    if (this.timer !== undefined) clearTimeout(this.timer);
    this.timer = undefined;
  }
}
