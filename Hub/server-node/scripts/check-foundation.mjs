import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const rootDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const hubDir = path.resolve(rootDir, '..');

function requireNode24Plus() {
  const major = Number(process.versions.node.split('.')[0]);
  assert.ok(Number.isInteger(major) && major >= 24, `Node.js >= 24 is required, got ${process.versions.node}`);
}

async function checkBuiltinSqlite() {
  const sqlite = await import('node:sqlite');
  assert.equal(typeof sqlite.DatabaseSync, 'function', 'node:sqlite DatabaseSync must exist');
  assert.equal(typeof sqlite.backup, 'function', 'node:sqlite backup must exist');
}

function checkPackageManifest() {
  const pkgPath = path.join(rootDir, 'package.json');
  const pkg = JSON.parse(fs.readFileSync(pkgPath, 'utf8'));
  assert.equal(pkg.type, 'module');
  assert.equal(pkg.private, true);
  assert.equal(pkg.engines?.node, '>=24');
  assert.equal(Object.keys(pkg.dependencies ?? {}).length, 0, 'S2.1 foundation keeps zero external dependencies');
}

function checkNoStubRoutes() {
  const srcDir = path.join(rootDir, 'src');
  const files = [];
  const stack = [srcDir];
  while (stack.length > 0) {
    const current = stack.pop();
    for (const entry of fs.readdirSync(current, { withFileTypes: true })) {
      const fullPath = path.join(current, entry.name);
      if (entry.isDirectory()) stack.push(fullPath);
      else if (entry.name.endsWith('.mjs')) files.push(fullPath);
    }
  }
  assert.ok(files.length >= 6, 'Expected foundation source files');

  const forbidden = /\b(createServer|MapGet|app\.get|app\.post|TODO\s*stub)\b/;
  for (const file of files) {
    const content = fs.readFileSync(file, 'utf8');
    assert.ok(!forbidden.test(content), `Found forbidden empty-route/stub pattern in ${path.relative(rootDir, file)}`);
  }
}

function checkContractReferences() {
  const requiredDocs = [
    path.join(hubDir, 'docs', 'node-server-migration.md'),
    path.join(hubDir, 'docs', 'contracts', 'runtime-report.schema.json'),
    path.join(hubDir, 'docs', 'contracts', 'usage-scenarios.json'),
  ];
  for (const docPath of requiredDocs) {
    assert.ok(fs.existsSync(docPath), `Missing required contract/design document: ${docPath}`);
  }
}

requireNode24Plus();
await checkBuiltinSqlite();
checkPackageManifest();
checkNoStubRoutes();
checkContractReferences();

console.log(`PASS: @codeparty/hub-server S2.1 foundation checks passed on Node.js v${process.versions.node}`);
