import { strict as assert } from 'node:assert';
import { describe, it } from 'node:test';
import { planComponentLenses, planHandlerLenses } from '../../model/codeLens';
import { parseHotspots } from '../../model/hotspots';
import { parseReport } from '../../model/report';
import { fixture, minimalReport } from './fixtures';

describe('planHandlerLenses', () => {
  const report = parseReport(fixture('jt-clean.report.json'));
  const hotspots = parseHotspots(fixture('jt-clean.hotspots.json'));

  it('puts failure paths, metrics and hotspot rank on the jt-clean handler line', () => {
    const lens = planHandlerLenses(report, hotspots).find((l) => l.handlerFullName.endsWith('.CreateTodoItemCommandHandler'));
    assert.ok(lens);
    assert.equal(lens.location.line, 13);
    assert.match(lens.title, /^1 failure path \| 20 lines · 1 dependency · fan-out 4 · CC 1 \| hotspot #\d+ · \d+ commits?$/);
    assert.match(lens.tooltip, /ValidationException → 400 \(validator\)/);
    assert.ok(lens.requestFullName?.endsWith('.CreateTodoItemCommand'));
  });

  it('adds a lens for every located handler, including event handlers', () => {
    const lenses = planHandlerLenses(report, undefined);
    const located = report.handlers.filter((h) => h.location).length + report.notificationHandlers.filter((h) => h.location && h.metrics).length;
    assert.equal(lenses.length, located);
    assert.ok(lenses.every((l) => !l.title.includes('hotspot')));
  });

  it('says when hotspots are ranked by size because git history is unavailable', () => {
    const loc = { file: 'a.cs', line: 1, column: 1 };
    const r = parseReport(
      minimalReport({
        requests: [{ name: 'X', fullName: 'N.X', kind: 'Query', handlers: ['N.XHandler'] }],
        handlers: [{ name: 'XHandler', fullName: 'N.XHandler', location: loc }],
      }),
    );
    const h = parseHotspots('{"since":"12 months ago","churnSource":"unavailable","reason":"not a git repository","hotspots":[{"fullName":"N.X","score":5}]}');
    assert.equal(planHandlerLenses(r, h)[0]?.title, 'no failure paths found | size rank #1 (no git history)');
  });

  it('counts unmapped failure paths', () => {
    const r = parseReport(
      minimalReport({
        requests: [
          {
            name: 'X',
            fullName: 'N.X',
            kind: 'Command',
            handlers: ['N.XHandler'],
            failurePaths: [
              { failure: 'A', kind: 'exception', origin: 'handler', statusCode: 404 },
              { failure: 'B', kind: 'exception', origin: 'handler' },
              // A status the endpoint computes is known to be direct, not unmapped.
              { failure: 'TypedResults.Problem', kind: 'status', origin: 'endpoint', statusSource: 'direct' },
            ],
          },
        ],
        handlers: [{ name: 'XHandler', fullName: 'N.XHandler', location: { file: 'a.cs', line: 1 } }],
      }),
    );
    assert.equal(planHandlerLenses(r, undefined)[0]?.title, '3 failure paths (1 unmapped)');
  });
});

describe('parseHotspots', () => {
  it('reads the real jt-clean hotspot output with ranks in CLI order', () => {
    const h = parseHotspots(fixture('jt-clean.hotspots.json'));
    assert.equal(h?.churnSource, 'git');
    assert.equal(h?.hotspots.length, 11);
    assert.deepEqual(
      h?.hotspots.slice(0, 3).map((x) => x.rank),
      [1, 2, 3],
    );
  });

  it('returns undefined for anything else, because hotspots are optional', () => {
    assert.equal(parseHotspots('not json'), undefined);
    assert.equal(parseHotspots('{"schemaVersion":1}'), undefined);
  });
});

describe('planComponentLenses', () => {
  const report = parseReport(fixture('jt-clean.report.json'));

  it('adds a lens with kind and metrics for each located component', () => {
    const lenses = planComponentLenses(report);
    assert.equal(lenses.length, report.components.filter((c) => c.location).length);
    const context = lenses.find((l) => l.handlerFullName.endsWith('.ApplicationDbContext'));
    assert.ok(context);
    assert.equal(context.title, 'DbContext · 11 lines · 1 dependency · fan-out 4 · CC 1');
    assert.equal(context.requestFullName, undefined);
    assert.match(context.tooltip, /^Noctua: CleanArchitecture\.Infrastructure\.Data\.ApplicationDbContext/);
  });

  it('shows the Roslyn framework fan-out next to the source fan-out', () => {
    const loc = { file: 'Order.cs', line: 3, column: 14 };
    const r = parseReport(
      minimalReport({
        componentMetrics: [
          { name: 'Order', fullName: 'N.Order', kind: 'aggregateRoot', location: loc,
            metrics: { lines: 11, constructorDependencies: 2, fanOut: 2, cyclomaticComplexity: 3, mostComplexMember: 'AddLine', frameworkFanOut: 2 } },
          { name: 'Future', fullName: 'N.Future', kind: 'saga', location: loc, metrics: { lines: 1 } },
        ],
      }),
    );
    assert.deepEqual(planComponentLenses(r).map((l) => l.title), ['Aggregate root · 11 lines · 2 dependencies · fan-out 2 (+2 framework) · CC 3']);
  });
});

