'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const vm = require('node:vm');

const { loadConfig } = require('../src/config.cjs');
const { bootstrapServer } = require('../src/server.cjs');
const { renderAdminHtml } = require('../src/admin-ui.cjs');

function makeTestServiceAccount() {
  const { privateKey } = crypto.generateKeyPairSync('rsa', { modulusLength: 2048 });
  return {
    project_id: 'test-proj',
    key_id: 'test-kid',
    private_key: privateKey.export({ type: 'pkcs8', format: 'pem' }).toString(),
    sub_account: 'test-sub',
  };
}

test('Unified server runs sync-only cleanly without push secrets and returns 503 on push endpoints', async () => {
  const token = 't'.repeat(40);
  const config = loadConfig({
    DB_PATH: ':memory:',
    SYNC_TOKEN: token,
    SYNC_DEFAULT_USER: 'lin',
  });
  assert.equal(config.enableSync, true);
  assert.equal(config.enablePush, false);

  const instance = bootstrapServer(config, { skipMigration: true });
  await new Promise((resolve) => instance.server.listen(0, '127.0.0.1', resolve));
  const baseUrl = `http://127.0.0.1:${instance.server.address().port}`;
  try {
    const pushResp = await fetch(`${baseUrl}/v1/devices/dev-1`, {
      headers: { Authorization: `Bearer ${token}` },
    });
    assert.equal(pushResp.status, 503);

    const status = await fetch(`${baseUrl}/v1/status`, {
      headers: { Authorization: `Bearer ${token}` },
    }).then((r) => r.json());
    assert.equal(status.ok, true);
    assert.equal(status.userId, 'lin');
    assert.equal(status.sync.enabled, true);
    assert.equal(status.push.enabled, false);

    // Web 管理页可访问且带严格安全头
    const adminResp = await fetch(`${baseUrl}/admin`);
    assert.equal(adminResp.status, 200);
    assert.match(adminResp.headers.get('content-security-policy') || '', /default-src 'self'/);
    assert.equal(adminResp.headers.get('x-frame-options'), 'DENY');
    const html = await adminResp.text();
    assert.match(html, /UniversityTodos 统一云服务控制台/);
    assert.equal(html.includes(token), false);
  } finally {
    await instance.close();
  }
});

test('Unified full mode enforces multi-user isolation across sync & push, exposes sanitized /v1/status, and shares SSE+Push cleanly', async () => {
  const tokenAlice = 'a'.repeat(40);
  const tokenBob = 'b'.repeat(40);
  const encKeyBase64 = crypto.randomBytes(32).toString('base64');
  const sa = makeTestServiceAccount();

  const config = loadConfig({
    DB_PATH: ':memory:',
    CLOUD_TOKENS: `alice:${tokenAlice},bob:${tokenBob}`,
    DATA_ENCRYPTION_KEY: encKeyBase64,
    HUAWEI_SERVICE_ACCOUNT_JSON: JSON.stringify(sa),
    POLL_INTERVAL_MINUTES: '5',
  });
  assert.equal(config.enableSync, true);
  assert.equal(config.enablePush, true);

  const instance = bootstrapServer(config, {
    skipMigration: true,
    platforms: {
      fetch: async () => [],
      fetchElectricity: async () => [],
      fetchWaterBills: async () => [],
    },
    pushClient: {
      sendNewHomework: async () => ({ sentIds: [], failedIds: [], error: '', invalidToken: false }),
    },
  });
  await new Promise((resolve) => instance.server.listen(0, '127.0.0.1', resolve));
  const baseUrl = `http://127.0.0.1:${instance.server.address().port}`;
  try {
    // 确认未设会截断 SSE 的全局 requestTimeout
    assert.equal(instance.server.requestTimeout, 0);

    // Alice 注册推送设备 phone-1
    const putAlice = await fetch(`${baseUrl}/v1/devices/phone-1`, {
      method: 'PUT',
      headers: {
        Authorization: `Bearer ${tokenAlice}`,
        'Content-Type': 'application/json',
      },
      body: JSON.stringify({
        contractVersion: 2,
        pushToken: 'alice-secret-huawei-token',
        sessions: { ykt: 'sessionid=alice-top-secret' },
        term: 202601,
        universityId: 3214,
      }),
    });
    assert.equal(putAlice.status, 200);

    // Bob 不能读取或轮询 Alice 的 phone-1
    const bobGet = await fetch(`${baseUrl}/v1/devices/phone-1`, {
      headers: { Authorization: `Bearer ${tokenBob}` },
    });
    assert.equal(bobGet.status, 404);

    const bobPoll = await fetch(`${baseUrl}/v1/devices/phone-1/poll`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${tokenBob}` },
      body: '{}',
    });
    assert.equal(bobPoll.status, 404);

    // Alice 立即轮询 phone-1 成功
    const alicePoll = await fetch(`${baseUrl}/v1/devices/phone-1/poll`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${tokenAlice}` },
      body: '{}',
    });
    assert.equal(alicePoll.status, 200);
    const pollJson = await alicePoll.json();
    assert.equal(pollJson.id, 'phone-1');
    assert.ok(pollJson.lastPollAt > 0);

    // Alice 的 /v1/status 包含同步与推送摘要，且绝不泄露 Cookie/PushToken
    const statusText = await fetch(`${baseUrl}/v1/status`, {
      headers: { Authorization: `Bearer ${tokenAlice}` },
    }).then((r) => r.text());
    assert.equal(statusText.includes('alice-secret-huawei-token'), false);
    assert.equal(statusText.includes('alice-top-secret'), false);
    const status = JSON.parse(statusText);
    assert.equal(status.userId, 'alice');
    assert.equal(status.push.enabled, true);
    assert.equal(status.push.deviceCount, 1);
    assert.equal(status.push.devices[0].deviceId, 'phone-1');
    assert.deepEqual(status.push.devices[0].configuredSessions, ['ykt']);

    // Bob 删除 phone-1 不会影响 Alice 的设备
    await fetch(`${baseUrl}/v1/devices/phone-1`, {
      method: 'DELETE',
      headers: { Authorization: `Bearer ${tokenBob}` },
    });
    const aliceStillExists = await fetch(`${baseUrl}/v1/devices/phone-1`, {
      headers: { Authorization: `Bearer ${tokenAlice}` },
    });
    assert.equal(aliceStillExists.status, 200);
  } finally {
    await instance.close();
  }
});

test('Admin UI inline script executes cleanly in browser-like sandbox without runtime errors', () => {
  const html = renderAdminHtml();
  const match = html.match(/<script>([\s\S]*?)<\/script>/);
  assert.ok(match, 'admin HTML must include inline script');

  const elements = new Map();
  const makeNode = (id = '') => ({
    id,
    value: '',
    textContent: '',
    className: '',
    checked: false,
    disabled: false,
    firstChild: null,
    classList: { toggle() {}, add() {}, remove() {} },
    setAttribute() {},
    appendChild() {},
    removeChild() {},
    addEventListener() {},
  });

  const store = new Map();
  const storage = {
    getItem: (k) => (store.has(k) ? store.get(k) : null),
    setItem: (k, v) => store.set(k, String(v)),
    removeItem: (k) => store.delete(k),
  };

  const sandbox = {
    navigator: {
      userAgent: 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/159.0.0.0 Safari/537.36 Edg/159.0.0.0',
      clipboard: { writeText: async () => {} },
    },
    localStorage: storage,
    sessionStorage: { getItem: () => null, setItem() {}, removeItem() {} },
    crypto: { getRandomValues: (arr) => crypto.randomFillSync(arr) },
    document: {
      getElementById: (id) => {
        if (!elements.has(id)) elements.set(id, makeNode(id));
        return elements.get(id);
      },
      querySelectorAll: () => [],
      createElement: () => makeNode(),
      createTextNode: (t) => ({ textContent: String(t) }),
    },
    window: { location: { origin: 'https://sync.pigeon-lin.top' }, prompt: () => null },
    fetch: async () => ({ ok: true, status: 200, json: async () => ({}), text: async () => '{}' }),
    setInterval: () => 1,
    clearInterval: () => {},
  };

  vm.runInNewContext(match[1], sandbox);
  assert.equal(elements.get('loginDeviceName').value, 'Edge · Windows');
  assert.equal(elements.get('regDeviceName').value, 'Edge · Windows');
  assert.match(elements.get('browserDeviceIdLabel').textContent, /^web-[0-9a-f]{12}$/);
});
