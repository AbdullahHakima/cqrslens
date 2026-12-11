import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';

/** Test fixtures live in vscode/test-fixtures; compiled tests run from vscode/lib/test/unit. */
export const FixtureDir = resolve(__dirname, '..', '..', '..', 'test-fixtures');

export function fixture(name: string): string {
  return readFileSync(resolve(FixtureDir, name), 'utf8');
}

/** A minimal valid report, with overrides, for focused cases. */
export function minimalReport(overrides: Record<string, unknown> = {}): string {
  return JSON.stringify({ schemaVersion: 1, requests: [], handlers: [], checks: [], ...overrides });
}
