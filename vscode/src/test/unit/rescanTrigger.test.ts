import { strict as assert } from 'node:assert';
import { join } from 'node:path';
import { describe, it } from 'node:test';
import { Debouncer, isRescanTrigger } from '../../rescanTrigger';

const root = join('/w', 'Shop');

describe('isRescanTrigger', () => {
  it('accepts scanned inputs inside the root', () => {
    for (const file of ['src/A.cs', 'App/App.csproj', 'Directory.Build.props', 'Shop.slnx', '.cqrslens.json', 'Views/I.cshtml']) {
      assert.equal(isRescanTrigger(join(root, file), root), true, file);
    }
  });

  it('ignores other files, build output and paths outside the root', () => {
    assert.equal(isRescanTrigger(join(root, 'README.md'), root), false);
    assert.equal(isRescanTrigger(join(root, 'App', 'obj', 'Gen.cs'), root), false);
    assert.equal(isRescanTrigger(join(root, 'App', 'bin', 'Debug', 'X.cs'), root), false);
    assert.equal(isRescanTrigger(join('/w', 'Other', 'A.cs'), root), false);
    assert.equal(isRescanTrigger(root, root), false);
  });
});

describe('Debouncer', () => {
  it('runs once after the last of several quick schedules', async () => {
    let calls = 0;
    const debouncer = new Debouncer(() => 40, () => calls++);
    debouncer.schedule();
    await new Promise((r) => setTimeout(r, 20));
    debouncer.schedule();
    debouncer.schedule();
    assert.equal(debouncer.pending, true);
    await new Promise((r) => setTimeout(r, 80));
    assert.equal(calls, 1);
    assert.equal(debouncer.pending, false);
  });

  it('drops a pending call on cancel', async () => {
    let calls = 0;
    const debouncer = new Debouncer(() => 20, () => calls++);
    debouncer.schedule();
    debouncer.cancel();
    await new Promise((r) => setTimeout(r, 50));
    assert.equal(calls, 0);
  });
});
