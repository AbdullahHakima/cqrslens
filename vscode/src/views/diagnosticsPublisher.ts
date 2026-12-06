import * as vscode from 'vscode';
import { planDiagnostics, plainMessage } from '../model/diagnostics';
import type { CheckSeverity } from '../model/report';
import type { ScanResult } from '../session';
import { locationRange, locationUri } from './locations';

const Severities: Readonly<Record<CheckSeverity, vscode.DiagnosticSeverity>> = {
  error: vscode.DiagnosticSeverity.Error,
  warning: vscode.DiagnosticSeverity.Warning,
  info: vscode.DiagnosticSeverity.Information,
};

/** Publishes checks to the Problems panel. Returns the number of findings without a location. */
export function publishDiagnostics(collection: vscode.DiagnosticCollection, result: ScanResult | undefined): number {
  collection.clear();
  if (result === undefined) return 0;
  const plan = planDiagnostics(result.report);
  for (const [file, specs] of plan.byFile) {
    const diagnostics = specs.map((spec) => {
      const diagnostic = new vscode.Diagnostic(locationRange(spec.location), plainMessage(spec.message), Severities[spec.severity]);
      diagnostic.code = spec.code;
      diagnostic.source = 'noctua';
      return diagnostic;
    });
    const first = specs[0];
    if (first !== undefined) collection.set(locationUri(result.locationRoot, { ...first.location, file }), diagnostics);
  }
  return plan.unlocated.length;
}
