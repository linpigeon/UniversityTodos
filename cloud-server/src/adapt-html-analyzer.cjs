'use strict';

const FRAME_DELIMITER = '<!--__UTODO_FRAME__-->';
const MAX_DIGEST_CHARS = 22_000;

function decodeHtmlEntities(text) {
  return String(text ?? '')
    .replace(/&nbsp;/gi, ' ')
    .replace(/&amp;/gi, '&')
    .replace(/&lt;/gi, '<')
    .replace(/&gt;/gi, '>')
    .replace(/&quot;/gi, '"')
    .replace(/&#39;|&apos;/gi, "'")
    .replace(/&#(\d+);/g, (_, num) => {
      const code = Number.parseInt(num, 10);
      return Number.isFinite(code) && code > 0 && code < 0x10ffff ? String.fromCodePoint(code) : '';
    });
}

function stripTags(html) {
  return decodeHtmlEntities(String(html ?? '').replace(/<br\s*\/?>/gi, ' / ').replace(/<[^>]+>/g, ' '))
    .replace(/\s+/g, ' ')
    .trim();
}

/**
 * 发往外部 LLM 前的二次隐私清洗：剥离身份证号、手机号、邮箱、常见 Cookie/Token 与显式姓名/学号键值对。
 */
function scrubPiiForLlm(text) {
  let out = String(text ?? '');
  out = out.replace(/((?:JSESSIONID|sessionid|csrftoken|CASTGC|MOD_AUTH_CAS|BIGipServer[^=]*|token|ticket)\s*=\s*)[A-Za-z0-9._\-]{6,}/gi, '$1[REDACTED]');
  out = out.replace(/\b([1-9]\d{5}(?:19|20)\d{2}(?:0[1-9]|1[0-2])(?:0[1-9]|[12]\d|3[01])\d{3}[\dXx])\b/g, '[ID_REDACTED]');
  out = out.replace(/(?<!\d)(1[3-9]\d{9})(?!\d)/g, '[PHONE_REDACTED]');
  out = out.replace(/\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b/g, '[EMAIL_REDACTED]');
  out = out.replace(/((?:学号|学生号|xh|studentNo|studentId)\s*[：:=]\s*["']?)(\d{7,16})(["']?)/gi, '$1[STU_ID]$3');
  out = out.replace(/((?:姓名|学生姓名|xm)\s*[：:=]\s*["']?)([\u4e00-\u9fa5·]{2,5})(["']?)/gi, '$1[NAME]$3');
  return out;
}

function splitFrames(rawHtml) {
  const text = String(rawHtml ?? '');
  if (!text.trim()) return [];
  return text
    .split(FRAME_DELIMITER)
    .map((part, index) => ({ index, html: part.trim() }))
    .filter((f) => f.html.length > 0);
}

function detectVendors(html, pageUrl = '') {
  const sample = `${pageUrl}\n${html}`;
  const hits = [];
  const rules = [
    { name: '正方新教务 (ZFSoft)', re: /jwglxt|kbcx_cxXsKb|kscx_cxXsksxx|cjcx_cxDgXscj|kbList/i },
    { name: '正方旧教务 (ZFSoft ASPX)', re: /xskbcx\.aspx|xscjcx\.aspx|__VIEWSTATE/i },
    { name: '强智教务 (QZ)', re: /\/jsxsd\/|xskb_list\.do|cjcx_list|kscx_list|kbcontent/i },
    { name: '树维 EAMS', re: /courseTableForStd|TaskActivity|teachClassName|eams/i },
    { name: 'URP 教务', re: /student\/courseSelect\/thisSemesterCurriculum|urp|xkAction\.do|bxqcjcxAction/i },
    { name: '青果教务 (Kingosoft)', re: /kingosoft|wsxk|ZNPK\/KBFB_ClassSel|STU_MyScore/i },
    { name: '金智 ehall', re: /ehallapp|jwapp\/sys\/wdkb|xskcb|cxxszhxqkb/i },
    { name: '乘方新教务 (NTSS/ENTSS)', re: /\/new\/student\/xsxk|businessHours|lay-tips|week\.page|ntss/i },
  ];
  for (const r of rules) {
    if (r.re.test(sample)) hits.push(r.name);
  }
  return hits;
}

/**
 * 从 HTML（支持多帧）中提取所有 <table> 的表头与样本行，供 LLM 摘要与表头别名离线实测复用。
 */
function extractTablesFromHtml(rawHtml, { maxTables = 12, maxSampleRows = 4 } = {}) {
  const frames = splitFrames(rawHtml);
  const tables = [];

  for (const frame of frames) {
    const noScript = frame.html
      .replace(/<script\b[^>]*>[\s\S]*?<\/script>/gi, '')
      .replace(/<style\b[^>]*>[\s\S]*?<\/style>/gi, '');

    const tableRe = /<table\b([^>]*)>([\s\S]*?)<\/table>/gi;
    let m;
    while ((m = tableRe.exec(noScript)) !== null) {
      if (tables.length >= maxTables) break;
      const attrs = m[1] || '';
      const body = m[2] || '';
      const idMatch = attrs.match(/\bid\s*=\s*["']([^"']+)["']/i);
      const clsMatch = attrs.match(/\bclass\s*=\s*["']([^"']+)["']/i);

      const rows = [];
      const trRe = /<tr\b[^>]*>([\s\S]*?)<\/tr>/gi;
      let trm;
      while ((trm = trRe.exec(body)) !== null) {
        const cells = [];
        const cellRe = /<(th|td)\b[^>]*>([\s\S]*?)<\/\1>/gi;
        let cm;
        let hasTh = false;
        while ((cm = cellRe.exec(trm[1])) !== null) {
          if (cm[1].toLowerCase() === 'th') hasTh = true;
          const cellText = stripTags(cm[2]).slice(0, 120);
          cells.push(cellText);
        }
        if (cells.length > 0 && cells.some((c) => c.length > 0)) {
          rows.push({ hasTh, cells });
        }
        if (rows.length >= maxSampleRows + 3) break;
      }

      if (rows.length === 0) continue;
      // 优先选择含 <th> 且列数最多的前两行作为表头，否则取第一行
      let headerIdx = 0;
      let bestScore = -1;
      for (let i = 0; i < Math.min(3, rows.length); i++) {
        const nonEmpty = rows[i].cells.filter(Boolean).length;
        const score = (rows[i].hasTh ? 100 : 0) + nonEmpty;
        if (score > bestScore) {
          bestScore = score;
          headerIdx = i;
        }
      }

      const headers = rows[headerIdx].cells.map((c) => scrubPiiForLlm(c));
      const sampleRows = rows
        .slice(headerIdx + 1, headerIdx + 1 + maxSampleRows)
        .map((r) => r.cells.map((c) => scrubPiiForLlm(c)));

      tables.push({
        frameIndex: frame.index,
        id: idMatch ? idMatch[1] : '',
        className: clsMatch ? clsMatch[1] : '',
        headerCount: headers.length,
        headers,
        sampleRows,
        totalObservedRows: rows.length,
      });
    }
  }

  return tables;
}

function extractSelects(frameHtml) {
  const noScript = frameHtml.replace(/<script\b[^>]*>[\s\S]*?<\/script>/gi, '');
  const out = [];
  const selRe = /<select\b([^>]*)>([\s\S]*?)<\/select>/gi;
  let m;
  while ((m = selRe.exec(noScript)) !== null && out.length < 8) {
    const attrs = m[1] || '';
    const id = (attrs.match(/\bid\s*=\s*["']([^"']+)["']/i) || [])[1] || '';
    const name = (attrs.match(/\bname\s*=\s*["']([^"']+)["']/i) || [])[1] || '';
    const options = [];
    const optRe = /<option\b([^>]*)>([\s\S]*?)<\/option>/gi;
    let om;
    while ((om = optRe.exec(m[2])) !== null && options.length < 10) {
      const val = (om[1].match(/\bvalue\s*=\s*["']([^"']*)["']/i) || [])[1] || '';
      const selected = /\bselected\b/i.test(om[1]);
      const label = scrubPiiForLlm(stripTags(om[2])).slice(0, 60);
      if (label || val) options.push({ value: val.slice(0, 40), label, selected });
    }
    if (options.length > 0) out.push({ id, name, options });
  }
  return out;
}

function extractScriptSignals(frameHtml) {
  const endpoints = new Set();
  const dataSnippets = [];
  const scriptRe = /<script\b[^>]*>([\s\S]*?)<\/script>/gi;
  let m;
  while ((m = scriptRe.exec(frameHtml)) !== null) {
    const js = m[1] || '';
    if (!js.trim()) continue;

    // 提取相对/同源接口路径
    const urlRe = /['"`](\/[A-Za-z0-9_.\-/]{3,160}(?:\.do|\.action|\.aspx|\.json|\.html|\?[A-Za-z0-9_=&%.\-]{0,80})?)['"`]/g;
    let um;
    while ((um = urlRe.exec(js)) !== null && endpoints.size < 25) {
      const candidate = um[1];
      if (/\.(css|js|png|jpg|jpeg|gif|svg|ico|woff2?|ttf|map)$/i.test(candidate)) continue;
      endpoints.add(candidate);
    }

    // 捕获关键内联课表/作息数据结构片段
    const signalRe = /(kbList|TaskActivity|businessHours|lay-tips|courseTable|jcList|xqList|kblist|cjList|ksList)/i;
    const hit = signalRe.exec(js);
    if (hit && dataSnippets.length < 4) {
      const start = Math.max(0, hit.index - 120);
      const snippet = scrubPiiForLlm(js.slice(start, start + 900).trim());
      dataSnippets.push({ keyword: hit[1], snippet });
    }
  }
  return {
    endpoints: Array.from(endpoints),
    dataSnippets,
  };
}

function compactFrameHtml(frameHtml, maxChars) {
  let cleaned = String(frameHtml ?? '')
    .replace(/<script\b[^>]*>[\s\S]*?<\/script>/gi, '')
    .replace(/<style\b[^>]*>[\s\S]*?<\/style>/gi, '')
    .replace(/<svg\b[^>]*>[\s\S]*?<\/svg>/gi, '<svg/>')
    .replace(/<!--[\s\S]*?-->/g, '')
    .replace(/data:image\/[a-z0-9.+-]+;base64,[A-Za-z0-9+/=]+/gi, 'data:image/stripped')
    .replace(/\s+style="[^"]*"/gi, '')
    .replace(/\s{2,}/g, ' ')
    .trim();
  cleaned = scrubPiiForLlm(cleaned);
  if (cleaned.length > maxChars) {
    cleaned = cleaned.slice(0, maxChars) + '\n... [HTML excerpt truncated]';
  }
  return cleaned;
}

/**
 * 为 DeepSeek 构建高信噪比的结构化脱敏摘要（通常将 300~800KB 原始抓包压缩至 8~22KB）。
 */
function buildHtmlAnalysisDigest(ticket) {
  const rawHtml = String((ticket && ticket.html) || '');
  const pageUrl = String((ticket && ticket.pageUrl) || '');
  const frames = splitFrames(rawHtml);
  const vendors = detectVendors(rawHtml, pageUrl);
  const tables = extractTablesFromHtml(rawHtml, { maxTables: 12, maxSampleRows: 4 });

  const frameSummaries = [];
  const allEndpoints = new Set();
  const allSnippets = [];

  for (const frame of frames.slice(0, 8)) {
    const titleMatch = frame.html.match(/<title[^>]*>([\s\S]*?)<\/title>/i);
    const title = titleMatch ? scrubPiiForLlm(stripTags(titleMatch[1])).slice(0, 80) : '';
    const selects = extractSelects(frame.html);
    const signals = extractScriptSignals(frame.html);
    for (const ep of signals.endpoints) allEndpoints.add(ep);
    for (const sn of signals.dataSnippets) {
      if (allSnippets.length < 5) allSnippets.push({ frameIndex: frame.index, ...sn });
    }
    const tableCount = (frame.html.match(/<table\b/gi) || []).length;
    frameSummaries.push({
      frameIndex: frame.index,
      length: frame.html.length,
      title,
      tableCount,
      selects,
    });
  }

  // 选出最可能包含业务数据的核心帧做精简 HTML 摘录
  let primaryFrame = frames[0] || { index: 0, html: '' };
  let bestFrameScore = -1;
  for (const f of frames) {
    const tableHits = (f.html.match(/<tr\b/gi) || []).length;
    const kwHits = (f.html.match(/课程|课表|星期|周次|节次|教室|考试|考场|座位|成绩|学分|绩点|kbList|TaskActivity/gi) || []).length;
    const score = tableHits * 2 + kwHits * 5 + Math.min(f.html.length, 40_000) / 2000;
    if (score > bestFrameScore) {
      bestFrameScore = score;
      primaryFrame = f;
    }
  }

  const structured = {
    ticketNo: ticket.ticketNo || '',
    schoolName: ticket.schoolName || '',
    category: ticket.category || 'schedule',
    pageUrl,
    parserNote: scrubPiiForLlm(ticket.parserNote || ''),
    userNote: scrubPiiForLlm(ticket.userNote || ''),
    frameCount: frames.length,
    rawHtmlChars: rawHtml.length,
    detectedVendors: vendors,
    frames: frameSummaries,
    tables,
    scriptEndpoints: Array.from(allEndpoints).slice(0, 25),
    scriptDataSnippets: allSnippets,
  };

  let digestJson = JSON.stringify(structured, null, 2);
  const remainingBudget = Math.max(2000, MAX_DIGEST_CHARS - digestJson.length - 400);
  const primaryExcerpt = compactFrameHtml(primaryFrame.html, Math.min(8500, remainingBudget));

  let digestText =
    `=== 工单与页面结构摘要 ===\n${digestJson}\n\n` +
    `=== 核心帧 (#${primaryFrame.index}) 精简 DOM 摘录 ===\n${primaryExcerpt}`;

  if (digestText.length > MAX_DIGEST_CHARS) {
    digestText = digestText.slice(0, MAX_DIGEST_CHARS) + '\n... [digest truncated]';
  }

  return {
    frameCount: frames.length,
    vendors,
    tables,
    primaryFrameIndex: primaryFrame.index,
    endpoints: Array.from(allEndpoints),
    digestText,
  };
}

module.exports = {
  FRAME_DELIMITER,
  scrubPiiForLlm,
  splitFrames,
  detectVendors,
  extractTablesFromHtml,
  buildHtmlAnalysisDigest,
};
