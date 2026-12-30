'use strict';

const { buildHtmlAnalysisDigest } = require('./adapt-html-analyzer.cjs');
const { verifyAdaptPatch, mergePatchIntoPack } = require('./adapt-verifier.cjs');
const { sendSmtpMail, buildAdaptNotificationEmail } = require('./smtp-mailer.cjs');

const DEFAULT_BASE_URL = 'https://api.deepseek.com/v1';
const DEFAULT_MODEL = 'deepseek-flash';

function normalizeChatEndpoint(rawBaseUrl) {
  const clean = String(rawBaseUrl || DEFAULT_BASE_URL).trim().replace(/\/+$/, '');
  if (!clean) return `${DEFAULT_BASE_URL}/chat/completions`;
  if (/\/chat\/completions$/i.test(clean)) return clean;
  if (/\/v1$/i.test(clean) || /\/compatible-mode\/v1$/i.test(clean)) return `${clean}/chat/completions`;
  return `${clean}/v1/chat/completions`;
}

function extractJsonObject(rawText) {
  const text = String(rawText || '').trim();
  if (!text) return null;
  const fenced = text.match(/```(?:json)?\s*([\s\S]*?)```/i);
  const candidate = fenced ? fenced[1].trim() : text;
  const start = candidate.indexOf('{');
  if (start < 0) return null;

  let depth = 0;
  let inString = false;
  let escaped = false;
  for (let i = start; i < candidate.length; i++) {
    const ch = candidate[i];
    if (inString) {
      if (escaped) escaped = false;
      else if (ch === '\\') escaped = true;
      else if (ch === '"') inString = false;
    } else if (ch === '"') {
      inString = true;
    } else if (ch === '{') {
      depth++;
    } else if (ch === '}') {
      depth--;
      if (depth === 0) {
        return candidate.slice(start, i + 1);
      }
    }
  }
  return candidate.slice(start);
}

function buildAdaptSystemPrompt() {
  return `你是 UniversityToDo 高校教务自动化适配专家。你的任务是根据用户反馈上传的脱敏高校教务页面结构摘要（课表 / 考试 / 成绩），输出可直接通过离线沙箱校验并热更新发布到客户端的严格 JSON 适配方案。

### 一、策略选择（strategy 必须是以下五者之一）
1. "exam_aliases"：当工单 category=exam 且页面含常规 <table> 考试表格，仅因列名特殊导致通用解析未命中时，补充 examHeaderAliases。
   - 允许的标准键：courseName, examTime, examDate, location, seat, campus, examName, method, courseCode, remark。
   - 提供的别名必须真实出现在当前抓包的表格表头中。
2. "grade_aliases"：当工单 category=grade 且页面含常规 <table> 成绩表格，仅因列名特殊导致未命中时，补充 gradeHeaderAliases。
   - 允许的标准键：courseName, score, credit, gpa, term, year, semester, courseCode, courseNature, assessment, examNature, teacher, college。
   - 提供的别名必须真实出现在当前抓包的表格表头中。
3. "schedule_script"：当工单 category=schedule 时，编写兼容 window.shiguangBridge / window.shiguangBridgePromise 的只读 JS 适配脚本（放进 extraSchool.adapters[0].inlineScript）。
4. "academic_script"：当工单 category=exam 或 grade 且页面非标准表格、必须通过定制 JS 提取时，输出 schoolAcademicScript（examScript / gradeScript，IIFE 返回 JSON 数组或字符串，每项含 courseName 等字段）。
5. "unsupported"：仅当抓包明显是未登录跳转页、报错页或完全不含任何课表/考试/成绩数据时返回。

### 二、schedule_script 强约束（离线沙箱会实测执行！）
1. 包裹在 (async function () { ... })(); 中。
2. **只读安全红线**：严禁使用 eval / new Function / document.cookie / localStorage / sessionStorage / WebSocket / document.write / 硬编码外部绝对域名 URL / 任何写接口。
3. **必须优先兼容离线 DOM 解析**：在教务 WebView 里可尝试同源相对路径 fetch，但当 fetch 失败或返回 404 时，**必须自动回退解析当前 document 以及所有同源 iframe.contentDocument 中已渲染的 DOM/表格/脚本数据**，确保在无网络的离线沙箱中也能直接从抓包 HTML 抽出全部课程！
4. 课程 JSON 结构：
   [{"name":"课程名","teacher":"教师","position":"教室","day":1,"startSection":1,"endSection":2,"weeks":[1,2,3],"note":""}]
   - day: 1..7（1=周一），startSection/endSection: 1..20，weeks: 1..30 正整数升序数组（不同周次换教室须拆成多条）。
5. 如有明确节次时间表，调用 await window.shiguangBridgePromise.savePresetTimeSlots(JSON.stringify([{number:1,startTime:"08:00",endTime:"08:45"}]))。
6. 结束前必须依次调用：
   - await window.shiguangBridgePromise.saveImportedCourses(JSON.stringify(courses));
   - window.shiguangBridge.showToast("已导入 " + courses.length + " 条课程");
   - window.shiguangBridge.notifyTaskCompletion();
   （即使异常也必须在 finally 中调用 window.shiguangBridge.notifyTaskCompletion()！）

### 三、严格输出纯 JSON 对象（不要输出任何 Markdown 解释文字）
{
  "strategy": "schedule_script | exam_aliases | grade_aliases | academic_script | unsupported",
  "detectedSystem": "识别出的教务厂商或系统名称",
  "confidence": 0.90,
  "analysisSummary": "简明说明页面结构、识别依据与抽取策略（50~200字）",
  "changelog": "面向客户端用户的简短热更新说明（如：新增XX大学课表适配）",
  "extraSchool": {
    "id": "SCHOOL_ID_UPPER",
    "name": "学校标准中文全称",
    "initial": "X",
    "adapters": [
      {
        "adapterId": "SCHOOL_ID_AI",
        "adapterName": "学校名（系统简称）",
        "category": "BACHELOR_AND_ASSOCIATE",
        "assetJsPath": "school_id.js",
        "importUrl": "https://...",
        "description": "登录后进入课表页点击导入",
        "inlineScript": "(async function(){ ... })();"
      }
    ]
  },
  "examHeaderAliases": null,
  "gradeHeaderAliases": null,
  "schoolAcademicScript": null
}`;
}

class AdaptAiService {
  constructor({
    config,
    mailDefaults,
    settingsStore,
    adaptFeedbackStore,
    academicRulesStore,
    aiJobStore,
    fetchImpl,
    mailSender,
    now = () => Date.now(),
    logger = console,
  }) {
    this.config = config || { enabled: false };
    this.mailDefaults = mailDefaults || {};
    this.settingsStore = settingsStore || null;
    this.adaptFeedbackStore = adaptFeedbackStore;
    this.academicRulesStore = academicRulesStore;
    this.aiJobStore = aiJobStore;
    this.fetchImpl = fetchImpl || globalThis.fetch;
    this.mailSender = mailSender || sendSmtpMail;
    this.now = now;
    this.logger = logger;

    this._queue = [];
    this._queuedTicketIds = new Set();
    this._processing = false;
    this._idleWaiters = [];
    this._closed = false;
  }

  getEffectiveConfig() {
    if (this.settingsStore) {
      return this.settingsStore.getEffectiveAiConfig(this.config);
    }
    return {
      enabled: Boolean(this.config && this.config.enabled && this.config.apiKey),
      apiKey: (this.config && this.config.apiKey) || '',
      apiKeySource: (this.config && this.config.apiKey) ? 'env' : 'none',
      baseUrl: (this.config && this.config.baseUrl) || DEFAULT_BASE_URL,
      model: (this.config && this.config.model) || DEFAULT_MODEL,
      autoAnalyze: Boolean(this.config && this.config.autoAnalyze),
      autoPublish: (this.config && this.config.autoPublish) || 'off',
      minConfidence: Number((this.config && this.config.minConfidence) ?? 0.72),
      maxRetries: Number((this.config && this.config.maxRetries) ?? 1),
      timeoutMs: Number((this.config && this.config.timeoutMs) ?? 120_000),
    };
  }

  getEffectiveMailConfig() {
    if (this.settingsStore) {
      return this.settingsStore.getEffectiveMailConfig(this.mailDefaults);
    }
    return {
      enabled: Boolean(this.mailDefaults && this.mailDefaults.enabled),
      ready: Boolean(this.mailDefaults && this.mailDefaults.enabled && this.mailDefaults.host && this.mailDefaults.to),
      ...this.mailDefaults,
      recipients: String((this.mailDefaults && this.mailDefaults.to) || '').split(/[,;\s]+/).filter(Boolean),
    };
  }

  get enabled() {
    const eff = this.getEffectiveConfig();
    return Boolean(eff.enabled && eff.apiKey);
  }

  getStatus() {
    const eff = this.getEffectiveConfig();
    const mail = this.getEffectiveMailConfig();
    return {
      enabled: Boolean(eff.enabled && eff.apiKey),
      apiKeySource: eff.apiKeySource,
      baseUrl: eff.baseUrl || DEFAULT_BASE_URL,
      model: eff.model || DEFAULT_MODEL,
      autoAnalyze: Boolean(eff.autoAnalyze),
      autoPublish: eff.autoPublish || 'off',
      minConfidence: Number(eff.minConfidence ?? 0.72),
      maxRetries: Number(eff.maxRetries ?? 1),
      mailEnabled: Boolean(mail.enabled),
      mailReady: Boolean(mail.ready),
      queueLength: this._queue.length,
      processing: this._processing,
      stats: this.aiJobStore ? this.aiJobStore.getStats() : null,
    };
  }

  shouldAutoPublish(strategy, overrideMode) {
    const eff = this.getEffectiveConfig();
    const mode = String(overrideMode !== undefined ? overrideMode : (eff.autoPublish || 'off')).toLowerCase();
    if (mode === 'all' || mode === 'true') return true;
    if (mode === 'aliases') return strategy === 'exam_aliases' || strategy === 'grade_aliases';
    return false;
  }

  /**
   * 校验 DeepSeek API 连通性（支持测试表单中尚未保存的临时 Key，或已保存的生效配置）。
   */
  async testConnection({ apiKey, baseUrl, model } = {}) {
    const eff = this.getEffectiveConfig();
    const useKey = String(apiKey || '').trim() || eff.apiKey;
    const useBaseUrl = String(baseUrl || '').trim() || eff.baseUrl || DEFAULT_BASE_URL;
    const useModel = String(model || '').trim() || eff.model || DEFAULT_MODEL;
    if (!useKey) {
      const err = new Error('请先填写 DeepSeek API Key 再测试连通');
      err.statusCode = 400;
      throw err;
    }

    const endpoint = normalizeChatEndpoint(useBaseUrl);
    const startedAt = this.now();
    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), 20_000);
    try {
      const res = await this.fetchImpl(endpoint, {
        method: 'POST',
        headers: {
          'Content-Type': 'application/json',
          Authorization: `Bearer ${useKey}`,
        },
        body: JSON.stringify({
          model: useModel,
          messages: [{ role: 'user', content: 'Reply with OK only.' }],
          max_tokens: 16,
        }),
        signal: controller.signal,
      });
      const text = await res.text();
      if (res.status < 200 || res.status >= 300) {
        throw new Error(`HTTP ${res.status}: ${text.slice(0, 220)}`);
      }
      const data = JSON.parse(text);
      const reply = String(data?.choices?.[0]?.message?.content || '').trim();
      return {
        ok: true,
        model: (data && data.model) || useModel,
        endpoint,
        elapsedMs: Math.max(0, this.now() - startedAt),
        reply: reply.slice(0, 80),
      };
    } catch (err) {
      const msg = err && err.name === 'AbortError' ? '连接超时（20s）' : (err && err.message ? err.message : String(err));
      const wrapped = new Error(`DeepSeek 连通测试失败：${msg}`);
      wrapped.statusCode = 502;
      throw wrapped;
    } finally {
      clearTimeout(timer);
    }
  }

  /**
   * 发送测试邮件（允许直接使用表单当前输入项，未填密码时复用已加密保存的 SMTP 授权码）。
   */
  async sendTestMail(overrideInput = {}) {
    const eff = this.getEffectiveMailConfig();
    const host = String(overrideInput.host !== undefined ? overrideInput.host : eff.host).trim();
    const port = Number.parseInt(String(overrideInput.port !== undefined ? overrideInput.port : eff.port), 10) || 465;
    const secure = String(overrideInput.secure !== undefined ? overrideInput.secure : eff.secure || 'ssl').trim().toLowerCase();
    const username = String(overrideInput.username !== undefined ? overrideInput.username : eff.username).trim();
    const password = String(overrideInput.password || '').trim() || eff.password;
    const from = String(overrideInput.from !== undefined ? overrideInput.from : eff.from).trim() || username;
    const toRaw = String(overrideInput.to !== undefined ? overrideInput.to : eff.to).trim();
    const recipients = toRaw.split(/[,;，；\s]+/).map((s) => s.trim()).filter(Boolean);
    const adminUrl = String(overrideInput.adminUrl !== undefined ? overrideInput.adminUrl : eff.adminUrl).trim() || 'https://feeback.pigeon-lin.top/';

    if (!host) {
      const err = new Error('请先填写 SMTP 服务器地址');
      err.statusCode = 400;
      throw err;
    }
    if (!from) {
      const err = new Error('请先填写发件账号或发件人邮箱');
      err.statusCode = 400;
      throw err;
    }
    if (recipients.length === 0) {
      const err = new Error('请先填写收件人邮箱');
      err.statusCode = 400;
      throw err;
    }

    const subject = '[UniversityToDo] 高校适配反馈系统测试邮件';
    const html = `<!DOCTYPE html><html lang="zh-CN"><body style="margin:0;padding:20px;background:#f3f5f9;font-family:-apple-system,BlinkMacSystemFont,'Segoe UI','PingFang SC',sans-serif;">
      <div style="max-width:560px;margin:0 auto;background:#ffffff;border:1px solid #e5e7eb;border-radius:12px;padding:20px 22px;">
        <h2 style="margin:0 0 8px 0;font-size:18px;color:#0f172a;">邮件通知配置测试成功</h2>
        <p style="margin:0 0 12px 0;font-size:13.5px;color:#475569;line-height:1.6;">
          这是一封来自 UniversityToDo 高校教务适配反馈系统的测试邮件。后续当 DeepSeek 自动适配完成并热发布，或遇到校验未通过/需要人工介入的工单时，系统都会向此邮箱发送通知。
        </p>
        <a href="${adminUrl.replace(/"/g, '&quot;')}" style="display:inline-block;padding:8px 16px;background:#2563eb;color:#ffffff;text-decoration:none;border-radius:8px;font-size:13px;font-weight:600;">打开反馈管理后台</a>
      </div>
    </body></html>`;

    try {
      await this.mailSender({
        host,
        port,
        secure,
        username,
        password,
        from,
        recipients,
        adminUrl,
      }, { subject, html });
      if (this.settingsStore) {
        this.settingsStore.recordMailResult({ ok: true, subject, nowMs: this.now() });
      }
      return { ok: true, subject, recipients };
    } catch (err) {
      const msg = err && err.message ? err.message : String(err);
      if (this.settingsStore) {
        this.settingsStore.recordMailResult({ ok: false, subject, error: msg, nowMs: this.now() });
      }
      const wrapped = new Error(`测试邮件发送失败：${msg}`);
      wrapped.statusCode = 502;
      throw wrapped;
    }
  }

  async _dispatchAdaptEmail({ eventType, ticket, job }) {
    const mail = this.getEffectiveMailConfig();
    if (!mail.ready) return false;

    const isPublished = eventType === 'published';
    const isManual = eventType === 'verified_draft' || eventType === 'verification_failed' || eventType === 'failed' || eventType === 'manual_no_ai';
    if (isPublished && !mail.notifyOnPublished) return false;
    if (isManual && !mail.notifyOnManualNeeded) return false;

    const { subject, html } = buildAdaptNotificationEmail({
      eventType,
      ticket,
      job,
      adminUrl: mail.adminUrl,
    });

    try {
      await this.mailSender(mail, { subject, html });
      if (this.settingsStore) {
        this.settingsStore.recordMailResult({ ok: true, subject, nowMs: this.now() });
      }
      return true;
    } catch (err) {
      const msg = err && err.message ? err.message : String(err);
      if (this.settingsStore) {
        this.settingsStore.recordMailResult({ ok: false, subject, error: msg, nowMs: this.now() });
      }
      if (this.logger && typeof this.logger.warn === 'function') {
        this.logger.warn(`[adapt-mail] 邮件通知发送失败 (${eventType} / ${ticket && ticket.ticketNo}): ${msg}`);
      }
      return false;
    }
  }

  notifyManualNeededForNewTicket(ticket) {
    if (!ticket) return;
    Promise.resolve()
      .then(() => this._dispatchAdaptEmail({ eventType: 'manual_no_ai', ticket, job: null }))
      .catch(() => {});
  }

  /**
   * 异步入队（供公开 POST /v1/adapt-feedback 立即触发，不阻塞用户提交响应）。
   */
  enqueueTicket(ticketId, options = {}) {
    if (!this.enabled || this._closed) return false;
    const id = Number(ticketId);
    if (!Number.isFinite(id) || id <= 0) return false;
    if (this._queuedTicketIds.has(id)) return true;

    this._queuedTicketIds.add(id);
    this._queue.push({ ticketId: id, options });
    this._drainQueue();
    return true;
  }

  _drainQueue() {
    if (this._processing || this._closed) return;
    const next = this._queue.shift();
    if (!next) {
      this._notifyIdle();
      return;
    }
    this._processing = true;
    Promise.resolve()
      .then(() => this.analyzeTicketNow(next.ticketId, next.options))
      .catch((err) => {
        if (this.logger && typeof this.logger.error === 'function') {
          this.logger.error(`[adapt-ai] 自动分析工单 #${next.ticketId} 异常:`, err && err.message ? err.message : err);
        }
      })
      .finally(() => {
        this._queuedTicketIds.delete(next.ticketId);
        this._processing = false;
        this._drainQueue();
      });
  }

  _notifyIdle() {
    if (this._processing || this._queue.length > 0) return;
    const waiters = this._idleWaiters.splice(0, this._idleWaiters.length);
    for (const resolve of waiters) resolve();
  }

  waitForIdle() {
    if (!this._processing && this._queue.length === 0) return Promise.resolve();
    return new Promise((resolve) => this._idleWaiters.push(resolve));
  }

  async close() {
    this._closed = true;
    this._queue.length = 0;
    this._queuedTicketIds.clear();
    await this.waitForIdle();
  }

  computeNextRulesVersion(nowMs) {
    const d = new Date(nowMs);
    const prefix = `${d.getFullYear()}.${String(d.getMonth() + 1).padStart(2, '0')}.${String(d.getDate()).padStart(2, '0')}`;
    const latest = this.academicRulesStore.getLatest();
    const history = this.academicRulesStore.listHistory(50);
    const allVersions = [latest.rulesVersion, ...history.map((h) => h.rulesVersion)];
    let maxSeq = 0;
    for (const ver of allVersions) {
      const m = String(ver || '').match(/^(\d{4}\.\d{2}\.\d{2})\.(\d+)$/);
      if (m && m[1] === prefix) {
        const seq = Number.parseInt(m[2], 10);
        if (Number.isFinite(seq) && seq > maxSeq) maxSeq = seq;
      }
    }
    return `${prefix}.${maxSeq + 1}`;
  }

  async _callDeepSeek(messages, model, effConfig) {
    const cfg = effConfig || this.getEffectiveConfig();
    const endpoint = normalizeChatEndpoint(cfg.baseUrl);
    const useModel = String(model || cfg.model || DEFAULT_MODEL).trim() || DEFAULT_MODEL;
    const isReasoner = /reasoner/i.test(useModel);

    const payload = {
      model: useModel,
      messages,
      max_tokens: 8192,
    };
    if (!isReasoner) {
      payload.temperature = 0.1;
      payload.response_format = { type: 'json_object' };
    }

    const doFetch = async (bodyObj) => {
      const controller = new AbortController();
      const timeoutMs = Math.max(5000, Number(cfg.timeoutMs || 120_000));
      const timer = setTimeout(() => controller.abort(), timeoutMs);
      try {
        const res = await this.fetchImpl(endpoint, {
          method: 'POST',
          headers: {
            'Content-Type': 'application/json',
            Authorization: `Bearer ${cfg.apiKey}`,
          },
          body: JSON.stringify(bodyObj),
          signal: controller.signal,
        });
        const text = await res.text();
        return { status: res.status, text };
      } finally {
        clearTimeout(timer);
      }
    };

    let resp = await doFetch(payload);
    // 兼容部分中转网关不支持 response_format=json_object
    if (resp.status === 400 && payload.response_format && /response_format/i.test(resp.text)) {
      delete payload.response_format;
      resp = await doFetch(payload);
    }

    if (resp.status < 200 || resp.status >= 300) {
      throw new Error(`DeepSeek API HTTP ${resp.status}: ${resp.text.slice(0, 300)}`);
    }

    let data;
    try {
      data = JSON.parse(resp.text);
    } catch (err) {
      throw new Error(`DeepSeek 响应非有效 JSON：${err.message}`);
    }

    const choice = data && Array.isArray(data.choices) ? data.choices[0] : null;
    const message = choice && choice.message ? choice.message : null;
    const content = String((message && message.content) || '').trim();
    const reasoning = String((message && message.reasoning_content) || '').trim();
    const usage = data && data.usage ? data.usage : {};

    if (!content) {
      throw new Error('DeepSeek 返回内容为空');
    }

    return {
      content,
      reasoning,
      promptTokens: Number(usage.prompt_tokens) || 0,
      completionTokens: Number(usage.completion_tokens) || 0,
    };
  }

  /**
   * 立即分析单条工单（含预提纯 → DeepSeek 生成 → 安全审计+沙箱试跑 → 失败自修复 → 按策略自动热发布）。
   */
  async analyzeTicketNow(ticketId, {
    triggerMode = 'manual',
    model,
    autoPublish,
    publishedBy,
  } = {}) {
    const eff = this.getEffectiveConfig();
    if (!eff.enabled || !eff.apiKey) {
      const err = new Error('未配置 DeepSeek API Key，请在管理后台「AI 与邮件设置」或服务端 .env 中填写后重试');
      err.statusCode = 503;
      throw err;
    }

    const ticket = this.adaptFeedbackStore.getById(ticketId, { includeHtml: true });
    if (!ticket) {
      const err = new Error('工单不存在');
      err.statusCode = 404;
      throw err;
    }

    const useModel = String(model || eff.model || DEFAULT_MODEL).trim() || DEFAULT_MODEL;
    const startedAt = this.now();
    const job = this.aiJobStore.createJob({
      ticketId: ticket.id,
      ticketNo: ticket.ticketNo,
      schoolName: ticket.schoolName,
      model: useModel,
      triggerMode,
      nowMs: startedAt,
    });

    const maxRetries = Math.max(0, Math.min(3, Number(eff.maxRetries ?? 1)));
    const maxAttempts = maxRetries + 1;
    const minConfidence = Number(eff.minConfidence ?? 0.72);

    let totalPromptTokens = 0;
    let totalCompletionTokens = 0;
    let lastReasoning = '';
    let lastPatch = null;
    let lastVerify = null;
    let attempts = 0;

    try {
      const digest = buildHtmlAnalysisDigest(ticket);
      const messages = [
        { role: 'system', content: buildAdaptSystemPrompt() },
        {
          role: 'user',
          content: `请分析以下高校教务反馈样本并输出严格 JSON 适配补丁：\n\n${digest.digestText}`,
        },
      ];

      for (let attempt = 1; attempt <= maxAttempts; attempt++) {
        attempts = attempt;
        const llm = await this._callDeepSeek(messages, useModel, eff);
        totalPromptTokens += llm.promptTokens;
        totalCompletionTokens += llm.completionTokens;
        if (llm.reasoning) lastReasoning = llm.reasoning.slice(0, 2800);

        const jsonStr = extractJsonObject(llm.content);
        if (!jsonStr) {
          lastVerify = {
            ok: false,
            errors: ['模型回复中未提取到合法 JSON 对象'],
            warnings: [],
            checks: [{ name: 'json_parse', ok: false, detail: '无法定位 JSON 对象' }],
            dryRunSummary: {},
            normalizedPatch: null,
          };
        } else {
          let parsedPatch = null;
          try {
            parsedPatch = JSON.parse(jsonStr);
          } catch (err) {
            lastVerify = {
              ok: false,
              errors: [`JSON 解析失败：${err.message}`],
              warnings: [],
              checks: [{ name: 'json_parse', ok: false, detail: err.message }],
              dryRunSummary: {},
              normalizedPatch: null,
            };
          }

          if (parsedPatch) {
            lastVerify = await verifyAdaptPatch(parsedPatch, ticket, { minConfidence });
            lastPatch = lastVerify.normalizedPatch || parsedPatch;
          }
        }

        if (lastVerify && lastVerify.ok) {
          break;
        }

        // 若模型明确判定 unsupported，或已是最后一轮，不再重试
        if ((lastPatch && lastPatch.strategy === 'unsupported') || attempt >= maxAttempts) {
          break;
        }

        // 自修复轮：把精确的校验/沙箱报错回喂给 DeepSeek
        messages.push({ role: 'assistant', content: llm.content.slice(0, 12_000) });
        messages.push({
          role: 'user',
          content:
            `你上一轮生成的适配方案未通过自动化校验与离线沙箱试跑，错误如下：\n` +
            `- ${(lastVerify.errors || []).join('\n- ')}\n\n` +
            `请严格修正上述问题，确保：\n` +
            `1. 零语法错误、无任何禁止的外部 URL / Cookie / eval 等危险调用；\n` +
            `2. 课表脚本在 fetch 失败时能直接解析当前抓取 HTML/iframe 中的 DOM 表格并抽出有效课程，且必调 saveImportedCourses 与 notifyTaskCompletion；\n` +
            `3. 重新输出完整的纯 JSON 对象。`,
        });
      }

      const elapsedMs = Math.max(0, this.now() - startedAt);
      const strategy = (lastPatch && lastPatch.strategy) || '';
      const detectedSystem = (lastPatch && lastPatch.detectedSystem) || '';
      const confidence = (lastPatch && Number(lastPatch.confidence)) || 0;
      const analysisSummary = (lastPatch && lastPatch.analysisSummary) || '';

      if (lastVerify && lastVerify.ok && lastVerify.normalizedPatch) {
        const allowAuto = this.shouldAutoPublish(strategy, autoPublish);
        if (allowAuto) {
          const pubResult = this._publishNormalizedPatch(
            ticket,
            lastVerify.normalizedPatch,
            lastVerify.dryRunSummary,
            {
              publishedBy: publishedBy || (triggerMode === 'auto' ? 'deepseek-auto' : 'admin+deepseek'),
              nowMs: this.now(),
            }
          );

          const finalPublished = this.aiJobStore.updateJob(job.id, {
            status: 'published',
            detectedSystem,
            strategy,
            confidence,
            analysisSummary,
            reasoningExcerpt: lastReasoning,
            patch: lastVerify.normalizedPatch,
            verification: {
              ok: true,
              checks: lastVerify.checks,
              warnings: lastVerify.warnings,
              dryRunSummary: lastVerify.dryRunSummary,
            },
            publishedRulesVersion: pubResult.rulesVersion,
            publishedPackId: pubResult.id,
            errorMessage: '',
            attempts,
            promptTokens: totalPromptTokens,
            completionTokens: totalCompletionTokens,
            elapsedMs,
          }, this.now());
          await this._dispatchAdaptEmail({ eventType: 'published', ticket, job: finalPublished });
          return finalPublished;
        }

        // 校验通过但当前策略不自动发布：保存为已校验草稿
        this._appendTicketNote(ticket, `[DeepSeek 草稿就绪] 模型 ${useModel} 识别为「${detectedSystem || strategy}」，离线校验通过，可在后台一键合入热发布。`, ticket.status === 'pending' ? 'in_progress' : undefined);
        const finalDraft = this.aiJobStore.updateJob(job.id, {
          status: 'verified_draft',
          detectedSystem,
          strategy,
          confidence,
          analysisSummary,
          reasoningExcerpt: lastReasoning,
          patch: lastVerify.normalizedPatch,
          verification: {
            ok: true,
            checks: lastVerify.checks,
            warnings: lastVerify.warnings,
            dryRunSummary: lastVerify.dryRunSummary,
          },
          errorMessage: '',
          attempts,
          promptTokens: totalPromptTokens,
          completionTokens: totalCompletionTokens,
          elapsedMs,
        }, this.now());
        await this._dispatchAdaptEmail({ eventType: 'verified_draft', ticket, job: finalDraft });
        return finalDraft;
      }

      // 校验未通过：保留失败诊断，绝不污染线上规则包
      const errText = (lastVerify && lastVerify.errors && lastVerify.errors.length > 0)
        ? lastVerify.errors.join('；')
        : 'AI 适配结果未通过自动化校验';
      this._appendTicketNote(ticket, `[DeepSeek 未通过校验] ${errText.slice(0, 260)}`, ticket.status === 'pending' ? 'in_progress' : undefined);

      const finalVerifyFailed = this.aiJobStore.updateJob(job.id, {
        status: 'verification_failed',
        detectedSystem,
        strategy,
        confidence,
        analysisSummary,
        reasoningExcerpt: lastReasoning,
        patch: lastPatch,
        verification: lastVerify ? {
          ok: false,
          errors: lastVerify.errors,
          warnings: lastVerify.warnings,
          checks: lastVerify.checks,
          dryRunSummary: lastVerify.dryRunSummary,
        } : null,
        errorMessage: errText,
        attempts,
        promptTokens: totalPromptTokens,
        completionTokens: totalCompletionTokens,
        elapsedMs,
      }, this.now());
      await this._dispatchAdaptEmail({ eventType: 'verification_failed', ticket, job: finalVerifyFailed });
      return finalVerifyFailed;
    } catch (err) {
      const elapsedMs = Math.max(0, this.now() - startedAt);
      const msg = err && err.message ? err.message : String(err);
      const finalFailed = this.aiJobStore.updateJob(job.id, {
        status: 'failed',
        reasoningExcerpt: lastReasoning,
        patch: lastPatch,
        errorMessage: msg,
        attempts,
        promptTokens: totalPromptTokens,
        completionTokens: totalCompletionTokens,
        elapsedMs,
      }, this.now());
      await this._dispatchAdaptEmail({ eventType: 'failed', ticket, job: finalFailed });
      return finalFailed;
    }
  }

  /**
   * 管理员对「已校验草稿」执行一键增量合并并热发布。
   */
  publishDraftJob(jobId, { publishedBy = 'admin', changelog = '' } = {}) {
    const job = this.aiJobStore.getById(jobId);
    if (!job) {
      const err = new Error('AI 解析任务不存在');
      err.statusCode = 404;
      throw err;
    }
    if (!job.patch || !job.verification || job.verification.ok !== true) {
      const err = new Error('该任务未通过安全审计与沙箱校验，禁止一键发布');
      err.statusCode = 400;
      throw err;
    }
    if (job.status === 'published' && job.publishedPackId > 0) {
      const err = new Error(`该任务已发布为版本 ${job.publishedRulesVersion}`);
      err.statusCode = 409;
      throw err;
    }

    const ticket = this.adaptFeedbackStore.getById(job.ticketId, { includeHtml: false });
    const pubResult = this._publishNormalizedPatch(
      ticket || { id: job.ticketId, schoolName: job.schoolName, adminNote: '', status: 'in_progress' },
      job.patch,
      job.verification.dryRunSummary || {},
      { publishedBy, changelog, nowMs: this.now() }
    );

    const updatedJob = this.aiJobStore.updateJob(job.id, {
      status: 'published',
      publishedRulesVersion: pubResult.rulesVersion,
      publishedPackId: pubResult.id,
    }, this.now());

    return { job: updatedJob, published: pubResult };
  }

  _publishNormalizedPatch(ticket, normalizedPatch, dryRunSummary, { publishedBy, changelog = '', nowMs }) {
    const latest = this.academicRulesStore.getLatest();
    const publishNowMs = Math.max(Number(nowMs) || Date.now(), (Number(latest.createdAt) || 0) + 1);
    const nextVersion = this.computeNextRulesVersion(publishNowMs);
    const mergedPack = mergePatchIntoPack(latest.pack, normalizedPatch, nextVersion, changelog);
    const published = this.academicRulesStore.publish(mergedPack, { publishedBy, nowMs: publishNowMs });

    if (ticket && ticket.id) {
      const summaryMetric = dryRunSummary && dryRunSummary.coursesCount
        ? `沙箱实测抽出 ${dryRunSummary.coursesCount} 条课程`
        : (dryRunSummary && dryRunSummary.matchedTables
          ? `命中 ${dryRunSummary.matchedTables} 张表格（${dryRunSummary.aliasCount || 0} 条别名）`
          : '校验通过');
      const noteLine = `[DeepSeek 自动热发布 ${published.rulesVersion}] ${normalizedPatch.detectedSystem || normalizedPatch.strategy} · ${summaryMetric}`;
      this._appendTicketNote(ticket, noteLine, 'done', nowMs);
    }

    return published;
  }

  _appendTicketNote(ticket, line, nextStatus, nowMs = this.now()) {
    if (!ticket || !ticket.id) return;
    const latestTicket = this.adaptFeedbackStore.getById(ticket.id, { includeHtml: false });
    if (!latestTicket) return;
    const prev = (latestTicket.adminNote || '').trim();
    const combined = prev ? `${prev}\n${line}` : line;
    this.adaptFeedbackStore.update(ticket.id, {
      status: nextStatus || latestTicket.status,
      adminNote: combined.slice(0, 2000),
    }, nowMs);
  }
}

module.exports = {
  DEFAULT_BASE_URL,
  DEFAULT_MODEL,
  normalizeChatEndpoint,
  extractJsonObject,
  buildAdaptSystemPrompt,
  AdaptAiService,
};
