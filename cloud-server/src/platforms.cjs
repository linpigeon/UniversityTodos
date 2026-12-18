'use strict';

function decodeHtml(value) {
  const entities = { amp: '&', lt: '<', gt: '>', quot: '"', apos: "'", nbsp: ' ' };
  return value.replace(/&(#x[0-9a-fA-F]+|#\d+|amp|lt|gt|quot|apos|nbsp);/g, (whole, entity) => {
    if (entity.startsWith('#x')) return String.fromCharCode(parseInt(entity.slice(2), 16));
    if (entity.startsWith('#')) return String.fromCharCode(Number(entity.slice(1)));
    return entities[entity] || whole;
  });
}

function cleanHtml(value) {
  return decodeHtml(String(value || '').replace(/<[^>]+>/g, ' ')).replace(/\s+/g, ' ').trim();
}

function normalizeCookieHeader(cookie) {
  return String(cookie).replace(/[\x00-\x20\x7f]/g, '').split('').map((character) =>
    character.charCodeAt(0) <= 0xff ? character : encodeURIComponent(character)
  ).join('');
}

function flexibleNumber(value) {
  if (value === undefined || value === null) return null;
  const number = Number(value);
  if (Number.isFinite(number)) return number;
  const parsed = Date.parse(String(value).includes('T') ? String(value) : `${String(value).replace(' ', 'T')}+08:00`);
  return Number.isNaN(parsed) ? null : parsed;
}

function queryParameter(url, name) {
  const match = String(url).match(new RegExp(`[?&]${name}=([^&]*)`));
  return match ? decodeURIComponent(match[1]) : '';
}

function segment(text, startMarker, endMarkers) {
  const start = text.indexOf(startMarker);
  if (start < 0) return '';
  const from = start + startMarker.length;
  let end = text.length;
  for (const marker of endMarkers) {
    const candidate = text.indexOf(marker, from);
    if (candidate >= 0 && candidate < end) end = candidate;
  }
  return cleanHtml(text.substring(from, end).replace(/^[：:]/, '').replace(/[;；]\s*$/, ''));
}

function relativeMilliseconds(value) {
  const days = value.match(/(\d+)天/);
  const hours = value.match(/(\d+)小时/);
  const minutes = value.match(/(\d+)分钟/);
  const total = (days ? Number(days[1]) : 0) * 86400000 +
    (hours ? Number(hours[1]) : 0) * 3600000 + (minutes ? Number(minutes[1]) : 0) * 60000;
  return total > 0 ? total : null;
}

function parseChaoxingTasks(html, isExam, anchor) {
  if (html.includes('<title>登录</title>') || html.includes('passport2.chaoxing.com/login')) {
    throw new Error('学习通登录态已失效，请在客户端重新登录');
  }
  const result = [];
  let recognizedRows = 0;
  const rows = /<li[^>]*data="([^"]+)"[^>]*>([\s\S]*?)<\/li>/g;
  let row = rows.exec(html);
  while (row !== null) {
    const url = decodeHtml(row[1]);
    const labelMatch = row[2].match(/aria-label=["']([\s\S]*?)["']/);
    if (labelMatch && ((isExam && url.includes('/task-exam?')) || (!isExam && url.includes('/mtaskmsgspecial')))) {
      recognizedRows++;
      const label = decodeHtml(labelMatch[1]);
      const title = isExam
        ? segment(label, '考试名称', ['考试状态', '剩余时间'])
        : segment(label, '作业名称', ['作业状态', '所属课程', '剩余时间']);
      const status = isExam
        ? segment(label, '考试状态', ['剩余时间'])
        : segment(label, '作业状态', ['所属课程', '剩余时间']);
      const course = isExam ? title : segment(label, '所属课程', ['剩余时间']).replace(/^[《]/, '').replace(/[》]$/, '');
      const taskId = queryParameter(url, 'taskrefId');
      if (!title || !taskId) throw new Error(`${isExam ? '考试' : '作业'}条目格式无法识别`);
      if (!['已批阅', '已完成', '已结束'].includes(status)) {
        const remaining = relativeMilliseconds(segment(label, '剩余时间', []));
        result.push({
          id: `chaoxing:${isExam ? 'exam' : 'work'}:${taskId}`,
          title,
          courseName: course,
          subject: course,
          dueAt: remaining ? anchor + remaining : null,
          sourceUrl: url.startsWith('http') ? url : `https://mooc1-api.chaoxing.com${url}`,
        });
      }
    }
    row = rows.exec(html);
  }
  const emptyPage = /(暂无|没有|全部完成)[^。！？]{0,30}(作业|考试|任务|数据|事项)|全部(作业|考试|任务)已完成/.test(cleanHtml(html));
  if (recognizedRows === 0 && !emptyPage) throw new Error(`${isExam ? '考试' : '作业'}页面格式无法识别`);
  return result;
}

function parseBeijingDate(value) {
  const match = value.match(/(\d{4})-(\d{2})-(\d{2})\s+(\d{2}):(\d{2})/);
  if (!match) return null;
  return Date.UTC(Number(match[1]), Number(match[2]) - 1, Number(match[3]), Number(match[4]) - 8, Number(match[5]));
}

function parsePigaiTasks(html) {
  if (html.includes('请先登录')) throw new Error('批改网登录态已失效，请在客户端重新登录');
  const result = [];
  let recognizedRows = 0;
  const rows = /<ul[^>]*class=["']reItemS["'][^>]*>([\s\S]*?)<\/ul>/g;
  let row = rows.exec(html);
  while (row !== null) {
    recognizedRows++;
    const block = row[1];
    const ridMatch = block.match(/[?&]c=v2&a=write&rid=(\d+)/);
    const titleMatch = block.match(/<a[^>]*href=["'][^"']*rid=\d+[^"']*["'][^>]*>([\s\S]*?)<\/a>/);
    if (ridMatch && titleMatch) {
      const columns = [];
      const columnPattern = /<li[^>]*>([\s\S]*?)<\/li>/g;
      let column = columnPattern.exec(block);
      while (column !== null) {
        columns.push(cleanHtml(column[1]));
        column = columnPattern.exec(block);
      }
      const title = cleanHtml(titleMatch[1]);
      if (title) {
        result.push({
          id: `pigai:${ridMatch[1]}`,
          title,
          courseName: columns[3] || '批改网',
          subject: columns[4] ? columns[4].replace(/[,，]$/, '') : (columns[3] || '批改网'),
          dueAt: columns.length > 5 ? parseBeijingDate(columns[5]) : null,
          sourceUrl: `https://www.pigai.org/index.php?c=v2&a=write&rid=${ridMatch[1]}`,
        });
      }
    }
    row = rows.exec(html);
  }
  const text = cleanHtml(html);
  const emptyPage = /(暂无|没有|全部完成|已完成全部)/.test(text) && /(作文|作业|写作|任务)/.test(text);
  if (recognizedRows !== result.length || (recognizedRows === 0 && !emptyPage)) {
    throw new Error('批改网页面格式无法识别');
  }
  return result;
}

const MAX_RESPONSE_BYTES = 8 * 1024 * 1024;

async function readResponseText(response, maxBytes = MAX_RESPONSE_BYTES, oversizeMessage = '平台响应过大') {
  const headerLength = response.headers && typeof response.headers.get === 'function'
    ? Number(response.headers.get('content-length'))
    : NaN;
  if (Number.isFinite(headerLength) && headerLength > maxBytes) {
    if (response.body && typeof response.body.cancel === 'function') {
      await response.body.cancel().catch(() => {});
    }
    throw new Error(oversizeMessage);
  }
  if (response.body && typeof response.body.getReader === 'function') {
    const reader = response.body.getReader();
    const chunks = [];
    let total = 0;
    try {
      while (true) {
        const { done, value } = await reader.read();
        if (done) break;
        if (!value) continue;
        total += value.byteLength;
        if (total > maxBytes) {
          await reader.cancel().catch(() => {});
          throw new Error(oversizeMessage);
        }
        chunks.push(Buffer.from(value.buffer, value.byteOffset, value.byteLength));
      }
    } finally {
      if (typeof reader.releaseLock === 'function') {
        try { reader.releaseLock(); } catch (_) {}
      }
    }
    return Buffer.concat(chunks, total).toString('utf8');
  }
  const text = await response.text();
  if (Buffer.byteLength(text, 'utf8') > maxBytes) {
    throw new Error(oversizeMessage);
  }
  return text;
}

class PlatformClient {
  constructor(fetchImpl = globalThis.fetch) {
    this.fetchImpl = fetchImpl;
  }

  async request(url, cookie, referer, headers = {}) {
    const response = await this.fetchImpl(url, {
      headers: {
        'User-Agent': 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/131.0.0.0 Safari/537.36',
        Referer: referer,
        Cookie: normalizeCookieHeader(cookie),
        Accept: 'application/json, text/plain, text/html, */*',
        ...headers,
      },
      signal: AbortSignal.timeout(45000),
    });
    const responseUrl = typeof response.url === 'string' ? response.url : '';
    if (responseUrl.includes('passport2.chaoxing.com/login') ||
      responseUrl.includes('pigai.org/?c=v2&a=login')) {
      if (response.body && typeof response.body.cancel === 'function') {
        await response.body.cancel().catch(() => {});
      }
      throw new Error('平台登录态已失效，请在客户端重新登录');
    }
    const text = await readResponseText(response, MAX_RESPONSE_BYTES, '平台响应过大');
    if (response.status === 401 || text.includes('Cookie has no sessionid')) {
      throw new Error('平台登录态已失效，请在客户端重新登录');
    }
    if (!response.ok) throw new Error(`平台请求失败（HTTP ${response.status}）`);
    let data;
    try {
      data = JSON.parse(text);
    } catch (_) {
      return text;
    }
    if (data && typeof data === 'object' && !Array.isArray(data)) {
      const code = data.errcode ?? data.error_code ?? data.errorcode;
      const numericCode = code === undefined || code === null || code === '' ? NaN : Number(code);
      if (numericCode === 401002 || numericCode === 401) {
        throw new Error('平台登录态已失效，请在客户端重新登录');
      }
      if (data.success === false || (code !== undefined && code !== null && code !== 0 && code !== '0')) {
        throw new Error(data.errmsg || data.errormsg || data.msg || data.detail || `平台接口错误（${code}）`);
      }
    }
    return text;
  }

  async fetch(source, cookie, settings) {
    if (source === 'ykt') return this.fetchYkt(cookie, settings);
    if (source === 'chaoxing') return this.fetchChaoxing(cookie);
    if (source === 'pigai') {
      const html = await this.request('https://www.pigai.org/index.php?c=write&a=waitComplete&bf=4', cookie, 'https://www.pigai.org/');
      return parsePigaiTasks(html);
    }
    throw new Error('不支持的平台');
  }

  async fetchYkt(cookie, settings) {
    const base = 'https://changjiang.yuketang.cn';
    const headers = { xtbz: 'ykt' };
    const courseText = await this.request(`${base}/v2/api/web/courses/list?identity=2`, cookie, `${base}/`, headers);
    const courseList = JSON.parse(courseText).data?.list;
    if (!Array.isArray(courseList)) throw new Error('雨课堂课程列表返回格式异常');
    const courses = courseList.filter((course) => flexibleNumber(course.term) === settings.term && flexibleNumber(course.classroom_id) !== null);
    try {
      const archiveText = await this.request(`${base}/v2/api/web/classroom_archive`, cookie, `${base}/`, headers);
      const archived = JSON.parse(archiveText).data?.classrooms || [];
      for (const classroom of archived) {
        const id = flexibleNumber(classroom.id);
        if (flexibleNumber(classroom.term) === settings.term && id !== null &&
          !courses.some((course) => flexibleNumber(course.classroom_id) === id)) {
          courses.push({ ...classroom, classroom_id: id });
        }
      }
    } catch (error) {
      if (String(error.message).includes('登录态')) throw error;
    }
    if (courses.length === 0) throw new Error('雨课堂当前学期接口返回 0 门课程，已保留原基线');
    const items = [];
    for (const course of courses) {
      const classroomId = flexibleNumber(course.classroom_id);
      const text = await this.request(
        `${base}/v2/api/web/logs/learn/${classroomId}?actype=-1&page=0&offset=500&sort=-1&term=latest&uv_id=${settings.universityId}`,
        cookie, `${base}/`, headers
      );
      const activities = JSON.parse(text).data?.activities;
      if (!Array.isArray(activities)) throw new Error(`${course.name || '雨课堂课程'}学习日志返回格式异常`);
      for (const activity of activities) {
        if (activity.type !== 5 && activity.type !== 19) continue;
        const leafId = activity.type === 5 ? flexibleNumber(activity.courseware_id) : flexibleNumber(activity.content?.leaf_id);
        const title = cleanHtml(activity.title);
        if (!leafId || !title) continue;
        items.push({
          id: `ykt:${classroomId}:${activity.type}:${leafId}`,
          title,
          courseName: course.name || '雨课堂课程',
          subject: course.course?.name || course.name || '雨课堂课程',
          dueAt: flexibleNumber(activity.content?.score_d),
          sourceUrl: activity.type === 5
            ? `${base}/v2/web/exam/${classroomId}/${leafId}`
            : `${base}/v2/web/exercise/${classroomId}/${flexibleNumber(activity.content?.leaf_type_id) || leafId}/${flexibleNumber(activity.content?.sku_id) || 0}`,
        });
      }
    }
    return items;
  }

  async fetchChaoxing(cookie) {
    const base = 'https://mooc1-api.chaoxing.com';
    const work = await this.request(`${base}/work/stu-work`, cookie, `${base}/`);
    const exams = await this.request(`${base}/exam-ans/exam/phone/examcode`, cookie, `${base}/`);
    const anchor = Date.now();
    return parseChaoxingTasks(work, false, anchor).concat(parseChaoxingTasks(exams, true, anchor));
  }
}

module.exports = {
  PlatformClient,
  cleanHtml,
  normalizeCookieHeader,
  parseChaoxingTasks,
  parsePigaiTasks,
  readResponseText,
  MAX_RESPONSE_BYTES,
};
