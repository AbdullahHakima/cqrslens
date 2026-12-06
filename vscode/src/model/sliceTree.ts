import type { FailurePath, HandlerMetrics, ScanReport, SourceLocation } from './report';

/** Node kinds; also used as the tree item's `contextValue`. */
export type SliceNodeKind =
  | 'group'
  | 'request'
  | 'event'
  | 'handler'
  | 'validator'
  | 'endpoint'
  | 'failurePath'
  | 'missing';

export interface SliceNode {
  readonly kind: SliceNodeKind;
  readonly label: string;
  readonly description: string | undefined;
  readonly tooltip: string | undefined;
  /** Fully qualified type name, used for slice trace and impact. */
  readonly fullName: string | undefined;
  readonly location: SourceLocation | undefined;
  readonly children: readonly SliceNode[];
}

const GroupOrder: readonly string[] = ['Command', 'Query', 'Request'];
const GroupLabels: Readonly<Record<string, string>> = { Command: 'Commands', Query: 'Queries', Request: 'Requests' };

function node(
  kind: SliceNodeKind,
  label: string,
  extra: Partial<Omit<SliceNode, 'kind' | 'label'>> = {},
): SliceNode {
  return {
    kind,
    label,
    description: extra.description,
    tooltip: extra.tooltip,
    fullName: extra.fullName,
    location: extra.location,
    children: extra.children ?? [],
  };
}

function byLabel(a: SliceNode, b: SliceNode): number {
  return a.label.localeCompare(b.label, 'en');
}

export function describeMetrics(metrics: HandlerMetrics | undefined): string | undefined {
  if (metrics === undefined) return undefined;
  return `${metrics.lines} lines · fan-out ${metrics.fanOut} · CC ${metrics.cyclomaticComplexity}`;
}

export function describeFailure(path: FailurePath): string {
  const status = path.statusCode !== undefined ? ` → ${path.statusCode}` : ' → unmapped';
  return `${path.failure}${status}`;
}

/**
 * Builds the Slices tree: one group per request kind (Commands, Queries, Requests), then Events.
 * Each slice lists its handlers, validators, endpoints and failure paths; a request with no handler gets a "no handler" child,
 * so a gap is visible instead of silently missing.
 */
export function buildSliceTree(report: ScanReport): SliceNode[] {
  const handlers = new Map(report.handlers.map((h) => [h.fullName, h]));
  const validators = new Map(report.validators.map((v) => [v.fullName, v]));
  const notificationHandlers = new Map(report.notificationHandlers.map((h) => [h.fullName, h]));
  const endpointsByRequest = new Map<string, SliceNode[]>();
  for (const endpoint of report.endpoints) {
    if (endpoint.targetRequestFullName === undefined) continue;
    const verb = endpoint.httpMethod ?? '';
    const label = [verb, endpoint.route ?? endpoint.name].filter((part) => part.length > 0).join(' ');
    const list = endpointsByRequest.get(endpoint.targetRequestFullName) ?? [];
    list.push(
      node('endpoint', label, {
        description: endpoint.inferred ? 'endpoint (inferred)' : 'endpoint',
        tooltip: endpoint.name,
        location: endpoint.location,
      }),
    );
    endpointsByRequest.set(endpoint.targetRequestFullName, list);
  }

  const groups = new Map<string, SliceNode[]>();
  for (const request of report.requests) {
    const children: SliceNode[] = [];
    for (const handlerName of request.handlers) {
      const handler = handlers.get(handlerName);
      children.push(
        node('handler', handler?.name ?? shortName(handlerName), {
          description: describeMetrics(handler?.metrics) ?? 'handler',
          tooltip: handlerName,
          fullName: handlerName,
          location: handler?.location,
        }),
      );
    }
    if (request.handlers.length === 0) {
      children.push(node('missing', 'no handler found', { tooltip: `The scan found no handler for ${request.fullName}.` }));
    }
    for (const validatorName of request.validators) {
      const validator = validators.get(validatorName);
      children.push(
        node('validator', validator?.name ?? shortName(validatorName), {
          description: 'validator',
          tooltip: validatorName,
          fullName: validatorName,
          location: validator?.location,
        }),
      );
    }
    children.push(...(endpointsByRequest.get(request.fullName) ?? []).sort(byLabel));
    for (const failure of request.failurePaths) {
      children.push(
        node('failurePath', describeFailure(failure), {
          description: failure.via !== undefined ? `${failure.origin}: ${failure.via}` : failure.origin,
          tooltip: `${failure.kind} failure from ${failure.origin}`,
          location: failure.location,
        }),
      );
    }
    const kind = GroupOrder.includes(request.kind) ? request.kind : 'Request';
    const list = groups.get(kind) ?? [];
    list.push(
      node('request', request.name, {
        description: request.responseType !== undefined ? `→ ${request.responseType}` : undefined,
        tooltip: request.fullName,
        fullName: request.fullName,
        location: request.location,
        children,
      }),
    );
    groups.set(kind, list);
  }

  const tree: SliceNode[] = [];
  for (const kind of GroupOrder) {
    const list = groups.get(kind);
    if (list === undefined || list.length === 0) continue;
    tree.push(node('group', GroupLabels[kind] ?? kind, { description: String(list.length), children: list.sort(byLabel) }));
  }

  const events = report.notifications
    .map((notification) =>
      node('event', notification.name, {
        tooltip: notification.fullName,
        fullName: notification.fullName,
        location: notification.location,
        children: notification.handlers.map((handlerName) => {
          const handler = notificationHandlers.get(handlerName);
          return node('handler', handler?.name ?? shortName(handlerName), {
            description: describeMetrics(handler?.metrics) ?? 'handler',
            tooltip: handlerName,
            fullName: handlerName,
            location: handler?.location,
          });
        }),
      }),
    )
    .sort(byLabel);
  if (events.length > 0) tree.push(node('group', 'Events', { description: String(events.length), children: events }));
  return tree;
}

export function shortName(fullName: string): string {
  const generic = fullName.indexOf('<');
  const head = generic >= 0 ? fullName.slice(0, generic) : fullName;
  const dot = head.lastIndexOf('.');
  return dot >= 0 ? fullName.slice(dot + 1) : fullName;
}
