import { Checkpoints } from '../src/contracts/checkpoints.js';
import { ProductPages } from '../src/pages/product.pages.js';
import { exerciseBootstrapProvenance } from '../src/journeys/exercise-bootstrap-provenance.journey.js';
import { expect, test } from '../src/fixtures/test.js';

test.use({ bootstrapProvenanceFixture: true });

test('bootstrapped namespaced resources remain editable while Pack resources are read-only after asynchronous application @responsive', async ({ page, product }) => {
  const pages = new ProductPages(page);
  const reached: string[] = [];
  await exerciseBootstrapProvenance({
    ...product, pages, checkpoint: async ({ name }) => { reached.push(name); },
  }, {
    packPublisher: 'playwright',
    packName: 'bootstrap-provenance',
    packVersion: '0.1.0',
  });
  expect(reached).toEqual([
    Checkpoints.bootstrapProvenance.entryEditable,
    Checkpoints.bootstrapProvenance.flowEditable,
    Checkpoints.bootstrapProvenance.agentEditable,
    Checkpoints.bootstrapProvenance.packReadOnly,
  ]);
});
