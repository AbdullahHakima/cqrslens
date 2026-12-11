/** Typed view of `cqrslens --hotspots --format json`. */

export interface SliceHotspot {
  readonly request: string;
  readonly fullName: string;
  readonly handlerLines: number;
  readonly commits: number;
  readonly authors: number;
  readonly score: number;
  /** 1-based rank in the CLI's order (highest score first). */
  readonly rank: number;
}

export interface HotspotSummary {
  readonly since: string;
  /** `git`, or why churn is unavailable (for example a shallow clone or no git). */
  readonly churnSource: string;
  /** Why history is unavailable or partial, when the CLI says so. */
  readonly reason: string | undefined;
  /** True when the clone is shallow, so churn counts are a lower bound. */
  readonly shallow: boolean;
  readonly hotspots: readonly SliceHotspot[];
}

/** Parses hotspot JSON. Returns undefined for anything that is not a hotspot report, because hotspots are optional decoration. */
export function parseHotspots(text: string): HotspotSummary | undefined {
  let root: unknown;
  try {
    root = JSON.parse(text);
  } catch {
    return undefined;
  }
  if (typeof root !== 'object' || root === null || Array.isArray(root)) return undefined;
  const obj = root as Record<string, unknown>;
  const list = obj['hotspots'];
  if (!Array.isArray(list)) return undefined;
  const hotspots: SliceHotspot[] = [];
  for (const item of list) {
    if (typeof item !== 'object' || item === null) continue;
    const h = item as Record<string, unknown>;
    if (typeof h['fullName'] !== 'string' || typeof h['score'] !== 'number') continue;
    hotspots.push({
      request: typeof h['request'] === 'string' ? h['request'] : h['fullName'],
      fullName: h['fullName'],
      handlerLines: typeof h['handlerLines'] === 'number' ? h['handlerLines'] : 0,
      commits: typeof h['commits'] === 'number' ? h['commits'] : 0,
      authors: typeof h['authors'] === 'number' ? h['authors'] : 0,
      score: h['score'],
      rank: hotspots.length + 1,
    });
  }
  return {
    since: typeof obj['since'] === 'string' ? obj['since'] : '',
    churnSource: typeof obj['churnSource'] === 'string' ? obj['churnSource'] : 'unknown',
    reason: typeof obj['reason'] === 'string' ? obj['reason'] : undefined,
    shallow: obj['shallow'] === true,
    hotspots,
  };
}
