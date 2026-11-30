import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { DatabaseSync } from 'node:sqlite';
import { fileURLToPath } from 'node:url';
import {
  EF_PRODUCT_VERSION,
  EXPECTED_TABLE_NAMES,
  LATEST_MIGRATION_ID,
  MIGRATIONS,
  MIGRATIONS_HISTORY_TABLE,
  applyMigrations,
  deriveAutoTitle,
  formatUtcTimestamp,
  getAppliedMigrations,
  getMigrationPlan,
  initializeStorageDatabase,
  initializeStorageFile,
  isStorageReady,
  listUserTables,
} from '../../src/storage/migrations/index.mjs';

const CURRENT_DIR = path.dirname(fileURLToPath(import.meta.url));
const REPO_SNAPSHOT_PATH = path.resolve(
  CURRENT_DIR,
  '../../../server/HarnessHub.Infrastructure/Migrations/HarnessHubDbContextModelSnapshot.cs',
);

const UUID_V4_RE = /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/;
const UTC_ISO_RE = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$/;

async function withTempDir(fn) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-migrations-fresh-'));
  try {
    return await fn(dir);
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
}

test('MIGRATIONS catalog lists all 55 EF Core migrations in chronological order with SQL files', () => {
  assert.equal(MIGRATIONS.length, 55);
  assert.equal(MIGRATIONS[0].id, '20261021115849_InitialCreate');
  assert.equal(MIGRATIONS[54].id, '20261129210000_AddKeyVaultWebsiteAccountHints');
  assert.equal(LATEST_MIGRATION_ID, MIGRATIONS[54].id);
  assert.equal(EXPECTED_TABLE_NAMES.length, 64);

  for (let i = 0; i < MIGRATIONS.length; i += 1) {
    const item = MIGRATIONS[i];
    assert.equal(item.ordinal, i + 1);
    assert.ok(fs.existsSync(item.sqlPath), `Missing SQL file for ${item.id}: ${item.sqlPath}`);
    if (i > 0) {
      assert.ok(item.id > MIGRATIONS[i - 1].id, `Out-of-order migration id: ${item.id}`);
    }
  }
});

test('deriveAutoTitle matches C# ConversationBranch.DeriveAutoTitle UTF-16 and whitespace rules', () => {
  assert.equal(deriveAutoTitle(null), null);
  assert.equal(deriveAutoTitle(undefined), null);
  assert.equal(deriveAutoTitle(''), null);
  assert.equal(deriveAutoTitle('   \n\t\r\n  \u3000 '), null);
  assert.equal(deriveAutoTitle('   \n  Fixed   old  title  \nmore'), 'Fixed old title');
  assert.equal(deriveAutoTitle('a\u0007b\u0085c\u3000d'), 'a b c d');
  // U+FEFF (BOM) is not char.IsWhiteSpace in .NET, unlike JS \s.
  assert.equal(deriveAutoTitle('\ufeffHello'), '\ufeffHello');

  // Exactly 40 UTF-16 code units max, never splitting a surrogate pair at index 39..40.
  const exact40 = 'a'.repeat(40);
  assert.equal(deriveAutoTitle(exact40), exact40);
  assert.equal(deriveAutoTitle('a'.repeat(45)), exact40);

  const emojiAtBoundary = `${'a'.repeat(39)}😀tail`;
  const truncated = deriveAutoTitle(emojiAtBoundary);
  assert.equal(truncated, 'a'.repeat(39));
  assert.equal(truncated.length, 39);
});

test('fresh database initialization creates 64 tables, 135 indexes, __EFMigrationsHistory, WAL, and singleton hub_instance', async () => {
  await withTempDir(async (dir) => {
    const dbPath = path.join(dir, 'nested', 'harnesshub.db');
    const fixedNow = new Date('2026-12-01T01:02:03.456Z');

    const result = await initializeStorageFile(dbPath, { now: fixedNow, verifyForeignKeys: true });
    assert.equal(result.migration.appliedNow.length, 55);
    assert.equal(result.migration.alreadyAppliedCount, 0);
    assert.equal(result.migration.latestAppliedId, LATEST_MIGRATION_ID);
    assert.equal(result.backfill.hubInstanceCreated, true);
    assert.match(result.hubInstanceId, UUID_V4_RE);
    assert.equal(result.backupPath, null);

    const db = new DatabaseSync(dbPath, { readOnly: true });
    try {
      const journal = db.prepare('PRAGMA journal_mode;').get();
      assert.equal(String(journal.journal_mode).toLowerCase(), 'wal');

      const readiness = isStorageReady(db);
      assert.equal(readiness.ready, true);
      assert.equal(readiness.pendingCount, 0);
      assert.equal(readiness.unknownCount, 0);
      assert.deepEqual(readiness.missingTables, []);
      assert.equal(readiness.hubInstanceCount, 1);
      assert.equal(readiness.hubInstanceId, result.hubInstanceId);

      const { historyTableExists, applied } = getAppliedMigrations(db);
      assert.equal(historyTableExists, true);
      assert.equal(applied.length, 55);
      assert.deepEqual(
        applied.map((row) => row.migrationId),
        MIGRATIONS.map((m) => m.id),
      );
      assert.ok(applied.every((row) => row.productVersion === EF_PRODUCT_VERSION));

      const tables = listUserTables(db);
      assert.equal(tables.includes(MIGRATIONS_HISTORY_TABLE), true);
      assert.equal(tables.includes('connector_secrets'), false);
      assert.deepEqual(
        tables.filter((name) => name !== MIGRATIONS_HISTORY_TABLE),
        [...EXPECTED_TABLE_NAMES],
      );

      const explicitIndexes = db
        .prepare("SELECT name, tbl_name, sql FROM sqlite_master WHERE type = 'index' AND sql IS NOT NULL ORDER BY name;")
        .all();
      assert.equal(explicitIndexes.length, 135);

      const hubInstance = db.prepare('SELECT id, instance_id, created_at FROM hub_instance;').get();
      assert.equal(hubInstance.id, 1);
      assert.equal(hubInstance.instance_id, result.hubInstanceId);
      assert.equal(hubInstance.created_at, formatUtcTimestamp(fixedNow));
      assert.match(hubInstance.created_at, UTC_ISO_RE);

      const fkViolations = db.prepare('PRAGMA foreign_key_check;').all();
      assert.deepEqual(fkViolations, []);
      const integrity = db.prepare('PRAGMA integrity_check;').get();
      assert.equal(integrity.integrity_check, 'ok');
    } finally {
      db.close();
    }

    // Re-running initialization is idempotent and never regenerates hub_instance.instance_id.
    const secondRun = await initializeStorageFile(dbPath, {
      backupBeforeUpgrade: true,
      now: new Date('2026-12-02T00:00:00.000Z'),
    });
    assert.equal(secondRun.migration.appliedNow.length, 0);
    assert.equal(secondRun.migration.alreadyAppliedCount, 55);
    assert.equal(secondRun.backfill.hubInstanceCreated, false);
    assert.equal(secondRun.hubInstanceId, result.hubInstanceId);
    assert.equal(secondRun.backupPath, null);
  });
});

test('fresh schema matches HarnessHubDbContextModelSnapshot tables, columns, PKs, FKs, checks, and indexes', {
  skip: !fs.existsSync(REPO_SNAPSHOT_PATH),
}, () => {
  const db = new DatabaseSync(':memory:');
  try {
    const readyBefore = isStorageReady(db);
    assert.equal(readyBefore.ready, false);
    assert.equal(readyBefore.pendingCount, 55);

    initializeStorageDatabase(db, { verifyForeignKeys: true });

    const snap = fs.readFileSync(REPO_SNAPSHOT_PATH, 'utf8');
    const blocks = snap.split('\n            modelBuilder.Entity("').slice(1);
    const snapTables = new Map();
    const entityToTable = new Map();

    for (const blk of blocks) {
      const entityName = blk.split('"', 1)[0];
      const toTableMatch = blk.match(/b\.ToTable\("([^"]+)"/);
      if (!toTableMatch) continue;
      const tableName = toTableMatch[1];
      entityToTable.set(entityName, tableName);

      const preTo = blk.split('b.ToTable(')[0];
      const props = new Map();
      const propRe = /b\.Property<([^>]+)>\("([^"]+)"\)([\s\S]*?);/g;
      let pm;
      while ((pm = propRe.exec(preTo)) !== null) {
        const [, ptype, pname, chain] = pm;
        const cname = chain.match(/\.HasColumnName\("([^"]+)"\)/)[1];
        const ctype = chain.match(/\.HasColumnType\("([^"]+)"\)/)[1];
        const nullableType = ptype.endsWith('?') || ptype === 'string' || ptype === 'byte[]';
        const required = chain.includes('.IsRequired()') || !nullableType;
        const auto = chain.includes('Sqlite:Autoincrement');
        props.set(pname, { name: cname, type: ctype, required, auto });
      }

      const pkMatch = preTo.match(/b\.HasKey\(([^)]+)\);/);
      const pkProps = [...pkMatch[1].matchAll(/"([^"]+)"/g)].map((m) => m[1]);
      for (const p of pkProps) {
        props.get(p).required = true;
      }
      const pkCols = pkProps.map((p) => props.get(p).name);

      const indexes = new Map();
      const idxRe = /b\.HasIndex\(([^)]+)\)([\s\S]*?);/g;
      let im;
      while ((im = idxRe.exec(preTo)) !== null) {
        const [, idxArgs, rest] = im;
        let idxPropList = [...idxArgs.matchAll(/"([^"]+)"/g)].map((m) => m[1]);
        let idxName = null;
        if (idxArgs.includes('new[]')) {
          const newMatch = idxArgs.match(/\s*new\[\]\s*\{\s*([^}]+)\s*\}([\s\S]*)/);
          idxPropList = [...newMatch[1].matchAll(/"([^"]+)"/g)].map((m) => m[1]);
          const customMatch = newMatch[2].match(/"([^"]+)"/);
          if (customMatch) idxName = customMatch[1];
        }
        const dbNameMatch = rest.match(/\.HasDatabaseName\("([^"]+)"\)/);
        if (dbNameMatch) idxName = dbNameMatch[1];
        const cols = idxPropList.map((p) => props.get(p).name);
        if (!idxName) idxName = `IX_${tableName}_${cols.join('_')}`;
        const unique = rest.includes('.IsUnique()');
        const filterMatch = rest.match(/\.HasFilter\("((?:[^"\\]|\\.)*)"\)/);
        const filter = filterMatch ? filterMatch[1].replace(/\\"/g, '"') : null;
        indexes.set(idxName, { name: idxName, cols, unique, filter });
      }

      const toBlock = blk.split('b.ToTable(')[1].split('\n                });')[0];
      const checks = new Map();
      const ckRe = /t\.HasCheckConstraint\("([^"]+)",\s*"([^"]+)"\)/g;
      let cm;
      while ((cm = ckRe.exec(toBlock)) !== null) {
        checks.set(cm[1], cm[2]);
      }

      snapTables.set(tableName, {
        props,
        colsByName: new Map([...props.values()].map((c) => [c.name, c])),
        pkCols,
        indexes,
        checks,
      });
    }

    const snapFks = new Map();
    for (const blk of blocks) {
      const entityName = blk.split('"', 1)[0];
      if (!blk.includes('b.HasOne(')) continue;
      const tableName = entityToTable.get(entityName);
      const fkRe = /b\.HasOne\("([^"]+)"([\s\S]*?)(?=\n\s+b\.HasOne|\n\s+b\.Navigation|\n\s+\}\);)/g;
      let fm;
      while ((fm = fkRe.exec(blk)) !== null) {
        const [, targetEntity, chain] = fm;
        const ptable = entityToTable.get(targetEntity);
        const fkMatch = chain.match(/\.HasForeignKey\(([^)]+)\)/);
        const fkArgs = [...fkMatch[1].matchAll(/"([^"]+)"/g)].map((m) => m[1]);
        const fkProps = fkArgs[0].startsWith('HarnessHub.') ? fkArgs.slice(1) : fkArgs;
        const fkCols = fkProps.map((p) => snapTables.get(tableName).props.get(p).name);
        const pcols = snapTables.get(ptable).pkCols;
        const onDelete = chain.includes('DeleteBehavior.Cascade') ? 'CASCADE' : 'RESTRICT';
        if (!snapFks.has(tableName)) snapFks.set(tableName, []);
        snapFks.get(tableName).push(`${fkCols.join(',')}=>${ptable}(${pcols.join(',')})[${onDelete}]`);
      }
    }

    const dbTables = listUserTables(db).filter((n) => n !== MIGRATIONS_HISTORY_TABLE);
    assert.deepEqual(dbTables, [...snapTables.keys()].sort());

    const allIndexRows = db
      .prepare("SELECT name, sql FROM sqlite_master WHERE type = 'index' AND sql IS NOT NULL;")
      .all();
    const indexSqlByName = new Map(allIndexRows.map((row) => [row.name, row.sql]));

    for (const [tableName, st] of snapTables.entries()) {
      const tableDef = db
        .prepare("SELECT sql FROM sqlite_master WHERE type = 'table' AND name = ?;")
        .get(tableName);
      const cols = db.prepare(`PRAGMA table_info("${tableName}");`).all();
      const colMap = new Map(cols.map((c) => [c.name, c]));

      assert.deepEqual([...colMap.keys()].sort(), [...st.colsByName.keys()].sort(), `Columns differ for ${tableName}`);
      for (const [cname, sc] of st.colsByName.entries()) {
        const nc = colMap.get(cname);
        assert.equal(nc.type, sc.type, `Type mismatch on ${tableName}.${cname}`);
        assert.equal(Boolean(nc.notnull), sc.required, `Nullability mismatch on ${tableName}.${cname}`);
        if (sc.auto) {
          assert.match(tableDef.sql, /\bAUTOINCREMENT\b/, `Missing AUTOINCREMENT on ${tableName}.${cname}`);
        }
      }

      const pkCols = cols.filter((c) => c.pk > 0).sort((a, b) => a.pk - b.pk).map((c) => c.name);
      assert.deepEqual(pkCols, st.pkCols, `PK mismatch on ${tableName}`);

      for (const [ckName, ckSql] of st.checks.entries()) {
        assert.ok(
          tableDef.sql.includes(`CONSTRAINT "${ckName}" CHECK (${ckSql})`),
          `Missing check constraint ${ckName} on ${tableName}`,
        );
      }

      const dbIdxList = db.prepare(`PRAGMA index_list("${tableName}");`).all().filter((i) => i.origin === 'c');
      assert.deepEqual(
        dbIdxList.map((i) => i.name).sort(),
        [...st.indexes.keys()].sort(),
        `Indexes differ for ${tableName}`,
      );
      for (const idx of dbIdxList) {
        const expected = st.indexes.get(idx.name);
        const idxCols = db
          .prepare(`PRAGMA index_info("${idx.name}");`)
          .all()
          .sort((a, b) => a.seqno - b.seqno)
          .map((c) => c.name);
        assert.deepEqual(idxCols, expected.cols, `Index cols differ on ${tableName}.${idx.name}`);
        assert.equal(idx.unique === 1, expected.unique, `Index unique differs on ${tableName}.${idx.name}`);
        const idxSql = indexSqlByName.get(idx.name);
        if (expected.filter) {
          assert.ok(idxSql.includes(`WHERE ${expected.filter}`), `Filter mismatch on ${idx.name}: ${idxSql}`);
        } else {
          assert.equal(idxSql.includes(' WHERE '), false, `Unexpected WHERE on ${idx.name}`);
        }
      }

      const fkGroups = new Map();
      for (const fk of db.prepare(`PRAGMA foreign_key_list("${tableName}");`).all()) {
        if (!fkGroups.has(fk.id)) fkGroups.set(fk.id, []);
        fkGroups.get(fk.id).push(fk);
      }
      const actualFks = [...fkGroups.values()].map((items) => {
        items.sort((a, b) => a.seq - b.seq);
        return `${items.map((x) => x.from).join(',')}=>${items[0].table}(${items.map((x) => x.to).join(',')})[${items[0].on_delete}]`;
      });
      assert.deepEqual(actualFks.sort(), (snapFks.get(tableName) ?? []).sort(), `FKs differ on ${tableName}`);
    }
  } finally {
    db.close();
  }
});

test('initializeStorageDatabase cooperates with an active external BEGIN IMMEDIATE transaction', () => {
  const db = new DatabaseSync(':memory:');
  try {
    db.exec('PRAGMA foreign_keys = ON;');
    db.exec('BEGIN IMMEDIATE;');
    assert.equal(db.isTransaction, true);

    const planBefore = getMigrationPlan(db);
    assert.equal(planBefore.pending.length, 55);

    const res = initializeStorageDatabase(db, { verifyForeignKeys: true });
    assert.equal(res.migration.appliedNow.length, 55);
    assert.equal(db.isTransaction, true, 'Must leave transaction ownership with outer caller');

    db.exec('ROLLBACK;');
    assert.equal(listUserTables(db).length, 0);

    // Re-run inside a committed external transaction.
    db.exec('BEGIN IMMEDIATE;');
    const committed = initializeStorageDatabase(db, { verifyForeignKeys: true });
    db.exec('COMMIT;');
    assert.equal(committed.migration.appliedNow.length, 55);
    assert.equal(isStorageReady(db).ready, true);

    // Second apply is a no-op.
    const noop = applyMigrations(db);
    assert.equal(noop.appliedNow.length, 0);
    assert.equal(noop.alreadyAppliedCount, 55);
  } finally {
    db.close();
  }
});
