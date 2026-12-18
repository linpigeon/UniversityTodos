'use strict';

const { normalizeCookieHeader, cleanHtml, readResponseText, MAX_RESPONSE_BYTES } = require('./platforms.cjs');

const ELECTRICITY_URL = 'https://xqh5.17wanxiao.com/smartWaterAndElectricityService/SWAEServlet';
const WATER_URL = 'https://mapp.zcst.edu.cn/_web/_apps/lightapp/waterCharges/mobile/permit/pc/pub/index.jsp';

function numberValue(value) {
  if (typeof value === 'number') return Number.isFinite(value) ? value : null;
  if (typeof value !== 'string' || !value.trim()) return null;
  const parsed = Number(value.trim());
  return Number.isFinite(parsed) ? parsed : null;
}

function parseRoom(raw, requireDetail) {
  const roomVerify = typeof raw.roomverify === 'string' ? raw.roomverify.trim() : '';
  if (!roomVerify) return null;
  const details = Array.isArray(raw.detaillist) ? raw.detaillist : [];
  if (requireDetail && details.length === 0) return null;
  const source = details[0] || raw;
  const odd = numberValue(source.odd);
  const use = numberValue(source.use);
  const status = numberValue(source.status);
  if (odd === null || use === null || status === null) return null;
  return {
    roomName: typeof raw.roomfullname === 'string' ? raw.roomfullname : '未知房间',
    roomVerify,
    odd,
    use,
    status: Math.round(status),
  };
}

function parseElectricityRooms(response) {
  let outer;
  try {
    outer = JSON.parse(response);
  } catch (_) {
    throw new Error('电费接口响应不是有效 JSON');
  }
  if (!outer || typeof outer !== 'object' || numberValue(outer.code_) !== 0 || typeof outer.body !== 'string') {
    throw new Error(`电费接口返回异常（code_=${outer && outer.code_ !== undefined ? outer.code_ : 'unknown'}）`);
  }
  let inner;
  try {
    inner = JSON.parse(outer.body);
  } catch (_) {
    throw new Error('电费房间数据解析失败');
  }
  if (!inner || typeof inner !== 'object') {
    throw new Error('电费房间数据格式无效');
  }
  if (Array.isArray(inner.roomlist) && inner.roomlist.length > 0) {
    return inner.roomlist.map((room) => parseRoom(room, true)).filter(Boolean);
  }
  const room = parseRoom(inner, false);
  return room ? [room] : [];
}

function parseWaterBills(html) {
  if (html.includes('<title>登录</title>') || html.includes('id="loginForm"')) {
    throw new Error('统一认证登录态已失效，请重新登录');
  }
  const bills = [];
  const rows = /<tr\b[^>]*>([\s\S]*?)<\/tr>/gi;
  let row = rows.exec(html);
  while (row !== null) {
    const cells = [];
    const cellPattern = /<t[dh]\b[^>]*>([\s\S]*?)<\/t[dh]>/gi;
    let cell = cellPattern.exec(row[1]);
    while (cell !== null) {
      cells.push(cleanHtml(cell[1]));
      cell = cellPattern.exec(row[1]);
    }
    if (cells.length >= 7) {
      const sequence = numberValue(cells[0]);
      const usage = numberValue(cells[5]);
      const fee = numberValue(cells[6]);
      if (sequence !== null && usage !== null && fee !== null) {
        bills.push({
          sequence: Math.round(sequence),
          roomNumber: cells[1],
          waterType: cells[2],
          startDate: cells[3],
          endDate: cells[4],
          usage,
          fee,
        });
      }
    }
    row = rows.exec(html);
  }
  if (bills.length === 0) throw new Error('水费页面未读取到账单，请检查登录态或页面结构');
  return bills;
}

function formatTimestamp(nowMs = Date.now()) {
  const china = new Date(nowMs + 8 * 3600000);
  const pad = (value, size) => String(value).padStart(size, '0');
  return `${china.getUTCFullYear()}${pad(china.getUTCMonth() + 1, 2)}${pad(china.getUTCDate(), 2)}` +
    `${pad(china.getUTCHours(), 2)}${pad(china.getUTCMinutes(), 2)}${pad(china.getUTCSeconds(), 2)}${pad(china.getUTCMilliseconds(), 3)}`;
}

class UtilityClient {
  constructor(fetchImpl = globalThis.fetch) {
    this.fetchImpl = fetchImpl;
  }

  async fetchElectricity(account) {
    const param = {
      cmd: 'getbindroom',
      account: account.trim(),
      timestamp: formatTimestamp(),
    };
    const body = [
      `param=${encodeURIComponent(JSON.stringify(param))}`,
      'customercode=1399',
      'method=getbindroom',
      'command=JBSWaterElecService',
    ].join('&');
    const response = await this.fetchImpl(ELECTRICITY_URL, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/x-www-form-urlencoded;charset=UTF-8',
        'User-Agent': 'Mozilla/5.0 (Linux; Android 14) AppleWebKit/537.36 Chrome/127.0.6533.103 Mobile Safari/537.36 Wanxiao/5.8.6',
        Referer: 'https://xqh5.17wanxiao.com/userwaterelecmini/index.html',
        Accept: '*/*',
        'X-Requested-With': 'com.newcapec.mobile.ncp',
      },
      body,
      signal: AbortSignal.timeout(30000),
    });
    const text = await readResponseText(response, MAX_RESPONSE_BYTES, '电费接口响应过大');
    if (!response.ok) throw new Error(`电费接口请求失败（HTTP ${response.status}）`);
    return parseElectricityRooms(text);
  }

  async fetchWaterBills(cookie) {
    const response = await this.fetchImpl(WATER_URL, {
      headers: {
        'User-Agent': 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/131.0.0.0 Safari/537.36',
        Referer: WATER_URL,
        Cookie: normalizeCookieHeader(cookie),
        Accept: 'text/html,application/xhtml+xml,application/json;q=0.9,*/*;q=0.8',
      },
      signal: AbortSignal.timeout(45000),
    });
    if (response.url && response.url.includes('sos.zcst.edu.cn')) {
      if (response.body && typeof response.body.cancel === 'function') {
        await response.body.cancel().catch(() => {});
      }
      throw new Error('统一认证登录态已失效，请重新登录');
    }
    if (response.status === 401 || response.status === 403) {
      if (response.body && typeof response.body.cancel === 'function') {
        await response.body.cancel().catch(() => {});
      }
      throw new Error('统一认证登录态已失效，请重新登录');
    }
    const text = await readResponseText(response, MAX_RESPONSE_BYTES, '水费接口响应过大');
    if (!response.ok) throw new Error(`水费接口请求失败（HTTP ${response.status}）`);
    return parseWaterBills(text);
  }
}

module.exports = { UtilityClient, parseElectricityRooms, parseWaterBills, ELECTRICITY_URL, WATER_URL };
