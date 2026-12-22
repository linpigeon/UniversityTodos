'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const { bootstrapServer } = require('../src/server.cjs');

async function startTestServer() {
  const adminToken = 'test-admin-rules-token-01234567890';
  const userToken = 'test-user-rules-token-012345678900';
  const ctx = bootstrapServer({
    dbPath: ':memory:',
    enableSync: false,
    enablePush: false,
    enableAdminUi: true,
    allowLegacyTokens: true,
    adminUsers: new Set(['admin']),
    tokenHashes: [
      { userId: 'admin', hash: crypto.createHash('sha256').update(adminToken, 'utf8').digest() },
      { userId: 'bob', hash: crypto.createHash('sha256').update(userToken, 'utf8').digest() },
    ],
  });
  await new Promise((resolve) => ctx.server.listen(0, '127.0.0.1', resolve));
  const baseUrl = `http://127.0.0.1:${ctx.server.address().port}`;
  return { ctx, baseUrl, adminToken, userToken };
}

test('academic-rules: baseline manifest, admin publish, ETag 304, history & delete', async (t) => {
  const { ctx, baseUrl, adminToken, userToken } = await startTestServer();
  t.after(() => ctx.close());

  // 1) 未发布前返回内置基线清单
  const m0 = await (await fetch(`${baseUrl}/v1/academic-rules/manifest`)).json();
  assert.equal(m0.ok, true);
  assert.equal(m0.rulesVersion, '2026.12.22.0');
  assert.equal(m0.extraSchoolsCount, 0);

  // 2) 普通用户禁止发布（403）
  const forbidden = await fetch(`${baseUrl}/v1/admin/academic-rules`, {
    method: 'POST',
    headers: { Authorization: `Bearer ${userToken}`, 'Content-Type': 'application/json' },
    body: JSON.stringify({ rulesVersion: '2026.12.22.1' }),
  });
  assert.equal(forbidden.status, 403);

  // 3) 管理员发布热更新版本
  const pubRes = await fetch(`${baseUrl}/v1/admin/academic-rules`, {
    method: 'POST',
    headers: { Authorization: `Bearer ${adminToken}`, 'Content-Type': 'application/json' },
    body: JSON.stringify({
      rulesVersion: '2026.12.22.1',
      changelog: '新增岭南示范大学与试室别名',
      extraSchools: [
        {
          id: 'LN_DEMO',
          name: '岭南示范大学',
          initial: 'L',
          adapters: [{ adapterId: 'LN_DEMO_UG', adapterName: '本科教务', importUrl: 'https://jw.lndemo.edu.cn/', inlineScript: 'return [];' }],
        },
      ],
      examHeaderAliases: { location: ['试室编号', '考室'] },
      gradeHeaderAliases: { score: ['折合总评'] },
      schoolAcademicScripts: [{ hostPattern: 'jw.lndemo.edu.cn', examScript: 'return [];' }],
    }),
  });
  assert.equal(pubRes.status, 201);
  const pub = await pubRes.json();
  assert.equal(pub.published.extraSchoolsCount, 1);
  assert.equal(pub.published.aliasRulesCount, 3);
  assert.equal(pub.published.scriptsCount, 1);

  // 4) 公开接口拉取最新版本 + ETag 304 缓存命中
  const latestRes = await fetch(`${baseUrl}/v1/academic-rules/latest`);
  assert.equal(latestRes.status, 200);
  const etag = latestRes.headers.get('etag');
  assert.ok(etag);
  const pack = await latestRes.json();
  assert.equal(pack.rulesVersion, '2026.12.22.1');
  assert.equal(pack.extraSchools[0].name, '岭南示范大学');

  const notModRes = await fetch(`${baseUrl}/v1/academic-rules/latest`, {
    headers: { 'If-None-Match': etag },
  });
  assert.equal(notModRes.status, 304);

  // 5) 重复版本号报 409
  const dupRes = await fetch(`${baseUrl}/v1/admin/academic-rules`, {
    method: 'POST',
    headers: { Authorization: `Bearer ${adminToken}`, 'Content-Type': 'application/json' },
    body: JSON.stringify({ rulesVersion: '2026.12.22.1' }),
  });
  assert.equal(dupRes.status, 409);

  // 6) 删除后自动回落基线
  const delRes = await fetch(`${baseUrl}/v1/admin/academic-rules/${pub.published.id}`, {
    method: 'DELETE',
    headers: { Authorization: `Bearer ${adminToken}` },
  });
  assert.equal(delRes.status, 200);
  const mAfter = await (await fetch(`${baseUrl}/v1/academic-rules/manifest`)).json();
  assert.equal(mAfter.rulesVersion, '2026.12.22.0');
});
