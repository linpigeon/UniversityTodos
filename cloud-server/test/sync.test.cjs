'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const { openDatabase } = require('../src/db.cjs');
const { SyncStore } = require('../src/sync-store.cjs');
const { parseTokens } = require('../src/auth.cjs');
const { createCloudApp } = require('../src/app.cjs');

async function startSyncOnlyServer(tokensEnv, clockFn, heartbeatMs = 25000) {
  const db = openDatabase(':memory:');
  const syncStore = new SyncStore(db);
  const tokenHashes = parseTokens(tokensEnv);
  const { server } = createCloudApp({
    tokenHashes,
    syncStore,
    enableSync: true,
    enablePush: false,
    enableAdminUi: true,
    heartbeatMs,
    now: clockFn,
  });
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  const addr = server.address();
  return {
    baseUrl: `http://127.0.0.1:${addr.port}`,
    close: async () => {
      await new Promise((resolve) => server.close(resolve));
      db.close();
    },
  };
}

test('healthz, auth, 3-device bidirectional sync, delete tombstone, conflict resolution, and schedule/cards', async () => {
  const tokenA = 'a'.repeat(40);
  const tokenB = 'b'.repeat(40);
  let now = 1_797_137_000_000;
  const srv = await startSyncOnlyServer({ CLOUD_TOKENS: `lin:${tokenA},other:${tokenB}` }, () => now);
  try {
    const hz = await fetch(`${srv.baseUrl}/healthz`).then((r) => r.json());
    assert.equal(hz.ok, true);
    assert.equal(hz.protocol, 1);
    assert.equal(hz.modules.sync, true);
    assert.equal(hz.modules.push, false);

    const unauth = await fetch(`${srv.baseUrl}/v1/health`);
    assert.equal(unauth.status, 401);

    const h = await fetch(`${srv.baseUrl}/v1/health`, {
      headers: { Authorization: `Bearer ${tokenA}` },
    }).then((r) => r.json());
    assert.equal(h.ok, true);
    assert.equal(h.userId, 'lin');
    assert.equal(h.serverRev, 0);

    // Windows 推送自建待办 + 已完成标记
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

    // 鸿蒙首次同步，拉回 Windows 记录并上传新待办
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
    assert.deepEqual(syncHm1.changes[0].payload.tags, ['高数', '考试']);

    // 并发编辑冲突裁决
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

    const androidStale = await fetch(`${srv.baseUrl}/v1/sync`, {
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
            payload: { title: '旧离线版', dueAtMs: null, remindAtMs: null, priority: 'low', tags: [], note: '' },
          },
        ],
      }),
    }).then((r) => r.json());
    assert.equal(androidStale.acks[0].accepted, false);
    assert.equal(androidStale.changes[0].payload.title, '高数期中复习（新版）');

    // 删除墓碑 + 作息表 + Bento 卡片
    now += 2000;
    const syncBundle = await fetch(`${srv.baseUrl}/v1/sync`, {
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
          {
            kind: 'schedule',
            id: 'periods-bundle',
            baseRev: 0,
            updatedAtMs: now,
            deleted: false,
            payload: {
              termStartDate: '2026-08-31',
              periods: [{ period: 1, startTime: '08:00', endTime: '08:45' }],
              periodSchedules: [],
            },
          },
          {
            kind: 'overview_cards',
            id: 'default',
            baseRev: 0,
            updatedAtMs: now,
            deleted: false,
            payload: {
              cards: [{ id: 'c1', kind: 'countdown', title: '期末考试', targetDate: '2026-12-30' }],
            },
          },
        ],
      }),
    }).then((r) => r.json());
    assert.equal(syncBundle.serverRev, 7);

    // 另一用户完全隔离
    const otherSync = await fetch(`${srv.baseUrl}/v1/sync`, {
      method: 'POST',
      headers: {
        Authorization: `Bearer ${tokenB}`,
        'X-Device-Id': 'other-1',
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

test('SSE /v1/events broadcasts sync_update to peer devices and reports online devices in /v1/status', async () => {
  const token = 's'.repeat(40);
  let now = 1_797_137_500_000;
  const srv = await startSyncOnlyServer({ SYNC_TOKEN: token, SYNC_DEFAULT_USER: 'lin' }, () => now);
  const ac = new AbortController();
  try {
    const resp = await fetch(`${srv.baseUrl}/v1/events`, {
      headers: {
        Authorization: `Bearer ${token}`,
        'X-Device-Id': 'harmony-sse-1',
        Accept: 'text/event-stream',
      },
      signal: ac.signal,
    });
    assert.equal(resp.status, 200);
    const reader = resp.body.getReader();
    const decoder = new TextDecoder();

    const firstChunk = await reader.read();
    const firstText = decoder.decode(firstChunk.value);
    assert.match(firstText, /event: connected/);

    // 检查 /v1/status 能看到在线 SSE 设备
    const status = await fetch(`${srv.baseUrl}/v1/status`, {
      headers: { Authorization: `Bearer ${token}` },
    }).then((r) => r.json());
    assert.equal(status.sync.onlineSseDevices.length, 1);
    assert.equal(status.sync.onlineSseDevices[0].deviceId, 'harmony-sse-1');

    // 另一端推送变更
    await fetch(`${srv.baseUrl}/v1/sync`, {
      method: 'POST',
      headers: {
        Authorization: `Bearer ${token}`,
        'X-Device-Id': 'win-pc-2',
        'Content-Type': 'application/json',
      },
      body: JSON.stringify({
        protocol: 1,
        cursorRev: 0,
        changes: [
          {
            kind: 'manual_todo',
            id: 'man-sse-1',
            baseRev: 0,
            updatedAtMs: now,
            deleted: false,
            payload: { title: 'SSE 实时验证', dueAtMs: null, remindAtMs: null, priority: 'normal', tags: [], note: '' },
          },
        ],
      }),
    });

    const secondChunk = await reader.read();
    const secondText = decoder.decode(secondChunk.value);
    assert.match(secondText, /event: sync_update/);
    assert.match(secondText, /"updatedBy":"win-pc-2"/);
  } finally {
    ac.abort();
    await srv.close();
  }
});

test('schedule 完整课表条目/配色/调休/多课表与 overview_cards.appConfig 跨端同步保留完整字段', () => {
  const store = new SyncStore(':memory:');
  try {
    const now = 1_798_100_000_000;
    const pushRes = store.sync('lin', 'win-1', 0, [
      {
        kind: 'schedule',
        id: 'periods-bundle',
        baseRev: 0,
        updatedAtMs: now,
        deleted: false,
        payload: {
          termStartDate: '2026-09-01',
          periods: [
            { period: 1, startTime: '08:00', endTime: '08:45' },
            { period: 2, startTime: '08:55', endTime: '09:40' },
          ],
          periodSchedules: [
            {
              id: 'default',
              name: '标准作息',
              activeWeeks: '',
              activeWeekdays: '',
              locationKeywords: '',
              periods: [
                { period: 1, startTime: '08:00', endTime: '08:45' },
                { period: 2, startTime: '08:55', endTime: '09:40' },
              ],
            },
          ],
          totalWeeks: 18,
          activeTimetableId: 'default',
          items: [
            {
              id: 'manual-c1',
              name: '高等数学',
              teacher: '王老师',
              location: '明德楼 302',
              weekday: 2,
              startPeriod: 1,
              endPeriod: 2,
              startWeek: 1,
              endWeek: 16,
              weekParity: 'Every',
              startTime: '08:00',
              endTime: '09:40',
              term: 202601,
              customColor: '#3B82F6',
              credit: 4,
              note: '带习题册',
            },
          ],
          overrides: [
            {
              id: 'ov-1',
              date: '2026-10-01',
              kind: 'SwapWeekday',
              substituteWeekday: 0,
              note: '国庆放假',
            },
            {
              id: 'ov-2',
              date: '2026-09-15',
              kind: 'CancelCourse',
              scheduleItemId: 'manual-c1',
              substituteWeekday: 0,
              note: '单次停课',
            },
          ],
          timetables: [
            {
              id: 'default',
              name: '主课表',
              term: 202601,
              termStartDate: '2026-09-01',
              totalWeeks: 18,
              items: [
                {
                  id: 'manual-c1',
                  name: '高等数学',
                  weekday: 2,
                  startPeriod: 1,
                  endPeriod: 2,
                  startWeek: 1,
                  endWeek: 16,
                  weekParity: 'Every',
                  startTime: '08:00',
                  endTime: '09:40',
                  term: 202601,
                  customColor: '#3B82F6',
                },
              ],
              overrides: [],
            },
            {
              id: 'tt-minor',
              name: '辅修课表',
              term: 202601,
              totalWeeks: 16,
              items: [],
              overrides: [],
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
          cards: [{ id: 'c1', kind: 'next-class', title: '下节课', value: '', unit: '', subtitle: '', tagText: '', accentKind: 'accent' }],
          widgetMiniCards: ['next-class', 'pending'],
          appConfig: {
            campusProfile: 'zcst',
            themeModeIndex: 1,
            autoRefreshMinutes: 15,
            electricityLowThreshold: 25,
            examCache: {
              LastAcademicYear: 2026,
              LastSemester: 1,
              SyncedAt: '2026-12-27T12:00:00+08:00',
              Items: [
                {
                  AcademicYear: 2026,
                  Semester: 1,
                  CourseName: '模拟电子技术',
                  CourseCode: 'B3221110',
                  ExamName: '2026-2027-1学期期末考试',
                  ExamMethod: '笔试',
                  Location: '博文楼阶梯E303',
                  Campus: '珠海',
                  SeatNumber: '31',
                  StartAt: '2026-12-30T16:30:00',
                  EndAt: '2026-12-30T18:30:00',
                },
              ],
            },
          },
        },
      },
    ], now);

    assert.equal(pushRes.acks.every((a) => a.accepted), true);

    const pullRes = store.sync('lin', 'android-1', 0, [], now + 1000);
    const schedChange = pullRes.changes.find((c) => c.kind === 'schedule');
    assert.ok(schedChange);
    assert.equal(schedChange.payload.totalWeeks, 18);
    assert.equal(schedChange.payload.activeTimetableId, 'default');
    assert.equal(schedChange.payload.items.length, 1);
    assert.equal(schedChange.payload.items[0].name, '高等数学');
    assert.equal(schedChange.payload.items[0].customColor, '#3B82F6');
    assert.equal(schedChange.payload.items[0].credit, 4);
    assert.equal(schedChange.payload.overrides.length, 2);
    assert.equal(schedChange.payload.overrides[0].kind, 'SwapWeekday');
    assert.equal(schedChange.payload.timetables.length, 2);
    assert.equal(schedChange.payload.timetables[1].name, '辅修课表');

    const cfgChange = pullRes.changes.find((c) => c.kind === 'overview_cards');
    assert.ok(cfgChange);
    assert.deepEqual(cfgChange.payload.widgetMiniCards, ['next-class', 'pending']);
    assert.equal(cfgChange.payload.appConfig.campusProfile, 'zcst');
    assert.equal(cfgChange.payload.appConfig.themeModeIndex, 1);
    assert.equal(cfgChange.payload.appConfig.electricityLowThreshold, 25);
    assert.ok(cfgChange.payload.appConfig.examCache);
    assert.equal(cfgChange.payload.appConfig.examCache.lastAcademicYear, 2026);
    assert.equal(cfgChange.payload.appConfig.examCache.items.length, 1);
    assert.equal(cfgChange.payload.appConfig.examCache.items[0].courseName, '模拟电子技术');
    assert.equal(cfgChange.payload.appConfig.examCache.items[0].seatNumber, '31');
  } finally {
    store.close();
  }
});

test('SyncStore preserves optional location and endAtMs on manual_todo payloads', () => {
  const store = new SyncStore(':memory:');
  try {
    const now = 1767000000000;
    const pushRes = store.sync('lin', 'win-1', 0, [
      {
        kind: 'manual_todo',
        id: 'man-wechat-loc-1',
        baseRev: 0,
        updatedAtMs: now,
        deleted: false,
        payload: {
          title: '年级大会',
          dueAtMs: now + 3600000,
          endAtMs: now + 7200000,
          remindAtMs: now + 1800000,
          location: '博文楼阶梯E303',
          priority: 'high',
          tags: ['会议'],
          note: '带学生证',
        },
      },
    ], now);

    assert.equal(pushRes.acks.length, 1);
    assert.equal(pushRes.acks[0].accepted, true);

    const pullRes = store.sync('lin', 'android-1', 0, [], now + 1000);
    const todo = pullRes.changes.find((c) => c.id === 'man-wechat-loc-1');
    assert.ok(todo);
    assert.equal(todo.payload.location, '博文楼阶梯E303');
    assert.equal(todo.payload.endAtMs, now + 7200000);
  } finally {
    store.close();
  }
});

test('SyncStore prevents stale empty schedule or period-only updates from wiping existing cloud courses', () => {
  const store = new SyncStore(':memory:');
  try {
    const t0 = 1_798_200_000_000;
    // 1) 设备 A 拉完课表推上云端（含 1 门课，rev=1）
    const p1 = store.sync('lin', 'win-a', 0, [
      {
        kind: 'schedule',
        id: 'periods-bundle',
        baseRev: 0,
        updatedAtMs: t0,
        deleted: false,
        payload: {
          termStartDate: '2026-09-01',
          periods: [{ period: 1, startTime: '08:00', endTime: '08:45' }],
          periodSchedules: [],
          totalWeeks: 20,
          activeTimetableId: 'default',
          items: [
            {
              id: 'c1',
              name: '信号与系统',
              weekday: 2,
              startPeriod: 1,
              endPeriod: 2,
              startWeek: 1,
              endWeek: 16,
              weekParity: 'Every',
              startTime: '08:00',
              endTime: '09:40',
            },
          ],
        },
      },
    ], t0);
    assert.equal(p1.serverRev, 1);

    // 2) 未同步过的设备 B（baseRev=0）改动开学日期并推了空 items: []（时间戳更新）
    const p2 = store.sync('lin', 'android-b', 0, [
      {
        kind: 'schedule',
        id: 'periods-bundle',
        baseRev: 0,
        updatedAtMs: t0 + 5000,
        deleted: false,
        payload: {
          termStartDate: '2026-09-07',
          periods: [{ period: 1, startTime: '08:00', endTime: '08:45' }],
          periodSchedules: [],
          items: [],
        },
      },
    ], t0 + 5000);
    // 服务端合并了新开学日期并保留了设备 A 的课程，同时立即回传给设备 B
    const returnedToB = p2.changes.find((c) => c.kind === 'schedule' && c.id === 'periods-bundle');
    assert.ok(returnedToB, '合并保留课程后的快照必须回传给推送端 B');
    assert.equal(returnedToB.payload.termStartDate, '2026-09-07');
    assert.equal(returnedToB.payload.items.length, 1);
    assert.equal(returnedToB.payload.items[0].name, '信号与系统');

    // 3) 设备 B 仅改作息（不含 items 字段）也必须保留既有课程
    const p3 = store.sync('lin', 'android-b', p2.serverRev, [
      {
        kind: 'schedule',
        id: 'periods-bundle',
        baseRev: p2.serverRev,
        updatedAtMs: t0 + 10000,
        deleted: false,
        payload: {
          termStartDate: '2026-09-07',
          periods: [{ period: 1, startTime: '08:30', endTime: '09:15' }],
          periodSchedules: [],
        },
      },
    ], t0 + 10000);
    const pullCheck = store.sync('lin', 'win-c', 0, [], t0 + 11000);
    const sched = pullCheck.changes.find((c) => c.kind === 'schedule' && c.id === 'periods-bundle');
    assert.equal(sched.payload.periods[0].startTime, '08:30');
    assert.equal(sched.payload.items.length, 1);
    assert.equal(sched.payload.items[0].name, '信号与系统');

    // 4) 已经持有最新 rev 的设备主动清空课表仍被允许
    const p4 = store.sync('lin', 'win-a', p3.serverRev, [
      {
        kind: 'schedule',
        id: 'periods-bundle',
        baseRev: p3.serverRev,
        updatedAtMs: t0 + 20000,
        deleted: false,
        payload: {
          termStartDate: '2026-09-07',
          periods: [{ period: 1, startTime: '08:30', endTime: '09:15' }],
          periodSchedules: [],
          items: [],
        },
      },
    ], t0 + 20000);
    const pullAfterClear = store.sync('lin', 'win-c', p3.serverRev, [], t0 + 21000);
    const cleared = pullAfterClear.changes.find((c) => c.kind === 'schedule' && c.id === 'periods-bundle');
    assert.equal(cleared.payload.items.length, 0);
  } finally {
    store.close();
  }
});
