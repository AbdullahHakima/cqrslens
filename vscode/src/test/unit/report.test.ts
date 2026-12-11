import { strict as assert } from 'node:assert';
import { describe, it } from 'node:test';
import { parseLocation, parseReport, ReportFormatError } from '../../model/report';
import { fixture, minimalReport } from './fixtures';

describe('parseReport', () => {
  it('reads the real jt-clean report produced by the CLI', () => {
    const report = parseReport(fixture('jt-clean.report.json'));
    assert.equal(report.schemaVersion, 1);
    assert.equal(report.rootName, 'jt-clean');
    assert.equal(report.requests.length, 11);
    assert.equal(report.handlers.length, 11);
    const create = report.requests.find((r) => r.name === 'CreateTodoItemCommand');
    assert.ok(create);
    assert.equal(create.kind, 'Command');
    assert.deepEqual(create.location, { file: 'src/Application/TodoItems/Commands/CreateTodoItem/CreateTodoItem.cs', line: 6, column: 15 });
    assert.equal(create.failurePaths[0]?.failure, 'ValidationException');
    assert.equal(create.failurePaths[0]?.statusCode, 400);
    const handler = report.handlers.find((h) => h.name === 'CreateTodoItemCommandHandler');
    assert.equal(handler?.metrics?.lines, 20);
    assert.equal(handler?.metrics?.fanOut, 4);
    assert.equal(handler?.metrics?.frameworkFanOut, undefined);
    assert.deepEqual(
      report.components.map((c) => c.kind).sort(),
      ['dbContext', 'endpoint', 'endpoint', 'endpoint', 'endpoint', 'entity', 'entity', 'service', 'service'],
    );
    const todoItem = report.components.find((c) => c.name === 'TodoItem');
    assert.equal(todoItem?.metrics.cyclomaticComplexity, 3);
    assert.equal(todoItem?.project, 'Domain');
  });

  it('reads a report without componentMetrics (CLI before 0.2) as having no components', () => {
    assert.deepEqual(parseReport(minimalReport()).components, []);
  });

  it('rejects text that is not JSON', () => {
    assert.throws(() => parseReport('Scanned 13 project(s)'), ReportFormatError);
  });

  it('rejects JSON without a schemaVersion', () => {
    assert.throws(() => parseReport('{"requests":[]}'), /no schemaVersion/);
  });

  it('rejects an unsupported schemaVersion instead of guessing', () => {
    assert.throws(() => parseReport(minimalReport({ schemaVersion: 2 })), /schemaVersion 2 is not supported/);
  });

  it('rejects a request without a fullName', () => {
    assert.throws(() => parseReport(minimalReport({ requests: [{ name: 'X' }] })), /requests\[0\]: missing string "fullName"/);
  });

  it('treats missing optional sections as empty', () => {
    const report = parseReport('{"schemaVersion":1}');
    assert.equal(report.requests.length, 0);
    assert.equal(report.endpoints.length, 0);
    assert.equal(report.canRunStrictChecks, true);
  });

  it('keeps canRunStrictChecks=false so the UI can flag an incomplete scan', () => {
    assert.equal(parseReport(minimalReport({ canRunStrictChecks: false })).canRunStrictChecks, false);
  });

  it('maps unknown severities to info', () => {
    const report = parseReport(minimalReport({ checks: [{ code: 'Custom', severity: 'suggestion', message: 'm' }] }));
    assert.equal(report.checks[0]?.severity, 'info');
  });
});

describe('parseLocation', () => {
  it('normalises Windows separators and clamps to 1-based positions', () => {
    assert.deepEqual(parseLocation({ file: 'src\\A\\B.cs', line: 0, column: 0 }), { file: 'src/A/B.cs', line: 1, column: 1 });
  });

  it('defaults a missing column to 1', () => {
    assert.deepEqual(parseLocation({ file: 'a.cs', line: 3 }), { file: 'a.cs', line: 3, column: 1 });
  });

  it('returns undefined without a file or line', () => {
    assert.equal(parseLocation({ line: 3 }), undefined);
    assert.equal(parseLocation({ file: 'a.cs' }), undefined);
    assert.equal(parseLocation(null), undefined);
  });
});
