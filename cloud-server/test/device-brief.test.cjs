'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const { openDatabase } = require('../src/db.cjs');
const { SyncStore } = require('../src/sync-store.cjs');
const { PushStore } = require('../src/push-store.cjs');
const { UserStore } = require('../src/user-store.cjs');
const { parseTokens } = require('../src/auth.cjs');
const { createCloudApp } = require('../src/app.cjs');

test('GET /v1/device-brief fuses manual_todo + push platform todos, filters done, sorts by urgency, and supports esp32 pairing', async () => {
  const db = openDatabase(':memory:');
  const syncStore = new SyncStore(db);
  const encKey = crypto.randomBytes(32);
  const pushStore = new PushStore(db, encKey);
  const userStore = new UserStore(db);
  const tokenA = 'a'.repeat(40);
  // 2026-12-27 12:00:00+08:00
  const nowMs = Date.UTC(2026, 11, 27, 4, 0, 0);
  const { server } = createCloudApp({
    tokenHashes: parseTokens({ CLOUD_TOKENS: `lin:${tokenA}` }),
    syncStore,
    pushStore,
    poller: { pollDevice: async () => ({ ok: true }) },
    userStore,
    enableSync: true,
    enablePush: true,
    enableAdminUi: false,
    now: () => nowMs,
  });
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  const baseUrl = `http://127.0.0.1:${server.address().port}`;

  try {
    // 1. Seed a push device snapshot containing platform assignments (chaoxing + ykt)
    const putRes = await fetch(`${baseUrl}/v1/devices/harmony-01`, {
      method: 'PUT',
      headers: {
        Authorization: `Bearer ${tokenA}`,
        'Content-Type': 'application/json',
      },
      body: JSON.stringify({
        contractVersion: 2,
        pushToken: 'test-device-push-token',
        pushEnabled: false,
        sessions: {},
        term: 202601,
        universityId: 3214,
        todos: [
          {
            id: 'hw-cx-work-1001',
            kind: 0,
            status: 0,
            title: '复变函数第五章作业',
            source: 'chaoxing',
            courseName: '复变函数',
            dueAt: nowMs - 3600_000, // overdue 1h
          },
          {
            id: 'hw-101-202',
            kind: 0,
            status: 2, // InProgress: must stay pending
            title: '大学物理实验预习',
            source: 'ykt',
            courseName: '大学物理',
            dueAt: nowMs + 4 * 3600_000, // due today
          },
          {
            id: 'hw-cx-work-submitted',
            kind: 0,
            status: 3, // Completed on platform: must be excluded
            title: '去年已提交的历史作业',
            source: 'chaoxing',
            courseName: '职业规划',
            dueAt: nowMs - 100 * 86400_000,
          },
          {
            id: 'hw-cx-work-done',
            kind: 0,
            status: 0,
            title: '已完成但快照未更新的作业',
            source: 'chaoxing',
            courseName: '高等数学',
            dueAt: nowMs + 2 * 3600_000,
          },
          {
            id: 'ann-101-999',
            kind: 1, // announcement should be excluded
            status: 0,
            title: '停课通知',
            source: 'ykt',
          },
        ],
        localState: { done: [] },
        snapshotUpdatedAt: nowMs - 10_000,
      }),
    });
    assert.equal(putRes.status, 200);

    // 2. Sync manual todos + mark hw-cx-work-done as done via POST /v1/sync
    const syncRes = await fetch(`${baseUrl}/v1/sync`, {
      method: 'POST',
      headers: {
        Authorization: `Bearer ${tokenA}`,
        'X-Device-Id': 'esp32-rlcd-01',
        'Content-Type': 'application/json',
      },
      body: JSON.stringify({
        protocol: 1,
        cursorRev: 0,
        changes: [
          {
            kind: 'manual_todo',
            id: 'man-abc123',
            baseRev: 0,
            updatedAtMs: nowMs,
            deleted: false,
            payload: {
              title: '准备英语演讲',
              dueAtMs: nowMs + 2 * 86400_000,
              remindAtMs: null,
              priority: 'high',
              tags: ['英语'],
              note: '带 U 盘',
            },
          },
          {
            kind: 'manual_todo',
            id: 'man-nodue',
            baseRev: 0,
            updatedAtMs: nowMs,
            deleted: false,
            payload: {
              title: '买电池',
              dueAtMs: null,
              remindAtMs: null,
              priority: 'normal',
              tags: [],
              note: '',
            },
          },
          {
            kind: 'local_flag',
            id: 'done:hw-cx-work-done',
            baseRev: 0,
            updatedAtMs: nowMs,
            deleted: false,
            payload: { enabled: true },
          },
        ],
      }),
    }).then((r) => r.json());
    assert.equal(syncRes.serverRev, 3);

    // 3. Query GET /v1/device-brief
    const brief = await fetch(`${baseUrl}/v1/device-brief?limit=10`, {
      headers: { Authorization: `Bearer ${tokenA}` },
    }).then((r) => r.json());

    assert.equal(brief.ok, true);
    assert.equal(brief.serverRev, 3);
    assert.deepEqual(brief.stats, {
      totalPending: 4,
      overdue: 1,
      dueToday: 1,
      due3d: 2,
    });
    assert.equal(brief.todos.length, 4);
    assert.equal(brief.todos[0].id, 'hw-cx-work-1001');
    assert.equal(brief.todos[0].overdue, true);
    assert.equal(brief.todos[0].source, 'chaoxing');
    assert.equal(brief.todos[0].meta, '学习通·复变函数');

    assert.equal(brief.todos[1].id, 'hw-101-202');
    assert.equal(brief.todos[1].overdue, false);
    assert.equal(brief.todos[1].meta, '雨课堂·大学物理');

    assert.equal(brief.todos[2].id, 'man-abc123');
    assert.equal(brief.todos[2].priority, 'high');
    assert.equal(brief.todos[2].meta, '自建·英语');
    assert.equal(brief.todos[2].isPlatform, false);

    assert.equal(brief.todos[3].id, 'man-nodue');
    assert.equal(brief.todos[3].dueAtMs, null);

    // 3b. A newer secondary device uploading an empty snapshot must NOT wipe platform todos
    const emptyPutRes = await fetch(`${baseUrl}/v1/devices/android-empty-02`, {
      method: 'PUT',
      headers: {
        Authorization: `Bearer ${tokenA}`,
        'Content-Type': 'application/json',
      },
      body: JSON.stringify({
        contractVersion: 2,
        pushToken: 'android-empty-token',
        pushEnabled: false,
        sessions: {},
        term: 202601,
        universityId: 3214,
        todos: [],
        localState: { done: [] },
        snapshotUpdatedAt: nowMs + 60_000,
      }),
    });
    assert.equal(emptyPutRes.status, 200);
    const briefAfterEmpty = await fetch(`${baseUrl}/v1/device-brief?limit=10`, {
      headers: { Authorization: `Bearer ${tokenA}` },
    }).then((r) => r.json());
    assert.equal(briefAfterEmpty.stats.totalPending, 4);
    assert.equal(briefAfterEmpty.todos[0].id, 'hw-cx-work-1001');

    // 3c. Exams whose time has passed are treated as completed (not overdue); in-progress exams stay pending without overdue
    const examPutRes = await fetch(`${baseUrl}/v1/devices/harmony-01`, {
      method: 'PUT',
      headers: {
        Authorization: `Bearer ${tokenA}`,
        'Content-Type': 'application/json',
      },
      body: JSON.stringify({
        contractVersion: 2,
        pushToken: 'test-device-push-token',
        pushEnabled: false,
        sessions: {},
        term: 202601,
        universityId: 3214,
        todos: [
          {
            id: 'exam-jw-passed',
            kind: 3,
            status: 1, // snapshot hasn't synced status=3 yet, but endAt is in the past
            title: '概率论与数理统计B · 期末考试',
            courseName: '概率论与数理统计B',
            dueAt: nowMs - 3 * 3600_000,
            endAt: nowMs - 1 * 3600_000,
          },
          {
            id: 'exam-jw-ongoing',
            kind: 3,
            status: 1, // currently taking exam: dueAt < now < endAt -> still visible, NOT overdue
            title: '大学物理BⅡ · 期末考试',
            courseName: '大学物理BⅡ',
            dueAt: nowMs - 1800_000,
            endAt: nowMs + 5400_000,
          },
          {
            id: 'hw-cx-work-1001',
            kind: 0,
            status: 0,
            title: '复变函数第五章作业',
            source: 'chaoxing',
            courseName: '复变函数',
            dueAt: nowMs - 3600_000,
          },
        ],
        localState: { done: [] },
        snapshotUpdatedAt: nowMs + 120_000,
      }),
    });
    assert.equal(examPutRes.status, 200);
    const briefAfterExams = await fetch(`${baseUrl}/v1/device-brief?limit=10`, {
      headers: { Authorization: `Bearer ${tokenA}` },
    }).then((r) => r.json());
    assert.equal(briefAfterExams.todos.some((t) => t.id === 'exam-jw-passed'), false);
    const ongoingExam = briefAfterExams.todos.find((t) => t.id === 'exam-jw-ongoing');
    assert.ok(ongoingExam);
    assert.equal(ongoingExam.overdue, false);
    assert.equal(ongoingExam.isExam, true);
    assert.equal(ongoingExam.endAtMs, nowMs + 5400_000);
    // Only hw-cx-work-1001 should count as overdue
    assert.equal(briefAfterExams.stats.overdue, 1);

    // 4. Test pair-code + pair-exchange with platform: esp32
    const reg = await fetch(`${baseUrl}/v1/auth/register`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: 'espuser', password: 'StrongPassword123!' }),
    }).then((r) => r.json());
    assert.ok(reg.token);

    const pair = await fetch(`${baseUrl}/v1/auth/pair-code`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${reg.token}` },
    }).then((r) => r.json());
    assert.ok(pair.pairCode);

    const ex = await fetch(`${baseUrl}/v1/auth/pair-exchange`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        pairCode: pair.pairCode,
        deviceId: 'esp32-rlcd-aabbcc',
        deviceName: 'ESP32-S3-RLCD',
        platform: 'esp32',
        appVersion: '1.1.0',
      }),
    }).then((r) => r.json());
    assert.ok(ex.token);
    assert.equal(ex.device.platform, 'esp32');
    assert.equal(ex.device.deviceId, 'esp32-rlcd-aabbcc');

    // 5. Test POST /v1/auth/devices/:id/test-notify (offline 409 -> online SSE 200)
    const offRes = await fetch(`${baseUrl}/v1/auth/devices/esp32-rlcd-aabbcc/test-notify`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${reg.token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({ title: '测试推送', body: '离线时应返回 409' }),
    });
    assert.equal(offRes.status, 409);

    const sseCtrl = new AbortController();
    const sseRes = await fetch(`${baseUrl}/v1/events?deviceId=esp32-rlcd-aabbcc`, {
      headers: { Authorization: `Bearer ${ex.token}`, 'X-Device-Id': 'esp32-rlcd-aabbcc' },
      signal: sseCtrl.signal,
    });
    assert.equal(sseRes.status, 200);
    const reader = sseRes.body.getReader();
    const firstChunk = await reader.read();
    assert.ok(Buffer.from(firstChunk.value).toString('utf8').includes('event: connected'));

    const onRes = await fetch(`${baseUrl}/v1/auth/devices/esp32-rlcd-aabbcc/test-notify`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${reg.token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({ title: '实时测试推送', body: 'ESP32 收到了吗' }),
    });
    assert.equal(onRes.status, 200);
    const onJson = await onRes.json();
    assert.equal(onJson.ok, true);
    assert.equal(onJson.delivered, 1);

    const notifChunk = await reader.read();
    const notifText = Buffer.from(notifChunk.value).toString('utf8');
    assert.ok(notifText.includes('event: notification'));
    assert.ok(notifText.includes('实时测试推送'));
    sseCtrl.abort();

    // 6. Test GET /v1/device-schedule expands cloud schedule|periods-bundle with overrides
    const schedSyncRes = await fetch(`${baseUrl}/v1/sync`, {
      method: 'POST',
      headers: {
        Authorization: `Bearer ${ex.token}`,
        'X-Device-Id': 'esp32-rlcd-aabbcc',
        'Content-Type': 'application/json',
      },
      body: JSON.stringify({
        protocol: 1,
        cursorRev: 0,
        changes: [
          {
            kind: 'schedule',
            id: 'periods-bundle',
            baseRev: 0,
            updatedAtMs: nowMs,
            deleted: false,
            payload: {
              termStartDate: '2026-08-31',
              totalWeeks: 20,
              periods: [
                { period: 1, startTime: '08:00', endTime: '08:45' },
                { period: 2, startTime: '08:55', endTime: '09:40' },
              ],
              items: [
                {
                  id: 'cls-1',
                  name: '信号与系统',
                  weekday: 1,
                  startPeriod: 1,
                  endPeriod: 2,
                  startWeek: 1,
                  endWeek: 20,
                  weekParity: 'Every',
                  startTime: '08:00',
                  endTime: '09:40',
                  location: '明德楼B107',
                },
              ],
              overrides: [],
            },
          },
        ],
      }),
    });
    assert.equal(schedSyncRes.status, 200);
    const devSched = await fetch(`${baseUrl}/v1/device-schedule?past=0&days=14&limit=50`, {
      headers: { Authorization: `Bearer ${ex.token}` },
    }).then((r) => r.json());
    assert.equal(devSched.ok, true);
    assert.equal(devSched.termStartDate, '2026-08-31');
    assert.ok(devSched.items.length >= 1);
    assert.equal(devSched.items[0].title, '信号与系统');
    assert.equal(devSched.items[0].start, '08:00');
    assert.equal(devSched.items[0].end, '09:40');
    assert.equal(devSched.items[0].location, '明德楼B107');
  } finally {
    await new Promise((resolve) => server.close(resolve));
    db.close();
  }
});
