'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const crypto = require('node:crypto');

const { openDatabase } = require('../src/db.cjs');
const { PushStore } = require('../src/push-store.cjs');
const { encryptText, decryptText } = require('../src/crypto.cjs');

test('PushStore encrypts sensitive fields at rest with user+device AAD and isolates multi-user devices', () => {
  const key = crypto.randomBytes(32);
  const db = openDatabase(':memory:');
  const store = new PushStore(db, key);
  try {
    store.upsertDevice('alice', 'phone-1', {
      contractVersion: 2,
      pushToken: 'secret-push-token-alice',
      sessions: { ykt: 'sessionid=alice-cookie-999' },
      term: 202601,
      universityId: 3214,
      termStartDate: '2026-08-31',
    }, 1000);

    // 同名 deviceId 归属不同用户互不干扰
    store.upsertDevice('bob', 'phone-1', {
      contractVersion: 2,
      pushToken: 'secret-push-token-bob',
      sessions: { ykt: 'sessionid=bob-cookie-111' },
      term: 202601,
      universityId: 3214,
    }, 2000);

    const aliceDev = store.getDevice('alice', 'phone-1');
    const bobDev = store.getDevice('bob', 'phone-1');
    assert.equal(aliceDev.pushToken, 'secret-push-token-alice');
    assert.equal(bobDev.pushToken, 'secret-push-token-bob');

    // 验证 SQLite 原始行不包含任何明文凭据
    const rawRow = db.prepare('SELECT credentials_enc FROM push_devices WHERE user_id = ? AND device_id = ?').get('alice', 'phone-1');
    assert.equal(rawRow.credentials_enc.includes('secret-push-token-alice'), false);
    assert.equal(rawRow.credentials_enc.includes('alice-cookie-999'), false);

    // 篡改/跨用户替换密文必须因 AAD 校验失败而拒绝解密
    assert.throws(() => {
      decryptText(rawRow.credentials_enc, key, 'bob:phone-1');
    });

    // listSummariesForUser 必须脱敏，不含 Cookie 或 PushToken
    const summaries = store.listSummariesForUser('alice');
    assert.equal(summaries.length, 1);
    const serialized = JSON.stringify(summaries);
    assert.equal(serialized.includes('secret-push-token-alice'), false);
    assert.equal(serialized.includes('alice-cookie-999'), false);
    assert.deepEqual(summaries[0].configuredSessions, ['ykt']);
  } finally {
    db.close();
  }
});

test('PushStore migrates legacy devices.json (v2 deviceId AAD) into SQLite idempotently', () => {
  const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'utodo-cloud-mig-'));
  const key = crypto.randomBytes(32);
  const legacyFile = path.join(tmpDir, 'devices.json');
  const dbPath = path.join(tmpDir, 'cloud.db');

  try {
    // 构造旧推送服务端格式的加密 devices.json（旧 AAD 为 deviceId）
    const legacyPayload = {
      version: 1,
      devices: {
        'hm-mate-70': {
          credentials: encryptText(
            JSON.stringify({
              pushToken: 'legacy-huawei-token',
              sessions: { ykt: 'sessionid=legacy-ykt', water: 'JSESSIONID=legacy-water' },
              utility: { electricityAccount: '20260001', electricityLowThreshold: 15, notifyElectricityLowBalance: true, notifyWaterBill: true },
              termStartDate: '2026-08-31',
              reminders: { notifyOnNewHomework: true, notifyDueSoon: true, dueSoonMinutes: 45, notifyOverdue: true, overdueDigestTime: '08:30', classReminderMinutes: 10 },
              todos: [{ id: 'man-legacy-1', title: '旧待办', dueAt: 1797200000000 }],
              schedule: { schemaVersion: 1, items: [], periods: [] },
              localState: { done: ['hw-old-1'], readAnnouncements: [], starred: [], inMyDay: [] },
            }),
            key,
            'hm-mate-70'
          ),
          term: 202601,
          universityId: 3214,
          createdAt: 1700000000000,
          updatedAt: 1700000500000,
          lastPollAt: 1700000600000,
          pushError: '',
          tokenInvalidatedAt: 0,
          reminderState: { sent: { 'todo:1:100': 1700000000000 } },
          sources: { ykt: { initialized: true, knownIds: ['ykt:1:19:2'], itemCount: 1 } },
        },
      },
    };
    fs.writeFileSync(legacyFile, JSON.stringify(legacyPayload), 'utf8');

    const db = openDatabase(dbPath);
    const store = new PushStore(db, key);
    try {
      const report = store.migrateFromLegacyJson(legacyFile, 'lin', 1797137000000);
      assert.equal(report.migrated, 1);
      assert.equal(report.skipped, 0);

      // 旧文件已被重命名，避免重复导入
      assert.equal(fs.existsSync(legacyFile), false);
      assert.equal(fs.existsSync(`${legacyFile}.migrated.1797137000000`), true);

      // 验证 SQLite 中数据完整且已升级为 userId:deviceId AAD
      const dev = store.getDevice('lin', 'hm-mate-70');
      assert.ok(dev);
      assert.equal(dev.pushToken, 'legacy-huawei-token');
      assert.equal(dev.sessions.ykt, 'sessionid=legacy-ykt');
      assert.equal(dev.utility.electricityAccount, '20260001');
      assert.equal(dev.sources.ykt.initialized, true);
      assert.deepEqual(dev.sources.ykt.knownIds, ['ykt:1:19:2']);

      // 再次调用迁移应为 0（幂等）
      const second = store.migrateFromLegacyJson(legacyFile, 'lin', 1797137001000);
      assert.equal(second.migrated, 0);
    } finally {
      db.close();
    }
  } finally {
    fs.rmSync(tmpDir, { recursive: true, force: true });
  }
});
