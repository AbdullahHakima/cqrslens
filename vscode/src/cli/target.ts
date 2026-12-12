import { dirname } from 'node:path';

const SolutionExtensions = ['.sln', '.slnx'];

export function isSolutionFile(path: string): boolean {
  const lower = path.toLowerCase();
  return SolutionExtensions.some((ext) => lower.endsWith(ext));
}

/**
 * The folder report locations are relative to. The CLI reports paths relative to the solution's folder when given a
 * solution file, and relative to the folder itself otherwise.
 */
export function locationRootFor(target: string): string {
  return isSolutionFile(target) ? dirname(target) : target;
}
