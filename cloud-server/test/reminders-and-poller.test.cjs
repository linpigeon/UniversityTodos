'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const crypto = require('node:crypto');

const { openDatabase } = require('../src/db.cjs');
const { SyncStore } = require('../src/sync-store.cjs');
const { PushStore } = require('../src/push-store.cjs');
const { Poller } = require('../src/poller.cjs');
const { collectReminders, chinaTimestamp, toSyncTargetId } = require('../src/reminders.cjs');
const { parseChaoxingTasks, parsePigaiTasks } = require('../src/platforms.cjs');
const { parseElectricityRooms, parseWaterBills } = require('../src/utilities.cjs');
const { createServiceAccountJwt, HuaweiPushClient } = require('../src/huawei-push.cjs');

test('toSyncTargetId maps polled platform IDs to unified cloud-sync IDs', () => {
  assert.equal(toSyncTargetId('chaoxing:work:12345'), 'hw-cx-work-12345');
  assert.equal(toSyncTargetId('chaoxing:exam:67890'), 'hw-cx-exam-67890');
  assert.equal(toSyncTargetId('pigai:9876'), 'hw-pg-9876');
  assert.equal(toSyncTargetId('ykt:555:19:777'), 'hw-555-777');
});

test('SyncStore overlay cancels reminders when another device checks off todo, and adds Windows manual todos', async () => {
  const key = crypto.randomBytes(32);
  const db = openDatabase(':memory:');
  const syncStore = new SyncStore(db);
  const pushStore = new PushStore(db, key);

  const now = chinaTimestamp(2026, 9, 10, 14, 0); // 2026-09-10 14:00 UTC+8
  const dueSoonAt = now + 60 * 60000; // 15:00 截止 -> 提前 60 分钟即 14:00 触发

  try {
    // 鸿蒙端在 13:00 上传了旧快照（包含未完成的 hw-cx-work-101 与未修改的 man-old）
    pushStore.upsertDevice('lin', 'harmony-1', {
      contractVersion: 2,
      pushToken: 'huawei-tok-1',
      sessions: { chaoxing: 'cx=cookie' },
      term: 202601,
      universityId: 3214,
      termStartDate: '2026-08-31',
      reminders: {
        notifyOnNewHomework: true,
        notifyDueSoon: true,
        dueSoonMinutes: 60,
        notifyOverdue: false,
        overdueDigestTime: '08:00',
        classReminderMinutes: 0,
      },
      todos: [
        { id: 'hw-cx-work-101', title: '高数第一章作业', dueAt: dueSoonAt },
        { id: 'man-old', title: '旧自建待办', dueAt: dueSoonAt },
      ],
      localState: { done: [], readAnnouncements: [], starred: [], inMyDay: [] },
    }, now - 3600_000);

    // Windows 端在 13:30 通过云同步：
    // 1. 把 hw-cx-work-101 标为已完成
    // 2. 把 man-old 删除
    // 3. 新建了一个自建待办 man-win-new（14:05 提醒）
    // 4. 把新抓取的 chaoxing:work:202 (hw-cx-work-202) 也标记为已完成
    syncStore.sync('lin', 'win-pc-1', 0, [
      {
        kind: 'local_flag',
        id: 'done:hw-cx-work-101',
        baseRev: 0,
        updatedAtMs: now - 1800_000,
        deleted: false,
        payload: { enabled: true },
      },
      {
        kind: 'local_flag',
        id: 'done:hw-cx-work-202',
        baseRev: 0,
        updatedAtMs: now - 1800_000,
        deleted: false,
        payload: { enabled: true },
      },
      {
        kind: 'manual_todo',
        id: 'man-old',
        baseRev: 0,
        updatedAtMs: now - 1800_000,
        deleted: true,
        payload: null,
      },
      {
        kind: 'manual_todo',
        id: 'man-win-new',
        baseRev: 0,
        updatedAtMs: now - 1800_000,
        deleted: false,
        payload: {
          title: '电脑端新建的答辩提醒',
          dueAtMs: dueSoonAt,
          remindAtMs: now + 5 * 60000,
          priority: 'urgent',
          tags: ['答辩'],
          note: '',
        },
      },
    ], now - 1800_000);

    // 预先建立学习通基线（含 work:101），然后下一轮出现 work:202（已在云同步勾选完成）和 work:203（未完成）
    let pollRound = 0;
    const sentItems = [];
    const poller = new Poller(
      pushStore,
      {
        fetch: async (source) => {
          if (source !== 'chaoxing') return [];
          pollRound += 1;
          if (pollRound === 1) {
            return [{ id: 'chaoxing:work:101', title: '高数第一章作业', subject: '高数' }];
          }
          return [
            { id: 'chaoxing:work:101', title: '高数第一章作业', subject: '高数' },
            { id: 'chaoxing:work:202', title: '已在电脑做完的作业', subject: '英语' },
            { id: 'chaoxing:work:203', title: '真正的新作业', subject: '大物' },
          ];
        },
        fetchElectricity: async () => [],
        fetchWaterBills: async () => [],
      },
      {
        sendNewHomework: async (_token, items) => {
          sentItems.push(...items);
          return { sentIds: items.map((i) => i.id), failedIds: [], error: '', invalidToken: false };
        },
      },
      { syncStore, now: () => now }
    );

    // 第一轮建立作业基线 + 发送提醒
    await poller.pollDevice('lin', 'harmony-1');
    const reminderIds = sentItems.map((i) => i.id);
    // hw-cx-work-101 已被 Windows 勾掉 -> 不发！
    assert.equal(reminderIds.some((id) => id.includes('hw-cx-work-101')), false);
    // man-old 已被 Windows 删除 -> 不发！
    assert.equal(reminderIds.some((id) => id.includes('man-old')), false);
    // man-win-new 是 Windows 新建的 -> 即使鸿蒙没打开上报，依然自动推送！
    assert.equal(reminderIds.some((id) => id.includes('man-win-new')), true);

    // 第二轮出现两条新学习通作业：202 已在云同步完成应过滤，203 应推送
    sentItems.length = 0;
    await poller.pollDevice('lin', 'harmony-1');
    assert.deepEqual(sentItems.map((i) => i.id), ['chaoxing:work:203']);
  } finally {
    db.close();
  }
});

test('collectReminders picks up updated schedule periods from SyncStore overlay', () => {
  const now = chinaTimestamp(2026, 9, 7, 8, 20); // 2026-09-07 周一第 2 周 08:20
  const device = {
    updatedAt: now - 10_000,
    term: 202601,
    termStartDate: '2026-08-31',
    reminders: { notifyDueSoon: false, notifyOverdue: false, classReminderMinutes: 15 },
    todos: [],
    localState: { done: [] },
    reminderState: { sent: {} },
    schedule: {
      schemaVersion: 1,
      items: [
        { id: 'c1', name: '操作系统', location: '教学楼A101', weekday: 1, startPeriod: 1, endPeriod: 2, startWeek: 1, endWeek: 16, startTime: '08:00', endTime: '09:35', term: 202601, weekParity: 0 },
      ],
      periods: [
        { period: 1, startTime: '08:00', endTime: '08:45' },
        { period: 2, startTime: '08:55', endTime: '09:40' },
      ],
    },
  };
  // 云同步中把第 1 节改成了 08:30 上课（提前 15 分钟 = 08:15，在 08:20 的补发窗口内）
  const overlay = {
    doneFlags: new Map(),
    manualTodos: new Map(),
    schedule: {
      updatedAtMs: now - 1000,
      termStartDate: '2026-08-31',
      periods: [
        { period: 1, startTime: '08:30', endTime: '09:15' },
        { period: 2, startTime: '09:25', endTime: '10:10' },
      ],
    },
  };
  const items = collectReminders(device, now, overlay);
  assert.equal(items.some((i) => i.kind === 'classStart' && i.title === '操作系统'), true);
});

test('Platform/Utility parsers and HuaweiPushClient JWT & invalidToken handling work correctly', async () => {
  // 学习通与批改网解析
  const cxHtml = '<ul><li data="/mtaskmsgspecial?taskrefId=901"><div aria-label="作业名称：实验1；作业状态：未交；所属课程：《计算机网络》；剩余时间：2天3小时"></div></li></ul>';
  const cxItems = parseChaoxingTasks(cxHtml, false, 1000);
  assert.equal(cxItems.length, 1);
  assert.equal(cxItems[0].id, 'chaoxing:work:901');

  const pgHtml = '<ul class="reItemS"><li>1</li><li><a href="?c=v2&a=write&rid=501">Essay 1</a></li><li>status</li><li>大学英语</li><li>英语写作,</li><li>2026-10-01 23:59</li></ul>';
  const pgItems = parsePigaiTasks(pgHtml);
  assert.equal(pgItems.length, 1);
  assert.equal(pgItems[0].id, 'pigai:501');

  // 电费与水费解析
  const elecJson = JSON.stringify({
    code_: 0,
    body: JSON.stringify({
      roomlist: [{ roomfullname: '松园1栋201', roomverify: 'R201', detaillist: [{ odd: '12.5', use: '88', status: '1' }] }],
    }),
  });
  const rooms = parseElectricityRooms(elecJson);
  assert.equal(rooms.length, 1);
  assert.equal(rooms[0].odd, 12.5);

  const waterHtml = '<table><tr><td>12</td><td>201</td><td>冷水</td><td>2026-08-01</td><td>2026-08-31</td><td>4.5</td><td>13.5</td></tr></table>';
  const bills = parseWaterBills(waterHtml);
  assert.equal(bills.length, 1);
  assert.equal(bills[0].fee, 13.5);

  // Huawei Push Kit PS256 JWT + 80300007 Token 失效识别
  const { privateKey } = crypto.generateKeyPairSync('rsa', { modulusLength: 2048 });
  const pem = privateKey.export({ type: 'pkcs8', format: 'pem' }).toString();
  const sa = { project_id: 'proj-1', key_id: 'kid-1', private_key: pem, sub_account: 'sub-1' };
  const jwt = createServiceAccountJwt(sa, 1797137000000);
  assert.equal(jwt.split('.').length, 3);

  const client = new HuaweiPushClient(sa, {
    maxRetries: 0,
    fetch: async () => new Response(JSON.stringify({ code: '80300007', msg: 'invalid token' }), { status: 200 }),
  });
  const res = await client.sendNewHomework('bad-tok', [{ id: 'ykt:1:19:1', title: '测试', subject: '高数' }]);
  assert.equal(res.invalidToken, true);
  assert.deepEqual(res.failedIds, ['ykt:1:19:1']);
});
