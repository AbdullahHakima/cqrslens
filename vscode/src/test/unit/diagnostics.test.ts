import { strict as assert } from 'node:assert';
import { describe, it } from 'node:test';
import { planDiagnostics, plainMessage } from '../../model/diagnostics';
import { parseReport } from '../../model/report';
import { fixture, minimalReport } from './fixtures';

describe('planDiagnostics', () => {
  it('places every jt-clean check on its file', () => {
    const report = parseReport(fixture('jt-clean.report.json'));
    const plan = planDiagnostics(report);
    const total = [...plan.byFile.values()].reduce((n, list) => n + list.length, 0);
    assert.equal(total, report.checks.length + report.diagnostics.length);
    assert.equal(plan.unlocated.length, 0);
    const deleteFile = plan.byFile.get('src/Application/TodoItems/Commands/DeleteTodoItem/DeleteTodoItem.cs');
    assert.ok(deleteFile?.some((d) => d.code === 'CommandWithoutValidator' && d.severity === 'warning'));
  });

  it('keeps custom-rule codes and severities, downgrades baselined findings, and collects unlocated ones', () => {
    const at = { file: 'src/A.cs', line: 9, column: 2 };
    const report = parseReport(
      minimalReport({
        checks: [
          { code: 'NoDirectDbInWeb', severity: 'error', message: 'custom rule', location: at },
          { code: 'CommandWithoutValidator', severity: 'warning', message: 'old', known: true, location: { ...at, line: 3 } },
          { code: 'Global', severity: 'warning', message: 'no location' },
        ],
        diagnostics: [{ code: 'UnresolvedContract', severity: 'warning', message: 'diag', location: { ...at, line: 5 } }],
      }),
    );
    const plan = planDiagnostics(report);
    const list = plan.byFile.get('src/A.cs');
    assert.deepEqual(
      list?.map((d) => [d.location.line, d.code, d.severity]),
      [
        [3, 'CommandWithoutValidator', 'info'],
        [5, 'UnresolvedContract', 'info'],
        [9, 'NoDirectDbInWeb', 'error'],
      ],
    );
    assert.equal(list?.[0]?.message, 'old (baselined)');
    assert.deepEqual(
      plan.unlocated.map((f) => f.code),
      ['Global'],
    );
  });
});

describe('plainMessage', () => {
  it('drops Markdown backticks', () => {
    assert.equal(plainMessage('Command `A.B` has no validator.'), 'Command A.B has no validator.');
  });
});
