'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const { createServer, parseTokens } = require('../src/server.cjs');

async function startTestServer(tokensEnv, clockFn) {
  const tokenHashes = parseTokens(tokensEnv);
  const { server } = createServer({ dbPath: ':memory:', tokenHashes, now: clockFn });
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  const addr = server.address();
  const baseUrl = `http://127.0.0.1:${addr.port}`;
  return {
    baseUrl,
    close: () => new Promise((resolve) => server.close(resolve)),
  };
}

test('healthz, auth, 3-device bidirectional sync, delete tombstone, and conflict resolution', async () => {
  const tokenA = 'a'.repeat(40);
  const tokenB = 'b'.repeat(40);
  let now = 1_797_137_000_000;
  const srv = await startTestServer({ SYNC_TOKENS: `lin:${tokenA},other:${tokenB}` }, () => now);
  try {
    // 1. /healthz works without auth
    const hz = await fetch(`${srv.baseUrl}/healthz`).then((r) => r.json());
    assert.equal(hz.ok, true);
    assert.equal(hz.protocol, 1);

    // 2. /v1/health rejects missing/bad token
    const unauth = await fetch(`${srv.baseUrl}/v1/health`);
    assert.equal(unauth.status, 401);

    const h = await fetch(`${srv.baseUrl}/v1/health`, {
      headers: { Authorization: `Bearer ${tokenA}` },
    }).then((r) => r.json());
    assert.equal(h.ok, true);
    assert.equal(h.userId, 'lin');
    assert.equal(h.serverRev, 0);

    // 3. Windows creates manual todo + checks off Chaoxing homework
    const syncWin1 = await fetch(`${srv.baseUrl}/v1/sync`, {
      method: 'POST',
      headers: {
        Authorization: `Bearer ${tokenA}`,
        'X-Device-Id': 'win-pc-1',
        'Content-Type': 'application/json',
      },
      body: JSON.stringify({
        protocol: 1,
        cursorRev: 0,
        changes: [
          {
            kind: 'manual_todo',
            id: 'man-0001',
            baseRev: 0,
            updatedAtMs: now,
            deleted: false,
            payload: {
              title: '准备高数期中复习',
              dueAtMs: now + 86_400_000,
              remindAtMs: now + 3_600_000,
              priority: 'high',
              tags: ['高数', '考试', '高数'],
              note: '整理错题本',
            },
          },
          {
            kind: 'local_flag',
            id: 'done:hw-cx-work-999',
            baseRev: 0,
            updatedAtMs: now + 10,
            deleted: false,
            payload: { enabled: true },
          },
        ],
      }),
    }).then((r) => r.json());

    assert.equal(syncWin1.serverRev, 2);
    assert.equal(syncWin1.acks.length, 2);
    assert.equal(syncWin1.acks[0].accepted, true);
    assert.equal(syncWin1.changes.length, 0);

    // 4. HarmonyOS joins with cursorRev=0 and pushes its own local todo -> gets Windows' records back!
    now += 1000;
    const syncHm1 = await fetch(`${srv.baseUrl}/v1/sync`, {
      method: 'POST',
      headers: {
        Authorization: `Bearer ${tokenA}`,
        'X-Device-Id': 'harmony-phone-1',
        'Content-Type': 'application/json',
      },
      body: JSON.stringify({
        protocol: 1,
        cursorRev: 0,
        changes: [
          {
            kind: 'manual_todo',
            id: 'man-hm-0002',
            baseRev: 0,
            updatedAtMs: now,
            deleted: false,
            payload: { title: '交实验报告', dueAtMs: null, remindAtMs: null, priority: 'normal', tags: [], note: '' },
          },
        ],
      }),
    }).then((r) => r.json());

    assert.equal(syncHm1.serverRev, 3);
    assert.equal(syncHm1.changes.length, 2);
    assert.equal(syncHm1.changes[0].id, 'man-0001');
    assert.deepEqual(syncHm1.changes[0].payload.tags, ['高数', '考试']);
    assert.equal(syncHm1.changes[1].id, 'done:hw-cx-work-999');
    assert.equal(syncHm1.changes[1].payload.enabled, true);

    // 5. Concurrent edit conflict on man-0001: Android (older edit, baseRev=1) vs HarmonyOS (newer edit, baseRev=1)
    now += 5000;
    const hmEdit = await fetch(`${srv.baseUrl}/v1/sync`, {
      method: 'POST',
      headers: {
        Authorization: `Bearer ${tokenA}`,
        'X-Device-Id': 'harmony-phone-1',
        'Content-Type': 'application/json',
      },
      body: JSON.stringify({
        protocol: 1,
        cursorRev: 3,
        changes: [
          {
            kind: 'manual_todo',
            id: 'man-0001',
            baseRev: 1,
            updatedAtMs: now,
            deleted: false,
            payload: { title: '高数期中复习（新版）', dueAtMs: null, remindAtMs: null, priority: 'urgent', tags: [], note: '' },
          },
        ],
      }),
    }).then((r) => r.json());
    assert.equal(hmEdit.serverRev, 4);
    assert.equal(hmEdit.acks[0].accepted, true);

    const androidStaleEdit = await fetch(`${srv.baseUrl}/v1/sync`, {
      method: 'POST',
      headers: {
        Authorization: `Bearer ${tokenA}`,
        'X-Device-Id': 'android-1',
        'Content-Type': 'application/json',
      },
      body: JSON.stringify({
        protocol: 1,
        cursorRev: 3,
        changes: [
          {
            kind: 'manual_todo',
            id: 'man-0001',
            baseRev: 1,
            updatedAtMs: now - 2000,
            deleted: false,
            payload: { title: '高数期中复习（旧离线版）', dueAtMs: null, remindAtMs: null, priority: 'low', tags: [], note: '' },
          },
        ],
      }),
    }).then((r) => r.json());
    assert.equal(androidStaleEdit.acks[0].accepted, false);
    assert.equal(androidStaleEdit.changes.length, 1);
    assert.equal(androidStaleEdit.changes[0].payload.title, '高数期中复习（新版）');

    // 6. Delete tombstone propagates cleanly
    now += 2000;
    const winDelete = await fetch(`${srv.baseUrl}/v1/sync`, {
      method: 'POST',
      headers: {
        Authorization: `Bearer ${tokenA}`,
        'X-Device-Id': 'win-pc-1',
        'Content-Type': 'application/json',
      },
      body: JSON.stringify({
        protocol: 1,
        cursorRev: 2,
        changes: [
          {
            kind: 'manual_todo',
            id: 'man-0001',
            baseRev: 4,
            updatedAtMs: now,
            deleted: true,
            payload: null,
          },
        ],
      }),
    }).then((r) => r.json());
    assert.equal(winDelete.serverRev, 5);
    assert.equal(winDelete.acks[0].accepted, true);
    // Windows also received HarmonyOS's man-hm-0002!
    assert.equal(winDelete.changes.some((c) => c.id === 'man-hm-0002'), true);

    // 7. Schedule (periods-bundle) & Overview Bento cards sync across devices
    now += 2000;
    const pushExt = await fetch(`${srv.baseUrl}/v1/sync`, {
      method: 'POST',
      headers: {
        Authorization: `Bearer ${tokenA}`,
        'X-Device-Id': 'win-pc-1',
        'Content-Type': 'application/json',
      },
      body: JSON.stringify({
        protocol: 1,
        cursorRev: 5,
        changes: [
          {
            kind: 'schedule',
            id: 'periods-bundle',
            baseRev: 0,
            updatedAtMs: now,
            deleted: false,
            payload: {
              termStartDate: '2026-08-31',
              periods: [{ period: 1, startTime: '08:00', endTime: '08:45' }],
              periodSchedules: [
                {
                  id: 'default',
                  name: '标准作息',
                  activeWeeks: '',
                  activeWeekdays: '',
                  locationKeywords: '',
                  periods: [{ period: 1, startTime: '08:00', endTime: '08:45' }],
                },
              ],
            },
          },
          {
            kind: 'overview_cards',
            id: 'default',
            baseRev: 0,
            updatedAtMs: now,
            deleted: false,
            payload: {
              cards: [
                { id: 'preset-pending', kind: 'pending', title: '待办进度', accentKind: 'accent' },
                { id: 'c1', kind: 'custom', title: '期末倒计时', targetDate: '2027-01-10', accentKind: 'warn' },
              ],
            },
          },
        ],
      }),
    }).then((r) => r.json());
    assert.equal(pushExt.serverRev, 7);
    assert.equal(pushExt.acks.every((a) => a.accepted), true);

    const pullExt = await fetch(`${srv.baseUrl}/v1/sync`, {
      method: 'POST',
      headers: {
        Authorization: `Bearer ${tokenA}`,
        'X-Device-Id': 'android-1',
        'Content-Type': 'application/json',
      },
      body: JSON.stringify({ protocol: 1, cursorRev: 5, changes: [] }),
    }).then((r) => r.json());
    assert.equal(pullExt.changes.length, 2);
    assert.equal(pullExt.changes[0].kind, 'schedule');
    assert.equal(pullExt.changes[0].payload.termStartDate, '2026-08-31');
    assert.equal(pullExt.changes[1].kind, 'overview_cards');
    assert.equal(pullExt.changes[1].payload.cards.length, 2);

    // 8. Root landing status works
    const rootInfo = await fetch(`${srv.baseUrl}/`).then((r) => r.json());
    assert.equal(rootInfo.status, 'ok');

    // 9. User isolation: tokenB cannot see lin's records
    const otherSync = await fetch(`${srv.baseUrl}/v1/sync`, {
      method: 'POST',
      headers: {
        Authorization: `Bearer ${tokenB}`,
        'X-Device-Id': 'other-dev',
        'Content-Type': 'application/json',
      },
      body: JSON.stringify({ protocol: 1, cursorRev: 0, changes: [] }),
    }).then((r) => r.json());
    assert.equal(otherSync.serverRev, 0);
    assert.equal(otherSync.changes.length, 0);
  } finally {
    await srv.close();
  }
});

test('SSE /v1/events broadcasts sync_update to other devices of same user only', async () => {
  const tokenA = 'c'.repeat(40);
  const tokenB = 'd'.repeat(40);
  let now = 1_797_141_000_000;
  const srv = await startTestServer({ SYNC_TOKENS: `lin:${tokenA},other:${tokenB}` }, () => now);
  const acWin = new AbortController();
  const acHm = new AbortController();
  const acOther = new AbortController();
  try {
    const openSse = async (token, deviceId, signal) => {
      const resp = await fetch(`${srv.baseUrl}/v1/events`, {
        headers: { Authorization: `Bearer ${token}`, 'X-Device-Id': deviceId },
        signal,
      });
      assert.equal(resp.status, 200);
      const reader = resp.body.getReader();
      const decoder = new TextDecoder();
      let buf = '';
      const nextEvent = async () => {
        while (true) {
          const sep = buf.indexOf('\n\n');
          if (sep >= 0) {
            const block = buf.slice(0, sep);
            buf = buf.slice(sep + 2);
            let event = 'message';
            let data = '';
            for (const line of block.split('\n')) {
              if (line.startsWith('event:')) event = line.slice(6).trim();
              else if (line.startsWith('data:')) data += line.slice(5).trim();
            }
            if (!data) continue;
            return { event, data: JSON.parse(data) };
          }
          const { value, done } = await reader.read();
          if (done) return null;
          buf += decoder.decode(value, { stream: true });
        }
      };
      return { nextEvent };
    };

    const winSse = await openSse(tokenA, 'win-pc-1', acWin.signal);
    const hmSse = await openSse(tokenA, 'harmony-1', acHm.signal);
    const otherSse = await openSse(tokenB, 'other-1', acOther.signal);

    const c1 = await winSse.nextEvent();
    const c2 = await hmSse.nextEvent();
    const c3 = await otherSse.nextEvent();
    assert.equal(c1.event, 'connected');
    assert.equal(c2.event, 'connected');
    assert.equal(c3.event, 'connected');

    // HarmonyOS creates a new todo -> Windows MUST receive sync_update immediately!
    const winUpdatePromise = winSse.nextEvent();
    now += 1000;
    const syncRes = await fetch(`${srv.baseUrl}/v1/sync`, {
      method: 'POST',
      headers: {
        Authorization: `Bearer ${tokenA}`,
        'X-Device-Id': 'harmony-1',
        'Content-Type': 'application/json',
      },
      body: JSON.stringify({
        protocol: 1,
        cursorRev: 0,
        changes: [
          {
            kind: 'manual_todo',
            id: 'man-rt-1',
            baseRev: 0,
            updatedAtMs: now,
            deleted: false,
            payload: { title: '鸿蒙实时推送测试', dueAtMs: null, remindAtMs: null, priority: 'high', tags: [], note: '' },
          },
        ],
      }),
    }).then((r) => r.json());
    assert.equal(syncRes.serverRev, 1);

    const pushed = await winUpdatePromise;
    assert.equal(pushed.event, 'sync_update');
    assert.equal(pushed.data.serverRev, 1);
    assert.equal(pushed.data.updatedBy, 'harmony-1');
    assert.deepEqual(pushed.data.kinds, ['manual_todo']);
  } finally {
    acWin.abort();
    acHm.abort();
    acOther.abort();
    await srv.close();
  }
});
