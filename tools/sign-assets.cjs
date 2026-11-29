#!/usr/bin/env node
// Build-time signing helper. Not shipped in the application package.
// Usage: node tools/sign-assets.mjs <stage-dir> <private-key.pem>
const fs = require('fs');
const path = require('path');
const crypto = require('crypto');

const stage = process.argv[2];
const privateKeyPath = process.argv[3];
if (!stage || !privateKeyPath) {
  console.error('usage: sign-assets.mjs <stage-dir> <private-key.pem>');
  process.exit(2);
}
const assets = path.join(stage, 'Assets');
const files = {};
function walk(dir, prefix) {
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    const rel = prefix ? prefix + '/' + entry.name : entry.name;
    if (entry.isDirectory()) walk(full, rel);
    else if (entry.isFile() && rel !== 'asset-manifest.json') {
      files['Assets/' + rel.split(path.sep).join('/')] =
        crypto.createHash('sha256').update(fs.readFileSync(full)).digest('hex');
    }
  }
}
walk(assets, '');
const keys = Object.keys(files).sort();
const canonical = 'v1\n' + keys.map(k => k + '=' + files[k] + '\n').join('');
const privateKey = fs.readFileSync(privateKeyPath, 'utf8');
const signature = crypto.sign(
  'sha256', Buffer.from(canonical, 'utf8'),
  { key: privateKey, dsaEncoding: 'der' }).toString('base64');
const manifest = { version: 1, files, signature };
fs.writeFileSync(
  path.join(assets, 'asset-manifest.json'),
  JSON.stringify(manifest, null, 2) + '\n', 'utf8');
console.log(`assets signed: ${keys.length} files`);
