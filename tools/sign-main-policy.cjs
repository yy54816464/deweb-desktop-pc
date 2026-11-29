#!/usr/bin/env node
// Sign an allowed-hash policy for the DeWEB PC main document.
// Usage:
//   node tools/sign-main-policy.cjs <out.json> <policy-private.pem> <current-hash>
//        [--previous h1,h2] [--revoked h1,h2] [--serial N] [--days N] [--notes TEXT]
const fs = require('fs');
const path = require('path');
const crypto = require('crypto');

const DOMAIN = 'DeWEB-PC-MAIN-POLICY/v1\n';
const KEY_ID = 'pc-main-v1';
const args = process.argv.slice(2);
if (args.length < 3) {
  console.error('usage: sign-main-policy.cjs <out.json> <policy-private.pem> <current-hash> [--previous h1,h2] [--revoked h1,h2] [--serial N] [--days N] [--notes TEXT]');
  process.exit(2);
}
const out = args[0];
const keyPath = args[1];
const current = args[2].trim().toLowerCase();
const hashes = {
  current,
  previous: [],
  revoked: []
};
let serial = 1;
let days = 30;
let notes = '';
let registry = '0xd6efb7adcc9c83dc4924ad56f6a8e4e969b9adb6';
let container = '0x685f01613654070d8974c1786f090cee9343beff';
let pagePath = 'index.html';
for (let i = 3; i < args.length; i++) {
  const v = args[i];
  if (v === '--previous' && i + 1 < args.length) hashes.previous = args[++i].split(',').map(x => x.trim().toLowerCase()).filter(Boolean);
  else if (v === '--revoked' && i + 1 < args.length) hashes.revoked = args[++i].split(',').map(x => x.trim().toLowerCase()).filter(Boolean);
  else if (v === '--serial' && i + 1 < args.length) serial = Number(args[++i]);
  else if (v === '--days' && i + 1 < args.length) days = Number(args[++i]);
  else if (v === '--notes' && i + 1 < args.length) notes = args[++i];
  else if (v === '--registry' && i + 1 < args.length) registry = args[++i];
  else if (v === '--container' && i + 1 < args.length) container = args[++i];
  else if (v === '--path' && i + 1 < args.length) pagePath = args[++i];
}
const all = [hashes.current, ...hashes.previous, ...hashes.revoked];
if (!/^[0-9a-f]{64}$/.test(hashes.current)
  || all.some(h => !/^[0-9a-f]{64}$/.test(h))
  || new Set(hashes.previous).size !== hashes.previous.length
  || new Set(hashes.revoked).size !== hashes.revoked.length
  || hashes.previous.length > 4 || hashes.revoked.length > 64
  || hashes.previous.includes(hashes.current)
  || hashes.revoked.includes(hashes.current)
  || hashes.previous.some(h => hashes.revoked.includes(h))) {
  console.error('invalid hash list (current must not be previous/revoked; max previous 4, revoked 64)');
  process.exit(2);
}
if (!Number.isInteger(serial) || serial < 1) { console.error('invalid serial'); process.exit(2); }
if (!Number.isFinite(days) || days < 1 || days > 90) { console.error('days must be 1..90'); process.exit(2); }
const issuedAt = Math.floor(Date.now() / 1000);
const notAfter = issuedAt + Math.floor(days * 24 * 3600);
const payload = {
  schema: 1,
  keyId: KEY_ID,
  product: 'deweb-pc',
  channel: 'release',
  chainId: 196,
  registry: registry.toLowerCase(),
  container: container.toLowerCase(),
  path: pagePath,
  serial,
  issuedAt,
  notAfter,
  current: hashes.current,
  previous: hashes.previous,
  revoked: hashes.revoked,
  notes
};
const payloadBytes = Buffer.from(JSON.stringify(payload), 'utf8');
const signature = crypto.sign('sha256',
  Buffer.concat([Buffer.from(DOMAIN, 'utf8'), payloadBytes]),
  { key: fs.readFileSync(keyPath, 'utf8'), dsaEncoding: 'der' }).toString('base64');
const outer = { payload: payloadBytes.toString('base64'), signature };
fs.mkdirSync(path.dirname(out), { recursive: true });
fs.writeFileSync(out, JSON.stringify(outer, null, 2), 'utf8');
console.log(`policy signed: serial=${serial} current=${current.slice(0, 12)}… previous=${hashes.previous.length} revoked=${hashes.revoked.length} expire=${new Date(notAfter * 1000).toISOString()}`);
