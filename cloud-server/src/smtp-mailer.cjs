'use strict';

const net = require('node:net');
const tls = require('node:tls');
const crypto = require('node:crypto');

function escapeHtml(str) {
  return String(str ?? '')
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;');
}

function encodeMimeWord(text) {
  const s = String(text || '');
  if (/^[\x20-\x7E]*$/.test(s)) return s;
  return `=?UTF-8?B?${Buffer.from(s, 'utf8').toString('base64')}?=`;
}

function wrapBase64(b64) {
  return b64.replace(/.{1,76}/g, '$&\r\n').replace(/\r\n$/, '');
}

function sanitizeHeaderValue(value) {
  return String(value || '').replace(/[\r\n]+/g, ' ').trim();
}

/**
 * 构造标准 RFC 5322 + UTF-8 Base64 HTML 邮件正文（避免中文乱码与裸点转义问题）。
 */
function buildRawMimeMessage({ from, fromName = 'UniversityToDo 适配助手', toList, subject, html }) {
  const cleanFrom = sanitizeHeaderValue(from);
  const cleanTo = toList.map(sanitizeHeaderValue).filter(Boolean);
  const domain = (cleanFrom.split('@')[1] || 'universitytodo.local').replace(/[^A-Za-z0-9.-]/g, '');
  const msgId = `<${Date.now()}.${crypto.randomBytes(6).toString('hex')}@${domain}>`;
  const headers = [
    `From: ${encodeMimeWord(fromName)} <${cleanFrom}>`,
    `To: ${cleanTo.join(', ')}`,
    `Subject: ${encodeMimeWord(sanitizeHeaderValue(subject))}`,
    `Date: ${new Date().toUTCString()}`,
    `Message-ID: ${msgId}`,
    'MIME-Version: 1.0',
    'Content-Type: text/html; charset=UTF-8',
    'Content-Transfer-Encoding: base64',
  ];
  const bodyB64 = wrapBase64(Buffer.from(String(html || ''), 'utf8').toString('base64'));
  return `${headers.join('\r\n')}\r\n\r\n${bodyB64}\r\n`;
}

/**
 * 零依赖 SMTP 客户端（支持 SSL/TLS 465、STARTTLS 587、明文 25 以及 AUTH LOGIN / AUTH PLAIN）。
 */
class SmtpClient {
  constructor(options) {
    this.host = String(options.host || '').trim();
    this.port = Number(options.port || 465);
    this.secure = String(options.secure || 'ssl').toLowerCase(); // 'ssl' | 'starttls' | 'none'
    this.username = String(options.username || '').trim();
    this.password = String(options.password || '');
    this.timeoutMs = Math.max(3000, Number(options.timeoutMs || 15_000));
    this.rejectUnauthorized = options.rejectUnauthorized !== false;
    this.socket = null;
    this.buffer = '';
    this.pendingResolve = null;
    this.pendingReject = null;
    this.pendingLines = [];
  }

  _attachSocket(sock) {
    this.socket = sock;
    this.buffer = '';
    this.pendingLines = [];
    sock.setEncoding('utf8');
    sock.setTimeout(this.timeoutMs);

    sock.on('data', (chunk) => {
      this.buffer += chunk;
      let idx;
      while ((idx = this.buffer.indexOf('\n')) >= 0) {
        const line = this.buffer.slice(0, idx).replace(/\r$/, '');
        this.buffer = this.buffer.slice(idx + 1);
        this.pendingLines.push(line);
        // SMTP 多行响应格式为 "250-..."，最后一行是 "250 ..."
        if (/^\d{3}(?: |$)/.test(line)) {
          const code = Number.parseInt(line.slice(0, 3), 10);
          const full = this.pendingLines.join('\n');
          this.pendingLines = [];
          const resolve = this.pendingResolve;
          this.pendingResolve = null;
          this.pendingReject = null;
          if (resolve) resolve({ code, text: full });
        }
      }
    });

    sock.on('timeout', () => {
      const err = new Error(`SMTP 连接或响应超时（${Math.round(this.timeoutMs / 1000)}s）`);
      this._failPending(err);
      try { sock.destroy(err); } catch (_) {}
    });

    sock.on('error', (err) => {
      this._failPending(new Error(`SMTP 网络错误：${err.message}`));
    });

    sock.on('close', () => {
      if (this.pendingReject) {
        this._failPending(new Error('SMTP 连接被远端意外关闭'));
      }
    });
  }

  _failPending(err) {
    const reject = this.pendingReject;
    this.pendingResolve = null;
    this.pendingReject = null;
    if (reject) reject(err);
  }

  _readResponse() {
    return new Promise((resolve, reject) => {
      this.pendingResolve = resolve;
      this.pendingReject = reject;
    });
  }

  async _sendCommand(cmd, expectedCodes, secretLabel = '') {
    const respPromise = this._readResponse();
    this.socket.write(`${cmd}\r\n`, 'utf8');
    const resp = await respPromise;
    if (!expectedCodes.includes(resp.code)) {
      if (resp.code === 535) {
        throw new Error('SMTP 认证失败（535）：请检查邮箱账号及授权码（QQ/163 邮箱需使用授权码而非登录密码）');
      }
      const label = secretLabel || cmd.split(' ')[0];
      throw new Error(`SMTP ${label} 失败（HTTP/SMTP ${resp.code}）：${resp.text.slice(0, 200)}`);
    }
    return resp;
  }

  async sendMail({ from, fromName, toList, subject, html }) {
    if (!this.host) throw new Error('未配置 SMTP 服务器地址');
    const recipients = Array.isArray(toList) ? toList.filter(Boolean) : [];
    if (recipients.length === 0) throw new Error('未配置收件人邮箱');

    try {
      await new Promise((resolve, reject) => {
        const onConnect = () => resolve();
        const sock = this.secure === 'ssl'
          ? tls.connect({
              host: this.host,
              port: this.port,
              servername: this.host,
              rejectUnauthorized: this.rejectUnauthorized,
            }, onConnect)
          : net.connect({ host: this.host, port: this.port }, onConnect);
        this._attachSocket(sock);
        sock.once('error', reject);
      });

      const greeting = await this._readResponse();
      if (greeting.code !== 220) {
        throw new Error(`SMTP 服务器拒绝连接（${greeting.code}）：${greeting.text.slice(0, 160)}`);
      }

      let ehloResp = await this._sendCommand('EHLO universitytodo.local', [250]);

      if (this.secure === 'starttls') {
        await this._sendCommand('STARTTLS', [220]);
        const plainSock = this.socket;
        plainSock.removeAllListeners('data');
        plainSock.removeAllListeners('timeout');
        plainSock.removeAllListeners('error');
        plainSock.removeAllListeners('close');

        await new Promise((resolve, reject) => {
          const tlsSock = tls.connect({
            socket: plainSock,
            servername: this.host,
            rejectUnauthorized: this.rejectUnauthorized,
          }, () => resolve());
          this._attachSocket(tlsSock);
          tlsSock.once('error', reject);
        });

        ehloResp = await this._sendCommand('EHLO universitytodo.local', [250]);
      }

      if (this.username) {
        const caps = ehloResp.text.toUpperCase();
        if (caps.includes('AUTH') && caps.includes('PLAIN') && !caps.includes('LOGIN')) {
          const token = Buffer.from(`\u0000${this.username}\u0000${this.password}`, 'utf8').toString('base64');
          await this._sendCommand(`AUTH PLAIN ${token}`, [235], 'AUTH PLAIN');
        } else {
          await this._sendCommand('AUTH LOGIN', [334], 'AUTH LOGIN');
          await this._sendCommand(Buffer.from(this.username, 'utf8').toString('base64'), [334], 'AUTH USER');
          await this._sendCommand(Buffer.from(this.password, 'utf8').toString('base64'), [235], 'AUTH PASS');
        }
      }

      await this._sendCommand(`MAIL FROM:<${sanitizeHeaderValue(from)}>`, [250], 'MAIL FROM');
      for (const rcpt of recipients) {
        await this._sendCommand(`RCPT TO:<${sanitizeHeaderValue(rcpt)}>`, [250, 251], 'RCPT TO');
      }

      await this._sendCommand('DATA', [354], 'DATA');
      const rawMsg = buildRawMimeMessage({ from, fromName, toList: recipients, subject, html });
      const dataRespPromise = this._readResponse();
      this.socket.write(`${rawMsg}\r\n.\r\n`, 'utf8');
      const dataResp = await dataRespPromise;
      if (dataResp.code !== 250) {
        throw new Error(`SMTP DATA 发送失败（${dataResp.code}）：${dataResp.text.slice(0, 200)}`);
      }

      try {
        await this._sendCommand('QUIT', [221, 250], 'QUIT');
      } catch (_) {
        // 部分服务器在 QUIT 后直接断开连接，忽略
      }
      return { ok: true };
    } finally {
      if (this.socket) {
        try { this.socket.end(); } catch (_) {}
        try { this.socket.destroy(); } catch (_) {}
        this.socket = null;
      }
    }
  }
}

async function sendSmtpMail(mailConfig, { subject, html }) {
  const client = new SmtpClient({
    host: mailConfig.host,
    port: mailConfig.port,
    secure: mailConfig.secure,
    username: mailConfig.username,
    password: mailConfig.password,
    timeoutMs: mailConfig.timeoutMs || 15_000,
    rejectUnauthorized: mailConfig.rejectUnauthorized !== false,
  });
  return client.sendMail({
    from: mailConfig.from || mailConfig.username,
    fromName: mailConfig.fromName || 'UniversityToDo 适配助手',
    toList: mailConfig.recipients || [],
    subject,
    html,
  });
}

const CATEGORY_NAMES = {
  schedule: '课表',
  exam: '考试信息',
  grade: '成绩与学分',
  other: '其他',
};

/**
 * 构造高校适配自动化流程完成 / 需要人工介入的结构化通知邮件。
 */
function buildAdaptNotificationEmail({ eventType, ticket, job, adminUrl = 'https://feeback.pigeon-lin.top/' }) {
  const school = (ticket && ticket.schoolName) || (job && job.schoolName) || '未知高校';
  const ticketNo = (ticket && ticket.ticketNo) || (job && job.ticketNo) || '-';
  const catLabel = CATEGORY_NAMES[(ticket && ticket.category) || 'schedule'] || '教务适配';
  const safeAdminUrl = /^https?:\/\//i.test(String(adminUrl || '')) ? String(adminUrl).trim() : 'https://feeback.pigeon-lin.top/';

  let badgeColor = '#2563eb';
  let badgeBg = '#eff6ff';
  let badgeText = '状态更新';
  let subject = `[UniversityToDo] ${school}（${ticketNo}）状态通知`;
  let headline = '';
  let actionHint = '';

  if (eventType === 'published') {
    badgeColor = '#15803d';
    badgeBg = '#dcfce7';
    badgeText = '自动化适配已完成并热发布';
    subject = `[适配完成] ${school}（${catLabel}）已自动热发布 ${job && job.publishedRulesVersion ? job.publishedRulesVersion : ''}`.trim();
    headline = `DeepSeek 已完成「${school}」的${catLabel}自动化适配，通过离线安全审计与沙箱实测，并自动发布热更新。`;
    actionHint = '无需手动操作；如需抽查规则包或回滚版本，可随时前往后台查看。';
  } else if (eventType === 'verified_draft') {
    badgeColor = '#0369a1';
    badgeBg = '#e0f2fe';
    badgeText = '草稿已过审 · 待人工一键发布';
    subject = `[待人工发布] ${school}（${catLabel}）AI 适配草稿已通过沙箱验证`;
    headline = `DeepSeek 已为「${school}」生成${catLabel}适配方案并通过离线沙箱校验，但当前策略为草稿审核模式，等待你确认发布。`;
    actionHint = '请打开反馈管理后台，检查生成的补丁 JSON 后点击「一键合入并热发布」。';
  } else if (eventType === 'manual_no_ai') {
    badgeColor = '#b45309';
    badgeBg = '#fef3c7';
    badgeText = '新适配工单 · 需人工介入';
    subject = `[需人工介入] 收到新的高校适配申请：${school}（${catLabel}）`;
    headline = `用户提交了「${school}」的${catLabel}适配样本，因当前未配置 DeepSeek API 或已关闭自动解析，需要你人工介入处理。`;
    actionHint = '请前往反馈管理后台下载脱敏 HTML 样本，或在「AI 与邮件设置」中填写 DeepSeek API Key 启用自动适配。';
  } else {
    badgeColor = '#dc2626';
    badgeBg = '#fee2e2';
    badgeText = '自动适配未通过 · 需人工介入';
    subject = `[需人工介入] ${school}（${catLabel}）自动适配失败，请排查`;
    headline = `DeepSeek 对「${school}」的${catLabel}自动适配未能通过校验或调用出错（线上规则包未受影响），需要你人工介入接管。`;
    actionHint = '请前往反馈管理后台查看沙箱报错与脱敏 HTML 样本，调整脚本或手动发布规则包。';
  }

  const dryRun = (job && job.verification && job.verification.dryRunSummary) || {};
  const metricParts = [];
  if (dryRun.coursesCount > 0) metricParts.push(`沙箱抽出 ${dryRun.coursesCount} 条课程`);
  if (dryRun.matchedTables > 0) metricParts.push(`命中 ${dryRun.matchedTables} 张表格`);
  if (job && job.confidence) metricParts.push(`置信度 ${Math.round(job.confidence * 100)}%`);
  if (job && job.attempts) metricParts.push(`尝试 ${job.attempts} 轮`);

  const rows = [
    ['高校名称', school],
    ['工单编号', ticketNo],
    ['适配类型', catLabel],
    ticket && ticket.pageUrl ? ['教务网址', ticket.pageUrl] : null,
    job && job.model ? ['使用模型', job.model] : null,
    job && job.detectedSystem ? ['识别系统', job.detectedSystem] : null,
    job && job.publishedRulesVersion ? ['发布版本', job.publishedRulesVersion] : null,
    metricParts.length > 0 ? ['验证指标', metricParts.join(' · ')] : null,
    job && job.analysisSummary ? ['分析摘要', job.analysisSummary] : null,
    job && job.errorMessage ? ['失败原因', job.errorMessage] : null,
    ticket && ticket.userNote ? ['用户说明', ticket.userNote] : null,
  ].filter(Boolean);

  const tableRowsHtml = rows.map(([k, v]) =>
    `<tr><td style="padding:7px 10px;color:#64748b;white-space:nowrap;vertical-align:top;border-bottom:1px solid #eef2f7;">${escapeHtml(k)}</td>` +
    `<td style="padding:7px 10px;color:#0f172a;word-break:break-all;border-bottom:1px solid #eef2f7;">${escapeHtml(v)}</td></tr>`
  ).join('');

  const html = `<!DOCTYPE html><html lang="zh-CN"><body style="margin:0;padding:20px;background:#f3f5f9;font-family:-apple-system,BlinkMacSystemFont,'Segoe UI','PingFang SC','Microsoft YaHei',sans-serif;">
  <div style="max-width:620px;margin:0 auto;background:#ffffff;border:1px solid #e5e7eb;border-radius:12px;overflow:hidden;">
    <div style="padding:18px 22px;border-bottom:1px solid #e5e7eb;background:#f8fafc;">
      <span style="display:inline-block;padding:3px 10px;border-radius:999px;font-size:12px;font-weight:600;color:${badgeColor};background:${badgeBg};">${escapeHtml(badgeText)}</span>
      <h2 style="margin:10px 0 4px 0;font-size:18px;color:#0f172a;">${escapeHtml(school)} · ${escapeHtml(catLabel)}</h2>
      <p style="margin:0;font-size:13px;color:#475569;line-height:1.55;">${escapeHtml(headline)}</p>
    </div>
    <div style="padding:16px 22px;">
      <table style="width:100%;border-collapse:collapse;font-size:13px;">${tableRowsHtml}</table>
      <p style="margin:14px 0 16px 0;font-size:13px;color:#475569;">${escapeHtml(actionHint)}</p>
      <a href="${escapeHtml(safeAdminUrl)}" style="display:inline-block;padding:9px 18px;background:#2563eb;color:#ffffff;text-decoration:none;border-radius:8px;font-size:13px;font-weight:600;">打开高校适配管理后台</a>
    </div>
    <div style="padding:12px 22px;background:#f8fafc;border-top:1px solid #e5e7eb;font-size:12px;color:#94a3b8;">
      UniversityToDo 自动化高校教务适配系统 · 本邮件由服务端自动发送
    </div>
  </div>
</body></html>`;

  return { subject, html };
}

module.exports = {
  SmtpClient,
  sendSmtpMail,
  buildRawMimeMessage,
  buildAdaptNotificationEmail,
};
