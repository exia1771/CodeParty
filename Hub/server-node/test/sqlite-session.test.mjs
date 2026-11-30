import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import test from 'node:test';
import {
  SqliteSessionManager,
  getSqlitePrimaryErrorCode,
  isSqliteBusyError,
} from '../src/storage/sqlite-session.mjs';
import { BUSINESS_ERROR_CODES, BusinessError } from '../src/contracts/errors.mjs';

async function withTempDb(fn) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-sqlite-test-'));
  try {
    return await fn(dir);
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
}

test('SQLite error classification maps primary and extended BUSY/LOCKED codes', () => {
  assert.equal(getSqlitePrimaryErrorCode({ errcode: 5 }), 5);
  assert.equal(getSqlitePrimaryErrorCode({ errcode: 5 | (1 << 8) }), 5);
  assert.equal(getSqlitePrimaryErrorCode({ errcode: 6 | (2 << 8) }), 6);
  assert.equal(isSqliteBusyError({ errcode: 261 }), true);
  assert.equal(isSqliteBusyError({ errcode: 262 }), true);
  assert.equal(isSqliteBusyError({ errcode: 19 }), false);
  assert.equal(isSqliteBusyError(null), false);
});

test('SqliteSessionManager configures WAL, foreign keys, FIFO write serialization, rollback, and online backup', async () => {
  await withTempDb(async (dir) => {
    const dbPath = path.join(dir, 'data', 'harnesshub.db');
    const manager = new SqliteSessionManager(dbPath);
    manager.ensureInitialized();
    assert.equal(manager.isInitialized, true);

    await manager.withWrite((db) => {
      const fk = db.prepare('PRAGMA foreign_keys;').get();
      assert.equal(fk.foreign_keys, 1);
      const journal = db.prepare('PRAGMA journal_mode;').get();
      assert.equal(String(journal.journal_mode).toLowerCase(), 'wal');

      db.exec(`
        CREATE TABLE parents (id TEXT PRIMARY KEY);
        CREATE TABLE children (
          id TEXT PRIMARY KEY,
          parent_id TEXT NOT NULL REFERENCES parents(id)
        );
        CREATE TABLE counters (k TEXT PRIMARY KEY, v INTEGER NOT NULL);
        INSERT INTO parents(id) VALUES ('p1');
        INSERT INTO counters(k, v) VALUES ('hits', 0);
      `);
    });

    // Foreign key enforcement throws constraint error rather than silently inserting orphan rows.
    await assert.rejects(
      () => manager.withWrite((db) => {
        db.prepare('INSERT INTO children(id, parent_id) VALUES (?, ?)').run('c-orphan', 'missing-parent');
      }),
      /FOREIGN KEY constraint failed/i,
    );

    // Thrown errors inside withWrite roll back all partial writes.
    await assert.rejects(
      () => manager.withWrite((db) => {
        db.prepare('UPDATE counters SET v = 999 WHERE k = ?').run('hits');
        throw new Error('simulated failure');
      }),
      /simulated failure/,
    );

    const afterRollback = await manager.withRead((db) =>
      db.prepare('SELECT v FROM counters WHERE k = ?').get('hits'),
    );
    assert.equal(afterRollback.v, 0);

    // Concurrent in-process writes execute in strict FIFO order without SQLITE_BUSY.
    const observedOrder = [];
    await Promise.all(
      Array.from({ length: 12 }, (_, idx) =>
        manager.withWrite(async (db) => {
          await new Promise((resolve) => setTimeout(resolve, idx === 0 ? 5 : 1));
          observedOrder.push(idx);
          db.prepare('UPDATE counters SET v = v + 1 WHERE k = ?').run('hits');
        }),
      ),
    );
    assert.deepEqual(observedOrder, Array.from({ length: 12 }, (_, i) => i));

    const finalCount = await manager.withRead((db) =>
      db.prepare('SELECT v FROM counters WHERE k = ?').get('hits'),
    );
    assert.equal(finalCount.v, 12);

    // Online backup produces a readable standalone SQLite database.
    const backupPath = path.join(dir, 'backups', 'harnesshub-backup.db');
    const pages = await manager.backupTo(backupPath);
    assert.ok(pages >= 1);

    const backupManager = new SqliteSessionManager(backupPath);
    const backedUpCount = await backupManager.withRead((db) =>
      db.prepare('SELECT v FROM counters WHERE k = ?').get('hits'),
    );
    assert.equal(backedUpCount.v, 12);

    // Backup from missing source database fails cleanly.
    const missingManager = new SqliteSessionManager(path.join(dir, 'missing', 'none.db'));
    await assert.rejects(
      () => missingManager.backupTo(path.join(dir, 'backups', 'never.db')),
      (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.NotFound,
    );
  });
});

test('SqliteSessionManager releases write gate and recovers cleanly on open, BEGIN IMMEDIATE (SQLITE_BUSY), and teardown failures', async () => {
  await withTempDb(async (dir) => {
    const dbPath = path.join(dir, 'recovery.db');
    let failNextOpen = false;
    let failNextClose = false;

    const manager = new SqliteSessionManager(dbPath, {
      busyTimeoutMs: 40,
      openDatabase(targetPath, opts) {
        if (!opts.readOnly && failNextOpen) {
          failNextOpen = false;
          const busyErr = Object.assign(new Error('injected open busy'), { errcode: 5 });
          throw busyErr;
        }
        const realDb = new DatabaseSync(targetPath, opts);
        if (!opts.readOnly && failNextClose) {
          failNextClose = false;
          return {
            get isTransaction() { return realDb.isTransaction; },
            get isOpen() { return realDb.isOpen; },
            prepare: (sql) => realDb.prepare(sql),
            exec: (sql) => {
              if (sql === 'ROLLBACK;') throw new Error('injected rollback failure');
              return realDb.exec(sql);
            },
            close: () => {
              realDb.close();
              throw new Error('injected close failure');
            },
          };
        }
        return realDb;
      },
    });

    await manager.withWrite((db) => {
      db.exec('CREATE TABLE items (id INTEGER PRIMARY KEY AUTOINCREMENT, note TEXT NOT NULL);');
    });

    // 1. Failure inside #openConnection under the write gate must release gate and recover cleanly.
    failNextOpen = true;
    await assert.rejects(
      () => manager.withWrite((db) => {
        db.exec("INSERT INTO items(note) VALUES ('should-not-run');");
      }),
      (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.StorageBusy && err.retryable === true,
    );

    await manager.withWrite((db) => {
      db.exec("INSERT INTO items(note) VALUES ('after-open-failure');");
    });

    // 2. Real cross-connection SQLITE_BUSY during BEGIN IMMEDIATE maps to StorageBusy and releases gate.
    const externalHolder = new DatabaseSync(dbPath, { timeout: 40 });
    externalHolder.exec('BEGIN IMMEDIATE;');
    externalHolder.exec("INSERT INTO items(note) VALUES ('external');");
    try {
      await assert.rejects(
        () => manager.withWrite((db) => {
          db.exec("INSERT INTO items(note) VALUES ('blocked');");
        }),
        (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.StorageBusy,
      );
    } finally {
      externalHolder.exec('COMMIT;');
      externalHolder.close();
    }

    // Subsequent queued writes proceed cleanly once external lock clears.
    await manager.withWrite((db) => {
      db.exec("INSERT INTO items(note) VALUES ('after-sqlite-busy');");
    });

    // 3. Failure in user fn + ROLLBACK + close still preserves primary error and releases write gate.
    failNextClose = true;
    await assert.rejects(
      () => manager.withWrite((db) => {
        db.exec("INSERT INTO items(note) VALUES ('will-rollback');");
        throw new Error('primary user error');
      }),
      /primary user error/,
    );

    // 4. Queued concurrent writes continue in FIFO order after an injected error mid-queue.
    const results = await Promise.allSettled([
      manager.withWrite((db) => {
        db.exec("INSERT INTO items(note) VALUES ('q1');");
        return 'q1';
      }),
      manager.withWrite(() => {
        throw new Error('q2-boom');
      }),
      manager.withWrite((db) => {
        db.exec("INSERT INTO items(note) VALUES ('q3');");
        return 'q3';
      }),
    ]);

    assert.equal(results[0].status, 'fulfilled');
    assert.equal(results[1].status, 'rejected');
    assert.equal(results[2].status, 'fulfilled');

    const rows = await manager.withRead((db) =>
      db.prepare('SELECT note FROM items ORDER BY id ASC').all().map((r) => r.note),
    );
    assert.deepEqual(rows, [
      'after-open-failure',
      'external',
      'after-sqlite-busy',
      'q1',
      'q3',
    ]);
  });
});
