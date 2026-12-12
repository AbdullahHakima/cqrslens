/**
 * Typed view of the cqrslens JSON report (`--format json`, `schemaVersion: 1`).
 * Only the fields the extension uses are modelled; unknown fields are ignored.
 * This module has no `vscode` import so it can be unit tested in plain Node.
 */

export const SupportedSchemaVersion = 1;

export interface SourceLocation {
  /** Path relative to the scan root, with forward slashes. */
  readonly file: string;
  /** 1-based. */
  readonly line: number;
  /** 1-based. */
  readonly column: number;
}

export type CheckSeverity = 'error' | 'warning' | 'info';

export interface HandlerMetrics {
  readonly lines: number;
  readonly constructorDependencies: number;
  readonly fanOut: number;
  readonly cyclomaticComplexity: number;
  readonly mostComplexMember: string | undefined;
  /** Roslyn mode only: referenced types that bind outside scanned source (a lower bound). */
  readonly frameworkFanOut: number | undefined;
}

export type ComponentKind = 'dbContext' | 'controller' | 'endpoint' | 'aggregateRoot' | 'entity' | 'service';

/** A measured service, entity, aggregate root, endpoint class, controller or DbContext (`componentMetrics[]`). */
export interface ComponentInfo {
  readonly name: string;
  readonly fullName: string;
  readonly kind: ComponentKind;
  readonly project: string | undefined;
  readonly location: SourceLocation | undefined;
  readonly metrics: HandlerMetrics;
}

export interface FailurePath {
  readonly failure: string;
  readonly kind: string;
  readonly origin: string;
  readonly via: string | undefined;
  readonly statusCode: number | undefined;
  /** mapped, convention, unmapped, or direct (returned by the endpoint itself). */
  readonly statusSource: string | undefined;
  readonly location: SourceLocation | undefined;
}

/** "404", "computed" for a status the endpoint computes at run time, or "unmapped". */
export function failureStatus(path: FailurePath): string {
  if (path.statusCode !== undefined) return String(path.statusCode);
  return path.statusSource === 'direct' ? 'computed' : 'unmapped';
}

export interface RequestInfo {
  readonly name: string;
  readonly fullName: string;
  /** `Command`, `Query` or `Request`, as reported. */
  readonly kind: string;
  readonly responseType: string | undefined;
  readonly project: string | undefined;
  readonly handlers: readonly string[];
  readonly validators: readonly string[];
  readonly failurePaths: readonly FailurePath[];
  readonly location: SourceLocation | undefined;
}

export interface HandlerInfo {
  readonly name: string;
  readonly fullName: string;
  readonly requestName: string | undefined;
  readonly location: SourceLocation | undefined;
  readonly metrics: HandlerMetrics | undefined;
}

export interface ValidatorInfo {
  readonly name: string;
  readonly fullName: string;
  readonly location: SourceLocation | undefined;
}

export interface EndpointInfo {
  readonly name: string;
  readonly httpMethod: string | undefined;
  readonly route: string | undefined;
  readonly targetRequestFullName: string | undefined;
  readonly inferred: boolean;
  readonly location: SourceLocation | undefined;
}

export interface NotificationInfo {
  readonly name: string;
  readonly fullName: string;
  readonly handlers: readonly string[];
  readonly location: SourceLocation | undefined;
}

export interface NotificationHandlerInfo {
  readonly name: string;
  readonly fullName: string;
  readonly location: SourceLocation | undefined;
  readonly metrics: HandlerMetrics | undefined;
}

export interface CheckFinding {
  readonly code: string;
  readonly severity: CheckSeverity;
  readonly message: string;
  readonly target: string | undefined;
  /** True when the finding is accepted by the baseline. */
  readonly known: boolean;
  readonly location: SourceLocation | undefined;
}

export interface ScanReport {
  readonly schemaVersion: number;
  readonly toolVersion: string | undefined;
  readonly scanner: string | undefined;
  readonly rootName: string | undefined;
  /** False when the scan was incomplete and the CLI refused to run strict checks. */
  readonly canRunStrictChecks: boolean;
  readonly requests: readonly RequestInfo[];
  readonly handlers: readonly HandlerInfo[];
  readonly validators: readonly ValidatorInfo[];
  readonly endpoints: readonly EndpointInfo[];
  readonly notifications: readonly NotificationInfo[];
  readonly notificationHandlers: readonly NotificationHandlerInfo[];
  /** Empty for a CLI older than 0.2 (no `componentMetrics`). */
  readonly components: readonly ComponentInfo[];
  readonly checks: readonly CheckFinding[];
  /** Scanner diagnostics (for example unresolved contracts); shown as information. */
  readonly diagnostics: readonly CheckFinding[];
}

export class ReportFormatError extends Error {
  constructor(message: string) {
    super(message);
    this.name = 'ReportFormatError';
  }
}

type Json = Record<string, unknown>;

function isObject(value: unknown): value is Json {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function str(value: unknown): string | undefined {
  return typeof value === 'string' ? value : undefined;
}

function num(value: unknown): number | undefined {
  return typeof value === 'number' && Number.isFinite(value) ? value : undefined;
}

function requiredStr(obj: Json, key: string, where: string): string {
  const value = str(obj[key]);
  if (value === undefined) throw new ReportFormatError(`${where}: missing string "${key}".`);
  return value;
}

function array(obj: Json, key: string): readonly unknown[] {
  const value = obj[key];
  return Array.isArray(value) ? value : [];
}

function objects(obj: Json, key: string, where: string): Json[] {
  return array(obj, key).map((item, index) => {
    if (!isObject(item)) throw new ReportFormatError(`${where}.${key}[${index}]: expected an object.`);
    return item;
  });
}

function strings(obj: Json, key: string): string[] {
  return array(obj, key).filter((item): item is string => typeof item === 'string');
}

export function parseLocation(value: unknown): SourceLocation | undefined {
  if (!isObject(value)) return undefined;
  const file = str(value['file']);
  const line = num(value['line']);
  if (file === undefined || file.length === 0 || line === undefined) return undefined;
  return {
    file: file.replace(/\\/g, '/'),
    line: Math.max(1, Math.trunc(line)),
    column: Math.max(1, Math.trunc(num(value['column']) ?? 1)),
  };
}

function parseMetrics(value: unknown): HandlerMetrics | undefined {
  if (!isObject(value)) return undefined;
  const lines = num(value['lines']);
  if (lines === undefined) return undefined;
  return {
    lines,
    constructorDependencies: num(value['constructorDependencies']) ?? 0,
    fanOut: num(value['fanOut']) ?? 0,
    cyclomaticComplexity: num(value['cyclomaticComplexity']) ?? 0,
    mostComplexMember: str(value['mostComplexMember']),
    frameworkFanOut: num(value['frameworkFanOut']),
  };
}

const componentKinds: readonly ComponentKind[] = ['dbContext', 'controller', 'endpoint', 'aggregateRoot', 'entity', 'service'];

function parseComponentKind(value: unknown): ComponentKind | undefined {
  return componentKinds.find((kind) => kind === value);
}

function parseSeverity(value: unknown): CheckSeverity {
  return value === 'error' || value === 'warning' ? value : 'info';
}

function parseFinding(item: Json, where: string): CheckFinding {
  return {
    code: requiredStr(item, 'code', where),
    severity: parseSeverity(item['severity']),
    message: str(item['message']) ?? '',
    target: str(item['target']),
    known: item['known'] === true,
    location: parseLocation(item['location']),
  };
}

/** Parses the text of a cqrslens JSON report. Throws {@link ReportFormatError} when it is not one. */
export function parseReport(text: string): ScanReport {
  let root: unknown;
  try {
    root = JSON.parse(text);
  } catch (error) {
    throw new ReportFormatError(`The report is not valid JSON: ${(error as Error).message}`);
  }
  if (!isObject(root)) throw new ReportFormatError('The report must be a JSON object.');
  const schemaVersion = num(root['schemaVersion']);
  if (schemaVersion === undefined) throw new ReportFormatError('The report has no schemaVersion; is this a cqrslens JSON report?');
  if (schemaVersion !== SupportedSchemaVersion) {
    throw new ReportFormatError(
      `Report schemaVersion ${schemaVersion} is not supported (this extension reads version ${SupportedSchemaVersion}). Update the extension or the CLI.`,
    );
  }

  return {
    schemaVersion,
    toolVersion: str(root['toolVersion']),
    scanner: str(root['scanner']),
    rootName: str(root['rootName']),
    canRunStrictChecks: root['canRunStrictChecks'] !== false,
    requests: objects(root, 'requests', 'report').map((r, i) => {
      const where = `requests[${i}]`;
      return {
        name: requiredStr(r, 'name', where),
        fullName: requiredStr(r, 'fullName', where),
        kind: str(r['kind']) ?? 'Request',
        responseType: str(r['responseType']),
        project: str(r['project']),
        handlers: strings(r, 'handlers'),
        validators: strings(r, 'validators'),
        failurePaths: objects(r, 'failurePaths', where).map((f) => ({
          failure: str(f['failure']) ?? 'unknown',
          kind: str(f['kind']) ?? 'unknown',
          origin: str(f['origin']) ?? 'unknown',
          via: str(f['via']),
          statusCode: num(f['statusCode']),
          statusSource: str(f['statusSource']),
          location: parseLocation(f['location']),
        })),
        location: parseLocation(r['location']),
      };
    }),
    handlers: objects(root, 'handlers', 'report').map((h, i) => ({
      name: requiredStr(h, 'name', `handlers[${i}]`),
      fullName: requiredStr(h, 'fullName', `handlers[${i}]`),
      requestName: str(h['requestName']),
      location: parseLocation(h['location']),
      metrics: parseMetrics(h['metrics']),
    })),
    validators: objects(root, 'validators', 'report').map((v, i) => ({
      name: requiredStr(v, 'name', `validators[${i}]`),
      fullName: requiredStr(v, 'fullName', `validators[${i}]`),
      location: parseLocation(v['location']),
    })),
    endpoints: objects(root, 'endpoints', 'report').map((e, i) => ({
      name: requiredStr(e, 'name', `endpoints[${i}]`),
      httpMethod: str(e['httpMethod']),
      route: str(e['route']),
      targetRequestFullName: str(e['targetRequestFullName']),
      inferred: e['inferred'] === true,
      location: parseLocation(e['location']),
    })),
    notifications: objects(root, 'notifications', 'report').map((n, i) => ({
      name: requiredStr(n, 'name', `notifications[${i}]`),
      fullName: requiredStr(n, 'fullName', `notifications[${i}]`),
      handlers: strings(n, 'handlers'),
      location: parseLocation(n['location']),
    })),
    notificationHandlers: objects(root, 'notificationHandlers', 'report').map((h, i) => ({
      name: requiredStr(h, 'name', `notificationHandlers[${i}]`),
      fullName: requiredStr(h, 'fullName', `notificationHandlers[${i}]`),
      location: parseLocation(h['location']),
      metrics: parseMetrics(h['metrics']),
    })),
    // A kind this extension does not know (a newer CLI) or an entry without metrics is skipped rather than failing the report.
    components: objects(root, 'componentMetrics', 'report').flatMap((c, i) => {
      const kind = parseComponentKind(c['kind']);
      const metrics = parseMetrics(c['metrics']);
      if (kind === undefined || metrics === undefined) return [];
      return [{
        name: requiredStr(c, 'name', `componentMetrics[${i}]`),
        fullName: requiredStr(c, 'fullName', `componentMetrics[${i}]`),
        kind,
        project: str(c['project']),
        location: parseLocation(c['location']),
        metrics,
      }];
    }),
    checks: objects(root, 'checks', 'report').map((c, i) => parseFinding(c, `checks[${i}]`)),
    diagnostics: objects(root, 'diagnostics', 'report').map((d, i) => parseFinding(d, `diagnostics[${i}]`)),
  };
}
