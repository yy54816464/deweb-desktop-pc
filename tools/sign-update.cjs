#!/usr/bin/env node
/**
 * Sign dist/pc-latest.json for the PC Shell updater.
 *
 * Canonical (must match UpdateChecker.VerifySignature):
 *   version + "\n" + downloadUrl + "\n" + sha256(lower) + "\n" + notes
 * Signature: ECDSA P-256/SHA-256, DER, base64.
 */
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');

function arg(name, fallback) {
  const i = process.argv.indexOf('--' + name);
  return i >= 0 ? process.argv[i + 1] : fallback;
}

const version = arg('version');
const zipPath = arg('zip');
const url = arg('url');
const notes = arg('notes', '');
const keyPath = arg('key');
const outPath = arg('out', path.join(path.dirname(zipPath || ''), 'pc-latest.json'));

if (!version || !zipPath || !url || !keyPath) {
  console.error('usage: sign-update.cjs --version <v> --zip <zip> --url <url> [--notes <text>] --key <pem> [--out <json>]');
  process.exit(1);
}

const sha = crypto.createHash('sha256').update(fs.readFileSync(zipPath)).digest('hex');
const canonical = version + '\n' + url + '\n' + sha + '\n' + notes;
const keyPem = fs.readFileSync(keyPath);
const signature = crypto.sign('sha256', Buffer.from(canonical, 'utf8'), keyPem);
const manifest = { version, downloadUrl: url, sha256: sha, notes, signature: signature.toString('base64') };
fs.writeFileSync(outPath, JSON.stringify(manifest, null, 2) + '\n');

const key = crypto.createPrivateKey(keyPem);
const pub = crypto.createPublicKey(key).export({ type: 'spki', format: 'der' }).toString('base64');
const selfCheck = crypto.verify(
  'sha256',
  Buffer.from(canonical, 'utf8'),
  { key: crypto.createPublicKey(key), dsaEncoding: 'der' },
  signature
);
console.log('WROTE  ' + outPath);
console.log('VERSION ' + version);
console.log('SHA256  ' + sha);
console.log('PUBKEY  ' + pub);
console.log('SELFVERIFY ' + selfCheck);
if (!selfCheck) process.exit(2);
