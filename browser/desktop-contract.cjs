'use strict';

const fs = require('node:fs');
const path = require('node:path');

const snapshotPath = path.join(__dirname, 'desktop-contract.json');
const adapterSchema = 13;
function loadDesktopContract() {
  const saved = JSON.parse(fs.readFileSync(snapshotPath, 'utf8'));
  // The retired browser build uses the saved desktop contract. New Windows schemas can be encrypted.
  if (saved.schema !== adapterSchema) throw new Error(
    'Update and test the Windows backup adapter for schema ' + saved.schema + ' before building.');
  return saved;
}
module.exports = {loadDesktopContract};
