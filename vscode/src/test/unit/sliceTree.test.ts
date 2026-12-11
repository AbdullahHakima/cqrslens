import { strict as assert } from 'node:assert';
import { describe, it } from 'node:test';
import { parseReport } from '../../model/report';
import { buildSliceTree, shortName, type SliceNode } from '../../model/sliceTree';
import { fixture, minimalReport } from './fixtures';

function find(nodes: readonly SliceNode[], label: string): SliceNode {
  const hit = nodes.find((n) => n.label === label);
  assert.ok(hit, `no node "${label}" in [${nodes.map((n) => n.label).join(', ')}]`);
  return hit;
}

describe('buildSliceTree', () => {
  const tree = buildSliceTree(parseReport(fixture('jt-clean.report.json')));

  it('groups jt-clean into Commands, Queries and Events', () => {
    assert.deepEqual(
      tree.map((g) => g.label),
      ['Commands', 'Queries', 'Events'],
    );
    assert.equal(find(tree, 'Commands').children.length + find(tree, 'Queries').children.length, 11);
  });

  it('shows a slice with its handler, validator, endpoint and failure path, each with a location', () => {
    const slice = find(find(tree, 'Commands').children, 'CreateTodoItemCommand');
    assert.equal(slice.kind, 'request');
    assert.equal(slice.description, '→ int');
    const kinds = slice.children.map((c) => c.kind);
    assert.deepEqual(kinds, ['handler', 'validator', 'endpoint', 'failurePath']);
    const handler = find(slice.children, 'CreateTodoItemCommandHandler');
    assert.equal(handler.description, '20 lines · fan-out 4 · CC 1');
    assert.equal(handler.location?.line, 13);
    assert.equal(find(slice.children, 'POST /api/TodoItems').location?.file, 'src/Web/Endpoints/TodoItems.cs');
    assert.equal(find(slice.children, 'ValidationException → 400').kind, 'failurePath');
    for (const child of slice.children) assert.ok(child.location, `${child.label} has no location`);
  });

  it('lists events with their handlers', () => {
    const event = find(find(tree, 'Events').children, 'TodoItemCompletedEvent');
    assert.equal(event.children[0]?.label, 'LogTodoItemCompleted');
    assert.equal(event.children[0]?.kind, 'handler');
  });

  it('shows a visible "no handler found" child instead of hiding a gap', () => {
    const report = parseReport(
      minimalReport({ requests: [{ name: 'Orphan', fullName: 'N.Orphan', kind: 'Query', handlers: [] }] }),
    );
    const slice = find(find(buildSliceTree(report), 'Queries').children, 'Orphan');
    assert.equal(slice.children[0]?.kind, 'missing');
  });

  it('files unknown request kinds under Requests', () => {
    const report = parseReport(minimalReport({ requests: [{ name: 'X', fullName: 'N.X', kind: 'Message' }] }));
    assert.deepEqual(
      buildSliceTree(report).map((g) => g.label),
      ['Requests'],
    );
  });

  it('marks an unmapped failure path', () => {
    const report = parseReport(
      minimalReport({
        requests: [{ name: 'X', fullName: 'N.X', kind: 'Command', failurePaths: [{ failure: 'Boom', kind: 'exception', origin: 'handler' }] }],
      }),
    );
    const slice = find(find(buildSliceTree(report), 'Commands').children, 'X');
    assert.ok(slice.children.some((c) => c.label === 'Boom → unmapped'));
  });

  it('shows statuses an endpoint returns itself, with the endpoint as origin', () => {
    const report = parseReport(
      minimalReport({
        requests: [
          {
            name: 'X',
            fullName: 'N.X',
            kind: 'Command',
            failurePaths: [
              { failure: 'TypedResults.NotFound', kind: 'status', origin: 'endpoint', via: 'Api.Get', statusCode: 404, statusSource: 'direct' },
              { failure: 'TypedResults.Problem', kind: 'status', origin: 'endpoint', via: 'Api.Get', statusSource: 'direct' },
            ],
          },
        ],
      }),
    );
    const slice = find(find(buildSliceTree(report), 'Commands').children, 'X');
    assert.deepEqual(
      slice.children.filter((c) => c.kind === 'failurePath').map((c) => `${c.label} | ${c.description}`),
      ['TypedResults.NotFound → 404 | endpoint: Api.Get', 'TypedResults.Problem → computed | endpoint: Api.Get'],
    );
  });
});

describe('shortName', () => {
  it('keeps generic arguments intact', () => {
    assert.equal(shortName('A.B.Handler<A.C.Thing>'), 'Handler<A.C.Thing>');
    assert.equal(shortName('Plain'), 'Plain');
  });
});
