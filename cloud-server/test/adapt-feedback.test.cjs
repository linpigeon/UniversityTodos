'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const zlib = require('node:zlib');
const crypto = require('node:crypto');
const { bootstrapServer } = require('../src/server.cjs');

async function startTestServer() {
  const adminToken = 'test-admin-secret-token-0123456789';
  const userToken = 'test-normal-user-token-0123456789';
  const config = {
    dbPath: ':memory:',
    enableSync: true,
    enablePush: false,
    enableAdminUi: true,
    allowLegacyTokens: true,
    adminUsers: new Set(['admin']),
    tokenHashes: [
      { userId: 'admin', hash: crypto.createHash('sha256').update(adminToken, 'utf8').digest() },
      { userId: 'alice', hash: crypto.createHash('sha256').update(userToken, 'utf8').digest() },
    ],
    sseHeartbeatMs: 60_000,
  };
  const ctx = bootstrapServer(config);
  await new Promise((resolve) => ctx.server.listen(0, '127.0.0.1', resolve));
  const addr = ctx.server.address();
  const baseUrl = `http://127.0.0.1:${addr.port}`;
  return { ctx, baseUrl, adminToken, userToken };
}

test('adapt-feedback: public submission, server redaction, gzip upload, admin management & host routing', async (t) => {
  const { ctx, baseUrl, adminToken, userToken } = await startTestServer();
  t.after(() => ctx.close());

  // 1) 健康探针
  const healthRes = await fetch(`${baseUrl}/v1/adapt-feedback/health`);
  assert.equal(healthRes.status, 200);
  const health = await healthRes.json();
  assert.equal(health.ok, true);
  assert.equal(health.enabled, true);

  // 2) 通过 feeback.pigeon-lin.top Host 访问根路径直出管理后台 HTML
  const rootUiRes = await fetch(`${baseUrl}/`, {
    headers: { 'X-Forwarded-Host': 'feeback.pigeon-lin.top' },
  });
  assert.equal(rootUiRes.status, 200);
  assert.match(rootUiRes.headers.get('content-type') || '', /text\/html/);
  const rootHtml = await rootUiRes.text();
  assert.ok(rootHtml.includes('高校教务适配反馈管理'));

  // 3) 公开提交（gzip 压缩，且检验服务端二次兜底脱敏身份证/JSESSIONID/查询串）
  const payload = {
    schoolName: '华南示例大学',
    category: 'schedule',
    pageUrl: 'https://jw.example.edu.cn/xskbcx.aspx?ticket=SECRET123&xh=20240001',
    parserNote: '未识别出课表结构（HTML 42 KB）',
    userNote: '周次显示在第3列，麻烦帮忙适配',
    contact: 'test@example.com',
    appVersion: '1.7.2',
    platform: 'Windows',
    frameCount: 2,
    redactionSummary: '客户端已脱敏 3 处',
    html: '<html><body><input name="_csrf" value="abc123token"/><table><tr><td>高等数学</td><td>440101200201011234</td><td>JSESSIONID=ABCDEF1234567890</td></tr></table></body></html>',
  };
  const gzBody = zlib.gzipSync(Buffer.from(JSON.stringify(payload), 'utf8'));
  const submitRes = await fetch(`${baseUrl}/v1/adapt-feedback`, {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
      'Content-Encoding': 'gzip',
    },
    body: gzBody,
  });
  assert.equal(submitRes.status, 201);
  const created = await submitRes.json();
  assert.equal(created.ok, true);
  assert.match(created.ticketNo, /^AD-\d{8}-[0-9A-F]{6}$/);
  assert.equal(created.pageUrl, 'https://jw.example.edu.cn/xskbcx.aspx');

  // 4) 普通用户禁止访问管理列表（403）
  const forbiddenRes = await fetch(`${baseUrl}/v1/admin/adapt-feedback`, {
    headers: { Authorization: `Bearer ${userToken}` },
  });
  assert.equal(forbiddenRes.status, 403);

  // 5) 管理员查询列表、查看详情、下载 .html/.json、改状态、删除
  const listRes = await fetch(`${baseUrl}/v1/admin/adapt-feedback?status=pending&q=华南`, {
    headers: { Authorization: `Bearer ${adminToken}` },
  });
  assert.equal(listRes.status, 200);
  const listData = await listRes.json();
  assert.equal(listData.total, 1);
  assert.equal(listData.counts.pending, 1);
  const id = listData.items[0].id;

  const detailRes = await fetch(`${baseUrl}/v1/admin/adapt-feedback/${id}`, {
    headers: { Authorization: `Bearer ${adminToken}` },
  });
  assert.equal(detailRes.status, 200);
  const detail = await detailRes.json();
  assert.ok(!detail.item.html.includes('440101200201011234'), '身份证号应被服务端二次脱敏');
  assert.ok(!detail.item.html.includes('ABCDEF1234567890'), 'JSESSIONID 应被服务端二次脱敏');
  assert.ok(!detail.item.html.includes('abc123token'), '隐藏 _csrf 应被脱敏');
  assert.ok(detail.item.html.includes('高等数学'), '课程表格结构应完整保留');

  const dlHtmlRes = await fetch(`${baseUrl}/v1/admin/adapt-feedback/${id}/download?format=html`, {
    headers: { Authorization: `Bearer ${adminToken}` },
  });
  assert.equal(dlHtmlRes.status, 200);
  assert.equal(dlHtmlRes.headers.get('content-security-policy'), 'sandbox');
  const dlHtml = await dlHtmlRes.text();
  assert.ok(dlHtml.includes('高等数学'));

  const patchRes = await fetch(`${baseUrl}/v1/admin/adapt-feedback/${id}`, {
    method: 'PATCH',
    headers: {
      Authorization: `Bearer ${adminToken}`,
      'Content-Type': 'application/json',
    },
    body: JSON.stringify({ status: 'done', adminNote: '已在 v1.7.3 补齐适配' }),
  });
  assert.equal(patchRes.status, 200);
  const patched = await patchRes.json();
  assert.equal(patched.item.status, 'done');
  assert.equal(patched.item.adminNote, '已在 v1.7.3 补齐适配');

  const delRes = await fetch(`${baseUrl}/v1/admin/adapt-feedback/${id}`, {
    method: 'DELETE',
    headers: { Authorization: `Bearer ${adminToken}` },
  });
  assert.equal(delRes.status, 200);

  const afterDel = await fetch(`${baseUrl}/v1/admin/adapt-feedback/${id}`, {
    headers: { Authorization: `Bearer ${adminToken}` },
  });
  assert.equal(afterDel.status, 404);
});
