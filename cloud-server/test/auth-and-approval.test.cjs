'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { DatabaseSync } = require('node:sqlite');

const { loadConfig } = require('../src/config.cjs');
const { openDatabase } = require('../src/db.cjs');
const { bootstrapServer } = require('../src/server.cjs');

test('Account registration approval flow, legacy lin claim protection, per-device session isolation, and kick', async () => {
  const legacyToken = 'L'.repeat(48);
  const config = loadConfig({
    DB_PATH: ':memory:',
    SYNC_TOKEN: legacyToken,
    SYNC_DEFAULT_USER: 'lin',
  });
  const instance = bootstrapServer(config, { skipMigration: true });
  await new Promise((resolve) => instance.server.listen(0, '127.0.0.1', resolve));
  const baseUrl = `http://127.0.0.1:${instance.server.address().port}`;

  try {
    // 1. 陌生人尝试抢注既有静态用户 lin -> 必须被 409 拦截！
    const hijack = await fetch(`${baseUrl}/v1/auth/register`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: 'lin', password: 'Password123!' }),
    });
    assert.equal(hijack.status, 409);

    // 2. 新用户 alice 提交注册 -> 进入 pending 状态，不可登录
    const regAlice = await fetch(`${baseUrl}/v1/auth/register`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: 'Alice', password: 'AlicePassword123', note: '302 室友' }),
    });
    assert.equal(regAlice.status, 202);
    const regAliceJson = await regAlice.json();
    assert.equal(regAliceJson.userId, 'alice');
    assert.equal(regAliceJson.status, 'pending');

    const pendingLogin = await fetch(`${baseUrl}/v1/auth/login`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: 'alice', password: 'AlicePassword123', deviceId: 'alice-phone' }),
    });
    assert.equal(pendingLogin.status, 403);

    // 3. 原静态令牌用户 lin 首次认领并设置密码 -> 升级为正式管理员账号
    const claimResp = await fetch(`${baseUrl}/v1/auth/password`, {
      method: 'POST',
      headers: {
        Authorization: `Bearer ${legacyToken}`,
        'Content-Type': 'application/json',
      },
      body: JSON.stringify({ newPassword: 'LinStrongPassword!99' }),
    });
    assert.equal(claimResp.status, 200);
    const claimJson = await claimResp.json();
    assert.equal(claimJson.claimed, true);
    assert.equal(claimJson.role, 'admin');

    // 4. lin 用账号密码在两台不同设备上登录，拿到两枚独立设备 Token
    const loginWin = await fetch(`${baseUrl}/v1/auth/login`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        username: 'lin',
        password: 'LinStrongPassword!99',
        deviceId: 'win-laptop-01',
        deviceName: 'ThinkBook 16',
        platform: 'windows',
      }),
    }).then((r) => r.json());
    assert.equal(loginWin.ok, true);
    assert.equal(loginWin.role, 'admin');
    assert.ok(loginWin.token.startsWith('utd_'));

    const loginPhone = await fetch(`${baseUrl}/v1/auth/login`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        username: 'lin',
        password: 'LinStrongPassword!99',
        deviceId: 'harmony-mate-70',
        deviceName: 'Mate 70 Pro',
        platform: 'harmonyos',
      }),
    }).then((r) => r.json());
    assert.notEqual(loginWin.token, loginPhone.token);

    // 5. 设备会话 Token 可直接同步（甚至省略 X-Device-Id 时自动取会话绑定的 deviceId）
    const syncRes = await fetch(`${baseUrl}/v1/sync`, {
      method: 'POST',
      headers: {
        Authorization: `Bearer ${loginWin.token}`,
        'Content-Type': 'application/json',
      },
      body: JSON.stringify({
        protocol: 1,
        cursorRev: 0,
        changes: [
          {
            kind: 'manual_todo',
            id: 'man-auth-1',
            baseRev: 0,
            updatedAtMs: Date.now(),
            deleted: false,
            payload: { title: '设备会话同步验证', dueAtMs: null, remindAtMs: null, priority: 'normal', tags: [], note: '' },
          },
        ],
      }),
    }).then((r) => r.json());
    assert.equal(syncRes.serverRev, 1);

    // 6. 查看设备列表能看到两台设备，踢出 harmony-mate-70 后该设备 Token 立刻失效，而 win-laptop-01 仍有效
    const devList = await fetch(`${baseUrl}/v1/auth/devices`, {
      headers: { Authorization: `Bearer ${loginWin.token}` },
    }).then((r) => r.json());
    assert.equal(devList.devices.length, 2);

    const kick = await fetch(`${baseUrl}/v1/auth/devices/harmony-mate-70`, {
      method: 'DELETE',
      headers: { Authorization: `Bearer ${loginWin.token}` },
    }).then((r) => r.json());
    assert.equal(kick.revoked, true);

    const kickedHealth = await fetch(`${baseUrl}/v1/health`, {
      headers: { Authorization: `Bearer ${loginPhone.token}` },
    });
    assert.equal(kickedHealth.status, 401);

    const winHealth = await fetch(`${baseUrl}/v1/health`, {
      headers: { Authorization: `Bearer ${loginWin.token}` },
    });
    assert.equal(winHealth.status, 200);

    // 7. 管理员审批 alice
    const adminUsers = await fetch(`${baseUrl}/v1/admin/users`, {
      headers: { Authorization: `Bearer ${loginWin.token}` },
    }).then((r) => r.json());
    assert.equal(adminUsers.pendingCount, 1);

    const approve = await fetch(`${baseUrl}/v1/admin/users/alice/approve`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${loginWin.token}` },
      body: '{}',
    });
    assert.equal(approve.status, 200);

    // 8. alice 现在可以登录，但无管理员权限（403）且看不到 lin 的同步数据
    const aliceLogin = await fetch(`${baseUrl}/v1/auth/login`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: 'alice', password: 'AlicePassword123', deviceId: 'alice-phone', platform: 'android' }),
    }).then((r) => r.json());
    assert.equal(aliceLogin.ok, true);
    assert.equal(aliceLogin.role, 'user');

    const aliceAdminTry = await fetch(`${baseUrl}/v1/admin/users`, {
      headers: { Authorization: `Bearer ${aliceLogin.token}` },
    });
    assert.equal(aliceAdminTry.status, 403);

    const aliceStatus = await fetch(`${baseUrl}/v1/status`, {
      headers: { Authorization: `Bearer ${aliceLogin.token}` },
    }).then((r) => r.json());
    assert.equal(aliceStatus.sync.serverRev, 0);

    // 9. 管理员停用 alice -> alice 现有会话立刻失效
    const disableAlice = await fetch(`${baseUrl}/v1/admin/users/alice/status`, {
      method: 'POST',
      headers: {
        Authorization: `Bearer ${loginWin.token}`,
        'Content-Type': 'application/json',
      },
      body: JSON.stringify({ status: 'disabled' }),
    });
    assert.equal(disableAlice.status, 200);

    const aliceAfterDisable = await fetch(`${baseUrl}/v1/status`, {
      headers: { Authorization: `Bearer ${aliceLogin.token}` },
    });
    assert.equal(aliceAfterDisable.status, 401);
  } finally {
    await instance.close();
  }
});

test('Fresh server with zero static tokens promotes first registered account to active admin', async () => {
  const config = loadConfig({ DB_PATH: ':memory:' });
  const instance = bootstrapServer(config, { skipMigration: true });
  await new Promise((resolve) => instance.server.listen(0, '127.0.0.1', resolve));
  const baseUrl = `http://127.0.0.1:${instance.server.address().port}`;
  try {
    const first = await fetch(`${baseUrl}/v1/auth/register`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: 'owner', password: 'OwnerPassword!123' }),
    });
    assert.equal(first.status, 201);
    const firstJson = await first.json();
    assert.equal(firstJson.role, 'admin');
    assert.equal(firstJson.status, 'active');

    const second = await fetch(`${baseUrl}/v1/auth/register`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: 'friend', password: 'FriendPassword!123' }),
    });
    assert.equal(second.status, 202);
    const secondJson = await second.json();
    assert.equal(secondJson.role, 'user');
    assert.equal(secondJson.status, 'pending');
  } finally {
    await instance.close();
  }
});

test('POST /v1/devices/:id/test-push delivers test notification through pushClient', async () => {
  const { privateKey } = crypto.generateKeyPairSync('rsa', { modulusLength: 2048 });
  const sa = {
    project_id: 'p1',
    key_id: 'k1',
    private_key: privateKey.export({ type: 'pkcs8', format: 'pem' }).toString(),
    sub_account: 's1',
  };
  const config = loadConfig({
    DB_PATH: ':memory:',
    DATA_ENCRYPTION_KEY: crypto.randomBytes(32).toString('base64'),
    HUAWEI_SERVICE_ACCOUNT_JSON: JSON.stringify(sa),
  });
  let sentCount = 0;
  const instance = bootstrapServer(config, {
    skipMigration: true,
    pushClient: {
      sendNewHomework: async (_token, items) => {
        sentCount += items.length;
        return { sentIds: items.map((i) => i.id), failedIds: [], error: '', invalidToken: false };
      },
    },
  });
  await new Promise((resolve) => instance.server.listen(0, '127.0.0.1', resolve));
  const baseUrl = `http://127.0.0.1:${instance.server.address().port}`;
  try {
    await fetch(`${baseUrl}/v1/auth/register`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: 'owner', password: 'OwnerPassword!123' }),
    });
    const login = await fetch(`${baseUrl}/v1/auth/login`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: 'owner', password: 'OwnerPassword!123', deviceId: 'web-1', platform: 'web' }),
    }).then((r) => r.json());

    await fetch(`${baseUrl}/v1/devices/hm-dev-1`, {
      method: 'PUT',
      headers: { Authorization: `Bearer ${login.token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({ contractVersion: 2, pushToken: 'tok-123', sessions: {}, term: 202601, universityId: 3214 }),
    });

    const testPush = await fetch(`${baseUrl}/v1/devices/hm-dev-1/test-push`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${login.token}` },
      body: '{}',
    });
    assert.equal(testPush.status, 200);
    assert.equal(sentCount, 1);
  } finally {
    await instance.close();
  }
});

test('Registration auto-detects device, issues token on bootstrap & after approval via one-time ticket, enforces strict device binding, and supports one-time pair codes', async () => {
  let currentNow = 1_800_000_000_000;
  const config = loadConfig({ DB_PATH: ':memory:' });
  const instance = bootstrapServer(config, {
    skipMigration: true,
    now: () => currentNow,
  });
  await new Promise((resolve) => instance.server.listen(0, '127.0.0.1', resolve));
  const baseUrl = `http://127.0.0.1:${instance.server.address().port}`;

  try {
    // 1. 首位管理员注册（不传 deviceId，由服务端自动识别 UA 并直接签发设备 Token）
    const adminRegResp = await fetch(`${baseUrl}/v1/auth/register`, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        'User-Agent': 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/128.0.0.0 Safari/537.36 Edg/128.0.0.0',
      },
      body: JSON.stringify({
        username: 'owner',
        password: 'OwnerPassword!123',
        appVersion: '1.6.4',
      }),
    });
    assert.equal(adminRegResp.status, 201);
    const adminReg = await adminRegResp.json();
    assert.equal(adminReg.status, 'active');
    assert.equal(adminReg.role, 'admin');
    assert.ok(adminReg.token.startsWith('utd_'));
    assert.equal(adminReg.device.deviceIdGenerated, true);
    assert.match(adminReg.device.deviceId, /^win-[0-9a-f]{12}$/);
    assert.equal(adminReg.device.platform, 'windows');
    assert.equal(adminReg.device.osInfo, 'Windows 10/11');
    assert.match(adminReg.device.deviceName, /Edge/);

    // 首位管理员无需二次登录，直接调用 /v1/auth/me 识别当前设备
    const adminMe = await fetch(`${baseUrl}/v1/auth/me`, {
      headers: { Authorization: `Bearer ${adminReg.token}` },
    }).then((r) => r.json());
    assert.equal(adminMe.userId, 'owner');
    assert.equal(adminMe.device.bound, true);
    assert.equal(adminMe.device.deviceId, adminReg.device.deviceId);
    assert.equal(adminMe.device.appVersion, '1.6.4');

    // 2. 普通用户 bob 从 Android 设备注册 -> pending + 签发绑定设备的一次性票据（不发正式 Token）
    const bobRegResp = await fetch(`${baseUrl}/v1/auth/register`, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        'User-Agent': 'Mozilla/5.0 (Linux; Android 14; Xiaomi 14 Build/UKQ1.230804.001) AppleWebKit/537.36 Chrome/126.0.0.0 Mobile Safari/537.36',
      },
      body: JSON.stringify({
        username: 'bob',
        password: 'BobPassword!123',
        note: '实验室同学',
      }),
    });
    assert.equal(bobRegResp.status, 202);
    const bobReg = await bobRegResp.json();
    assert.equal(bobReg.status, 'pending');
    assert.equal(bobReg.token, undefined);
    assert.ok(bobReg.registrationTicket.startsWith('reg_'));
    assert.equal(bobReg.device.platform, 'android');
    assert.equal(bobReg.device.osInfo, 'Android 14');
    assert.match(bobReg.device.deviceName, /Xiaomi 14/);
    assert.match(bobReg.device.deviceId, /^android-[0-9a-f]{12}$/);

    // 注册票据绝不能当作正式 Bearer Token 访问业务接口
    const ticketAsBearer = await fetch(`${baseUrl}/v1/status`, {
      headers: { Authorization: `Bearer ${bobReg.registrationTicket}` },
    });
    assert.equal(ticketAsBearer.status, 401);

    // 管理员列表能看到 bob 的申请来源设备
    const adminList = await fetch(`${baseUrl}/v1/admin/users`, {
      headers: { Authorization: `Bearer ${adminReg.token}` },
    }).then((r) => r.json());
    const bobRow = adminList.users.find((u) => u.userId === 'bob');
    assert.ok(bobRow && bobRow.pendingDevice);
    assert.equal(bobRow.pendingDevice.deviceId, bobReg.device.deviceId);
    assert.equal(bobRow.pendingDevice.platform, 'android');

    // 审批前查询票据返回 202 pending（不发 Token）
    const claimBefore = await fetch(`${baseUrl}/v1/auth/register/claim`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ registrationTicket: bobReg.registrationTicket }),
    });
    assert.equal(claimBefore.status, 202);
    const claimBeforeJson = await claimBefore.json();
    assert.equal(claimBeforeJson.status, 'pending');
    assert.equal(claimBeforeJson.token, undefined);

    // 3. 管理员批准 bob，bob 凭票据自动领取本机专属 Token
    const approveBob = await fetch(`${baseUrl}/v1/admin/users/bob/approve`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${adminReg.token}` },
      body: '{}',
    });
    assert.equal(approveBob.status, 200);

    const claimAfter = await fetch(`${baseUrl}/v1/auth/register/claim`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ registrationTicket: bobReg.registrationTicket }),
    });
    assert.equal(claimAfter.status, 200);
    const bobSession = await claimAfter.json();
    assert.equal(bobSession.status, 'active');
    assert.ok(bobSession.token.startsWith('utd_'));
    assert.equal(bobSession.deviceId, bobReg.device.deviceId);

    // 票据仅可领取一次，重放必须 410
    const claimReplay = await fetch(`${baseUrl}/v1/auth/register/claim`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ registrationTicket: bobReg.registrationTicket }),
    });
    assert.equal(claimReplay.status, 410);

    // 4. 严格设备绑定：携带不匹配的 X-Device-Id 访问 /v1/sync 或 /v1/events 必须被 403 拦截
    const spoofSync = await fetch(`${baseUrl}/v1/sync`, {
      method: 'POST',
      headers: {
        Authorization: `Bearer ${bobSession.token}`,
        'X-Device-Id': 'other-spoofed-device',
        'Content-Type': 'application/json',
      },
      body: JSON.stringify({ protocol: 1, cursorRev: 0, changes: [] }),
    });
    assert.equal(spoofSync.status, 403);
    const spoofSyncJson = await spoofSync.json();
    assert.equal(spoofSyncJson.expectedDeviceId, bobSession.deviceId);

    const spoofSse = await fetch(`${baseUrl}/v1/events`, {
      headers: {
        Authorization: `Bearer ${bobSession.token}`,
        'X-Device-Id': 'other-spoofed-device',
      },
    });
    assert.equal(spoofSse.status, 403);

    // 携带一致的 X-Device-Id（或省略）正常通过
    const okSync = await fetch(`${baseUrl}/v1/sync`, {
      method: 'POST',
      headers: {
        Authorization: `Bearer ${bobSession.token}`,
        'X-Device-Id': bobSession.deviceId,
        'Content-Type': 'application/json',
      },
      body: JSON.stringify({ protocol: 1, cursorRev: 0, changes: [] }),
    });
    assert.equal(okSync.status, 200);

    // 5. 被拒绝的注册申请：票据查询返回 403 rejected
    const charlieReg = await fetch(`${baseUrl}/v1/auth/register`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: 'charlie', password: 'CharliePassword!123' }),
    }).then((r) => r.json());

    const rejCharlie = await fetch(`${baseUrl}/v1/admin/users/charlie/reject`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${adminReg.token}` },
      body: '{}',
    });
    assert.equal(rejCharlie.status, 200);

    const claimRejected = await fetch(`${baseUrl}/v1/auth/register/claim`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ registrationTicket: charlieReg.registrationTicket }),
    });
    assert.equal(claimRejected.status, 403);
    const claimRejectedJson = await claimRejected.json();
    assert.equal(claimRejectedJson.status, 'rejected');

    // 6. 一次性设备配对码：bob 生成配对码给鸿蒙手机兑换独立设备 Token
    const pairResp = await fetch(`${baseUrl}/v1/auth/pair-code`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${bobSession.token}` },
      body: '{}',
    });
    assert.equal(pairResp.status, 201);
    const pairData = await pairResp.json();
    assert.ok(pairData.pairCode.startsWith('utp_'));

    const hmExchange = await fetch(`${baseUrl}/v1/auth/pair-exchange`, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        'User-Agent': 'Mozilla/5.0 (Phone; OpenHarmony 5.0) AppleWebKit/537.36 ArkWeb/4.1.6.1',
      },
      body: JSON.stringify({
        pairCode: pairData.pairCode,
        deviceName: 'Mate 70 Pro',
        appVersion: '1.6.4',
      }),
    });
    assert.equal(hmExchange.status, 200);
    const hmSession = await hmExchange.json();
    assert.ok(hmSession.token.startsWith('utd_'));
    assert.notEqual(hmSession.token, bobSession.token);
    assert.equal(hmSession.platform, 'harmonyos');
    assert.match(hmSession.deviceId, /^harmony-[0-9a-f]{12}$/);

    // 配对码不可重复使用
    const pairReplay = await fetch(`${baseUrl}/v1/auth/pair-exchange`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ pairCode: pairData.pairCode }),
    });
    assert.equal(pairReplay.status, 410);

    // 过期配对码不可使用
    const pair2 = await fetch(`${baseUrl}/v1/auth/pair-code`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${hmSession.token}` },
      body: '{}',
    }).then((r) => r.json());
    currentNow += 6 * 60 * 1000;
    const pairExpired = await fetch(`${baseUrl}/v1/auth/pair-exchange`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ pairCode: pair2.pairCode }),
    });
    assert.equal(pairExpired.status, 410);

    // 注销 Android 设备不会影响通过配对码获得的鸿蒙设备
    await fetch(`${baseUrl}/v1/auth/logout`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${bobSession.token}` },
      body: '{}',
    });
    const androidAfterLogout = await fetch(`${baseUrl}/v1/auth/me`, {
      headers: { Authorization: `Bearer ${bobSession.token}` },
    });
    assert.equal(androidAfterLogout.status, 401);

    // 7. PATCH /v1/auth/devices/current 更新当前设备信息
    const patchRes = await fetch(`${baseUrl}/v1/auth/devices/current`, {
      method: 'PATCH',
      headers: {
        Authorization: `Bearer ${hmSession.token}`,
        'Content-Type': 'application/json',
      },
      body: JSON.stringify({ deviceName: '主力鸿蒙手机', appVersion: '1.7.0' }),
    });
    assert.equal(patchRes.status, 200);

    const hmMe = await fetch(`${baseUrl}/v1/auth/me`, {
      headers: { Authorization: `Bearer ${hmSession.token}` },
    }).then((r) => r.json());
    assert.equal(hmMe.device.deviceName, '主力鸿蒙手机');
    assert.equal(hmMe.device.appVersion, '1.7.0');

    // 8. 修改密码并勾选 revokeOtherSessions -> 保留当前设备，下线其他设备
    const winLogin = await fetch(`${baseUrl}/v1/auth/login`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        username: 'bob',
        password: 'BobPassword!123',
        platform: 'windows',
        deviceName: 'Bob PC',
      }),
    }).then((r) => r.json());
    assert.ok(winLogin.token.startsWith('utd_'));

    const pwdRes = await fetch(`${baseUrl}/v1/auth/password`, {
      method: 'POST',
      headers: {
        Authorization: `Bearer ${hmSession.token}`,
        'Content-Type': 'application/json',
      },
      body: JSON.stringify({
        currentPassword: 'BobPassword!123',
        newPassword: 'BobNewStrongPassword!456',
        revokeOtherSessions: true,
      }),
    });
    assert.equal(pwdRes.status, 200);
    const pwdJson = await pwdRes.json();
    assert.equal(pwdJson.revokedCount, 1);

    const winAfterPwd = await fetch(`${baseUrl}/v1/auth/me`, {
      headers: { Authorization: `Bearer ${winLogin.token}` },
    });
    assert.equal(winAfterPwd.status, 401);

    const hmStillValid = await fetch(`${baseUrl}/v1/auth/me`, {
      headers: { Authorization: `Bearer ${hmSession.token}` },
    });
    assert.equal(hmStillValid.status, 200);
  } finally {
    await instance.close();
  }
});

test('openDatabase seamlessly upgrades legacy device_sessions schema without losing existing rows', () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'utodo-cloud-mig-'));
  const dbPath = path.join(dir, 'cloud.db');
  try {
    const legacyDb = new DatabaseSync(dbPath);
    legacyDb.exec(`
      CREATE TABLE device_sessions (
        token_hash TEXT PRIMARY KEY,
        user_id TEXT NOT NULL,
        device_id TEXT NOT NULL,
        device_name TEXT NOT NULL DEFAULT '',
        platform TEXT NOT NULL DEFAULT 'unknown',
        created_at INTEGER NOT NULL,
        last_seen_at INTEGER NOT NULL,
        last_ip TEXT NOT NULL DEFAULT '',
        revoked_at INTEGER NOT NULL DEFAULT 0
      );
      INSERT INTO device_sessions VALUES ('hash1', 'lin', 'win-1', 'MyPC', 'windows', 1000, 1000, '127.0.0.1', 0);
    `);
    legacyDb.close();

    const upgraded = openDatabase(dbPath);
    try {
      const cols = upgraded.prepare('PRAGMA table_info(device_sessions)').all().map((c) => c.name);
      assert.ok(cols.includes('os_info'));
      assert.ok(cols.includes('app_version'));
      assert.ok(cols.includes('user_agent'));
      const row = upgraded.prepare('SELECT device_id, os_info, app_version FROM device_sessions WHERE token_hash = ?').get('hash1');
      assert.equal(row.device_id, 'win-1');
      assert.equal(row.os_info, '');
      assert.equal(row.app_version, '');
    } finally {
      upgraded.close();
    }
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
});

test('Profile & custom avatar APIs validate image magic bytes, support ETag 304, and broadcast SSE profile_update', async () => {
  const config = loadConfig({ DB_PATH: ':memory:' });
  const instance = bootstrapServer(config, { skipMigration: true });
  await new Promise((resolve) => instance.server.listen(0, '127.0.0.1', resolve));
  const baseUrl = `http://127.0.0.1:${instance.server.address().port}`;
  const ac = new AbortController();

  // 最小合法 1x1 PNG
  const tinyPng = Buffer.from(
    'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=',
    'base64'
  );

  try {
    const reg = await fetch(`${baseUrl}/v1/auth/register`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: 'lin', password: 'OwnerPassword!123', deviceId: 'win-1', platform: 'windows' }),
    }).then((r) => r.json());

    const phone = await fetch(`${baseUrl}/v1/auth/login`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: 'lin', password: 'OwnerPassword!123', deviceId: 'android-1', platform: 'android' }),
    }).then((r) => r.json());

    // 手机端建立 SSE 监听
    const sseResp = await fetch(`${baseUrl}/v1/events`, {
      headers: { Authorization: `Bearer ${phone.token}`, Accept: 'text/event-stream' },
      signal: ac.signal,
    });
    assert.equal(sseResp.status, 200);
    const reader = sseResp.body.getReader();
    const decoder = new TextDecoder();
    const first = decoder.decode((await reader.read()).value);
    assert.match(first, /event: connected/);

    // 1. 更新姓名与学校学号 -> SSE 广播 profile_update
    const patchProf = await fetch(`${baseUrl}/v1/auth/profile`, {
      method: 'PATCH',
      headers: { Authorization: `Bearer ${reg.token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({ displayName: '林同学', subtitle: '珠海科技学院 · 03251508' }),
    }).then((r) => r.json());
    assert.equal(patchProf.profile.displayName, '林同学');
    assert.equal(patchProf.profile.subtitle, '珠海科技学院 · 03251508');

    const sseProf = decoder.decode((await reader.read()).value);
    assert.match(sseProf, /event: profile_update/);
    assert.match(sseProf, /林同学/);

    // 2. 拒绝非法格式（如 SVG）与超限体积
    const badSvg = await fetch(`${baseUrl}/v1/auth/profile/avatar`, {
      method: 'PUT',
      headers: { Authorization: `Bearer ${reg.token}`, 'Content-Type': 'image/svg+xml' },
      body: '<svg xmlns="http://www.w3.org/2000/svg"></svg>',
    });
    assert.equal(badSvg.status, 400);

    const tooBig = await fetch(`${baseUrl}/v1/auth/profile/avatar`, {
      method: 'PUT',
      headers: { Authorization: `Bearer ${reg.token}`, 'Content-Type': 'image/png' },
      body: Buffer.concat([tinyPng, Buffer.alloc(260 * 1024)]),
    });
    assert.equal(tooBig.status, 413);

    // 3. 上传合法 PNG 头像
    const up = await fetch(`${baseUrl}/v1/auth/profile/avatar`, {
      method: 'PUT',
      headers: { Authorization: `Bearer ${reg.token}`, 'Content-Type': 'image/png' },
      body: tinyPng,
    });
    assert.equal(up.status, 200);
    const upJson = await up.json();
    assert.equal(upJson.hasAvatar, true);
    assert.equal(upJson.mimeType, 'image/png');
    assert.ok(upJson.etag);

    // 另一端收到头像更新广播
    const sseAvatar = decoder.decode((await reader.read()).value);
    assert.match(sseAvatar, /event: profile_update/);
    assert.match(sseAvatar, /"hasAvatar":true/);

    // 4. 下载头像 + ETag 304 缓存命中 + 未鉴权拒绝
    const unauthAvatar = await fetch(`${baseUrl}/v1/auth/profile/avatar`);
    assert.equal(unauthAvatar.status, 401);

    const getAv = await fetch(`${baseUrl}/v1/auth/profile/avatar`, {
      headers: { Authorization: `Bearer ${phone.token}` },
    });
    assert.equal(getAv.status, 200);
    assert.equal(getAv.headers.get('content-type'), 'image/png');
    const etag = getAv.headers.get('etag');
    const downloaded = Buffer.from(await getAv.arrayBuffer());
    assert.deepEqual(downloaded, tinyPng);

    const notMod = await fetch(`${baseUrl}/v1/auth/profile/avatar`, {
      headers: { Authorization: `Bearer ${phone.token}`, 'If-None-Match': etag },
    });
    assert.equal(notMod.status, 304);

    // 5. 清除头像恢复默认首字
    const delAv = await fetch(`${baseUrl}/v1/auth/profile/avatar`, {
      method: 'DELETE',
      headers: { Authorization: `Bearer ${reg.token}` },
    });
    assert.equal(delAv.status, 200);
    const afterDel = await fetch(`${baseUrl}/v1/auth/profile/avatar`, {
      headers: { Authorization: `Bearer ${phone.token}` },
    });
    assert.equal(afterDel.status, 404);
  } finally {
    ac.abort();
    await instance.close();
  }
});

test('Admin user management APIs: create, view devices, reset password, role toggle, revoke sessions, and delete with purgeData', async () => {
  const config = loadConfig({ DB_PATH: ':memory:' });
  const instance = bootstrapServer(config, { skipMigration: true });
  await new Promise((resolve) => instance.server.listen(0, '127.0.0.1', resolve));
  const baseUrl = `http://127.0.0.1:${instance.server.address().port}`;

  try {
    // 首位管理员
    const owner = await fetch(`${baseUrl}/v1/auth/register`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: 'owner', password: 'OwnerPassword!123', deviceId: 'web-admin', platform: 'web' }),
    }).then((r) => r.json());

    // 1. 管理员直接创建已激活用户 dave（无需审批）
    const createRes = await fetch(`${baseUrl}/v1/admin/users`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${owner.token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: 'dave', password: 'DavePassword!123', role: 'user', note: '实验室成员' }),
    });
    assert.equal(createRes.status, 201);
    const created = await createRes.json();
    assert.equal(created.user.userId, 'dave');
    assert.equal(created.user.status, 'active');

    // dave 直接登录并写入一条同步数据
    const daveLogin = await fetch(`${baseUrl}/v1/auth/login`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: 'dave', password: 'DavePassword!123', deviceId: 'dave-win-1', platform: 'windows' }),
    }).then((r) => r.json());
    assert.ok(daveLogin.token.startsWith('utd_'));

    await fetch(`${baseUrl}/v1/sync`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${daveLogin.token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({
        protocol: 1,
        cursorRev: 0,
        changes: [
          {
            kind: 'manual_todo',
            id: 'dave-todo-1',
            baseRev: 0,
            updatedAtMs: Date.now(),
            deleted: false,
            payload: { title: '测试待办', dueAtMs: null, remindAtMs: null, priority: 'normal', tags: [], note: '' },
          },
        ],
      }),
    });

    // 2. 管理员查看 dave 的活跃设备
    const daveDevs = await fetch(`${baseUrl}/v1/admin/users/dave/devices`, {
      headers: { Authorization: `Bearer ${owner.token}` },
    }).then((r) => r.json());
    assert.equal(daveDevs.devices.length, 1);
    assert.equal(daveDevs.devices[0].deviceId, 'dave-win-1');

    // 3. 管理员修改 dave 角色为 admin，但禁止降级自身
    const promote = await fetch(`${baseUrl}/v1/admin/users/dave/role`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${owner.token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({ role: 'admin' }),
    });
    assert.equal(promote.status, 200);

    const selfDemote = await fetch(`${baseUrl}/v1/admin/users/owner/role`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${owner.token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({ role: 'user' }),
    });
    assert.equal(selfDemote.status, 400);

    // 4. 管理员重置 dave 密码（默认强制下线旧设备）
    const resetRes = await fetch(`${baseUrl}/v1/admin/users/dave/reset-password`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${owner.token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({ newPassword: 'DaveResetPass!999', revokeSessions: true }),
    }).then((r) => r.json());
    assert.equal(resetRes.revokedCount, 1);

    const oldTokenCheck = await fetch(`${baseUrl}/v1/auth/me`, {
      headers: { Authorization: `Bearer ${daveLogin.token}` },
    });
    assert.equal(oldTokenCheck.status, 401);

    // 用新密码可以重新登录，然后管理员一键强制下线全部会话
    const daveLogin2 = await fetch(`${baseUrl}/v1/auth/login`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: 'dave', password: 'DaveResetPass!999', deviceId: 'dave-win-2', platform: 'windows' }),
    }).then((r) => r.json());
    assert.ok(daveLogin2.token.startsWith('utd_'));

    const revokeAll = await fetch(`${baseUrl}/v1/admin/users/dave/revoke-sessions`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${owner.token}` },
      body: '{}',
    }).then((r) => r.json());
    assert.equal(revokeAll.revokedCount, 1);

    const afterRevoke = await fetch(`${baseUrl}/v1/auth/me`, {
      headers: { Authorization: `Bearer ${daveLogin2.token}` },
    });
    assert.equal(afterRevoke.status, 401);

    // 5. 禁止删除当前管理员自身；允许删除 dave 并清空数据
    const selfDel = await fetch(`${baseUrl}/v1/admin/users/owner`, {
      method: 'DELETE',
      headers: { Authorization: `Bearer ${owner.token}` },
    });
    assert.equal(selfDel.status, 400);

    const delDave = await fetch(`${baseUrl}/v1/admin/users/dave?purgeData=1`, {
      method: 'DELETE',
      headers: { Authorization: `Bearer ${owner.token}` },
    });
    assert.equal(delDave.status, 200);
    const delJson = await delDave.json();
    assert.equal(delJson.deleted, true);
    assert.equal(delJson.purgedData, true);
    assert.equal(instance.syncStore.getServerRev('dave'), 0);
  } finally {
    await instance.close();
  }
});

test('Web console logins are recorded only in webLoginRecords and excluded from client device management & SSE counts', async () => {
  const config = loadConfig({ DB_PATH: ':memory:' });
  const instance = bootstrapServer(config, { skipMigration: true });
  await new Promise((resolve) => instance.server.listen(0, '127.0.0.1', resolve));
  const baseUrl = `http://127.0.0.1:${instance.server.address().port}`;
  const ac = new AbortController();

  try {
    // 1. 首位注册管理员（浏览器端）
    const reg = await fetch(`${baseUrl}/v1/auth/register`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        username: 'lin',
        password: 'LinPassword!1234',
        deviceId: 'web-browser-01',
        deviceName: 'Edge · Windows',
        platform: 'web',
      }),
    }).then((r) => r.json());
    assert.equal(reg.status, 'active');

    // 2. 再用一台真实 Windows 客户端登录
    const winLogin = await fetch(`${baseUrl}/v1/auth/login`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        username: 'lin',
        password: 'LinPassword!1234',
        deviceId: 'win-desktop-01',
        deviceName: '台式机',
        platform: 'windows',
      }),
    }).then((r) => r.json());
    assert.equal(winLogin.ok, true);

    // 3. 浏览器以观察者模式订阅 SSE，不应计入 onlineSseDevices
    const sseResp = await fetch(`${baseUrl}/v1/events?observer=1&deviceId=web-browser-01`, {
      headers: {
        Authorization: `Bearer ${reg.token}`,
        Accept: 'text/event-stream',
      },
      signal: ac.signal,
    });
    assert.equal(sseResp.status, 200);
    const reader = sseResp.body.getReader();
    await reader.read(); // connected

    // 4. 校验 /v1/status、/v1/auth/devices、/v1/admin/users 的统计和列表
    const status = await fetch(`${baseUrl}/v1/status`, {
      headers: { Authorization: `Bearer ${reg.token}` },
    }).then((r) => r.json());
    assert.equal(status.sessions.length, 1);
    assert.equal(status.sessions[0].deviceId, 'win-desktop-01');
    assert.equal(status.sync.onlineSseDevices.length, 0);
    assert.equal(status.webLoginRecords.length, 1);
    assert.equal(status.webLoginRecords[0].deviceId, 'web-browser-01');
    assert.equal(status.webLoginRecords[0].active, true);
    assert.equal(status.webLoginRecords[0].isCurrent, true);

    const devResp = await fetch(`${baseUrl}/v1/auth/devices`, {
      headers: { Authorization: `Bearer ${reg.token}` },
    }).then((r) => r.json());
    assert.equal(devResp.devices.length, 1);
    assert.equal(devResp.webLoginRecords.length, 1);

    const usersResp = await fetch(`${baseUrl}/v1/admin/users`, {
      headers: { Authorization: `Bearer ${reg.token}` },
    }).then((r) => r.json());
    assert.equal(usersResp.users[0].activeSessionCount, 1);
  } finally {
    ac.abort();
    await instance.close();
  }
});

test('Self-service account deletion blocks sole admin, rejects wrong password, and purges user data', async () => {
  const config = loadConfig({ DB_PATH: ':memory:' });
  const instance = bootstrapServer(config, { skipMigration: true });
  await new Promise((resolve) => instance.server.listen(0, '127.0.0.1', resolve));
  const baseUrl = `http://127.0.0.1:${instance.server.address().port}`;

  try {
    // 1. 首个注册用户成为唯一活跃管理员
    const adminReg = await fetch(`${baseUrl}/v1/auth/register`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        username: 'admin1',
        password: 'AdminPassword!123',
        deviceId: 'admin-dev-1',
        platform: 'harmonyos',
      }),
    }).then((r) => r.json());
    assert.equal(adminReg.status, 'active');

    // 2. 普通用户 bob 注册并由管理员批准
    const bobReg = await fetch(`${baseUrl}/v1/auth/register`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        username: 'bob',
        password: 'BobPassword!123',
        deviceId: 'bob-dev-1',
        platform: 'harmonyos',
      }),
    }).then((r) => r.json());
    assert.equal(bobReg.status, 'pending');

    const approveBob = await fetch(`${baseUrl}/v1/admin/users/bob/approve`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${adminReg.token}` },
      body: '{}',
    });
    assert.equal(approveBob.status, 200);

    const bobClaim = await fetch(`${baseUrl}/v1/auth/register/claim`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ registrationTicket: bobReg.registrationTicket }),
    }).then((r) => r.json());
    assert.equal(bobClaim.status, 'active');
    assert.ok(bobClaim.token);

    // 3. 唯一活跃管理员在存在其他用户时不可直接注销 -> 400
    const soleAdminDel = await fetch(`${baseUrl}/v1/auth/delete-account`, {
      method: 'POST',
      headers: {
        Authorization: `Bearer ${adminReg.token}`,
        'Content-Type': 'application/json',
      },
      body: JSON.stringify({ currentPassword: 'AdminPassword!123' }),
    });
    assert.equal(soleAdminDel.status, 400);

    // 4. 普通用户输错密码注销 -> 401
    const wrongPwdDel = await fetch(`${baseUrl}/v1/auth/delete-account`, {
      method: 'POST',
      headers: {
        Authorization: `Bearer ${bobClaim.token}`,
        'Content-Type': 'application/json',
      },
      body: JSON.stringify({ currentPassword: 'WrongPassword!' }),
    });
    assert.equal(wrongPwdDel.status, 401);

    // 5. 普通用户提供正确密码注销 -> 200，且原 token 与原密码登录均失效
    const bobDel = await fetch(`${baseUrl}/v1/auth/delete-account`, {
      method: 'POST',
      headers: {
        Authorization: `Bearer ${bobClaim.token}`,
        'Content-Type': 'application/json',
      },
      body: JSON.stringify({ currentPassword: 'BobPassword!123' }),
    });
    assert.equal(bobDel.status, 200);
    const bobDelJson = await bobDel.json();
    assert.equal(bobDelJson.deleted, true);
    assert.equal(bobDelJson.purgedData, true);

    const meAfterDel = await fetch(`${baseUrl}/v1/auth/me`, {
      headers: { Authorization: `Bearer ${bobClaim.token}` },
    });
    assert.equal(meAfterDel.status, 401);

    const loginAfterDel = await fetch(`${baseUrl}/v1/auth/login`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: 'bob', password: 'BobPassword!123', deviceId: 'bob-dev-1' }),
    });
    assert.equal(loginAfterDel.status, 401);
  } finally {
    await instance.close();
  }
});
