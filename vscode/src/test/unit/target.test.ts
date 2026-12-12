import { strict as assert } from 'node:assert';
import { describe, it } from 'node:test';
import { isSolutionFile, locationRootFor } from '../../cli/target';

describe('scan target', () => {
  it('resolves locations against the solution folder for .sln and .slnx', () => {
    assert.equal(locationRootFor('/w/src/App.slnx'), '/w/src');
    assert.equal(locationRootFor('/w/App.SLN'), '/w');
  });

  it('resolves locations against the folder itself otherwise', () => {
    assert.equal(locationRootFor('/w'), '/w');
    assert.equal(isSolutionFile('/w/App.csproj'), false);
  });
});
