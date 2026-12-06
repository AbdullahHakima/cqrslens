import type { CheckFinding, CheckSeverity, ScanReport, SourceLocation } from './report';

export interface DiagnosticSpec {
  readonly code: string;
  readonly severity: CheckSeverity;
  readonly message: string;
  readonly location: SourceLocation;
}

export interface DiagnosticPlan {
  /** Diagnostics keyed by the file path relative to the scan root. */
  readonly byFile: ReadonlyMap<string, readonly DiagnosticSpec[]>;
  /** Findings with no source location; they cannot appear in the Problems panel, so the UI reports the count. */
  readonly unlocated: readonly CheckFinding[];
}

/**
 * Maps architecture checks (built-in and custom rules) and scanner diagnostics to Problems-panel entries.
 * Baselined findings (`known: true`) are kept but downgraded to information, so they stay visible without failing anything.
 */
export function planDiagnostics(report: ScanReport): DiagnosticPlan {
  const byFile = new Map<string, DiagnosticSpec[]>();
  const unlocated: CheckFinding[] = [];
  const add = (finding: CheckFinding, severity: CheckSeverity, message: string): void => {
    if (finding.location === undefined) {
      unlocated.push(finding);
      return;
    }
    const list = byFile.get(finding.location.file) ?? [];
    list.push({ code: finding.code, severity, message, location: finding.location });
    byFile.set(finding.location.file, list);
  };
  for (const check of report.checks) {
    if (check.known) add(check, 'info', `${check.message} (baselined)`);
    else add(check, check.severity, check.message);
  }
  for (const diagnostic of report.diagnostics) add(diagnostic, 'info', diagnostic.message);
  for (const list of byFile.values()) list.sort((a, b) => a.location.line - b.location.line || a.location.column - b.location.column);
  return { byFile, unlocated };
}

/** Removes Markdown backticks the CLI uses around type names; the Problems panel shows plain text. */
export function plainMessage(message: string): string {
  return message.replace(/`/g, '');
}
