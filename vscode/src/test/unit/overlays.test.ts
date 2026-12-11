import assert from 'node:assert/strict';
import { existsSync, readFileSync, statSync } from 'node:fs';
import { join } from 'node:path';
import { describe, it } from 'node:test';
import { createBackend } from '../../cli/backend';
import { collectOverlays, isOverlayCandidate, writeOverlayFile, type OpenDocument } from '../../cli/overlays';
import { ServeClient } from '../../cli/serveClient';
import { fakeOldCli, fakeServeCli, fakeServeCliWithoutOverlays } from './fakeServe';

const root = join('/', 'repo');
const doc = (fsPath: string, isDirty = true, scheme = 'file', text = `// ${fsPath}`): OpenDocument => ({ scheme, fsPath, isDirty, getText: () => text });

interface Echo {
  readonly args: string[];
  readonly overlays?: Record<string, string> | { readonly file: string; readonly content: Record<string, string> };
}

describe('overlay collection', () => {
  it('accepts only .cs files inside the root, outside bin and obj', () => {
    assert.ok(isOverlayCandidate(join(root, 'src', 'A.cs'), root));
    assert.ok(!isOverlayCandidate(join(root, 'src', 'A.razor'), root));
    assert.ok(!isOverlayCandidate(join(root, 'src', 'App.csproj'), root));
    assert.ok(!isOverlayCandidate(join(root, 'obj', 'Debug', 'A.cs'), root));
    assert.ok(!isOverlayCandidate(join(root, 'src', 'Bin', 'A.cs'), root));
    assert.ok(!isOverlayCandidate(join('/', 'other', 'A.cs'), root));
    assert.ok(!isOverlayCandidate(root, root));
  });

  it('collects dirty file documents only, and nothing when no buffer is dirty', () => {
    const overlays = collectOverlays(
      [doc(join(root, 'A.cs'), true, 'file', 'class A {}'), doc(join(root, 'B.cs'), false), doc(join(root, 'C.cs'), true, 'untitled'), doc(join(root, 'D.razor'))],
      root,
    );
    assert.deepEqual(overlays, { [join(root, 'A.cs')]: 'class A {}' });
    assert.equal(collectOverlays([doc(join(root, 'B.cs'), false)], root), undefined);
    assert.equal(collectOverlays([], root), undefined);
  });

  it('writes a private temp file and removes it on dispose', async () => {
    const file = await writeOverlayFile({ '/repo/A.cs': 'class A { string s = "\u00e9\\n"; }' });
    assert.deepEqual(JSON.parse(readFileSync(file.path, 'utf8')), { '/repo/A.cs': 'class A { string s = "\u00e9\\n"; }' });
    if (process.platform !== 'win32') assert.equal(statSync(file.path).mode & 0o777, 0o600);
    await file.dispose();
    assert.ok(!existsSync(file.path));
  });
});

describe('overlays through the CLI backends', () => {
  const overlays = { '/repo/A.cs': 'class A {}' };

  it('sends overlays in the run request when the server has the capability, and not otherwise', async () => {
    const client = new ServeClient(fakeServeCli());
    try {
      const withOverlays = JSON.parse((await client.run(['/ok'], { overlays })).stdout) as Echo;
      assert.ok(client.supportsOverlays);
      assert.deepEqual(withOverlays.overlays, overlays);
      assert.equal((JSON.parse((await client.run(['/ok'])).stdout) as Echo).overlays, undefined);
    } finally {
      client.dispose();
    }
  });

  it('passes overlays one-shot as a temp --overlays file that is removed after the run', async () => {
    const backend = createBackend(fakeServeCli(), 'off', () => undefined);
    const echo = JSON.parse((await backend.run(['/ok'], { overlays })).stdout) as Echo;
    const sent = echo.overlays as { readonly file: string; readonly content: Record<string, string> };
    assert.deepEqual(echo.args.slice(0, 3), ['/ok', '--overlays', sent.file]);
    assert.deepEqual(sent.content, overlays);
    assert.ok(!existsSync(sent.file));
    const plain = JSON.parse((await backend.run(['/ok'])).stdout) as Echo;
    assert.deepEqual(plain.args, ['/ok']);
  });

  it('scans the saved files with a CLI that predates overlays, through serve or one-shot, and says so once', async () => {
    const log: string[] = [];
    const serve = createBackend(fakeServeCliWithoutOverlays(), 'auto', (l) => log.push(l));
    try {
      const echo = JSON.parse((await serve.run(['/ok'], { overlays })).stdout) as Echo;
      assert.equal(serve.lastRunVia, 'serve');
      assert.equal(echo.overlays, undefined);
      await serve.run(['/ok'], { overlays });
    } finally {
      serve.dispose();
    }
    assert.equal(log.filter((l) => l.includes('cannot scan unsaved buffers')).length, 1);

    const oneShotLog: string[] = [];
    const oneShot = createBackend(fakeOldCli(), 'auto', (l) => oneShotLog.push(l));
    const first = JSON.parse((await oneShot.run(['/ok'], { overlays })).stdout) as Echo;
    assert.deepEqual(first.args, ['/ok']);
    await oneShot.run(['/ok'], { overlays });
    assert.equal(oneShotLog.filter((l) => l.includes('cannot scan unsaved buffers')).length, 1);
  });
});
