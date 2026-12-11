import { existsSync } from 'node:fs';
import { isAbsolute, join, resolve } from 'node:path';

/** What to start: an executable plus arguments that always come first (the dll when run through `dotnet`). */
export interface CliCommand {
  readonly command: string;
  readonly prefixArgs: readonly string[];
  /** Human-readable form for messages. */
  readonly display: string;
}

export type AnalysisMode = 'text' | 'roslyn';

export interface ScanSettings {
  readonly analysis: AnalysisMode;
  /** Absolute path, or undefined for the CLI's own config discovery. */
  readonly configFile: string | undefined;
}

export class CliNotFoundError extends Error {
  constructor(
    readonly cliPath: string,
    detail: string,
  ) {
    super(detail);
    this.name = 'CliNotFoundError';
  }
}

/**
 * Resolves the `noctua.cliPath` setting. A `.dll` runs through `dotnet`; anything else is started directly
 * (a bare name such as `cqrslens` is looked up on PATH by the OS when spawned).
 */
export function resolveCli(cliPath: string, workspaceRoot: string | undefined, env: NodeJS.ProcessEnv = process.env): CliCommand {
  const trimmed = cliPath.trim();
  const value = trimmed.length > 0 ? trimmed : 'cqrslens';
  const looksLikePath = value.includes('/') || value.includes('\\');
  const absolute = looksLikePath && !isAbsolute(value) && workspaceRoot !== undefined ? resolve(workspaceRoot, value) : value;
  if (absolute.toLowerCase().endsWith('.dll')) {
    if (!existsSync(absolute)) throw new CliNotFoundError(value, `The CLI assembly ${absolute} does not exist.`);
    const dotnet = dotnetHost(env);
    return { command: dotnet, prefixArgs: [absolute], display: `${dotnet} ${absolute}` };
  }
  if (looksLikePath && !existsSync(absolute)) throw new CliNotFoundError(value, `The CLI ${absolute} does not exist.`);
  return { command: absolute, prefixArgs: [], display: absolute };
}

/**
 * The `dotnet` host for running a dll. A user-local install (for example ~/.dotnet) is often on DOTNET_ROOT but not on the PATH
 * that VS Code resolves from the login shell, so DOTNET_ROOT wins when it holds a host.
 */
export function dotnetHost(env: NodeJS.ProcessEnv): string {
  const root = env['DOTNET_ROOT'];
  if (root !== undefined && root.length > 0) {
    const candidate = join(root, process.platform === 'win32' ? 'dotnet.exe' : 'dotnet');
    if (existsSync(candidate)) return candidate;
  }
  return 'dotnet';
}

function common(settings: ScanSettings): string[] {
  const args = ['--no-banner'];
  if (settings.analysis === 'roslyn') args.push('--analysis', 'roslyn');
  if (settings.configFile !== undefined) args.push('--config', settings.configFile);
  return args;
}

/** Full scan to a JSON file; the file, not stdout, carries the report, so console noise cannot break parsing. */
export function scanArgs(target: string, outputFile: string, settings: ScanSettings): string[] {
  return [target, '--format', 'json', '-o', outputFile, ...common(settings)];
}

export function hotspotArgs(target: string, settings: ScanSettings): string[] {
  return [target, '--hotspots', '--format', 'json', ...common(settings)];
}

export function sliceTraceArgs(target: string, request: string, outputFile: string, settings: ScanSettings): string[] {
  return [target, '--slice', request, '--format', 'md', '-o', outputFile, ...common(settings)];
}

export function impactArgs(target: string, impactTarget: string, outputFile: string, settings: ScanSettings): string[] {
  return [target, '--impact', impactTarget, '--format', 'md', '-o', outputFile, ...common(settings)];
}

/** The CLI's documented exit codes (`cqrslens --help`). */
export function describeExitCode(code: number): string {
  switch (code) {
    case 0:
      return 'ok';
    case 1:
      return 'usage error';
    case 2:
      return 'path not found';
    case 3:
      return 'no projects found';
    case 4:
      return 'strict check failure';
    case 5:
      return 'unexpected failure';
    default:
      return `exit code ${code}`;
  }
}
