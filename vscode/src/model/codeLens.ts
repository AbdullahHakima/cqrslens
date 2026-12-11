import type { HotspotSummary } from './hotspots';
import type { HandlerMetrics, RequestInfo, ScanReport, SourceLocation } from './report';

export interface HandlerLensSpec {
  readonly location: SourceLocation;
  readonly title: string;
  readonly tooltip: string;
  readonly handlerFullName: string;
  /** The request the handler serves, for "Show slice trace"; undefined for event handlers. */
  readonly requestFullName: string | undefined;
}

function plural(count: number, word: string): string {
  return `${count} ${word}${count === 1 ? '' : 's'}`;
}

function metricsText(metrics: HandlerMetrics | undefined): string | undefined {
  if (metrics === undefined) return undefined;
  return `${metrics.lines} lines · ${metrics.constructorDependencies} ${metrics.constructorDependencies === 1 ? 'dependency' : 'dependencies'} · fan-out ${metrics.fanOut} · CC ${metrics.cyclomaticComplexity}`;
}

function failureText(request: RequestInfo | undefined): string | undefined {
  if (request === undefined) return undefined;
  const count = request.failurePaths.length;
  if (count === 0) return 'no failure paths found';
  const unmapped = request.failurePaths.filter((f) => f.statusCode === undefined).length;
  return unmapped > 0 ? `${plural(count, 'failure path')} (${unmapped} unmapped)` : plural(count, 'failure path');
}

function hotspotText(hotspots: HotspotSummary | undefined, requestFullName: string | undefined): string | undefined {
  if (hotspots === undefined || requestFullName === undefined) return undefined;
  const hit = hotspots.hotspots.find((h) => h.fullName === requestFullName);
  if (hit === undefined) return undefined;
  if (hotspots.churnSource !== 'git') return `size rank #${hit.rank} (no git history)`;
  return `hotspot #${hit.rank} · ${plural(hit.commits, 'commit')}${hotspots.shallow ? ' (shallow clone)' : ''}`;
}

/** One CodeLens per handler with a known location: failure paths, metrics and hotspot rank, in that order. */
export function planHandlerLenses(report: ScanReport, hotspots: HotspotSummary | undefined): HandlerLensSpec[] {
  const requestsByHandler = new Map<string, RequestInfo>();
  for (const request of report.requests) for (const handler of request.handlers) requestsByHandler.set(handler, request);

  const lenses: HandlerLensSpec[] = [];
  for (const handler of report.handlers) {
    if (handler.location === undefined) continue;
    const request = requestsByHandler.get(handler.fullName);
    const parts = [failureText(request), metricsText(handler.metrics), hotspotText(hotspots, request?.fullName)].filter(
      (part): part is string => part !== undefined,
    );
    if (parts.length === 0) continue;
    const failures = request?.failurePaths.map((f) => `${f.failure} → ${f.statusCode ?? 'unmapped'} (${f.origin})`) ?? [];
    lenses.push({
      location: handler.location,
      title: parts.join(' | '),
      tooltip: [`Noctua: ${request?.name ?? handler.name}`, ...failures].join('\n'),
      handlerFullName: handler.fullName,
      requestFullName: request?.fullName,
    });
  }
  for (const handler of report.notificationHandlers) {
    if (handler.location === undefined) continue;
    const text = metricsText(handler.metrics);
    if (text === undefined) continue;
    lenses.push({
      location: handler.location,
      title: text,
      tooltip: `Noctua: ${handler.name}`,
      handlerFullName: handler.fullName,
      requestFullName: undefined,
    });
  }
  return lenses;
}
