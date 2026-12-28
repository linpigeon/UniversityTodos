'use strict';

const crypto = require('node:crypto');

const DEVICE_ID_RE = /^[A-Za-z0-9._-]{1,128}$/;

const VALID_PLATFORMS = new Set([
  'windows',
  'android',
  'harmonyos',
  'esp32',
  'ios',
  'macos',
  'linux',
  'web',
  'unknown',
]);

const PLATFORM_PREFIX = {
  windows: 'win',
  android: 'android',
  harmonyos: 'harmony',
  esp32: 'esp32',
  ios: 'ios',
  macos: 'mac',
  linux: 'linux',
  web: 'web',
  unknown: 'dev',
};

const PLATFORM_LABELS = {
  windows: 'Windows 设备',
  android: 'Android 设备',
  harmonyos: 'HarmonyOS 设备',
  esp32: 'ESP32 桌面屏',
  ios: 'iOS 设备',
  macos: 'macOS 设备',
  linux: 'Linux 设备',
  web: 'Web 浏览器',
  unknown: '未知设备',
};

function httpError(statusCode, message) {
  return Object.assign(new Error(message), { statusCode });
}

function cleanText(raw, maxLen) {
  return String(raw || '')
    .replace(/[\r\n\t]+/g, ' ')
    .replace(/\s{2,}/g, ' ')
    .trim()
    .slice(0, maxLen);
}

function stripQuotes(raw) {
  return String(raw || '').trim().replace(/^["']+|["']+$/g, '');
}

function normalizePlatform(raw) {
  const clean = String(raw || '').trim().toLowerCase();
  if (!clean) return '';
  if (clean === 'win' || clean === 'win32' || clean === 'win64' || clean === 'windows') return 'windows';
  if (clean === 'android') return 'android';
  if (clean === 'harmony' || clean === 'harmonyos' || clean === 'openharmony' || clean === 'ohos') return 'harmonyos';
  if (clean === 'esp32' || clean === 'esp32s3' || clean === 'rlcd' || clean === 'iot') return 'esp32';
  if (clean === 'ios' || clean === 'iphone' || clean === 'ipad' || clean === 'ipados') return 'ios';
  if (clean === 'mac' || clean === 'macos' || clean === 'osx' || clean === 'darwin') return 'macos';
  if (clean === 'linux') return 'linux';
  if (clean === 'web' || clean === 'browser') return 'web';
  return VALID_PLATFORMS.has(clean) ? clean : '';
}

function detectBrowserOrClient(ua) {
  if (!ua) return '';
  const appMatch = ua.match(/UniversityTodos(?:[-/]([A-Za-z0-9._-]+))?/i);
  if (appMatch) {
    return 'UniversityTodos 客户端';
  }
  if (/EdgA?\/|EdgiOS\/|Edge\//i.test(ua)) return 'Edge';
  if (/OPR\/|Opera/i.test(ua)) return 'Opera';
  if (/HuaweiBrowser|HBPC/i.test(ua)) return '华为浏览器';
  if (/ArkWeb/i.test(ua)) return 'ArkWeb';
  if (/Firefox\/|FxiOS\//i.test(ua)) return 'Firefox';
  if (/CriOS\/|Chrome\//i.test(ua) && !/Edg/i.test(ua)) return 'Chrome';
  if (/Safari\//i.test(ua) && !/Chrome\/|Chromium\/|CriOS\//i.test(ua)) return 'Safari';
  if (/curl\//i.test(ua)) return 'curl';
  return '';
}

function detectFromUserAgent(userAgent, secChUaPlatform) {
  const ua = cleanText(userAgent, 256);
  const chPlatform = stripQuotes(secChUaPlatform).toLowerCase();

  let platform = '';
  let osInfo = '';
  let model = '';

  if (/OpenHarmony|HarmonyOS/i.test(ua) || chPlatform.includes('harmony')) {
    platform = 'harmonyos';
    const hmVer = ua.match(/(?:OpenHarmony|HarmonyOS)[/\s]?([0-9.]+)/i);
    osInfo = hmVer ? `HarmonyOS ${hmVer[1]}` : 'HarmonyOS';
    const hmModel = ua.match(/\((?:Phone|Tablet|PC);\s*OpenHarmony[^;)]*(?:;\s*([^;)]+))?/i);
    if (hmModel && hmModel[1]) {
      model = cleanText(hmModel[1], 40);
    }
  } else if (/Android/i.test(ua) || chPlatform === 'android') {
    platform = 'android';
    const ver = ua.match(/Android\s+([0-9.]+)/i);
    osInfo = ver ? `Android ${ver[1]}` : 'Android';
    const buildMatch = ua.match(/Android[^;)]*;\s*([^;)]+?)\s+Build\//i);
    if (buildMatch && buildMatch[1] && buildMatch[1].trim().toLowerCase() !== 'k') {
      model = cleanText(buildMatch[1], 40);
    }
  } else if (/iPhone|iPad|iPod/i.test(ua) || chPlatform === 'ios') {
    platform = 'ios';
    const dev = ua.match(/(iPhone|iPad|iPod)/i);
    const ver = ua.match(/OS\s+([0-9_]+)/i);
    const verText = ver ? ver[1].replace(/_/g, '.') : '';
    osInfo = verText ? `iOS ${verText}` : 'iOS';
    if (dev) model = dev[1];
  } else if (/Windows NT|Win64|Win32/i.test(ua) || chPlatform === 'windows') {
    platform = 'windows';
    const nt = ua.match(/Windows NT\s+([0-9.]+)/i);
    if (nt && nt[1] === '10.0') osInfo = 'Windows 10/11';
    else if (nt) osInfo = `Windows NT ${nt[1]}`;
    else osInfo = 'Windows';
  } else if (/Macintosh|Mac OS X/i.test(ua) || chPlatform === 'macos') {
    platform = 'macos';
    const ver = ua.match(/Mac OS X\s+([0-9_]+)/i);
    osInfo = ver ? `macOS ${ver[1].replace(/_/g, '.')}` : 'macOS';
  } else if (/Linux/i.test(ua) || chPlatform === 'linux') {
    platform = 'linux';
    osInfo = 'Linux';
  }

  const client = detectBrowserOrClient(ua);
  let suggestedName = '';
  if (model) {
    suggestedName = client && client !== 'UniversityTodos 客户端' ? `${model} (${client})` : model;
  } else if (client && osInfo) {
    suggestedName = `${client} · ${osInfo}`;
  } else if (osInfo) {
    suggestedName = osInfo;
  } else if (client) {
    suggestedName = client;
  }

  return {
    platform: platform || 'unknown',
    osInfo,
    suggestedName: cleanText(suggestedName, 64),
    userAgent: ua,
  };
}

function generateDeviceId(platform = 'unknown') {
  const prefix = PLATFORM_PREFIX[platform] || 'dev';
  return `${prefix}-${crypto.randomBytes(6).toString('hex')}`;
}

/**
 * 综合请求体、自定义设备头与 User-Agent 自动识别当前设备，
 * 若未传入 deviceId 则由服务端生成规范的持久化设备标识符。
 */
function resolveDeviceContext(req, body = {}) {
  const headers = (req && req.headers) || {};
  const payload = body && typeof body === 'object' && !Array.isArray(body) ? body : {};

  const uaInfo = detectFromUserAgent(
    headers['user-agent'] || '',
    headers['sec-ch-ua-platform'] || ''
  );

  const explicitPlatform = normalizePlatform(payload.platform || headers['x-device-platform']);
  const platform = explicitPlatform || uaInfo.platform || 'unknown';

  const rawDeviceId = String(payload.deviceId || headers['x-device-id'] || '').trim();
  let deviceId = '';
  let deviceIdGenerated = false;
  if (rawDeviceId) {
    if (!DEVICE_ID_RE.test(rawDeviceId)) {
      throw httpError(400, 'deviceId 格式无效（仅支持 1–128 位字母、数字、._-）');
    }
    deviceId = rawDeviceId;
  } else {
    deviceId = generateDeviceId(platform);
    deviceIdGenerated = true;
  }

  const explicitOsInfo = cleanText(payload.osInfo || headers['x-device-os'], 64);
  const osInfo = explicitOsInfo || uaInfo.osInfo || '';

  const appVersion = cleanText(payload.appVersion || headers['x-app-version'], 32);

  const explicitName = cleanText(payload.deviceName || headers['x-device-name'], 64);
  let deviceName = explicitName;
  if (!deviceName) {
    if (uaInfo.suggestedName) {
      deviceName = uaInfo.suggestedName;
    } else {
      deviceName = PLATFORM_LABELS[platform] || deviceId;
    }
  }

  return {
    deviceId,
    deviceIdGenerated,
    deviceName,
    platform,
    osInfo,
    appVersion,
    userAgent: uaInfo.userAgent,
  };
}

module.exports = {
  DEVICE_ID_RE,
  VALID_PLATFORMS,
  PLATFORM_LABELS,
  normalizePlatform,
  detectFromUserAgent,
  generateDeviceId,
  resolveDeviceContext,
  cleanText,
};
