'use strict';

const { VALID_CHANNEL_TYPES, VALID_PUSH_CATEGORIES, assertWebhookUrlAllowed } = require('./push-dispatcher.cjs');

const PROFILE_NAME_RE = /^[A-Za-z0-9._-]{1,32}$/;
const MAX_CHANNELS_PER_DEVICE = 5;

const TODO_NUMBER_FIELDS = [
  'kind', 'classroomId', 'dueAt', 'deadlineAnchor', 'remainingAtSync', 'publishedAt',
  'status', 'done', 'total', 'score', 'noticeId', 'priority', 'remindAt',
];

const TIME_OF_DAY = /^([01]\d|2[0-3]):[0-5]\d$/;

function badRequest(message) {
  return Object.assign(new Error(message), { statusCode: 400 });
}

function integerInRange(value, minimum, maximum) {
  return Number.isInteger(value) && value >= minimum && value <= maximum;
}

function validateUtility(value) {
  if (value === undefined) return undefined;
  if (!value || typeof value !== 'object' || Array.isArray(value)) {
    throw badRequest('水电配置无效');
  }
  const account = value.electricityAccount === undefined ? '' : String(value.electricityAccount).trim();
  if (account.length > 64) throw badRequest('电费账号过长');
  const threshold = Number(value.electricityLowThreshold ?? 20);
  if (!Number.isFinite(threshold) || threshold < 0 || threshold > 100000) {
    throw badRequest('电费提醒阈值无效');
  }
  for (const key of ['notifyElectricityLowBalance', 'notifyWaterBill']) {
    if (value[key] !== undefined && typeof value[key] !== 'boolean') {
      throw badRequest(`${key} 必须为布尔值`);
    }
  }
  return {
    electricityAccount: account,
    electricityLowThreshold: threshold,
    notifyElectricityLowBalance: value.notifyElectricityLowBalance ?? true,
    notifyWaterBill: value.notifyWaterBill ?? true,
  };
}

function validateReminders(value) {
  if (value === undefined) return undefined;
  if (!value || typeof value !== 'object' || Array.isArray(value)) {
    throw badRequest('提醒配置无效');
  }
  const dueSoonMinutes = Number(value.dueSoonMinutes ?? 60);
  const classReminderMinutes = Number(value.classReminderMinutes ?? 15);
  if (
    !Number.isFinite(dueSoonMinutes) || dueSoonMinutes < 5 || dueSoonMinutes > 1440 ||
    !Number.isFinite(classReminderMinutes) || classReminderMinutes < 0 || classReminderMinutes > 120
  ) {
    throw badRequest('提醒时间配置无效');
  }
  for (const key of ['notifyOnNewHomework', 'notifyDueSoon', 'notifyOverdue']) {
    if (value[key] !== undefined && typeof value[key] !== 'boolean') {
      throw badRequest(`${key} 必须为布尔值`);
    }
  }
  if (value.overdueDigestTime !== undefined && !TIME_OF_DAY.test(value.overdueDigestTime)) {
    throw badRequest('逾期摘要时间无效');
  }
  return {
    notifyOnNewHomework: value.notifyOnNewHomework ?? true,
    notifyDueSoon: value.notifyDueSoon ?? true,
    dueSoonMinutes,
    notifyOverdue: value.notifyOverdue ?? true,
    overdueDigestTime: value.overdueDigestTime || '08:00',
    classReminderMinutes,
  };
}

function validateTodos(value) {
  if (value === undefined || value === null) return [];
  if (!Array.isArray(value) || value.length > 2000) throw badRequest('待办数据无效');
  return value.map((todo) => {
    if (!todo || typeof todo !== 'object' || Array.isArray(todo)) throw badRequest('待办数据无效');
    if (typeof todo.id !== 'string' || todo.id.length === 0 || todo.id.length > 512) throw badRequest('待办数据无效');
    if (typeof todo.title !== 'string' || todo.title.length === 0 || todo.title.length > 1000) throw badRequest('待办数据无效');
    for (const key of TODO_NUMBER_FIELDS) {
      const field = todo[key];
      if (field !== undefined && field !== null && !Number.isFinite(field)) throw badRequest('待办数据无效');
    }
    if (todo.tags !== undefined && (!Array.isArray(todo.tags) || todo.tags.length > 200 ||
      todo.tags.some((tag) => typeof tag !== 'string'))) {
      throw badRequest('待办数据无效');
    }
    return todo;
  });
}

function validateScheduleItem(item) {
  if (!item || typeof item !== 'object' || Array.isArray(item)) throw badRequest('课表数据无效');
  if (typeof item.id !== 'string' || item.id.length === 0 || item.id.length > 512) throw badRequest('课表数据无效');
  if (typeof item.name !== 'string' || item.name.length > 1000) throw badRequest('课表数据无效');
  for (const key of ['teacher', 'location']) {
    if (item[key] !== undefined && (typeof item[key] !== 'string' || item[key].length > 500)) throw badRequest('课表数据无效');
  }
  if (
    !integerInRange(item.weekday, 1, 7) ||
    !integerInRange(item.startPeriod, 1, 30) || !integerInRange(item.endPeriod, 1, 30) ||
    item.startPeriod > item.endPeriod ||
    !integerInRange(item.startWeek, 1, 60) || !integerInRange(item.endWeek, 1, 60) ||
    item.startWeek > item.endWeek
  ) {
    throw badRequest('课表数据无效');
  }
  if (
    typeof item.startTime !== 'string' || !TIME_OF_DAY.test(item.startTime) ||
    typeof item.endTime !== 'string' || !TIME_OF_DAY.test(item.endTime)
  ) {
    throw badRequest('课表数据无效');
  }
  if (item.term !== undefined && item.term !== null && item.term !== 0 && !integerInRange(item.term, 1, 999999)) {
    throw badRequest('课表数据无效');
  }
  if (item.weekParity !== undefined && item.weekParity !== null &&
    ![0, 1, 2, 'Every', 'Odd', 'Even'].includes(item.weekParity)) {
    throw badRequest('课表数据无效');
  }
  return {
    ...item,
    teacher: item.teacher === undefined ? '' : item.teacher,
    location: item.location === undefined ? '' : item.location,
    term: item.term === undefined || item.term === null ? 0 : item.term,
    weekParity: item.weekParity === undefined || item.weekParity === null ? 0 : item.weekParity,
  };
}

function validatePeriod(slot) {
  if (!slot || typeof slot !== 'object' || Array.isArray(slot)) throw badRequest('课表数据无效');
  if (!integerInRange(slot.period, 1, 30)) throw badRequest('课表数据无效');
  if (
    typeof slot.startTime !== 'string' || !TIME_OF_DAY.test(slot.startTime) ||
    typeof slot.endTime !== 'string' || !TIME_OF_DAY.test(slot.endTime)
  ) {
    throw badRequest('课表数据无效');
  }
  return { period: slot.period, startTime: slot.startTime, endTime: slot.endTime };
}

function validateSchedule(value) {
  if (value === undefined || value === null) return { schemaVersion: 1, items: [], periods: [] };
  if (
    !value || typeof value !== 'object' || Array.isArray(value) ||
    !Array.isArray(value.items) || value.items.length > 500 ||
    !Array.isArray(value.periods) || value.periods.length > 30
  ) {
    throw badRequest('课表数据无效');
  }
  return {
    schemaVersion: Number.isInteger(value.schemaVersion) ? value.schemaVersion : 1,
    items: value.items.map(validateScheduleItem),
    periods: value.periods.map(validatePeriod),
  };
}

function validateLocalState(value) {
  const result = { done: [], readAnnouncements: [], starred: [], inMyDay: [] };
  if (value === undefined) return result;
  if (!value || typeof value !== 'object' || Array.isArray(value)) {
    throw badRequest('完成状态无效');
  }
  for (const key of Object.keys(result)) {
    const ids = value[key];
    if (ids === undefined || ids === null) continue;
    if (!Array.isArray(ids) || ids.length > 10000 ||
      ids.some((id) => typeof id !== 'string' || id.length === 0 || id.length > 512)) {
      throw badRequest('完成状态无效');
    }
    result[key] = ids;
  }
  return result;
}

function validateTermStartDate(value) {
  if (value === undefined || value === null) return '';
  if (typeof value !== 'string') return '';
  const text = value.trim();
  if (text.length === 0) return '';
  const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(text);
  if (!match) throw badRequest('学期开始日期无效');
  const year = Number(match[1]);
  const month = Number(match[2]);
  const day = Number(match[3]);
  const date = new Date(Date.UTC(year, month - 1, day));
  if (date.getUTCFullYear() !== year || date.getUTCMonth() !== month - 1 || date.getUTCDate() !== day) {
    throw badRequest('学期开始日期无效');
  }
  return text;
}

function validateContractVersion(value) {
  if (value === undefined || value === null) return 1;
  const version = Number(value);
  if (!Number.isInteger(version) || version < 1 || version > 100) {
    throw badRequest('contractVersion 无效');
  }
  return version;
}

function validateChannels(value, webhookOptions = {}) {
  if (value === undefined || value === null) return undefined;
  if (!Array.isArray(value) || value.length > MAX_CHANNELS_PER_DEVICE) {
    throw badRequest(`channels 必须为数组且最多配置 ${MAX_CHANNELS_PER_DEVICE} 个推送通道`);
  }
  return value.map((item) => {
    if (!item || typeof item !== 'object' || Array.isArray(item)) {
      throw badRequest('推送通道配置无效');
    }
    const type = String(item.type || '').trim().toLowerCase();
    if (!VALID_CHANNEL_TYPES.has(type)) {
      throw badRequest(`不支持的推送通道类型：${type}（支持 webhook / bark / ntfy / gotify / dengdeng / wecom / feishu / dingtalk）`);
    }
    const url = String(item.url || '').trim();
    if (!url || url.length > 1024) {
      throw badRequest('推送通道 url 缺失或过长');
    }
    assertWebhookUrlAllowed(url, webhookOptions);
    const token = item.token === undefined || item.token === null ? '' : String(item.token).trim();
    if (token.length > 512) {
      throw badRequest('推送通道 token 过长');
    }
    const name = item.name === undefined || item.name === null ? '' : String(item.name).trim().slice(0, 40);
    return {
      type,
      url,
      token,
      name,
      enabled: item.enabled !== false,
    };
  });
}

function validatePushProfile(value) {
  if (value === undefined || value === null || String(value).trim() === '') return undefined;
  const clean = String(value).trim();
  if (!PROFILE_NAME_RE.test(clean)) {
    throw badRequest('pushProfile 格式无效（仅支持 1–32 位字母、数字、._-）');
  }
  return clean;
}

function validatePushCategory(value) {
  if (value === undefined || value === null || String(value).trim() === '') return undefined;
  const clean = String(value).trim().toLowerCase();
  if (!VALID_PUSH_CATEGORIES.has(clean)) {
    throw badRequest(`不支持的云推送类别：${clean}（支持 auto / huawei_direct / huawei_relay / android_pull / webhook / sse_only）`);
  }
  return clean;
}

function validateDeviceSettingsPatch(body, webhookOptions = {}) {
  if (!body || typeof body !== 'object' || Array.isArray(body)) {
    throw badRequest('设备推送配置请求体无效');
  }
  const patch = {};
  let hasField = false;

  if (body.pushEnabled !== undefined) {
    if (typeof body.pushEnabled !== 'boolean') {
      throw badRequest('pushEnabled 必须为布尔值');
    }
    patch.pushEnabled = body.pushEnabled;
    hasField = true;
  }
  if (body.pushCategory !== undefined) {
    const cat = validatePushCategory(body.pushCategory);
    if (!cat) {
      throw badRequest('pushCategory 不能为空');
    }
    patch.pushCategory = cat;
    hasField = true;
  }
  if (body.pushProfile !== undefined) {
    if (body.pushProfile === null || String(body.pushProfile).trim() === '') {
      patch.pushProfile = 'default';
    } else {
      patch.pushProfile = validatePushProfile(body.pushProfile);
    }
    hasField = true;
  }
  if (body.enableSseNotifications !== undefined) {
    if (typeof body.enableSseNotifications !== 'boolean') {
      throw badRequest('enableSseNotifications 必须为布尔值');
    }
    patch.enableSseNotifications = body.enableSseNotifications;
    hasField = true;
  }
  if (body.channels !== undefined) {
    patch.channels = validateChannels(body.channels, webhookOptions) || [];
    hasField = true;
  }

  if (!hasField) {
    throw badRequest('请提供至少一项需要更新的推送配置（pushEnabled / pushCategory / pushProfile / enableSseNotifications / channels）');
  }
  return patch;
}

function validateRegistration(body, webhookOptions = {}) {
  if (!body || typeof body !== 'object' || Array.isArray(body)) {
    throw badRequest('注册请求体无效');
  }
  const explicitContractVersion = validateContractVersion(body.contractVersion);
  const channels = validateChannels(body.channels, webhookOptions);
  const pushProfile = validatePushProfile(body.pushProfile);
  const pushCategory = validatePushCategory(body.pushCategory);
  let pushEnabled;
  if (body.pushEnabled !== undefined) {
    if (typeof body.pushEnabled !== 'boolean') {
      throw badRequest('pushEnabled 必须为布尔值');
    }
    pushEnabled = body.pushEnabled;
  }
  const enableSseNotifications = body.enableSseNotifications === undefined
    ? undefined
    : Boolean(body.enableSseNotifications);

  const rawToken = body.pushToken === undefined || body.pushToken === null ? '' : body.pushToken;
  if (typeof rawToken !== 'string' || rawToken.length > 16384) {
    throw badRequest('pushToken 无效');
  }
  const hasActiveChannel = Array.isArray(channels) && channels.some((c) => c.enabled !== false);
  const allowTokenless = pushEnabled === false
    || pushCategory === 'android_pull'
    || pushCategory === 'sse_only'
    || hasActiveChannel
    || (explicitContractVersion >= 3 && enableSseNotifications !== false);
  if (rawToken.length === 0 && !allowTokenless) {
    throw badRequest('pushToken 无效（若不使用华为 Push Kit，请配置 channels 或使用 contractVersion >= 3 启用 SSE 通知）');
  }
  if (!body.sessions || typeof body.sessions !== 'object' || Array.isArray(body.sessions)) {
    throw badRequest('sessions 无效');
  }
  const sessions = {};
  for (const source of ['ykt', 'chaoxing', 'pigai', 'jw', 'water']) {
    const value = body.sessions[source];
    if (value === undefined || value === null || value === '') continue;
    if (typeof value !== 'string' || value.length > 65536) {
      throw badRequest(`${source} 会话无效`);
    }
    sessions[source] = value;
  }
  const term = Number(body.term);
  const universityId = Number(body.universityId);
  if (!Number.isInteger(term) || term < 200001 || term > 210003 ||
    !Number.isInteger(universityId) || universityId < 0) {
    throw badRequest('学期或学校参数无效');
  }
  const hasV3Payload = channels !== undefined || pushProfile !== undefined || pushCategory !== undefined ||
    pushEnabled !== undefined || enableSseNotifications !== undefined;
  const hasV2Payload = body.utility !== undefined || body.reminders !== undefined ||
    body.todos !== undefined || body.schedule !== undefined ||
    body.localState !== undefined || body.termStartDate !== undefined;
  const contractVersion = explicitContractVersion >= 3 || hasV3Payload
    ? Math.max(3, explicitContractVersion)
    : (explicitContractVersion >= 2 || hasV2Payload ? 2 : 1);
  return {
    contractVersion,
    pushEnabled,
    pushCategory,
    pushToken: rawToken,
    pushProfile,
    enableSseNotifications,
    channels,
    sessions,
    term,
    universityId,
    termStartDate: body.termStartDate === undefined ? undefined : validateTermStartDate(body.termStartDate),
    utility: validateUtility(body.utility),
    reminders: body.reminders === undefined ? undefined : validateReminders(body.reminders),
    todos: body.todos === undefined ? undefined : validateTodos(body.todos),
    schedule: body.schedule === undefined ? undefined : validateSchedule(body.schedule),
    localState: body.localState === undefined ? undefined : validateLocalState(body.localState),
  };
}

module.exports = { validateRegistration, validateDeviceSettingsPatch, validatePushCategory };
