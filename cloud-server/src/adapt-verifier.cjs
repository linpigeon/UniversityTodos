'use strict';

const vm = require('node:vm');
const { extractTablesFromHtml, splitFrames } = require('./adapt-html-analyzer.cjs');

const MAX_SCRIPT_CHARS = 120_000;
const MAX_PACK_BYTES = 2 * 1024 * 1024;
const SANDBOX_TIMEOUT_MS = 2500;

const VALID_STRATEGIES = new Set([
  'schedule_script',
  'exam_aliases',
  'grade_aliases',
  'academic_script',
  'unsupported',
]);

// 与 UniversalAcademicParser.cs 严格对齐的考试/成绩标准表头键及基线关键字
const EXAM_BASELINE_KEYWORDS = {
  courseName: ['课程名称', '课程名', '考试课程', '课程', '科目名称', '科目'],
  examTime: ['考试时间', '时间安排', '考试日期时间', '时间'],
  examDate: ['考试日期', '日期'],
  location: ['考试地点', '考场名称', '考场地点', '考场', '教室', '考试教室', '地点'],
  seat: ['座位号', '座号', '考位'],
  campus: ['校区', '考试校区'],
  examName: ['考试名称', '考试场次', '场次', '考试类型', '批次'],
  method: ['考核方式', '考试方式', '考试形式'],
  courseCode: ['课程代码', '课程编号', '课号'],
  remark: ['备注', '说明'],
};

const GRADE_BASELINE_KEYWORDS = {
  courseName: ['课程名称', '课程名', '课程', '科目名称', '科目'],
  score: ['成绩', '总评成绩', '最终成绩', '总成绩', '分数', '考核成绩', '期末成绩'],
  credit: ['学分'],
  gpa: ['绩点', '学分绩点', '平均学分绩点', 'gpa'],
  term: ['学年学期', '开课学期', '学期学年'],
  year: ['学年'],
  semester: ['学期'],
  courseCode: ['课程代码', '课程编号', '课号'],
  courseNature: ['课程性质', '课程属性', '课程类别', '修读性质'],
  assessment: ['考核方式', '考试方式'],
  examNature: ['成绩标识', '考试性质', '修读方式'],
  teacher: ['任课教师', '教师', '授课教师'],
  college: ['开课学院', '学院', '开课单位'],
};

const EXAM_ALIAS_KEYS = new Set(Object.keys(EXAM_BASELINE_KEYWORDS));
const GRADE_ALIAS_KEYS = new Set(Object.keys(GRADE_BASELINE_KEYWORDS));

/**
 * 静态安全审计（硬阻断）：防止自动生成的 JS 在客户端教务 WebView 中外传 Cookie/数据、执行 eval 或触碰写操作接口。
 */
function auditScriptSecurity(code, { kind = 'schedule_script' } = {}) {
  const errors = [];
  const warnings = [];
  const text = String(code ?? '');

  if (!text.trim()) {
    errors.push('脚本内容为空');
    return { ok: false, errors, warnings };
  }
  if (text.length > MAX_SCRIPT_CHARS) {
    errors.push(`脚本长度 ${text.length} 超过上限 ${MAX_SCRIPT_CHARS}`);
  }

  // 1) JS 语法校验（零外部进程开销）
  try {
    new vm.Script(text, { filename: `${kind}.js` });
  } catch (err) {
    errors.push(`JS 语法错误：${err && err.message ? err.message : String(err)}`);
    return { ok: false, errors, warnings };
  }

  // 去除单行与多行注释后再做安全扫描（保留字符串字面量用于 URL 检查）
  const codeNoComments = text
    .replace(/\/\*[\s\S]*?\*\//g, ' ')
    .replace(/(^|[^:\\])\/\/[^\n]*/g, '$1 ');

  const forbiddenPatterns = [
    { re: /\beval\s*\(/, msg: '禁止使用 eval()' },
    { re: /\bnew\s+Function\s*\(/, msg: '禁止使用 new Function()' },
    { re: /\bFunction\s*\(/, msg: '禁止动态构造 Function()' },
    { re: /\brequire\s*\(/, msg: '禁止调用 Node require()' },
    { re: /\bimport\s*\(/, msg: '禁止动态 import()' },
    { re: /\bdocument\s*\.\s*cookie\b/i, msg: '禁止读取或修改 document.cookie' },
    { re: /\b(?:localStorage|sessionStorage|indexedDB)\b/, msg: '禁止访问浏览器本地存储（localStorage/sessionStorage/indexedDB）' },
    { re: /\b(?:WebSocket|EventSource|RTCPeerConnection)\b/, msg: '禁止建立 WebSocket / EventSource / WebRTC 外部连接' },
    { re: /\bnavigator\s*\.\s*sendBeacon\b/, msg: '禁止使用 navigator.sendBeacon' },
    { re: /\bdocument\s*\.\s*write\s*\(/i, msg: '禁止调用 document.write()' },
    { re: /\bfetch\s*\(\s*['"`]https?:\/\//i, msg: '禁止 fetch 访问硬编码外部绝对域名（仅允许同源相对路径或 location.origin）' },
    { re: /\.open\s*\(\s*['"`][^'"`]+['"`]\s*,\s*['"`]https?:\/\//i, msg: '禁止 XMLHttpRequest 访问硬编码外部绝对域名' },
    { re: /\.\s*src\s*=\s*['"`]https?:\/\//i, msg: '禁止通过动态 src 外传数据到外部域名' },
    { re: /(?:fetch|\.open)\s*\([^)]*(?:退课|选课提交|评教提交|dropCourse|deleteCourse|changePwd|changePassword|logout)/i, msg: '禁止触碰选课/退课/评教/改密/登出等写操作接口' },
  ];

  for (const rule of forbiddenPatterns) {
    if (rule.re.test(codeNoComments)) {
      errors.push(`安全审计拦截：${rule.msg}`);
    }
  }

  if (kind === 'schedule_script') {
    if (!/\b(?:shiguangBridge|shiguangBridgePromise|AndroidBridge|AndroidBridgePromise)\b/.test(codeNoComments)) {
      errors.push('课表脚本未调用 shiguangBridge / shiguangBridgePromise 桥接对象');
    }
    if (!/saveImportedCourses/.test(codeNoComments)) {
      errors.push('课表脚本未调用 saveImportedCourses 回传课程');
    }
    if (!/notifyTaskCompletion/.test(codeNoComments)) {
      errors.push('课表脚本未调用 notifyTaskCompletion 通知结束');
    }
  }

  return { ok: errors.length === 0, errors, warnings };
}

/**
 * 轻量纯 JS HTML DOM 模拟器（零外部依赖）：
 * 将原始抓包 HTML（含 <!--__UTODO_FRAME__--> 多帧）解析为可查询节点树，
 * 支持常见教务脚本用到的 querySelector/querySelectorAll/getElementById/rows/cells/textContent/innerHTML/iframe.contentDocument。
 */
function parseAttrs(attrStr) {
  const attrs = Object.create(null);
  const re = /([A-Za-z0-9_:\-]+)(?:\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s"'=<>`]+)))?/g;
  let m;
  while ((m = re.exec(attrStr || '')) !== null) {
    const k = m[1].toLowerCase();
    const v = m[2] !== undefined ? m[2] : (m[3] !== undefined ? m[3] : (m[4] !== undefined ? m[4] : ''));
    attrs[k] = decodeBasicEntities(v);
  }
  return attrs;
}

function decodeBasicEntities(s) {
  return String(s ?? '')
    .replace(/&nbsp;/gi, ' ')
    .replace(/&amp;/gi, '&')
    .replace(/&lt;/gi, '<')
    .replace(/&gt;/gi, '>')
    .replace(/&quot;/gi, '"')
    .replace(/&#39;|&apos;/gi, "'");
}

const VOID_TAGS = new Set([
  'area', 'base', 'br', 'col', 'embed', 'hr', 'img', 'input', 'link', 'meta', 'param', 'source', 'track', 'wbr',
]);

function createSimpleDom(rawHtml, { url = 'https://jw.example.edu.cn/', extraFrameDocs = [] } = {}) {
  const html = String(rawHtml ?? '');

  function makeNode(tag, attrs = Object.create(null), parent = null) {
    const node = {
      nodeType: tag === '#text' ? 3 : 1,
      tagName: tag === '#text' ? '' : tag.toUpperCase(),
      nodeName: tag === '#text' ? '#text' : tag.toUpperCase(),
      _tag: tag.toLowerCase(),
      _attrs: attrs,
      parentNode: parent,
      parentElement: parent && parent.nodeType === 1 ? parent : null,
      children: [],
      childNodes: [],
      _text: '',
      _rawInner: '',
      contentDocument: null,
      contentWindow: null,
      get id() { return this._attrs.id || ''; },
      get className() { return this._attrs.class || ''; },
      get classList() {
        const list = (this._attrs.class || '').split(/\s+/).filter(Boolean);
        return {
          contains: (c) => list.includes(c),
          toString: () => list.join(' '),
          length: list.length,
        };
      },
      get value() {
        if (this._tag === 'select') {
          const opts = this.querySelectorAll('option');
          const sel = opts.find((o) => 'selected' in o._attrs) || opts[0];
          return sel ? (sel._attrs.value !== undefined ? sel._attrs.value : sel.textContent.trim()) : '';
        }
        return this._attrs.value !== undefined ? this._attrs.value : this.textContent;
      },
      get selectedIndex() {
        if (this._tag !== 'select') return -1;
        const opts = this.querySelectorAll('option');
        const idx = opts.findIndex((o) => 'selected' in o._attrs);
        return idx >= 0 ? idx : (opts.length > 0 ? 0 : -1);
      },
      get options() {
        return this._tag === 'select' ? this.querySelectorAll('option') : [];
      },
      get rows() {
        return this._tag === 'table' || this._tag === 'tbody' || this._tag === 'thead'
          ? this.querySelectorAll('tr')
          : [];
      },
      get cells() {
        return this._tag === 'tr' ? this.children.filter((c) => c._tag === 'td' || c._tag === 'th') : [];
      },
      get textContent() {
        if (this.nodeType === 3) return this._text;
        if (this._tag === 'br') return '\n';
        return this.childNodes.map((c) => c.textContent).join('');
      },
      get innerText() {
        return this.textContent;
      },
      get innerHTML() {
        return this._rawInner || serializeChildren(this);
      },
      get outerHTML() {
        return serializeNode(this);
      },
      getAttribute(name) {
        const k = String(name || '').toLowerCase();
        return k in this._attrs ? this._attrs[k] : null;
      },
      hasAttribute(name) {
        return String(name || '').toLowerCase() in this._attrs;
      },
      get dataset() {
        const ds = {};
        for (const [k, v] of Object.entries(this._attrs)) {
          if (k.startsWith('data-')) {
            const camel = k.slice(5).replace(/-([a-z])/g, (_, ch) => ch.toUpperCase());
            ds[camel] = v;
          }
        }
        return ds;
      },
      matches(selector) { return matchesSelectorList(this, selector); },
      closest(selector) {
        let cur = this;
        while (cur && cur.nodeType === 1) {
          if (matchesSelectorList(cur, selector)) return cur;
          cur = cur.parentElement;
        }
        return null;
      },
      querySelector(selector) {
        const all = this.querySelectorAll(selector);
        return all.length > 0 ? all[0] : null;
      },
      querySelectorAll(selector) {
        const res = [];
        walkElements(this, (el) => {
          if (el !== this && matchesSelectorList(el, selector)) res.push(el);
        });
        return res;
      },
      getElementsByTagName(tagName) {
        const target = String(tagName || '').toLowerCase();
        const res = [];
        walkElements(this, (el) => {
          if (el !== this && (target === '*' || el._tag === target)) res.push(el);
        });
        return res;
      },
      getElementsByClassName(cls) {
        const parts = String(cls || '').trim().split(/\s+/).filter(Boolean);
        const res = [];
        walkElements(this, (el) => {
          if (el === this) return;
          const elClasses = (el._attrs.class || '').split(/\s+/).filter(Boolean);
          if (parts.every((p) => elClasses.includes(p))) res.push(el);
        });
        return res;
      },
      getElementById(id) {
        const target = String(id || '');
        let found = null;
        walkElements(this, (el) => {
          if (!found && el !== this && el._attrs.id === target) found = el;
        });
        return found;
      },
    };
    return node;
  }

  function serializeChildren(node) {
    return node.childNodes.map((c) => serializeNode(c)).join('');
  }

  function serializeNode(node) {
    if (node.nodeType === 3) return node._text;
    const attrPairs = Object.entries(node._attrs).map(([k, v]) => `${k}="${String(v).replace(/"/g, '&quot;')}"`);
    const open = attrPairs.length > 0 ? `<${node._tag} ${attrPairs.join(' ')}>` : `<${node._tag}>`;
    if (VOID_TAGS.has(node._tag)) return open;
    return `${open}${serializeChildren(node)}</${node._tag}>`;
  }

  function walkElements(root, fn) {
    for (const child of root.children) {
      fn(child);
      walkElements(child, fn);
    }
  }

  function matchesSimpleSelector(el, sel) {
    if (!el || el.nodeType !== 1) return false;
    let rest = sel.trim();
    if (!rest) return false;
    if (rest === '*') return true;

    // 处理伪类 :checked / :selected / :not(...) / :first-child
    rest = rest.replace(/:(?:checked|selected)\b/gi, () => {
      return '';
    });
    const notMatch = rest.match(/:not\(([^)]+)\)/i);
    if (notMatch) {
      const inner = notMatch[1];
      if (matchesSimpleSelector(el, inner)) return false;
      rest = rest.replace(notMatch[0], '');
    }

    // 属性选择器 [attr], [attr="val"], [attr*="val"], [attr^="val"], [attr$="val"]
    const attrRe = /\[([A-Za-z0-9_:\-]+)(?:\s*([*^$~|]?=)\s*(?:"([^"]*)"|'([^']*)'|([^\]]*)))?\]/g;
    let am;
    while ((am = attrRe.exec(rest)) !== null) {
      const k = am[1].toLowerCase();
      const op = am[2];
      const expected = am[3] !== undefined ? am[3] : (am[4] !== undefined ? am[4] : (am[5] || ''));
      if (!(k in el._attrs)) return false;
      const actual = String(el._attrs[k] ?? '');
      if (op === '=' && actual !== expected) return false;
      if (op === '*=' && !actual.includes(expected)) return false;
      if (op === '^=' && !actual.startsWith(expected)) return false;
      if (op === '$=' && !actual.endsWith(expected)) return false;
    }
    rest = rest.replace(attrRe, '');

    // 解析 tag / #id / .class
    const tagMatch = rest.match(/^[A-Za-z][A-Za-z0-9_-]*/);
    if (tagMatch) {
      if (el._tag !== tagMatch[0].toLowerCase()) return false;
      rest = rest.slice(tagMatch[0].length);
    }

    const idMatches = rest.match(/#[A-Za-z0-9_\-]+/g) || [];
    for (const idTok of idMatches) {
      if (el._attrs.id !== idTok.slice(1)) return false;
    }

    const clsMatches = rest.match(/\.[A-Za-z0-9_\-]+/g) || [];
    if (clsMatches.length > 0) {
      const elClasses = (el._attrs.class || '').split(/\s+/).filter(Boolean);
      for (const cTok of clsMatches) {
        if (!elClasses.includes(cTok.slice(1))) return false;
      }
    }
    return true;
  }

  function matchesCompoundChain(el, selector) {
    // 拆分后代与直接子代选择器
    const tokens = selector.trim().replace(/\s*>\s*/g, ' > ').split(/\s+/).filter(Boolean);
    if (tokens.length === 0) return false;

    function matchAt(node, idx) {
      if (idx < 0) return true;
      if (!node || node.nodeType !== 1) return false;
      if (!matchesSimpleSelector(node, tokens[idx])) return false;
      if (idx === 0) return true;
      if (tokens[idx - 1] === '>') {
        return matchAt(node.parentElement, idx - 2);
      }
      let cur = node.parentElement;
      while (cur) {
        if (matchAt(cur, idx - 1)) return true;
        cur = cur.parentElement;
      }
      return false;
    }

    return matchAt(el, tokens.length - 1);
  }

  function matchesSelectorList(el, selectorList) {
    const parts = String(selectorList || '').split(',');
    for (const part of parts) {
      const clean = part.trim();
      if (clean && matchesCompoundChain(el, clean)) return true;
    }
    return false;
  }

  const root = makeNode('document', Object.create(null), null);
  const stack = [root];

  // 轻量词法扫描构建元素树（忽略 HTML 注释与 <style>）
  const cleaned = html.replace(/<!--[\s\S]*?-->/g, '');
  const tokenRe = /<script\b[^>]*>[\s\S]*?<\/script>|<style\b[^>]*>[\s\S]*?<\/style>|<\/([A-Za-z][A-Za-z0-9_-]*)\s*>|<([A-Za-z][A-Za-z0-9_-]*)([^>]*?)(\/?)>|([^<]+)/gi;
  let tm;
  while ((tm = tokenRe.exec(cleaned)) !== null) {
    const full = tm[0];
    if (/^<style\b/i.test(full)) continue;
    if (/^<script\b/i.test(full)) {
      const scriptNode = makeNode('script', Object.create(null), stack[stack.length - 1]);
      const innerMatch = full.match(/^<script\b([^>]*)>([\s\S]*?)<\/script>$/i);
      if (innerMatch) {
        scriptNode._attrs = parseAttrs(innerMatch[1]);
        const tNode = makeNode('#text', Object.create(null), scriptNode);
        tNode._text = innerMatch[2] || '';
        scriptNode.childNodes.push(tNode);
      }
      stack[stack.length - 1].children.push(scriptNode);
      stack[stack.length - 1].childNodes.push(scriptNode);
      continue;
    }

    if (tm[1]) {
      const closeTag = tm[1].toLowerCase();
      for (let i = stack.length - 1; i > 0; i--) {
        if (stack[i]._tag === closeTag) {
          stack.length = i;
          break;
        }
      }
      continue;
    }

    if (tm[2]) {
      const tag = tm[2].toLowerCase();
      const attrs = parseAttrs(tm[3]);
      const selfClose = Boolean(tm[4]) || VOID_TAGS.has(tag);
      const parent = stack[stack.length - 1];
      // HTML 表格隐式闭合容错（常见于旧教务系统漏写 </td> </tr>）
      if ((tag === 'td' || tag === 'th') && (parent._tag === 'td' || parent._tag === 'th')) {
        stack.pop();
      } else if (tag === 'tr' && parent._tag === 'tr') {
        stack.pop();
      } else if (tag === 'option' && parent._tag === 'option') {
        stack.pop();
      }
      const actualParent = stack[stack.length - 1];
      const el = makeNode(tag, attrs, actualParent);
      actualParent.children.push(el);
      actualParent.childNodes.push(el);
      if (!selfClose) stack.push(el);
      continue;
    }

    if (tm[5]) {
      const text = decodeBasicEntities(tm[5]);
      if (text) {
        const parent = stack[stack.length - 1];
        const tNode = makeNode('#text', Object.create(null), parent);
        tNode._text = text;
        parent.childNodes.push(tNode);
      }
    }
  }

  // 把额外抓取帧挂载为 virtual <iframe>，便于同源多帧脚本在沙箱里直接遍历 document.querySelectorAll('iframe')
  if (extraFrameDocs.length > 0) {
    const bodyEl = root.querySelector('body') || root;
    const existingIframes = root.querySelectorAll('iframe');
    for (let i = 0; i < extraFrameDocs.length; i++) {
      const targetIframe = existingIframes[i] || makeNode('iframe', { id: `utodo-frame-${i + 1}` }, bodyEl);
      if (!existingIframes[i]) {
        bodyEl.children.push(targetIframe);
        bodyEl.childNodes.push(targetIframe);
      }
      targetIframe.contentDocument = extraFrameDocs[i];
      targetIframe.contentWindow = { document: extraFrameDocs[i], location: extraFrameDocs[i].location };
    }
  }

  let parsedUrl;
  try {
    parsedUrl = new URL(url || 'https://jw.example.edu.cn/');
  } catch (_) {
    parsedUrl = new URL('https://jw.example.edu.cn/');
  }

  const htmlEl = root.querySelector('html') || root;
  const bodyEl = root.querySelector('body') || root;
  const titleEl = root.querySelector('title');

  const doc = {
    documentElement: htmlEl,
    body: bodyEl,
    title: titleEl ? titleEl.textContent.trim() : '',
    URL: parsedUrl.href,
    location: {
      href: parsedUrl.href,
      origin: parsedUrl.origin,
      host: parsedUrl.host,
      hostname: parsedUrl.hostname,
      pathname: parsedUrl.pathname,
      protocol: parsedUrl.protocol,
      search: parsedUrl.search,
    },
    getElementById: (id) => root.getElementById(id),
    getElementsByTagName: (t) => root.getElementsByTagName(t),
    getElementsByClassName: (c) => root.getElementsByClassName(c),
    querySelector: (s) => root.querySelector(s),
    querySelectorAll: (s) => root.querySelectorAll(s),
  };
  return doc;
}

function validateCourseObjects(courses) {
  const errors = [];
  if (!Array.isArray(courses) || courses.length === 0) {
    errors.push('沙箱试跑未提取出任何课程（courses 为空）');
    return { ok: false, errors, validCount: 0, sampleCourses: [] };
  }

  let validCount = 0;
  for (let i = 0; i < courses.length; i++) {
    const c = courses[i];
    if (!c || typeof c !== 'object') {
      errors.push(`第 ${i + 1} 条课程不是对象`);
      continue;
    }
    const name = String(c.name || '').trim();
    if (!name || name.length > 120) {
      errors.push(`第 ${i + 1} 条课程缺少有效 name`);
      continue;
    }
    const day = Number(c.day);
    if (!Number.isInteger(day) || day < 1 || day > 7) {
      errors.push(`课程「${name}」的 day=${c.day} 非法（须为 1..7）`);
      continue;
    }
    const hasCustomTime = Boolean(c.isCustomTime && c.customStartTime && c.customEndTime);
    const hasSectionsArray = Array.isArray(c.sections) && c.sections.length > 0
      && c.sections.every((s) => Number.isInteger(Number(s)) && Number(s) >= 1 && Number(s) <= 20);
    const ss = Number(c.startSection);
    const es = Number(c.endSection);
    const hasStartEnd = Number.isInteger(ss) && Number.isInteger(es) && ss >= 1 && es >= ss && es <= 20;
    if (!hasCustomTime && !hasSectionsArray && !hasStartEnd) {
      errors.push(`课程「${name}」节次非法（startSection=${c.startSection}, endSection=${c.endSection}）`);
      continue;
    }
    const hasWeeksArr = Array.isArray(c.weeks) && c.weeks.length > 0
      && c.weeks.every((w) => Number.isInteger(Number(w)) && Number(w) >= 1 && Number(w) <= 30);
    const sw = Number(c.startWeek);
    const ew = Number(c.endWeek);
    const hasStartEndWeek = Number.isInteger(sw) && Number.isInteger(ew) && sw >= 1 && ew >= sw && ew <= 30;
    if (!hasWeeksArr && !hasStartEndWeek) {
      errors.push(`课程「${name}」周次非法（需提供 1..30 有效 weeks 或 startWeek/endWeek）`);
      continue;
    }
    validCount++;
  }

  return {
    ok: errors.length === 0 && validCount > 0,
    errors: errors.slice(0, 8),
    validCount,
    sampleCourses: courses.slice(0, 5).map((c) => ({
      name: String(c && c.name || '').slice(0, 40),
      day: c && c.day,
      startSection: c && c.startSection,
      endSection: c && c.endSection,
      weeksCount: Array.isArray(c && c.weeks) ? c.weeks.length : undefined,
      position: String(c && c.position || '').slice(0, 40),
      teacher: String(c && c.teacher || '').slice(0, 30),
    })),
  };
}

/**
 * 在隔离的 node:vm 沙箱中对真实抓包 HTML 试跑课表适配脚本（零网络、超时 2.5s）。
 */
async function dryRunScheduleScript(scriptCode, ticket) {
  const frames = splitFrames(ticket.html || '');
  const extraDocs = frames.slice(1).map((f) => createSimpleDom(f.html, { url: ticket.pageUrl }));
  const mainDoc = createSimpleDom(frames[0] ? frames[0].html : (ticket.html || ''), {
    url: ticket.pageUrl,
    extraFrameDocs: extraDocs,
  });

  const captured = {
    coursesJson: null,
    timeSlotsJson: null,
    configJson: null,
    toasts: [],
    alerts: [],
    notifiedComplete: false,
  };

  let completeResolve;
  const completedPromise = new Promise((resolve) => {
    completeResolve = resolve;
  });

  const shiguangBridge = {
    showToast: (msg) => captured.toasts.push(String(msg || '')),
    notifyTaskCompletion: () => {
      captured.notifiedComplete = true;
      if (completeResolve) completeResolve();
    },
  };

  const shiguangBridgePromise = {
    showAlert: async (title, content) => {
      captured.alerts.push(`${title || ''}: ${content || ''}`);
      return true;
    },
    showPrompt: async (_title, _tip, defaultText) => String(defaultText || ''),
    showSingleSelection: async (_title, _itemsJson, defaultIndex) =>
      Number.isInteger(defaultIndex) && defaultIndex >= 0 ? defaultIndex : 0,
    saveImportedCourses: async (jsonStr) => {
      captured.coursesJson = String(jsonStr ?? '');
      return true;
    },
    savePresetTimeSlots: async (jsonStr) => {
      captured.timeSlotsJson = String(jsonStr ?? '');
      return true;
    },
    saveCourseConfig: async (jsonStr) => {
      captured.configJson = String(jsonStr ?? '');
      return true;
    },
  };

  const sandboxWindow = {
    document: mainDoc,
    location: mainDoc.location,
    shiguangBridge,
    shiguangBridgePromise,
    AndroidBridge: shiguangBridge,
    AndroidBridgePromise: shiguangBridgePromise,
    DOMParser: class FakeDOMParser {
      parseFromString(str) {
        return createSimpleDom(str, { url: ticket.pageUrl });
      }
    },
    URL,
    URLSearchParams,
    fetch: async () => ({
      ok: false,
      status: 404,
      text: async () => '',
      json: async () => ({}),
    }),
    console: { log() {}, warn() {}, error() {}, info() {} },
    setTimeout: (fn, ms) => setTimeout(fn, Math.min(Number(ms) || 0, 50)),
    clearTimeout,
  };
  sandboxWindow.window = sandboxWindow;
  sandboxWindow.self = sandboxWindow;
  sandboxWindow.globalThis = sandboxWindow;
  sandboxWindow.frames = extraDocs.map((d) => ({ document: d, location: d.location }));

  const ctx = vm.createContext(sandboxWindow);
  const errors = [];
  try {
    const compiled = new vm.Script(scriptCode, { filename: 'schedule-adapter.js' });
    const result = compiled.runInContext(ctx, { timeout: SANDBOX_TIMEOUT_MS });
    if (result && typeof result.then === 'function') {
      await Promise.race([
        result,
        new Promise((_, reject) => setTimeout(() => reject(new Error('脚本异步执行超时（>2.5s）')), SANDBOX_TIMEOUT_MS)),
      ]);
    } else if (!captured.notifiedComplete) {
      await Promise.race([
        completedPromise,
        new Promise((resolve) => setTimeout(resolve, 350)),
      ]);
    }
  } catch (err) {
    errors.push(`沙箱执行异常：${err && err.message ? err.message : String(err)}`);
    return { ok: false, errors, dryRunSummary: { alerts: captured.alerts, toasts: captured.toasts } };
  }

  if (!captured.notifiedComplete) {
    errors.push('脚本执行完毕但未调用 shiguangBridge.notifyTaskCompletion()');
  }
  if (!captured.coursesJson) {
    errors.push('脚本未调用 shiguangBridgePromise.saveImportedCourses(...)（请确保接口不可用时能回退解析当前文档/iframe DOM）');
    return { ok: false, errors, dryRunSummary: { alerts: captured.alerts, toasts: captured.toasts } };
  }

  let courses;
  try {
    courses = JSON.parse(captured.coursesJson);
  } catch (err) {
    errors.push(`saveImportedCourses 传入的 JSON 无效：${err.message}`);
    return { ok: false, errors, dryRunSummary: {} };
  }

  const courseCheck = validateCourseObjects(courses);
  if (!courseCheck.ok) errors.push(...courseCheck.errors);

  let timeSlotsCount = 0;
  if (captured.timeSlotsJson) {
    try {
      const slots = JSON.parse(captured.timeSlotsJson);
      if (!Array.isArray(slots)) {
        errors.push('savePresetTimeSlots 必须传入数组 JSON');
      } else {
        timeSlotsCount = slots.length;
        for (const s of slots) {
          if (!s || !Number.isInteger(Number(s.number)) || !/^\d{2}:\d{2}$/.test(String(s.startTime || '')) || !/^\d{2}:\d{2}$/.test(String(s.endTime || ''))) {
            errors.push('savePresetTimeSlots 含非法节次时间（须为 HH:mm）');
            break;
          }
        }
      }
    } catch (err) {
      errors.push(`savePresetTimeSlots JSON 解析失败：${err.message}`);
    }
  }

  let semesterStartDate = '';
  let semesterTotalWeeks = 0;
  if (captured.configJson) {
    try {
      const cfg = JSON.parse(captured.configJson);
      if (cfg && typeof cfg === 'object') {
        semesterStartDate = String(cfg.semesterStartDate || '');
        semesterTotalWeeks = Number(cfg.semesterTotalWeeks) || 0;
      }
    } catch (err) {
      errors.push(`saveCourseConfig JSON 解析失败：${err.message}`);
    }
  }

  return {
    ok: errors.length === 0,
    errors,
    dryRunSummary: {
      coursesCount: courseCheck.validCount,
      sampleCourses: courseCheck.sampleCourses,
      timeSlotsCount,
      semesterStartDate,
      semesterTotalWeeks,
      toasts: captured.toasts.slice(0, 3),
    },
  };
}

/**
 * 离线沙箱试跑考试/成绩专属提取脚本（支持返回数组或 JSON 字符串，或 Promise）。
 */
async function dryRunAcademicScript(scriptCode, ticket, kind) {
  const frames = splitFrames(ticket.html || '');
  const extraDocs = frames.slice(1).map((f) => createSimpleDom(f.html, { url: ticket.pageUrl }));
  const mainDoc = createSimpleDom(frames[0] ? frames[0].html : (ticket.html || ''), {
    url: ticket.pageUrl,
    extraFrameDocs: extraDocs,
  });

  const sandboxWindow = {
    document: mainDoc,
    location: mainDoc.location,
    DOMParser: class FakeDOMParser {
      parseFromString(str) {
        return createSimpleDom(str, { url: ticket.pageUrl });
      }
    },
    URL,
    URLSearchParams,
    fetch: async () => ({ ok: false, status: 404, text: async () => '', json: async () => ({}) }),
    console: { log() {}, warn() {}, error() {}, info() {} },
  };
  sandboxWindow.window = sandboxWindow;
  sandboxWindow.self = sandboxWindow;
  sandboxWindow.globalThis = sandboxWindow;

  const ctx = vm.createContext(sandboxWindow);
  const errors = [];
  let rawOut;
  try {
    const compiled = new vm.Script(scriptCode, { filename: `${kind}-script.js` });
    rawOut = compiled.runInContext(ctx, { timeout: SANDBOX_TIMEOUT_MS });
    if (rawOut && typeof rawOut.then === 'function') {
      rawOut = await Promise.race([
        rawOut,
        new Promise((_, reject) => setTimeout(() => reject(new Error('学术脚本异步执行超时')), SANDBOX_TIMEOUT_MS)),
      ]);
    }
  } catch (err) {
    return { ok: false, errors: [`沙箱执行异常：${err && err.message ? err.message : String(err)}`], dryRunSummary: {} };
  }

  let parsed = rawOut;
  if (typeof rawOut === 'string') {
    try {
      parsed = JSON.parse(rawOut);
    } catch (err) {
      return { ok: false, errors: [`脚本返回的 JSON 无法解析：${err.message}`], dryRunSummary: {} };
    }
  }
  const items = Array.isArray(parsed) ? parsed : (parsed && Array.isArray(parsed.items) ? parsed.items : null);
  if (!items || items.length === 0) {
    errors.push(`学术脚本未提取出任何${kind === 'exam' ? '考试' : '成绩'}记录`);
    return { ok: false, errors, dryRunSummary: {} };
  }
  const validItems = items.filter((it) => it && typeof it === 'object' && String(it.courseName || it.name || '').trim().length > 0);
  if (validItems.length === 0) {
    errors.push('提取结果缺少 courseName 字段');
  }
  return {
    ok: errors.length === 0,
    errors,
    dryRunSummary: {
      itemsCount: validItems.length,
      sampleItems: validItems.slice(0, 4),
    },
  };
}

function normalizeHeaderCell(text) {
  return String(text || '').replace(/[\s\u3000()（）\[\]【】:：*·]/g, '').toLowerCase();
}

function verifyHeaderAliasesOnHtml(aliasesMap, kind, rawHtml) {
  const validKeys = kind === 'exam' ? EXAM_ALIAS_KEYS : GRADE_ALIAS_KEYS;
  const baseline = kind === 'exam' ? EXAM_BASELINE_KEYWORDS : GRADE_BASELINE_KEYWORDS;
  const errors = [];
  const normalized = {};
  let totalAliases = 0;

  if (!aliasesMap || typeof aliasesMap !== 'object' || Array.isArray(aliasesMap)) {
    return { ok: false, errors: ['表头别名对象缺失或格式无效'], normalized: {}, dryRunSummary: {} };
  }

  for (const [key, list] of Object.entries(aliasesMap)) {
    if (!validKeys.has(key)) {
      errors.push(`存在不支持的表头标准键名：${key}`);
      continue;
    }
    if (!Array.isArray(list)) {
      errors.push(`键 ${key} 的别名值必须是字符串数组`);
      continue;
    }
    const clean = [];
    const seen = new Set();
    for (const raw of list) {
      const s = String(raw || '').trim();
      if (s.length >= 1 && s.length <= 48 && !seen.has(s)) {
        seen.add(s);
        clean.push(s);
      }
    }
    if (clean.length > 0) {
      normalized[key] = clean;
      totalAliases += clean.length;
    }
  }

  if (totalAliases === 0) {
    errors.push('未提供任何有效的表头别名');
    return { ok: false, errors, normalized, dryRunSummary: {} };
  }

  // 合并基线 + 新增别名，对真实抓包 HTML 表格执行实测匹配
  const merged = {};
  for (const k of validKeys) {
    merged[k] = [...(baseline[k] || []), ...(normalized[k] || [])].map(normalizeHeaderCell);
  }
  const newOnly = {};
  for (const [k, list] of Object.entries(normalized)) {
    newOnly[k] = list.map(normalizeHeaderCell);
  }

  const tables = extractTablesFromHtml(rawHtml, { maxTables: 15, maxSampleRows: 4 });
  let matchedTables = 0;
  let newAliasHitCount = 0;
  let matchedColsSample = [];

  for (const tbl of tables) {
    const matchedFields = new Set();
    for (const header of tbl.headers) {
      const norm = normalizeHeaderCell(header);
      if (!norm) continue;
      for (const [field, kws] of Object.entries(merged)) {
        if (kws.some((kw) => kw && (norm === kw || norm.includes(kw)))) {
          matchedFields.add(field);
        }
      }
      for (const [field, kws] of Object.entries(newOnly)) {
        if (kws.some((kw) => kw && (norm === kw || norm.includes(kw)))) {
          newAliasHitCount++;
        }
      }
    }
    const requiredOk = kind === 'exam'
      ? matchedFields.has('courseName') && (matchedFields.has('examTime') || matchedFields.has('examDate'))
      : matchedFields.has('courseName') && matchedFields.has('score');
    if (requiredOk) {
      matchedTables++;
      if (matchedColsSample.length === 0) matchedColsSample = Array.from(matchedFields);
    }
  }

  if (matchedTables === 0) {
    errors.push(`新增${kind === 'exam' ? '考试' : '成绩'}表头别名在真实抓包表格中未命中必填列`);
  }
  if (newAliasHitCount === 0) {
    errors.push('新增的表头别名均未在当前抓包表头中出现（疑似幻觉列名）');
  }

  return {
    ok: errors.length === 0,
    errors,
    normalized,
    dryRunSummary: {
      aliasCount: totalAliases,
      matchedTables,
      newAliasHitCount,
      matchedFields: matchedColsSample,
    },
  };
}

/**
 * 全流程校验 DeepSeek 返回的适配补丁（Schema + 置信度 + 静态安全审计 + 真实样本离线沙箱试跑）。
 */
async function verifyAdaptPatch(patch, ticket, { minConfidence = 0.72 } = {}) {
  const errors = [];
  const warnings = [];
  const checks = [];

  if (!patch || typeof patch !== 'object' || Array.isArray(patch)) {
    return { ok: false, errors: ['AI 返回结果不是合法 JSON 对象'], warnings, checks, dryRunSummary: {}, normalizedPatch: null };
  }

  const strategy = String(patch.strategy || '').trim();
  if (!VALID_STRATEGIES.has(strategy)) {
    errors.push(`无效的 strategy：${strategy || '(空)'}`);
    return { ok: false, errors, warnings, checks, dryRunSummary: {}, normalizedPatch: null };
  }

  const confidence = Number(patch.confidence);
  const safeConfidence = Number.isFinite(confidence) ? Math.max(0, Math.min(1, confidence)) : 0;
  const detectedSystem = String(patch.detectedSystem || '').trim().slice(0, 120);
  const analysisSummary = String(patch.analysisSummary || '').trim().slice(0, 1200);
  const changelog = String(patch.changelog || '').trim().slice(0, 600)
    || `DeepSeek 自动适配 ${ticket.schoolName}（${ticket.category}）`;

  if (strategy === 'unsupported') {
    errors.push(analysisSummary || 'AI 判定当前抓包样本缺少有效教务数据（例如未登录页或纯空壳），无法自动适配');
    return {
      ok: false,
      errors,
      warnings,
      checks: [{ name: 'feasibility', ok: false, detail: 'unsupported' }],
      dryRunSummary: {},
      normalizedPatch: null,
    };
  }

  if (safeConfidence < minConfidence) {
    errors.push(`模型置信度 ${safeConfidence.toFixed(2)} 低于自动发布阈值 ${minConfidence.toFixed(2)}`);
  }
  checks.push({ name: 'confidence', ok: safeConfidence >= minConfidence, detail: `${safeConfidence.toFixed(2)} >= ${minConfidence}` });

  const normalizedPatch = {
    strategy,
    detectedSystem,
    confidence: safeConfidence,
    analysisSummary,
    changelog,
    extraSchool: null,
    examHeaderAliases: null,
    gradeHeaderAliases: null,
    schoolAcademicScript: null,
  };

  let dryRunSummary = {};

  if (strategy === 'exam_aliases') {
    const res = verifyHeaderAliasesOnHtml(patch.examHeaderAliases, 'exam', ticket.html);
    checks.push({ name: 'exam_aliases_match', ok: res.ok, detail: JSON.stringify(res.dryRunSummary) });
    if (!res.ok) errors.push(...res.errors);
    normalizedPatch.examHeaderAliases = res.normalized;
    dryRunSummary = res.dryRunSummary;
  } else if (strategy === 'grade_aliases') {
    const res = verifyHeaderAliasesOnHtml(patch.gradeHeaderAliases, 'grade', ticket.html);
    checks.push({ name: 'grade_aliases_match', ok: res.ok, detail: JSON.stringify(res.dryRunSummary) });
    if (!res.ok) errors.push(...res.errors);
    normalizedPatch.gradeHeaderAliases = res.normalized;
    dryRunSummary = res.dryRunSummary;
  } else if (strategy === 'schedule_script') {
    const es = patch.extraSchool;
    if (!es || typeof es !== 'object') {
      errors.push('strategy=schedule_script 必须提供 extraSchool 对象');
    } else {
      const id = String(es.id || '').trim().replace(/[^A-Za-z0-9_\-]/g, '_').slice(0, 64);
      const name = String(es.name || ticket.schoolName || '').trim().slice(0, 120);
      const initial = String(es.initial || '').trim().toUpperCase().slice(0, 2) || 'Z';
      const adapter = Array.isArray(es.adapters) && es.adapters[0] ? es.adapters[0] : (es.adapter || null);
      if (!id || !name || !adapter || typeof adapter !== 'object') {
        errors.push('extraSchool 缺少必填字段（id / name / adapters[0]）');
      } else {
        const script = String(adapter.inlineScript || '');
        const sec = auditScriptSecurity(script, { kind: 'schedule_script' });
        checks.push({ name: 'script_security', ok: sec.ok, detail: sec.ok ? '语法与安全审计通过' : sec.errors.join('；') });
        if (!sec.ok) errors.push(...sec.errors);
        warnings.push(...sec.warnings);

        if (sec.ok) {
          const dry = await dryRunScheduleScript(script, ticket);
          checks.push({ name: 'sandbox_dry_run', ok: dry.ok, detail: dry.ok ? `抽出 ${dry.dryRunSummary.coursesCount} 条课程` : dry.errors.join('；') });
          if (!dry.ok) errors.push(...dry.errors);
          dryRunSummary = dry.dryRunSummary;
        }

        let importUrl = String(adapter.importUrl || ticket.pageUrl || '').trim().slice(0, 400);
        if (importUrl && !/^https?:\/\//i.test(importUrl)) importUrl = '';

        normalizedPatch.extraSchool = {
          id,
          name,
          initial,
          resourceFolder: '',
          adapters: [
            {
              adapterId: String(adapter.adapterId || `${id}_AI`).trim().slice(0, 100),
              adapterName: String(adapter.adapterName || `${name}（AI 自动适配）`).trim().slice(0, 120),
              category: String(adapter.category || 'BACHELOR_AND_ASSOCIATE').trim().slice(0, 40),
              assetJsPath: String(adapter.assetJsPath || `${id.toLowerCase()}.js`).trim().slice(0, 200),
              importUrl,
              description: String(adapter.description || '登录后进入课表页面点击导入（由 DeepSeek 自动生成并经沙箱校验）。').trim().slice(0, 500),
              maintainer: 'UniversityToDo AI 自动适配',
              repo: 'hotfix',
              inlineScript: script,
            },
          ],
        };
      }
    }
  } else if (strategy === 'academic_script') {
    const sc = patch.schoolAcademicScript;
    if (!sc || typeof sc !== 'object') {
      errors.push('strategy=academic_script 必须提供 schoolAcademicScript 对象');
    } else {
      let hostPattern = String(sc.hostPattern || '').trim().toLowerCase();
      if (!hostPattern && ticket.pageUrl) {
        try { hostPattern = new URL(ticket.pageUrl).host.toLowerCase(); } catch (_) {}
      }
      const examScript = String(sc.examScript || '');
      const gradeScript = String(sc.gradeScript || '');
      if (!hostPattern) errors.push('schoolAcademicScript 缺少 hostPattern');
      if (!examScript.trim() && !gradeScript.trim()) {
        errors.push('schoolAcademicScript 至少需提供 examScript 或 gradeScript 之一');
      }

      const dryStats = {};
      if (examScript.trim()) {
        const sec = auditScriptSecurity(examScript, { kind: 'academic_script' });
        checks.push({ name: 'exam_script_security', ok: sec.ok, detail: sec.ok ? '通过' : sec.errors.join('；') });
        if (!sec.ok) errors.push(...sec.errors);
        else if (ticket.category === 'exam' || !gradeScript.trim()) {
          const dry = await dryRunAcademicScript(examScript, ticket, 'exam');
          checks.push({ name: 'exam_sandbox_dry_run', ok: dry.ok, detail: dry.ok ? `抽出 ${dry.dryRunSummary.itemsCount} 条考试` : dry.errors.join('；') });
          if (!dry.ok) errors.push(...dry.errors);
          dryStats.exam = dry.dryRunSummary;
        }
      }
      if (gradeScript.trim()) {
        const sec = auditScriptSecurity(gradeScript, { kind: 'academic_script' });
        checks.push({ name: 'grade_script_security', ok: sec.ok, detail: sec.ok ? '通过' : sec.errors.join('；') });
        if (!sec.ok) errors.push(...sec.errors);
        else if (ticket.category === 'grade' || !examScript.trim()) {
          const dry = await dryRunAcademicScript(gradeScript, ticket, 'grade');
          checks.push({ name: 'grade_sandbox_dry_run', ok: dry.ok, detail: dry.ok ? `抽出 ${dry.dryRunSummary.itemsCount} 条成绩` : dry.errors.join('；') });
          if (!dry.ok) errors.push(...dry.errors);
          dryStats.grade = dry.dryRunSummary;
        }
      }
      dryRunSummary = dryStats;

      normalizedPatch.schoolAcademicScript = {
        id: String(sc.id || hostPattern).trim().slice(0, 80),
        schoolName: String(sc.schoolName || ticket.schoolName || '').trim().slice(0, 120),
        hostPattern: hostPattern.slice(0, 160),
        examPagePath: String(sc.examPagePath || '').trim().slice(0, 240),
        gradePagePath: String(sc.gradePagePath || '').trim().slice(0, 240),
        examScript,
        gradeScript,
        note: String(sc.note || 'DeepSeek 自动适配脚本').trim().slice(0, 300),
      };
    }
  }

  return {
    ok: errors.length === 0,
    errors,
    warnings,
    checks,
    dryRunSummary,
    normalizedPatch: errors.length === 0 ? normalizedPatch : normalizedPatch,
  };
}

/**
 * 将已校验的增量补丁无损合并到当前线上最新规则包（不覆盖其他高校/既有适配器/已有表头别名）。
 */
function mergePatchIntoPack(currentPack, normalizedPatch, nextVersion, customChangelog = '') {
  const base = currentPack && typeof currentPack === 'object' ? currentPack : {};
  const extraSchools = Array.isArray(base.extraSchools)
    ? JSON.parse(JSON.stringify(base.extraSchools))
    : [];
  const examHeaderAliases = base.examHeaderAliases && typeof base.examHeaderAliases === 'object'
    ? JSON.parse(JSON.stringify(base.examHeaderAliases))
    : {};
  const gradeHeaderAliases = base.gradeHeaderAliases && typeof base.gradeHeaderAliases === 'object'
    ? JSON.parse(JSON.stringify(base.gradeHeaderAliases))
    : {};
  const schoolAcademicScripts = Array.isArray(base.schoolAcademicScripts)
    ? JSON.parse(JSON.stringify(base.schoolAcademicScripts))
    : [];

  if (normalizedPatch.extraSchool) {
    const incoming = normalizedPatch.extraSchool;
    const idx = extraSchools.findIndex(
      (s) => s && (String(s.id).toLowerCase() === String(incoming.id).toLowerCase()
        || String(s.name).trim() === String(incoming.name).trim())
    );
    if (idx < 0) {
      extraSchools.push(incoming);
    } else {
      const existing = extraSchools[idx];
      const existingAdapters = Array.isArray(existing.adapters) ? existing.adapters.slice() : [];
      for (const a of (incoming.adapters || [])) {
        const aIdx = existingAdapters.findIndex((x) => x && x.adapterId === a.adapterId);
        if (aIdx >= 0) existingAdapters[aIdx] = a;
        else existingAdapters.push(a);
      }
      extraSchools[idx] = { ...existing, ...incoming, adapters: existingAdapters };
    }
  }

  function mergeAliases(target, incomingMap) {
    if (!incomingMap || typeof incomingMap !== 'object') return;
    for (const [k, list] of Object.entries(incomingMap)) {
      const cur = Array.isArray(target[k]) ? target[k].slice() : [];
      const seen = new Set(cur);
      for (const item of list) {
        if (!seen.has(item)) {
          seen.add(item);
          cur.push(item);
        }
      }
      if (cur.length > 0) target[k] = cur;
    }
  }
  mergeAliases(examHeaderAliases, normalizedPatch.examHeaderAliases);
  mergeAliases(gradeHeaderAliases, normalizedPatch.gradeHeaderAliases);

  if (normalizedPatch.schoolAcademicScript) {
    const sc = normalizedPatch.schoolAcademicScript;
    const idx = schoolAcademicScripts.findIndex(
      (x) => x && String(x.hostPattern || '').toLowerCase() === String(sc.hostPattern || '').toLowerCase()
    );
    if (idx < 0) {
      schoolAcademicScripts.push(sc);
    } else {
      const prev = schoolAcademicScripts[idx];
      schoolAcademicScripts[idx] = {
        ...prev,
        ...sc,
        examScript: sc.examScript || prev.examScript || '',
        gradeScript: sc.gradeScript || prev.gradeScript || '',
        examPagePath: sc.examPagePath || prev.examPagePath || '',
        gradePagePath: sc.gradePagePath || prev.gradePagePath || '',
      };
    }
  }

  const merged = {
    schemaVersion: 1,
    rulesVersion: nextVersion,
    changelog: (customChangelog || normalizedPatch.changelog || '').trim().slice(0, 1500),
    extraSchools,
    examHeaderAliases,
    gradeHeaderAliases,
    schoolAcademicScripts,
  };

  if (Buffer.byteLength(JSON.stringify(merged), 'utf8') > MAX_PACK_BYTES) {
    throw new Error('合并后的规则包体积超过 2 MB 上限');
  }
  return merged;
}

module.exports = {
  EXAM_ALIAS_KEYS,
  GRADE_ALIAS_KEYS,
  auditScriptSecurity,
  createSimpleDom,
  dryRunScheduleScript,
  dryRunAcademicScript,
  verifyHeaderAliasesOnHtml,
  verifyAdaptPatch,
  mergePatchIntoPack,
};
