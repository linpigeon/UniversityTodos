'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const crypto = require('node:crypto');

const { loadConfig } = require('../src/config.cjs');
const { bootstrapServer } = require('../src/server.cjs');

function makeServiceAccount(projectId) {
  const { privateKey } = crypto.generateKeyPairSync('rsa', { modulusLength: 2048 });
  return {
    project_id: projectId,
    key_id: `kid-${projectId}`,
    private_key: privateKey.export({ type: 'pkcs8', format: 'pem' }).toString(),
    sub_account: `sub-${projectId}`,
  };
}

test('Multi-profile Huawei Push Kit routes debug/release profiles, attaches extraData, and broadcasts SSE push_token_invalid on 80300007', async () => {
  const saRelease = makeServiceAccount('proj-release');
  const saDebug = makeServiceAccount('proj-debug');
  const encKey = crypto.randomBytes(32).toString('base64');

  const huaweiRequests = [];
  let forceInvalidToken = false;
  const fakeFetch = async (url, init) => {
    huaweiRequests.push({ url, headers: init.headers, body: JSON.parse(init.body) });
    if (forceInvalidToken) {
      return new Response(JSON.stringify({ code: '80300007', msg: 'invalid token' }), { status: 200 });
    }
    return new Response(JSON.stringify({ code: '80000000', msg: 'Success' }), { status: 200 });
  };

  const config = loadConfig({
    DB_PATH: ':memory:',
    DATA_ENCRYPTION_KEY: encKey,
    HUAWEI_SERVICE_ACCOUNT_JSON: JSON.stringify(saRelease),
    HUAWEI_PUSH_PROFILES_JSON: JSON.stringify({
      debug: { ...saDebug, testMessage: true, category: 'IM' },
    }),
  });

  const instance = bootstrapServer(config, {
    skipMigration: true,
    fetch: fakeFetch,
    platforms: {
      fetch: async () => [],
      fetchElectricity: async () => [],
      fetchWaterBills: async () => [],
    },
  });
  await new Promise((resolve) => instance.server.listen(0, '127.0.0.1', resolve));
  const baseUrl = `http://127.0.0.1:${instance.server.address().port}`;
  const ac = new AbortController();

  try {
    const reg = await fetch(`${baseUrl}/v1/auth/register`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: 'lin', password: 'OwnerPassword!123', deviceId: 'hm-dbg', platform: 'harmonyos' }),
    }).then((r) => r.json());

    // 连接 SSE 监听 push_token_invalid
    const sseResp = await fetch(`${baseUrl}/v1/events`, {
      headers: { Authorization: `Bearer ${reg.token}`, Accept: 'text/event-stream' },
      signal: ac.signal,
    });
    const reader = sseResp.body.getReader();
    const decoder = new TextDecoder();
    assert.match(decoder.decode((await reader.read()).value), /event: connected/);

    // 注册使用 debug profile 的鸿蒙测试设备
    const putRes = await fetch(`${baseUrl}/v1/devices/hm-dbg`, {
      method: 'PUT',
      headers: { Authorization: `Bearer ${reg.token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({
        contractVersion: 3,
        pushToken: 'tok-debug-1',
        pushProfile: 'debug',
        sessions: {},
        term: 202601,
        universityId: 3214,
      }),
    });
    assert.equal(putRes.status, 200);

    // 触发测试推送 -> 路由到 proj-debug，带 testMessage=true、category=IM 和 clickAction.data
    const testPush = await fetch(`${baseUrl}/v1/devices/hm-dbg/test-push`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${reg.token}` },
      body: '{}',
    });
    assert.equal(testPush.status, 200);
    assert.equal(huaweiRequests.length, 1);
    assert.match(huaweiRequests[0].url, /\/v3\/proj-debug\/messages:send$/);
    assert.equal(huaweiRequests[0].body.pushOptions.testMessage, true);
    assert.equal(huaweiRequests[0].body.payload.notification.category, 'IM');
    assert.ok(huaweiRequests[0].body.payload.notification.clickAction.data.itemId);

    // 首次测试推送同时通过 SSE 广播 notification
    assert.match(decoder.decode((await reader.read()).value), /event: notification/);

    // 模拟 80300007 Token 失效 -> 服务端立即经由 SSE 广播 push_token_invalid
    forceInvalidToken = true;
    const failedPush = await fetch(`${baseUrl}/v1/devices/hm-dbg/test-push`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${reg.token}` },
      body: '{}',
    });
    assert.equal(failedPush.status, 502);

    const sseText = decoder.decode((await reader.read()).value);
    assert.match(sseText, /event: push_token_invalid/);
    assert.match(sseText, /"deviceId":"hm-dbg"/);
  } finally {
    ac.abort();
    await instance.close();
  }
});

test('Self-hosted cloud-server without Huawei keys relays sanitized notifications through central Push Relay server', async () => {
  const relayToken = 'R'.repeat(40);
  const saMain = makeServiceAccount('proj-central');
  const huaweiSent = [];

  // 1. 启动持有华为私钥的中心主站（开启 ENABLE_PUSH_RELAY=true）
  const mainConfig = loadConfig({
    DB_PATH: ':memory:',
    DATA_ENCRYPTION_KEY: crypto.randomBytes(32).toString('base64'),
    HUAWEI_SERVICE_ACCOUNT_JSON: JSON.stringify(saMain),
    ENABLE_PUSH_RELAY: 'true',
    PUSH_RELAY_TOKENS: relayToken,
  });
  const mainSrv = bootstrapServer(mainConfig, {
    skipMigration: true,
    fetch: async (url, init) => {
      huaweiSent.push({ url, body: JSON.parse(init.body) });
      return new Response(JSON.stringify({ code: '80000000', msg: 'Success' }), { status: 200 });
    },
    platforms: { fetch: async () => [], fetchElectricity: async () => [], fetchWaterBills: async () => [] },
  });
  await new Promise((resolve) => mainSrv.server.listen(0, '127.0.0.1', resolve));
  const mainUrl = `http://127.0.0.1:${mainSrv.server.address().port}`;

  // 2. 启动第三方自建站（无任何华为私钥，只配 PUSH_RELAY_URL + PUSH_RELAY_TOKEN）
  let pollCount = 0;
  const selfConfig = loadConfig({
    DB_PATH: ':memory:',
    DATA_ENCRYPTION_KEY: crypto.randomBytes(32).toString('base64'),
    PUSH_RELAY_URL: `${mainUrl}/v1/push/relay`,
    PUSH_RELAY_TOKEN: relayToken,
  });
  assert.equal(selfConfig.enablePush, true);
  assert.equal(selfConfig.push.serviceAccount, null);

  const selfSrv = bootstrapServer(selfConfig, {
    skipMigration: true,
    platforms: {
      fetch: async (source) => {
        if (source !== 'ykt') return [];
        pollCount += 1;
        return pollCount === 1
          ? [{ id: 'ykt:1', subject: '高数', title: '旧作业' }]
          : [
              { id: 'ykt:1', subject: '高数', title: '旧作业' },
              { id: 'ykt:2', subject: '线代', title: '新矩阵作业' },
            ];
      },
      fetchElectricity: async () => [],
      fetchWaterBills: async () => [],
    },
  });
  await new Promise((resolve) => selfSrv.server.listen(0, '127.0.0.1', resolve));
  const selfUrl = `http://127.0.0.1:${selfSrv.server.address().port}`;

  try {
    // 非法中继令牌必须被主站 401 拒绝
    const badRelay = await fetch(`${mainUrl}/v1/push/relay`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${'X'.repeat(40)}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({ pushToken: 't', title: 'hi', body: 'msg' }),
    });
    assert.equal(badRelay.status, 401);

    // 用户在自建站注册并上报设备（含私密雨课堂 Cookie）
    const reg = await fetch(`${selfUrl}/v1/auth/register`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: 'selfhoster', password: 'StrongPassword!123', deviceId: 'hm-self-1', platform: 'harmonyos' }),
    }).then((r) => r.json());

    await fetch(`${selfUrl}/v1/devices/hm-self-1`, {
      method: 'PUT',
      headers: { Authorization: `Bearer ${reg.token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({
        contractVersion: 3,
        pushToken: 'self-user-huawei-token',
        sessions: { ykt: 'sessionid=PRIVATE_SELF_COOKIE_NEVER_LEAK' },
        term: 202601,
        universityId: 3214,
      }),
    });

    // 首次轮询建立基线，第二次轮询发现新作业并经由中继发往华为 Push Kit
    await fetch(`${selfUrl}/v1/devices/hm-self-1/poll`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${reg.token}` },
      body: '{}',
    });
    await fetch(`${selfUrl}/v1/devices/hm-self-1/poll`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${reg.token}` },
      body: '{}',
    });

    assert.equal(huaweiSent.length, 1);
    assert.match(huaweiSent[0].url, /\/v3\/proj-central\/messages:send$/);
    assert.equal(huaweiSent[0].body.target.token[0], 'self-user-huawei-token');
    assert.match(huaweiSent[0].body.payload.notification.body, /新矩阵作业/);
    assert.equal(JSON.stringify(huaweiSent[0]).includes('PRIVATE_SELF_COOKIE_NEVER_LEAK'), false);
  } finally {
    await selfSrv.close();
    await mainSrv.close();
  }
});

test('Zero-Huawei-key mode enforces webhook SSRF guard, encrypts channel secrets, and delivers via Bark/ntfy + SSE', async () => {
  const deliveredHooks = [];
  const config = loadConfig({
    DB_PATH: ':memory:',
    ENABLE_PUSH: 'true',
    DATA_ENCRYPTION_KEY: crypto.randomBytes(32).toString('base64'),
  });
  assert.equal(config.enablePush, true);

  const instance = bootstrapServer(config, {
    skipMigration: true,
    fetch: async (url, init) => {
      deliveredHooks.push({ url, headers: init.headers, body: JSON.parse(init.body) });
      return new Response('ok', { status: 200 });
    },
    platforms: { fetch: async () => [], fetchElectricity: async () => [], fetchWaterBills: async () => [] },
  });
  await new Promise((resolve) => instance.server.listen(0, '127.0.0.1', resolve));
  const baseUrl = `http://127.0.0.1:${instance.server.address().port}`;
  const ac = new AbortController();

  try {
    const reg = await fetch(`${baseUrl}/v1/auth/register`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: 'bob', password: 'BobPassword!123', deviceId: 'android-1', platform: 'android' }),
    }).then((r) => r.json());

    // 1. SSRF 防护：拦截内网 IP 与非 https 地址
    const ssrfResp = await fetch(`${baseUrl}/v1/devices/android-1`, {
      method: 'PUT',
      headers: { Authorization: `Bearer ${reg.token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({
        contractVersion: 3,
        pushToken: '',
        channels: [{ type: 'webhook', url: 'https://192.168.3.47/secret' }],
        sessions: {},
        term: 202601,
        universityId: 3214,
      }),
    });
    assert.equal(ssrfResp.status, 400);

    // 2. 无需 pushToken，注册 Bark + ntfy 通道并连接 SSE
    const sseResp = await fetch(`${baseUrl}/v1/events`, {
      headers: { Authorization: `Bearer ${reg.token}`, Accept: 'text/event-stream' },
      signal: ac.signal,
    });
    const reader = sseResp.body.getReader();
    const decoder = new TextDecoder();
    assert.match(decoder.decode((await reader.read()).value), /event: connected/);

    const okPut = await fetch(`${baseUrl}/v1/devices/android-1`, {
      method: 'PUT',
      headers: { Authorization: `Bearer ${reg.token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({
        contractVersion: 3,
        pushToken: '',
        channels: [
          { type: 'bark', name: '我的 iPhone', url: 'https://api.day.app/push', token: 'SUPER_SECRET_BARK_KEY' },
          { type: 'ntfy', name: '桌面订阅', url: 'https://ntfy.sh/my-secret-topic', token: 'NTFY_SECRET_TOKEN' },
        ],
        sessions: {},
        term: 202601,
        universityId: 3214,
      }),
    });
    assert.equal(okPut.status, 200);

    // /v1/status 脱敏不泄露任何 channel token 或私密路径
    const statusText = await fetch(`${baseUrl}/v1/status`, {
      headers: { Authorization: `Bearer ${reg.token}` },
    }).then((r) => r.text());
    assert.equal(statusText.includes('SUPER_SECRET_BARK_KEY'), false);
    assert.equal(statusText.includes('NTFY_SECRET_TOKEN'), false);
    assert.equal(statusText.includes('my-secret-topic'), false);
    const statusJson = JSON.parse(statusText);
    assert.equal(statusJson.push.devices[0].channels.length, 2);
    assert.equal(statusJson.push.devices[0].channels[0].host, 'api.day.app');

    // 发送测试通知 -> 同时投递 Bark、ntfy 并通过 SSE 广播 notification
    const testPush = await fetch(`${baseUrl}/v1/devices/android-1/test-push`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${reg.token}` },
      body: '{}',
    });
    assert.equal(testPush.status, 200);
    assert.equal(deliveredHooks.length, 2);
    assert.equal(deliveredHooks[0].body.device_key, 'SUPER_SECRET_BARK_KEY');
    assert.equal(deliveredHooks[1].url, 'https://ntfy.sh/');
    assert.equal(deliveredHooks[1].body.topic, 'my-secret-topic');

    const sseNotify = decoder.decode((await reader.read()).value);
    assert.match(sseNotify, /event: notification/);
    assert.match(sseNotify, /控制台测试通知/);
  } finally {
    ac.abort();
    await instance.close();
  }
});

test('Per-device pushEnabled switch and pushCategory strictly allocate services, skip disabled polls, and preserve allocation across client snapshots', async () => {
  const saMain = makeServiceAccount('proj-alloc');
  const huaweiHits = [];
  const webhookHits = [];
  let platformFetches = 0;
  let currentNow = Date.UTC(2026, 11, 17, 10, 0, 0);

  const config = loadConfig({
    DB_PATH: ':memory:',
    DATA_ENCRYPTION_KEY: crypto.randomBytes(32).toString('base64'),
    HUAWEI_SERVICE_ACCOUNT_JSON: JSON.stringify(saMain),
  });

  const instance = bootstrapServer(config, {
    skipMigration: true,
    now: () => currentNow,
    fetch: async (url, init) => {
      if (String(url).includes('push-api.cloud.huawei.com')) {
        huaweiHits.push({ url, body: JSON.parse(init.body) });
        return new Response(JSON.stringify({ code: '80000000', msg: 'Success' }), { status: 200 });
      }
      webhookHits.push({ url, body: JSON.parse(init.body) });
      return new Response('ok', { status: 200 });
    },
    platforms: {
      fetch: async () => {
        platformFetches += 1;
        return [];
      },
      fetchElectricity: async () => [],
      fetchWaterBills: async () => [],
    },
  });
  await new Promise((resolve) => instance.server.listen(0, '127.0.0.1', resolve));
  const baseUrl = `http://127.0.0.1:${instance.server.address().port}`;
  const ac = new AbortController();

  try {
    const reg = await fetch(`${baseUrl}/v1/auth/register`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: 'allocuser', password: 'AllocPassword!123', deviceId: 'dev-alloc-1', platform: 'harmonyos' }),
    }).then((r) => r.json());

    // 连接 SSE 用于验证 sse_only 分配
    const sseResp = await fetch(`${baseUrl}/v1/events`, {
      headers: { Authorization: `Bearer ${reg.token}`, Accept: 'text/event-stream' },
      signal: ac.signal,
    });
    const reader = sseResp.body.getReader();
    const decoder = new TextDecoder();
    assert.match(decoder.decode((await reader.read()).value), /event: connected/);

    // 1. 注册同时具备华为 Token 与 Webhook 的设备（默认 pushEnabled=true, pushCategory='auto'）
    const put1 = await fetch(`${baseUrl}/v1/devices/dev-alloc-1`, {
      method: 'PUT',
      headers: { Authorization: `Bearer ${reg.token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({
        contractVersion: 3,
        pushToken: 'huawei-tok-1',
        channels: [{ type: 'webhook', name: '备用 Hook', url: 'https://hooks.example.com/notify' }],
        sessions: { ykt: 'sessionid=KEEP_ME_SAFE' },
        term: 202601,
        universityId: 3214,
      }),
    }).then((r) => r.json());
    assert.equal(put1.ok, true);
    assert.equal(put1.pushEnabled, true);
    assert.equal(put1.pushCategory, 'auto');
    assert.equal(put1.allocatedService, 'huawei_direct');

    const snapshotAt1 = currentNow;
    currentNow += 60_000;

    // 2. 指定服务类别为 webhook -> 仅走 Webhook，绝不触发华为直连，且保留 sessions 与 snapshotUpdatedAt
    const patchWebhook = await fetch(`${baseUrl}/v1/devices/dev-alloc-1`, {
      method: 'PATCH',
      headers: { Authorization: `Bearer ${reg.token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({ pushCategory: 'webhook' }),
    }).then((r) => r.json());
    assert.equal(patchWebhook.ok, true);
    assert.equal(patchWebhook.device.allocatedService, 'webhook');
    assert.equal(patchWebhook.device.snapshotUpdatedAt, snapshotAt1);
    assert.deepEqual(patchWebhook.device.configuredSessions, ['ykt']);

    const testWh = await fetch(`${baseUrl}/v1/devices/dev-alloc-1/test-push`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${reg.token}` },
      body: '{}',
    }).then((r) => r.json());
    assert.equal(testWh.ok, true);
    assert.equal(testWh.allocatedService, 'webhook');
    assert.equal(huaweiHits.length, 0);
    assert.equal(webhookHits.length, 1);
    // 消费 SSE 镜像事件
    assert.match(decoder.decode((await reader.read()).value), /event: notification/);

    // 3. 指定服务类别为 sse_only -> 既不走华为也不走 Webhook，仅走 SSE
    await fetch(`${baseUrl}/v1/devices/dev-alloc-1`, {
      method: 'PATCH',
      headers: { Authorization: `Bearer ${reg.token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({ pushCategory: 'sse_only' }),
    });
    const testSse = await fetch(`${baseUrl}/v1/devices/dev-alloc-1/test-push`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${reg.token}` },
      body: '{}',
    }).then((r) => r.json());
    assert.equal(testSse.ok, true);
    assert.equal(testSse.allocatedService, 'sse_only');
    assert.equal(huaweiHits.length, 0);
    assert.equal(webhookHits.length, 1);
    assert.match(decoder.decode((await reader.read()).value), /event: notification/);

    // 4. 指定服务类别为 huawei_direct -> 仅走华为直连，不走 Webhook
    await fetch(`${baseUrl}/v1/devices/dev-alloc-1`, {
      method: 'PATCH',
      headers: { Authorization: `Bearer ${reg.token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({ pushCategory: 'huawei_direct' }),
    });
    const testHw = await fetch(`${baseUrl}/v1/devices/dev-alloc-1/test-push`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${reg.token}` },
      body: '{}',
    }).then((r) => r.json());
    assert.equal(testHw.ok, true);
    assert.equal(testHw.allocatedService, 'huawei_direct');
    assert.equal(huaweiHits.length, 1);
    assert.equal(webhookHits.length, 1);
    assert.match(decoder.decode((await reader.read()).value), /event: notification/);

    // 5. 停用云推送 -> pollAll 完全跳过，手动轮询与测试通知返回 409
    await fetch(`${baseUrl}/v1/devices/dev-alloc-1`, {
      method: 'PATCH',
      headers: { Authorization: `Bearer ${reg.token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({ pushEnabled: false }),
    });
    await instance.poller.pollAll();
    assert.equal(platformFetches, 0);

    const disabledPoll = await fetch(`${baseUrl}/v1/devices/dev-alloc-1/poll`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${reg.token}` },
      body: '{}',
    });
    assert.equal(disabledPoll.status, 409);

    const disabledTest = await fetch(`${baseUrl}/v1/devices/dev-alloc-1/test-push`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${reg.token}` },
      body: '{}',
    });
    assert.equal(disabledTest.status, 409);

    // 6. 旧版客户端再次 PUT 上报快照（未携带 pushEnabled / pushCategory）-> 必须保留服务端暂停状态与类别分配
    const putLegacy = await fetch(`${baseUrl}/v1/devices/dev-alloc-1`, {
      method: 'PUT',
      headers: { Authorization: `Bearer ${reg.token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({
        pushToken: 'huawei-tok-1',
        sessions: { ykt: 'sessionid=KEEP_ME_SAFE' },
        term: 202601,
        universityId: 3214,
      }),
    }).then((r) => r.json());
    assert.equal(putLegacy.pushEnabled, false);
    assert.equal(putLegacy.pushCategory, 'huawei_direct');
    assert.equal(putLegacy.allocatedService, 'disabled');

    // 7. 重新启用 -> pollAll 恢复轮询
    await fetch(`${baseUrl}/v1/devices/dev-alloc-1`, {
      method: 'PATCH',
      headers: { Authorization: `Bearer ${reg.token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({ pushEnabled: true }),
    });
    await instance.poller.pollAll();
    assert.equal(platformFetches, 1);
  } finally {
    ac.abort();
    await instance.close();
  }
});

test('POST /v1/devices/cleanup previews and removes stale push devices while preserving active devices', async () => {
  let currentNow = Date.UTC(2026, 11, 1, 8, 0, 0);
  const config = loadConfig({
    DB_PATH: ':memory:',
    ENABLE_PUSH: 'true',
    DATA_ENCRYPTION_KEY: crypto.randomBytes(32).toString('base64'),
  });
  const instance = bootstrapServer(config, {
    skipMigration: true,
    now: () => currentNow,
    platforms: { fetch: async () => [], fetchElectricity: async () => [], fetchWaterBills: async () => [] },
  });
  await new Promise((resolve) => instance.server.listen(0, '127.0.0.1', resolve));
  const baseUrl = `http://127.0.0.1:${instance.server.address().port}`;

  try {
    const reg = await fetch(`${baseUrl}/v1/auth/register`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: 'cleanuser', password: 'CleanPassword!123', deviceId: 'dev-fresh', platform: 'harmonyos' }),
    }).then((r) => r.json());

    // 在第 1 天注册两台旧设备
    for (const oldId of ['dev-stale-1', 'dev-stale-2']) {
      await fetch(`${baseUrl}/v1/devices/${oldId}`, {
        method: 'PUT',
        headers: { Authorization: `Bearer ${reg.token}`, 'Content-Type': 'application/json' },
        body: JSON.stringify({ contractVersion: 3, pushToken: '', sessions: {}, term: 202601, universityId: 3214 }),
      });
    }

    // 推进 10 天后注册一台活跃设备
    currentNow += 10 * 86400000;
    await fetch(`${baseUrl}/v1/devices/dev-fresh`, {
      method: 'PUT',
      headers: { Authorization: `Bearer ${reg.token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({ contractVersion: 3, pushToken: '', sessions: {}, term: 202601, universityId: 3214 }),
    });

    // 状态总览应标出 2 台陈旧设备
    const stBefore = await fetch(`${baseUrl}/v1/status`, {
      headers: { Authorization: `Bearer ${reg.token}` },
    }).then((r) => r.json());
    assert.equal(stBefore.push.serviceAllocation.total, 3);
    assert.equal(stBefore.push.serviceAllocation.staleCount, 2);

    // dryRun 仅预览不删除
    const preview = await fetch(`${baseUrl}/v1/devices/cleanup`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${reg.token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({ staleDays: 3, dryRun: true }),
    }).then((r) => r.json());
    assert.equal(preview.ok, true);
    assert.equal(preview.dryRun, true);
    assert.deepEqual(preview.matchedDeviceIds.sort(), ['dev-stale-1', 'dev-stale-2']);
    assert.equal(preview.removedCount, 0);

    // 正式清理
    const cleaned = await fetch(`${baseUrl}/v1/devices/cleanup`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${reg.token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({ staleDays: 3, dryRun: false }),
    }).then((r) => r.json());
    assert.equal(cleaned.ok, true);
    assert.equal(cleaned.removedCount, 2);

    const stAfter = await fetch(`${baseUrl}/v1/status`, {
      headers: { Authorization: `Bearer ${reg.token}` },
    }).then((r) => r.json());
    assert.equal(stAfter.push.deviceCount, 1);
    assert.equal(stAfter.push.devices[0].deviceId, 'dev-fresh');
  } finally {
    await instance.close();
  }
});

test('android_pull allocates offline notification inbox + SSE and supports incremental GET /v1/notifications?since=', async () => {
  let pollTurn = 0;
  const config = loadConfig({
    DB_PATH: ':memory:',
    ENABLE_PUSH: 'true',
    DATA_ENCRYPTION_KEY: crypto.randomBytes(32).toString('base64'),
  });
  const instance = bootstrapServer(config, {
    skipMigration: true,
    platforms: {
      fetch: async (source) => {
        if (source !== 'ykt') return [];
        pollTurn += 1;
        return pollTurn === 1
          ? [{ id: 'ykt:10', subject: '操作系统', title: '实验一' }]
          : [
              { id: 'ykt:10', subject: '操作系统', title: '实验一' },
              { id: 'ykt:11', subject: '操作系统', title: '实验二：进程调度' },
            ];
      },
      fetchElectricity: async () => [],
      fetchWaterBills: async () => [],
    },
  });
  await new Promise((resolve) => instance.server.listen(0, '127.0.0.1', resolve));
  const baseUrl = `http://127.0.0.1:${instance.server.address().port}`;

  try {
    const reg = await fetch(`${baseUrl}/v1/auth/register`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: 'androiduser', password: 'AndroidPassword!123', deviceId: 'android-a1', platform: 'android' }),
    }).then((r) => r.json());

    // 无 pushToken、无 Webhook，直接以 android_pull 类别注册
    const put = await fetch(`${baseUrl}/v1/devices/android-a1`, {
      method: 'PUT',
      headers: { Authorization: `Bearer ${reg.token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({
        contractVersion: 3,
        pushCategory: 'android_pull',
        pushEnabled: true,
        pushToken: '',
        sessions: { ykt: 'sessionid=ANDROID_YKT_COOKIE' },
        term: 202601,
        universityId: 3214,
      }),
    }).then((r) => r.json());
    assert.equal(put.ok, true);
    assert.equal(put.allocatedService, 'android_pull');

    // 在完全离线（0 个 SSE 连接）状态下轮询发现新作业 -> 应自动写入离线收件箱并计为已投递
    await fetch(`${baseUrl}/v1/devices/android-a1/poll`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${reg.token}` },
      body: '{}',
    });
    const poll2 = await fetch(`${baseUrl}/v1/devices/android-a1/poll`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${reg.token}` },
      body: '{}',
    }).then((r) => r.json());
    assert.equal(poll2.pushError, '');

    // 安卓后台 JobScheduler 醒来拉取 GET /v1/notifications?since=0
    const inbox1 = await fetch(`${baseUrl}/v1/notifications?since=0`, {
      headers: { Authorization: `Bearer ${reg.token}` },
    }).then((r) => r.json());
    assert.equal(inbox1.ok, true);
    assert.equal(inbox1.items.length, 1);
    assert.match(inbox1.items[0].body, /实验二：进程调度/);
    assert.ok(inbox1.latestSeq > 0);

    // 带上游标再次拉取 -> 返回空列表（不重复弹窗）
    const inbox2 = await fetch(`${baseUrl}/v1/notifications?since=${inbox1.latestSeq}`, {
      headers: { Authorization: `Bearer ${reg.token}` },
    }).then((r) => r.json());
    assert.equal(inbox2.items.length, 0);
    assert.equal(inbox2.latestSeq, inbox1.latestSeq);

    // 离线测试通知也应写入收件箱并返回 200
    const testPush = await fetch(`${baseUrl}/v1/devices/android-a1/test-push`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${reg.token}` },
      body: '{}',
    }).then((r) => r.json());
    assert.equal(testPush.ok, true);
    assert.equal(testPush.allocatedService, 'android_pull');

    const inbox3 = await fetch(`${baseUrl}/v1/notifications?since=${inbox1.latestSeq}`, {
      headers: { Authorization: `Bearer ${reg.token}` },
    }).then((r) => r.json());
    assert.equal(inbox3.items.length, 1);
    assert.match(inbox3.items[0].title, /控制台测试通知/);
  } finally {
    await instance.close();
  }
});

test('Multi-device push isolation: Android test-push and sessionExpired never bleed to Windows SSE or inbox, and /v1/status attaches platform metadata', async () => {
  const config = loadConfig({
    DB_PATH: ':memory:',
    ENABLE_PUSH: 'true',
    DATA_ENCRYPTION_KEY: crypto.randomBytes(32).toString('base64'),
  });
  const instance = bootstrapServer(config, {
    platforms: {
      fetch: async (source) => {
        if (source === 'ykt') {
          const err = new Error('平台登录态已失效，请在客户端重新登录');
          err.code = 'SESSION_EXPIRED';
          throw err;
        }
        return [];
      },
      fetchElectricity: async () => [],
      fetchWaterBills: async () => [],
    },
  });
  await new Promise((resolve) => instance.server.listen(0, '127.0.0.1', resolve));
  const baseUrl = `http://127.0.0.1:${instance.server.address().port}`;
  const ac = new AbortController();

  try {
    // 1. 同一账号分别在 Windows 与 Android 登录
    const winLogin = await fetch(`${baseUrl}/v1/auth/register`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        username: 'multiuser',
        password: 'MultiPassword!123',
        deviceId: 'win-pc-01',
        deviceName: 'LIN-PC',
        platform: 'windows',
      }),
    }).then((r) => r.json());
    const androidLogin = await fetch(`${baseUrl}/v1/auth/login`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        username: 'multiuser',
        password: 'MultiPassword!123',
        deviceId: 'android-mate40',
        deviceName: 'Mate 40 Pro',
        platform: 'android',
      }),
    }).then((r) => r.json());

    // 2. 两端各自按正确平台类别注册推送设备
    const putWin = await fetch(`${baseUrl}/v1/devices/win-pc-01`, {
      method: 'PUT',
      headers: { Authorization: `Bearer ${winLogin.token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({
        contractVersion: 3,
        pushCategory: 'sse_only',
        pushEnabled: true,
        pushToken: '',
        sessions: {},
        term: 202601,
        universityId: 0,
      }),
    }).then((r) => r.json());
    assert.equal(putWin.ok, true);
    assert.equal(putWin.allocatedService, 'sse_only');

    const putAndroid = await fetch(`${baseUrl}/v1/devices/android-mate40`, {
      method: 'PUT',
      headers: { Authorization: `Bearer ${androidLogin.token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({
        contractVersion: 3,
        pushCategory: 'android_pull',
        pushEnabled: true,
        pushToken: '',
        sessions: { ykt: 'sessionid=EXPIRED_ANDROID' },
        term: 202601,
        universityId: 3214,
      }),
    }).then((r) => r.json());
    assert.equal(putAndroid.ok, true);
    assert.equal(putAndroid.allocatedService, 'android_pull');

    // 3. Windows 建立 SSE 连接；Android 处于离线状态
    const winSse = await fetch(`${baseUrl}/v1/events`, {
      headers: { Authorization: `Bearer ${winLogin.token}`, Accept: 'text/event-stream' },
      signal: ac.signal,
    });
    const winReader = winSse.body.getReader();
    const decoder = new TextDecoder();
    assert.match(decoder.decode((await winReader.read()).value), /event: connected/);

    // 4. Android 触发测试推送与会话过期轮询
    const androidTest = await fetch(`${baseUrl}/v1/devices/android-mate40/test-push`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${androidLogin.token}` },
      body: '{}',
    }).then((r) => r.json());
    assert.equal(androidTest.ok, true);

    await fetch(`${baseUrl}/v1/devices/android-mate40/poll`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${androidLogin.token}` },
      body: '{}',
    });

    // 5. Android 拉取收件箱可以看到自己的测试推送和会话过期提醒
    const androidInbox = await fetch(`${baseUrl}/v1/notifications?since=0`, {
      headers: { Authorization: `Bearer ${androidLogin.token}` },
    }).then((r) => r.json());
    assert.equal(androidInbox.items.length, 2);
    assert.ok(androidInbox.items.some((i) => i.id.startsWith('test-push:android-mate40:')));
    assert.ok(androidInbox.items.some((i) => i.kind === 'sessionExpired'));

    // 6. Windows 拉取收件箱绝不应收到 Android 的测试推送与会话过期提醒
    const winInbox = await fetch(`${baseUrl}/v1/notifications?since=0`, {
      headers: { Authorization: `Bearer ${winLogin.token}` },
    }).then((r) => r.json());
    assert.equal(winInbox.items.length, 0);

    // 7. 给 Windows 发测试推送，Windows SSE 应立即收到且第一条就是自己的测试推送（前面没有收到 Android 的）
    const winTest = await fetch(`${baseUrl}/v1/devices/win-pc-01/test-push`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${winLogin.token}` },
      body: '{}',
    }).then((r) => r.json());
    assert.equal(winTest.ok, true);
    const winChunk = decoder.decode((await winReader.read()).value);
    assert.match(winChunk, /event: notification/);
    assert.match(winChunk, /test-push:win-pc-01:/);
    assert.equal(winChunk.includes('android-mate40'), false);

    // 8. /v1/status 应正确为每台推送设备附带 platform、deviceName 和 sseOnline
    const status = await fetch(`${baseUrl}/v1/status`, {
      headers: { Authorization: `Bearer ${winLogin.token}` },
    }).then((r) => r.json());
    const winCard = status.push.devices.find((d) => d.deviceId === 'win-pc-01');
    const androidCard = status.push.devices.find((d) => d.deviceId === 'android-mate40');
    assert.equal(winCard.platform, 'windows');
    assert.equal(winCard.deviceName, 'LIN-PC');
    assert.equal(winCard.sseOnline, true);
    assert.equal(androidCard.platform, 'android');
    assert.equal(androidCard.deviceName, 'Mate 40 Pro');
    assert.equal(androidCard.sseOnline, false);
  } finally {
    ac.abort();
    await instance.close();
  }
});
