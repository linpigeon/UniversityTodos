'use strict';

/**
 * 零外部依赖的「高校教务适配反馈」Web 管理后台（GET /feedback-admin，亦在 feeback.pigeon-lin.top 根路径直出）。
 * - 复用统一云服务管理员账号体系（/v1/auth/login 或 Bearer Token）；
 * - 支持状态统计、按学校/工单号/类型/状态筛选、查看脱敏 HTML、一键下载 .html / .json 样本包、修改状态与备注、删除；
 * - 全部动态数据通过 textContent 渲染，兼容严格 CSP 与暗黑模式。
 */
function renderFeedbackAdminHtml() {
  return `<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>高校教务适配反馈管理 · UniversityToDo</title>
<style>
  :root {
    --bg: #f3f5f9;
    --card: #ffffff;
    --surface: #f8fafc;
    --border: #e5e7eb;
    --border-strong: #d1d5db;
    --text: #0f172a;
    --text-2: #475569;
    --muted: #64748b;
    --accent: #2563eb;
    --accent-hover: #1d4ed8;
    --accent-soft: #eff6ff;
    --ok: #15803d;
    --ok-bg: #dcfce7;
    --warn: #b45309;
    --warn-bg: #fef3c7;
    --err: #dc2626;
    --err-bg: #fee2e2;
    --info: #0369a1;
    --info-bg: #e0f2fe;
    --code-bg: #0f172a;
    --code-fg: #e2e8f0;
  }
  @media (prefers-color-scheme: dark) {
    :root {
      --bg: #0b1120;
      --card: #111c33;
      --surface: #16223d;
      --border: #1e293b;
      --border-strong: #334155;
      --text: #f1f5f9;
      --text-2: #cbd5e1;
      --muted: #94a3b8;
      --accent: #3b82f6;
      --accent-hover: #60a5fa;
      --accent-soft: rgba(59, 130, 246, 0.16);
      --ok: #4ade80;
      --ok-bg: rgba(34, 197, 94, 0.16);
      --warn: #fbbf24;
      --warn-bg: rgba(245, 158, 11, 0.18);
      --err: #f87171;
      --err-bg: rgba(239, 68, 68, 0.18);
      --info: #38bdf8;
      --info-bg: rgba(56, 189, 248, 0.16);
      --code-bg: #060b16;
      --code-fg: #e2e8f0;
    }
  }
  * { box-sizing: border-box; }
  body {
    margin: 0;
    font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", "PingFang SC", "Microsoft YaHei", sans-serif;
    background: var(--bg);
    color: var(--text);
    font-size: 13.5px;
    line-height: 1.5;
  }
  .hidden { display: none !important; }
  .mono { font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace; font-size: 12px; }
  .muted { color: var(--muted); font-size: 12px; }
  .wrap { max-width: 1280px; margin: 0 auto; padding: 20px; }
  .card {
    background: var(--card);
    border: 1px solid var(--border);
    border-radius: 12px;
    padding: 18px;
  }
  .topbar {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    justify-content: space-between;
    gap: 12px;
    margin-bottom: 16px;
  }
  .topbar h1 { margin: 0; font-size: 20px; }
  .row { display: flex; flex-wrap: wrap; gap: 10px; align-items: center; }
  .stats {
    display: grid;
    grid-template-columns: repeat(auto-fit, minmax(150px, 1fr));
    gap: 12px;
    margin-bottom: 16px;
  }
  .stat {
    background: var(--card);
    border: 1px solid var(--border);
    border-radius: 12px;
    padding: 14px 16px;
  }
  .stat .num { font-size: 24px; font-weight: 700; margin-top: 4px; }
  input[type="text"], input[type="password"], select, textarea {
    padding: 8px 11px;
    border: 1px solid var(--border);
    border-radius: 8px;
    background: var(--surface);
    color: var(--text);
    font-size: 13px;
    outline: none;
  }
  input[type="text"]:focus, input[type="password"]:focus, select:focus, textarea:focus {
    border-color: var(--accent);
  }
  button {
    padding: 8px 13px;
    border-radius: 8px;
    border: 1px solid var(--border);
    background: var(--card);
    color: var(--text);
    font-size: 13px;
    font-weight: 500;
    cursor: pointer;
  }
  button:hover:not(:disabled) { background: var(--surface); border-color: var(--border-strong); }
  button.primary { background: var(--accent); border-color: var(--accent); color: #fff; }
  button.primary:hover:not(:disabled) { background: var(--accent-hover); }
  button.danger { color: var(--err); border-color: rgba(220,38,38,0.4); }
  button:disabled { opacity: 0.55; cursor: not-allowed; }
  .badge {
    display: inline-block;
    padding: 2px 8px;
    border-radius: 999px;
    font-size: 11.5px;
    font-weight: 600;
  }
  .b-pending { background: var(--warn-bg); color: var(--warn); }
  .b-in_progress { background: var(--info-bg); color: var(--info); }
  .b-done { background: var(--ok-bg); color: var(--ok); }
  .b-ignored { background: var(--surface); color: var(--muted); }
  .b-cat { background: var(--accent-soft); color: var(--accent); }
  .split {
    display: grid;
    grid-template-columns: minmax(340px, 430px) minmax(0, 1fr);
    gap: 16px;
    align-items: start;
  }
  @media (max-width: 920px) {
    .split { grid-template-columns: 1fr; }
  }
  .list-item {
    border: 1px solid var(--border);
    border-radius: 10px;
    padding: 12px;
    margin-bottom: 10px;
    cursor: pointer;
    background: var(--surface);
  }
  .list-item:hover { border-color: var(--accent); }
  .list-item.active { border-color: var(--accent); background: var(--accent-soft); }
  .list-title { font-weight: 600; font-size: 14px; }
  .code-box {
    background: var(--code-bg);
    color: var(--code-fg);
    border-radius: 10px;
    padding: 12px;
    max-height: 440px;
    overflow: auto;
    white-space: pre-wrap;
    word-break: break-all;
    font-size: 12px;
    line-height: 1.45;
  }
  .kv { display: grid; grid-template-columns: 96px 1fr; gap: 6px 10px; margin: 10px 0; font-size: 13px; }
  .kv .k { color: var(--muted); }
  .login-box { max-width: 420px; margin: 64px auto; }
  .field { margin-bottom: 12px; }
  .field label { display: block; font-size: 12px; color: var(--muted); margin-bottom: 4px; }
  .field input, .field textarea { width: 100%; }
  .msg-ok { color: var(--ok); font-size: 12.5px; margin-top: 8px; }
  .msg-err { color: var(--err); font-size: 12.5px; margin-top: 8px; }
</style>
</head>
<body>
<div class="wrap">
  <!-- 登录视图 -->
  <div id="loginPanel" class="card login-box">
    <h1 style="margin:0 0 6px 0;font-size:19px;">高校教务适配反馈后台</h1>
    <div class="muted" style="margin-bottom:16px;">请使用 UniversityToDo 云服务管理员账号登录查看与下载用户提交的脱敏页面样本。</div>
    <div class="field">
      <label for="loginUser">管理员用户名</label>
      <input id="loginUser" type="text" placeholder="输入管理员 userId" autocomplete="username">
    </div>
    <div class="field">
      <label for="loginPass">密码</label>
      <input id="loginPass" type="password" placeholder="输入管理员密码" autocomplete="current-password">
    </div>
    <div class="field">
      <label for="loginToken">或直接粘贴管理员 Bearer Token（可选）</label>
      <input id="loginToken" type="password" placeholder="留空则使用上方账号密码登录">
    </div>
    <button id="loginBtn" class="primary" style="width:100%;">登录管理后台</button>
    <div id="loginError" class="msg-err hidden"></div>
  </div>

  <!-- 主后台视图 -->
  <div id="appPanel" class="hidden">
    <div class="topbar">
      <div>
        <h1>高校教务适配反馈管理</h1>
        <div class="muted">接收客户端脱敏上传的课表 / 考试 / 成绩 HTML 样本，支持 DeepSeek V4.1 Flash 自动解析、沙箱验证与热更新发布</div>
        <div id="aiStatusBanner" class="muted" style="margin-top:4px;"></div>
      </div>
      <div class="row">
        <span id="adminIdentity" class="muted"></span>
        <button id="tabFeedbackBtn" class="primary">适配反馈工单</button>
        <button id="tabRulesBtn">适配资源包热更新</button>
        <button id="tabSettingsBtn">AI 与邮件设置</button>
        <button id="refreshBtn">刷新</button>
        <a href="/admin" style="text-decoration:none;"><button type="button">统一云控制台</button></a>
        <button id="logoutBtn" class="danger">退出登录</button>
      </div>
    </div>

    <div id="feedbackSection">

    <div class="stats">
      <div class="stat"><div class="muted">全部工单</div><div id="statTotal" class="num">0</div></div>
      <div class="stat"><div class="muted">待处理</div><div id="statPending" class="num" style="color:var(--warn);">0</div></div>
      <div class="stat"><div class="muted">适配中</div><div id="statProgress" class="num" style="color:var(--info);">0</div></div>
      <div class="stat"><div class="muted">已适配</div><div id="statDone" class="num" style="color:var(--ok);">0</div></div>
    </div>

    <div class="card" style="margin-bottom:16px;">
      <div class="row">
        <input id="filterQuery" type="text" placeholder="搜索学校名称、工单号、网址、说明…" style="flex:1;min-width:200px;">
        <select id="filterStatus" style="width:130px;">
          <option value="all">全部状态</option>
          <option value="pending">待处理</option>
          <option value="in_progress">适配中</option>
          <option value="done">已适配</option>
          <option value="ignored">忽略</option>
        </select>
        <select id="filterCategory" style="width:130px;">
          <option value="all">全部类型</option>
          <option value="schedule">课表</option>
          <option value="exam">考试信息</option>
          <option value="grade">成绩与学分</option>
          <option value="other">其他</option>
        </select>
        <button id="searchBtn" class="primary">筛选</button>
      </div>
    </div>

    <div class="split">
      <div class="card">
        <div class="row" style="justify-content:space-between;margin-bottom:10px;">
          <strong>适配申请列表</strong>
          <span id="listCountText" class="muted">共 0 条</span>
        </div>
        <div id="listContainer"></div>
      </div>

      <div class="card">
        <div id="detailEmpty" class="muted" style="padding:36px 12px;text-align:center;">
          请从左侧点击一条适配申请查看详情与脱敏 HTML 样本
        </div>
        <div id="detailView" class="hidden">
          <div class="row" style="justify-content:space-between;">
            <div>
              <span id="detailSchool" style="font-size:17px;font-weight:700;"></span>
              <span id="detailTicket" class="mono muted" style="margin-left:8px;"></span>
            </div>
            <div class="row">
              <button id="dlHtmlBtn" class="primary">下载 .html 样本</button>
              <button id="dlJsonBtn">下载 .json 完整包</button>
              <button id="copyHtmlBtn">复制 HTML</button>
              <button id="deleteBtn" class="danger">删除</button>
            </div>
          </div>

          <div class="kv">
            <div class="k">类型 / 状态</div><div id="detailBadges"></div>
            <div class="k">教务网址</div><div id="detailUrl" class="mono" style="word-break:break-all;"></div>
            <div class="k">客户端诊断</div><div id="detailParserNote"></div>
            <div class="k">用户说明</div><div id="detailUserNote"></div>
            <div class="k">联系方式</div><div id="detailContact"></div>
            <div class="k">客户端版本</div><div id="detailAppInfo"></div>
            <div class="k">隐私脱敏</div><div id="detailRedaction"></div>
            <div class="k">提交时间</div><div id="detailCreated"></div>
          </div>

          <div style="border-top:1px solid var(--border);padding-top:12px;margin:12px 0;">
            <div class="row" style="margin-bottom:8px;">
              <label for="editStatus" class="muted">处理状态：</label>
              <select id="editStatus" style="width:140px;">
                <option value="pending">待处理</option>
                <option value="in_progress">适配中</option>
                <option value="done">已适配</option>
                <option value="ignored">忽略</option>
              </select>
              <button id="saveStatusBtn" class="primary">保存状态与备注</button>
              <span id="saveMsg" class="msg-ok" style="margin:0;"></span>
            </div>
            <textarea id="editAdminNote" rows="2" style="width:100%;" placeholder="填写管理员处理备注（例如：已在 v1.7.4 接入强智适配）"></textarea>
          </div>

          <div id="aiPanel" style="border-top:1px solid var(--border);padding-top:12px;margin:12px 0;">
            <div class="row" style="justify-content:space-between;margin-bottom:8px;">
              <strong>DeepSeek 自动适配与离线沙箱验证</strong>
              <span id="aiJobStatusBadge" class="badge b-ignored">未分析</span>
            </div>
            <div class="row" style="margin-bottom:8px;">
              <select id="aiModelSelect" style="width:180px;">
                <option value="deepseek-flash">deepseek-flash (V4.1 Flash)</option>
                <option value="deepseek-reasoner">deepseek-reasoner (R1)</option>
                <option value="deepseek-chat">deepseek-chat</option>
              </select>
              <select id="aiPublishModeSelect" style="width:170px;">
                <option value="">按服务端自动发布策略</option>
                <option value="all">校验通过即自动热发布</option>
                <option value="off">仅生成并校验草稿</option>
              </select>
              <button id="aiRunBtn" class="primary" type="button">立即 AI 解析</button>
              <button id="aiPublishDraftBtn" type="button" class="hidden">一键合入并热发布</button>
              <button id="aiRollbackBtn" type="button" class="danger hidden">一键回滚此自动版本</button>
            </div>
            <div id="aiActionMsg" class="muted" style="margin-bottom:6px;"></div>
            <div id="aiReportBox" class="hidden" style="background:var(--surface);border:1px solid var(--border);border-radius:10px;padding:10px 12px;margin-bottom:8px;">
              <div id="aiReportMeta" class="muted" style="margin-bottom:6px;"></div>
              <div id="aiReportSummary" style="margin-bottom:6px;"></div>
              <div id="aiReportChecks" class="mono" style="font-size:12px;white-space:pre-wrap;margin-bottom:6px;"></div>
              <div id="aiReportError" class="msg-err hidden" style="margin:4px 0;"></div>
              <details id="aiPatchDetails" style="margin-top:6px;">
                <summary class="muted" style="cursor:pointer;">查看生成的补丁 JSON 与推理摘录</summary>
                <pre id="aiPatchCode" class="code-box mono" style="max-height:260px;margin-top:6px;"></pre>
              </details>
            </div>
          </div>

          <div class="row" style="justify-content:space-between;margin-bottom:6px;">
            <strong>脱敏 HTML 样本内容</strong>
            <span id="detailHtmlSize" class="muted"></span>
          </div>
          <pre id="detailHtmlCode" class="code-box mono"></pre>
        </div>
      </div>
    </div>
    </div>

    <!-- 适配资源包热更新发布区 -->
    <div id="rulesSection" class="hidden">
      <div class="stats">
        <div class="stat"><div class="muted">当前线上版本</div><div id="ruleStatVer" class="num mono" style="font-size:18px;">-</div></div>
        <div class="stat"><div class="muted">热更新高校数</div><div id="ruleStatSchools" class="num">0</div></div>
        <div class="stat"><div class="muted">表头识别别名</div><div id="ruleStatAliases" class="num">0</div></div>
        <div class="stat"><div class="muted">专属提取脚本</div><div id="ruleStatScripts" class="num">0</div></div>
      </div>

      <div class="split">
        <div class="card">
          <div class="row" style="justify-content:space-between;margin-bottom:10px;">
            <strong>发布新版适配资源包（客户端免更新软件热生效）</strong>
            <div class="row">
              <button id="ruleLoadSampleBtn" type="button">填入示例模板</button>
              <button id="ruleFormatBtn" type="button">格式化 JSON</button>
            </div>
          </div>
          <div class="row" style="margin-bottom:10px;">
            <div style="flex:1;min-width:180px;">
              <label for="ruleVersionInput" class="muted" style="display:block;margin-bottom:4px;">资源版本号（须递增，如 2026.12.22.1）</label>
              <input id="ruleVersionInput" type="text" style="width:100%;" placeholder="2026.12.22.1">
            </div>
            <div style="flex:2;min-width:220px;">
              <label for="ruleChangelogInput" class="muted" style="display:block;margin-bottom:4px;">更新说明（展示给客户端用户）</label>
              <input id="ruleChangelogInput" type="text" style="width:100%;" placeholder="例如：新增 XX 大学课表与成绩适配">
            </div>
          </div>
          <label for="ruleJsonInput" class="muted" style="display:block;margin-bottom:4px;">
            资源包 JSON（支持 extraSchools / examHeaderAliases / gradeHeaderAliases / schoolAcademicScripts）
          </label>
          <textarea id="ruleJsonInput" class="mono" rows="16" style="width:100%;font-size:12px;"></textarea>
          <div class="row" style="margin-top:10px;">
            <button id="rulePublishBtn" class="primary">立即发布热更新</button>
            <span id="rulePublishMsg" class="msg-ok" style="margin:0;"></span>
          </div>
        </div>

        <div class="card">
          <div class="row" style="justify-content:space-between;margin-bottom:10px;">
            <strong>已发布历史版本</strong>
            <a href="/v1/academic-rules/latest" target="_blank" style="text-decoration:none;"><button type="button">查看线上 JSON</button></a>
          </div>
          <div id="ruleHistoryContainer"></div>
        </div>
      </div>
    </div>

    <!-- AI 与邮件通知设置区 -->
    <div id="settingsSection" class="hidden">
      <div class="split" style="grid-template-columns:repeat(auto-fit,minmax(360px,1fr));">
        <!-- 左卡：DeepSeek API 配置 -->
        <div class="card">
          <div class="row" style="justify-content:space-between;margin-bottom:10px;">
            <strong>DeepSeek 自动适配 API 配置</strong>
            <span id="cfgAiBadge" class="badge b-ignored">未配置</span>
          </div>
          <div class="muted" style="margin-bottom:12px;">
            保存后立即生效（无需重启服务端），API Key 使用 AES-256-GCM 加密落盘，页面绝不回显明文密钥。
          </div>

          <div class="field">
            <label for="cfgAiApiKey">DeepSeek API Key</label>
            <input id="cfgAiApiKey" type="password" placeholder="粘贴 sk-...（留空保存则保留已存密钥）" autocomplete="off">
            <div id="cfgAiKeyHint" class="muted" style="margin-top:4px;">当前未保存密钥</div>
          </div>

          <div class="field">
            <label for="cfgAiBaseUrl">API Base URL（OpenAI 兼容地址）</label>
            <input id="cfgAiBaseUrl" type="text" placeholder="https://api.deepseek.com/v1">
          </div>

          <div class="row" style="margin-bottom:12px;">
            <div style="flex:1;min-width:170px;">
              <label for="cfgAiModel" class="muted" style="display:block;margin-bottom:4px;">默认模型</label>
              <input id="cfgAiModel" type="text" list="deepseekModelPresets" style="width:100%;" placeholder="deepseek-flash">
              <datalist id="deepseekModelPresets">
                <option value="deepseek-flash"></option>
                <option value="deepseek-reasoner"></option>
                <option value="deepseek-chat"></option>
              </datalist>
            </div>
            <div style="flex:1;min-width:170px;">
              <label for="cfgAiAutoPublish" class="muted" style="display:block;margin-bottom:4px;">自动发布策略</label>
              <select id="cfgAiAutoPublish" style="width:100%;">
                <option value="all">全自动热发布（校验通过即发）</option>
                <option value="aliases">仅表头别名自动发（脚本待审）</option>
                <option value="off">仅生成草稿（人工确认发布）</option>
              </select>
            </div>
          </div>

          <div class="row" style="margin-bottom:12px;">
            <div style="flex:1;min-width:140px;">
              <label for="cfgAiMinConf" class="muted" style="display:block;margin-bottom:4px;">最低自动发布置信度 (0.1~1.0)</label>
              <input id="cfgAiMinConf" type="text" style="width:100%;" placeholder="0.72">
            </div>
            <div style="flex:1;min-width:140px;">
              <label for="cfgAiMaxRetries" class="muted" style="display:block;margin-bottom:4px;">沙箱报错自修复重试次数 (0~3)</label>
              <input id="cfgAiMaxRetries" type="text" style="width:100%;" placeholder="1">
            </div>
          </div>

          <div class="field">
            <label style="display:flex;align-items:center;gap:8px;color:var(--text);cursor:pointer;">
              <input id="cfgAiAutoAnalyze" type="checkbox" checked>
              <span>收到新的高校适配工单后，自动进入 DeepSeek 解析队列</span>
            </label>
          </div>

          <div class="row" style="margin-top:12px;">
            <button id="cfgAiSaveBtn" class="primary" type="button">保存 DeepSeek 配置</button>
            <button id="cfgAiTestBtn" type="button">测试 API 连通</button>
            <button id="cfgAiClearKeyBtn" class="danger" type="button">清除已存密钥</button>
          </div>
          <div id="cfgAiMsg" class="muted" style="margin-top:8px;"></div>
        </div>

        <!-- 右卡：SMTP 邮件通知配置 -->
        <div class="card">
          <div class="row" style="justify-content:space-between;margin-bottom:10px;">
            <strong>自动化完成 / 人工介入邮件通知（SMTP）</strong>
            <span id="cfgMailBadge" class="badge b-ignored">未启用</span>
          </div>
          <div class="muted" style="margin-bottom:10px;">
            自动适配热发布完成，或草稿待审核 / 校验失败 / 需要人工介入时，自动发邮件提醒你。QQ / 163 邮箱请使用「SMTP 授权码」。
          </div>

          <div class="row" style="margin-bottom:12px;">
            <span class="muted">快速预设：</span>
            <button type="button" id="presetQqMailBtn" style="padding:4px 9px;font-size:12px;">QQ 邮箱 (465)</button>
            <button type="button" id="preset163MailBtn" style="padding:4px 9px;font-size:12px;">163 邮箱 (465)</button>
            <button type="button" id="presetAliMailBtn" style="padding:4px 9px;font-size:12px;">阿里企业邮 (465)</button>
            <button type="button" id="presetGmailBtn" style="padding:4px 9px;font-size:12px;">Gmail (465)</button>
          </div>

          <div class="field">
            <label style="display:flex;align-items:center;gap:8px;color:var(--text);cursor:pointer;">
              <input id="cfgMailEnabled" type="checkbox">
              <span>启用邮件通知</span>
            </label>
          </div>

          <div class="row" style="margin-bottom:12px;">
            <div style="flex:2;min-width:180px;">
              <label for="cfgMailHost" class="muted" style="display:block;margin-bottom:4px;">SMTP 服务器</label>
              <input id="cfgMailHost" type="text" style="width:100%;" placeholder="smtp.qq.com">
            </div>
            <div style="width:90px;">
              <label for="cfgMailPort" class="muted" style="display:block;margin-bottom:4px;">端口</label>
              <input id="cfgMailPort" type="text" style="width:100%;" placeholder="465">
            </div>
            <div style="width:130px;">
              <label for="cfgMailSecure" class="muted" style="display:block;margin-bottom:4px;">加密方式</label>
              <select id="cfgMailSecure" style="width:100%;">
                <option value="ssl">SSL/TLS (465)</option>
                <option value="starttls">STARTTLS (587)</option>
                <option value="none">无加密 (25)</option>
              </select>
            </div>
          </div>

          <div class="row" style="margin-bottom:12px;">
            <div style="flex:1;min-width:170px;">
              <label for="cfgMailUser" class="muted" style="display:block;margin-bottom:4px;">发件邮箱账号 (SMTP User)</label>
              <input id="cfgMailUser" type="text" style="width:100%;" placeholder="your_account@qq.com">
            </div>
            <div style="flex:1;min-width:170px;">
              <label for="cfgMailPass" class="muted" style="display:block;margin-bottom:4px;">邮箱授权码 / 密码</label>
              <input id="cfgMailPass" type="password" style="width:100%;" placeholder="留空保存则保留已存授权码" autocomplete="off">
            </div>
          </div>
          <div id="cfgMailPassHint" class="muted" style="margin:-6px 0 10px 0;">当前未保存授权码</div>

          <div class="row" style="margin-bottom:12px;">
            <div style="flex:1;min-width:170px;">
              <label for="cfgMailFrom" class="muted" style="display:block;margin-bottom:4px;">发件人邮箱（可选，留空同账号）</label>
              <input id="cfgMailFrom" type="text" style="width:100%;" placeholder="留空则使用发件邮箱账号">
            </div>
            <div style="flex:1;min-width:170px;">
              <label for="cfgMailTo" class="muted" style="display:block;margin-bottom:4px;">接收通知邮箱（支持逗号分隔多个）</label>
              <input id="cfgMailTo" type="text" style="width:100%;" placeholder="you@example.com">
            </div>
          </div>

          <div class="field">
            <label for="cfgMailAdminUrl">邮件内「打开后台」直达链接</label>
            <input id="cfgMailAdminUrl" type="text" placeholder="https://feeback.pigeon-lin.top/">
          </div>

          <div class="field">
            <label style="display:flex;align-items:center;gap:8px;color:var(--text);cursor:pointer;margin-bottom:6px;">
              <input id="cfgMailOnPublished" type="checkbox" checked>
              <span>自动化适配通过并热发布完成后通知我</span>
            </label>
            <label style="display:flex;align-items:center;gap:8px;color:var(--text);cursor:pointer;">
              <input id="cfgMailOnManual" type="checkbox" checked>
              <span>需要人工介入时通知我（草稿待审核 / 校验未通过 / API 异常 / 未配 Key 新工单）</span>
            </label>
          </div>

          <div id="cfgMailLastStatus" class="muted" style="margin-bottom:10px;"></div>

          <div class="row">
            <button id="cfgMailSaveBtn" class="primary" type="button">保存邮件配置</button>
            <button id="cfgMailTestBtn" type="button">发送测试邮件</button>
            <button id="cfgMailClearPassBtn" class="danger" type="button">清除授权码</button>
          </div>
          <div id="cfgMailMsg" class="muted" style="margin-top:8px;"></div>
        </div>
      </div>
    </div>
  </div>
</div>

<script>
(() => {
  const TOKEN_KEY = 'utodo_feedback_admin_token';
  const DEVICE_KEY = 'utodo_feedback_admin_device';
  const CAT_LABELS = { schedule: '课表', exam: '考试信息', grade: '成绩与学分', other: '其他' };
  const STATUS_LABELS = { pending: '待处理', in_progress: '适配中', done: '已适配', ignored: '忽略' };

  let token = sessionStorage.getItem(TOKEN_KEY) || '';
  let currentId = null;
  let currentDetail = null;
  let currentLatestJob = null;
  let aiStatusCache = null;

  const AI_STATUS_LABELS = {
    running: '分析中',
    published: '已自动热发布',
    verified_draft: '草稿已过审',
    verification_failed: '校验未通过',
    failed: '调用失败',
  };
  const AI_STATUS_CLASS = {
    running: 'b-in_progress',
    published: 'b-done',
    verified_draft: 'b-in_progress',
    verification_failed: 'b-pending',
    failed: 'b-pending',
  };

  function getDeviceId() {
    let id = localStorage.getItem(DEVICE_KEY);
    if (!id) {
      id = 'fb-admin-' + Math.random().toString(36).slice(2, 10);
      localStorage.setItem(DEVICE_KEY, id);
    }
    return id;
  }

  function $(id) { return document.getElementById(id); }

  function fmtTime(ms) {
    if (!ms) return '-';
    const d = new Date(ms);
    return d.toLocaleString('zh-CN', { hour12: false });
  }

  function fmtBytes(n) {
    if (!n) return '0 B';
    if (n < 1024) return n + ' B';
    return (n / 1024).toFixed(1) + ' KB';
  }

  async function apiFetch(path, options = {}) {
    const headers = Object.assign({}, options.headers || {});
    if (token) headers['Authorization'] = 'Bearer ' + token;
    headers['X-Device-Id'] = getDeviceId();
    const res = await fetch(path, Object.assign({}, options, { headers }));
    if (res.status === 401 || res.status === 403) {
      const errData = await res.json().catch(() => ({}));
      throw Object.assign(new Error(errData.error || '认证失效或非管理员账号'), { authError: true });
    }
    const data = await res.json().catch(() => ({}));
    if (!res.ok) throw new Error(data.error || ('请求失败 HTTP ' + res.status));
    return data;
  }

  function showLogin(errMsg) {
    $('appPanel').classList.add('hidden');
    $('loginPanel').classList.remove('hidden');
    const el = $('loginError');
    if (errMsg) {
      el.textContent = errMsg;
      el.classList.remove('hidden');
    } else {
      el.classList.add('hidden');
    }
  }

  function showApp(userLabel) {
    $('loginPanel').classList.add('hidden');
    $('appPanel').classList.remove('hidden');
    $('adminIdentity').textContent = userLabel ? ('管理员：' + userLabel) : '';
  }

  async function doLogin() {
    const errEl = $('loginError');
    errEl.classList.add('hidden');
    const directToken = $('loginToken').value.trim();
    const userId = $('loginUser').value.trim();
    const password = $('loginPass').value;

    $('loginBtn').disabled = true;
    try {
      if (directToken) {
        token = directToken;
      } else {
        if (!userId || !password) throw new Error('请输入管理员用户名和密码');
        const res = await fetch('/v1/auth/login', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json', 'X-Device-Id': getDeviceId() },
          body: JSON.stringify({
            username: userId,
            password,
            deviceId: getDeviceId(),
            deviceName: 'Feedback Admin Web',
            platform: 'web',
          }),
        });
        const data = await res.json().catch(() => ({}));
        if (!res.ok || !data.token) throw new Error(data.error || '登录失败');
        token = data.token;
      }
      sessionStorage.setItem(TOKEN_KEY, token);
      await loadAiStatus().catch(() => {});
      await loadList();
      showApp(userId || '已认证');
    } catch (err) {
      token = '';
      sessionStorage.removeItem(TOKEN_KEY);
      showLogin(err.message || '登录失败');
    } finally {
      $('loginBtn').disabled = false;
    }
  }

  async function loadList() {
    const qs = new URLSearchParams();
    qs.set('status', $('filterStatus').value);
    qs.set('category', $('filterCategory').value);
    const q = $('filterQuery').value.trim();
    if (q) qs.set('q', q);

    const data = await apiFetch('/v1/admin/adapt-feedback?' + qs.toString());
    const c = data.counts || {};
    $('statTotal').textContent = String(c.total || 0);
    $('statPending').textContent = String(c.pending || 0);
    $('statProgress').textContent = String(c.in_progress || 0);
    $('statDone').textContent = String(c.done || 0);
    $('listCountText').textContent = '共 ' + (data.total || 0) + ' 条';

    const container = $('listContainer');
    container.textContent = '';
    const items = data.items || [];
    if (items.length === 0) {
      const empty = document.createElement('div');
      empty.className = 'muted';
      empty.style.padding = '24px 8px';
      empty.style.textAlign = 'center';
      empty.textContent = '暂无符合条件的适配申请';
      container.appendChild(empty);
      return;
    }

    for (const item of items) {
      const div = document.createElement('div');
      div.className = 'list-item' + (item.id === currentId ? ' active' : '');
      div.addEventListener('click', () => loadDetail(item.id));

      const top = document.createElement('div');
      top.className = 'row';
      top.style.justifyContent = 'space-between';

      const title = document.createElement('span');
      title.className = 'list-title';
      title.textContent = item.schoolName;
      top.appendChild(title);

      const stBadge = document.createElement('span');
      stBadge.className = 'badge b-' + item.status;
      stBadge.textContent = STATUS_LABELS[item.status] || item.status;
      top.appendChild(stBadge);
      div.appendChild(top);

      const meta = document.createElement('div');
      meta.className = 'row';
      meta.style.marginTop = '6px';
      const catBadge = document.createElement('span');
      catBadge.className = 'badge b-cat';
      catBadge.textContent = CAT_LABELS[item.category] || item.category;
      meta.appendChild(catBadge);

      const ticket = document.createElement('span');
      ticket.className = 'mono muted';
      ticket.textContent = item.ticketNo;
      meta.appendChild(ticket);

      const size = document.createElement('span');
      size.className = 'muted';
      size.textContent = fmtBytes(item.htmlSizeBytes);
      meta.appendChild(size);
      div.appendChild(meta);

      const foot = document.createElement('div');
      foot.className = 'muted';
      foot.style.marginTop = '4px';
      foot.textContent = fmtTime(item.createdAt) + (item.pageUrl ? ' · ' + item.pageUrl : '');
      div.appendChild(foot);

      container.appendChild(div);
    }
  }

  async function loadAiStatus() {
    const data = await apiFetch('/v1/admin/adapt-ai/status');
    aiStatusCache = data;
    const banner = $('aiStatusBanner');
    if (data.enabled) {
      const pubText = data.autoPublish === 'all'
        ? '全自动无人值守热发布'
        : (data.autoPublish === 'aliases' ? '仅表头别名自动热发布' : '仅生成草稿待审核');
      banner.textContent = 'DeepSeek 自动适配已启用 · 模型：' + (data.model || 'deepseek-flash')
        + ' · 新工单自动分析：' + (data.autoAnalyze ? '开' : '关')
        + ' · 策略：' + pubText
        + ' · 邮件通知：' + (data.mailReady ? '已就绪' : (data.mailEnabled ? '配置不完整' : '未启用'))
        + (data.stats ? (' · 累计自动热发布 ' + (data.stats.published || 0) + ' 次') : '');
      const sel = $('aiModelSelect');
      if (data.model && !Array.from(sel.options).some((o) => o.value === data.model)) {
        const opt = document.createElement('option');
        opt.value = data.model;
        opt.textContent = data.model;
        sel.insertBefore(opt, sel.firstChild);
      }
      if (data.model) sel.value = data.model;
      $('aiRunBtn').disabled = false;
    } else {
      banner.textContent = 'DeepSeek 自动适配未启用 · 邮件通知：' + (data.mailReady ? '已就绪' : '未启用') + '（请点右上角「AI 与邮件设置」直接填写 API Key）';
      $('aiRunBtn').disabled = true;
    }
  }

  function renderAiJobPanel(jobs) {
    const list = Array.isArray(jobs) ? jobs : [];
    const job = list.length > 0 ? list[0] : null;
    currentLatestJob = job;
    $('aiActionMsg').textContent = '';

    const badge = $('aiJobStatusBadge');
    const reportBox = $('aiReportBox');
    const pubBtn = $('aiPublishDraftBtn');
    const rbBtn = $('aiRollbackBtn');
    pubBtn.classList.add('hidden');
    rbBtn.classList.add('hidden');

    if (!job) {
      badge.className = 'badge b-ignored';
      badge.textContent = '未分析';
      reportBox.classList.add('hidden');
      return;
    }

    badge.className = 'badge ' + (AI_STATUS_CLASS[job.status] || 'b-ignored');
    badge.textContent = (AI_STATUS_LABELS[job.status] || job.status)
      + (job.publishedRulesVersion ? (' · ' + job.publishedRulesVersion) : '');

    if (job.status === 'verified_draft' && job.verification && job.verification.ok) {
      pubBtn.classList.remove('hidden');
    }
    if (job.status === 'published' && job.publishedPackId > 0) {
      rbBtn.classList.remove('hidden');
    }

    reportBox.classList.remove('hidden');
    const metaParts = [
      '模型 ' + (job.model || '-'),
      '触发 ' + (job.triggerMode === 'auto' ? '自动' : '手动'),
      '轮次 ' + (job.attempts || 0),
      '耗时 ' + ((job.elapsedMs || 0) / 1000).toFixed(1) + 's',
      'Token ' + (job.promptTokens || 0) + '+' + (job.completionTokens || 0),
    ];
    if (job.detectedSystem) metaParts.push('识别：' + job.detectedSystem);
    if (job.strategy) metaParts.push('策略：' + job.strategy);
    if (job.confidence) metaParts.push('置信度 ' + Math.round(job.confidence * 100) + '%');
    $('aiReportMeta').textContent = metaParts.join(' · ');
    $('aiReportSummary').textContent = job.analysisSummary || '（无摘要）';

    const checkLines = [];
    if (job.verification && Array.isArray(job.verification.checks)) {
      for (const ch of job.verification.checks) {
        checkLines.push((ch.ok ? '[通过] ' : '[拦截] ') + ch.name + '：' + (ch.detail || ''));
      }
    }
    if (job.verification && job.verification.dryRunSummary && Object.keys(job.verification.dryRunSummary).length > 0) {
      checkLines.push('沙箱实测摘要：' + JSON.stringify(job.verification.dryRunSummary));
    }
    $('aiReportChecks').textContent = checkLines.join('\\n');

    const errEl = $('aiReportError');
    if (job.errorMessage) {
      errEl.textContent = '错误/阻断原因：' + job.errorMessage;
      errEl.classList.remove('hidden');
    } else {
      errEl.textContent = '';
      errEl.classList.add('hidden');
    }

    const detailPayload = {};
    if (job.patch) detailPayload.patch = job.patch;
    if (job.reasoningExcerpt) detailPayload.reasoningExcerpt = job.reasoningExcerpt;
    $('aiPatchCode').textContent = JSON.stringify(detailPayload, null, 2);
  }

  async function loadDetail(id) {
    currentId = id;
    $('saveMsg').textContent = '';
    const data = await apiFetch('/v1/admin/adapt-feedback/' + id);
    const item = data.item;
    currentDetail = item;
    renderAiJobPanel(data.aiJobs || []);

    $('detailEmpty').classList.add('hidden');
    $('detailView').classList.remove('hidden');
    $('detailSchool').textContent = item.schoolName;
    $('detailTicket').textContent = item.ticketNo;

    const badges = $('detailBadges');
    badges.textContent = '';
    const b1 = document.createElement('span');
    b1.className = 'badge b-cat';
    b1.textContent = CAT_LABELS[item.category] || item.category;
    const b2 = document.createElement('span');
    b2.className = 'badge b-' + item.status;
    b2.style.marginLeft = '6px';
    b2.textContent = STATUS_LABELS[item.status] || item.status;
    badges.appendChild(b1);
    badges.appendChild(b2);

    $('detailUrl').textContent = item.pageUrl || '-';
    $('detailParserNote').textContent = item.parserNote || '-';
    $('detailUserNote').textContent = item.userNote || '（用户未填写）';
    $('detailContact').textContent = item.contact || '（未留联系方式）';
    $('detailAppInfo').textContent = [item.platform, item.appVersion, item.clientIp].filter(Boolean).join(' · ') || '-';
    $('detailRedaction').textContent = item.redactionSummary || '已完成脱敏';
    $('detailCreated').textContent = fmtTime(item.createdAt) + '（更新：' + fmtTime(item.updatedAt) + '）';
    $('editStatus').value = item.status;
    $('editAdminNote').value = item.adminNote || '';
    $('detailHtmlSize').textContent = fmtBytes(item.htmlSizeBytes) + '（压缩后 ' + fmtBytes(item.compressedBytes) + ' · ' + item.frameCount + ' 帧）';
    $('detailHtmlCode').textContent = item.html || '';

    await loadList().catch(() => {});
  }

  async function downloadCurrent(format) {
    if (!currentId || !currentDetail) return;
    const res = await fetch('/v1/admin/adapt-feedback/' + currentId + '/download?format=' + format, {
      headers: { 'Authorization': 'Bearer ' + token, 'X-Device-Id': getDeviceId() },
    });
    if (!res.ok) throw new Error('下载失败 HTTP ' + res.status);
    const blob = await res.blob();
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = currentDetail.ticketNo + '-' + currentDetail.schoolName + '.' + format;
    document.body.appendChild(a);
    a.click();
    a.remove();
    URL.revokeObjectURL(url);
  }

  $('loginBtn').addEventListener('click', doLogin);
  $('loginPass').addEventListener('keydown', (e) => { if (e.key === 'Enter') doLogin(); });

  let activeTab = 'feedback';
  function switchTab(tab) {
    activeTab = tab;
    const isFb = tab === 'feedback';
    const isRules = tab === 'rules';
    const isSettings = tab === 'settings';
    $('feedbackSection').classList.toggle('hidden', !isFb);
    $('rulesSection').classList.toggle('hidden', !isRules);
    $('settingsSection').classList.toggle('hidden', !isSettings);
    $('tabFeedbackBtn').classList.toggle('primary', isFb);
    $('tabRulesBtn').classList.toggle('primary', isRules);
    $('tabSettingsBtn').classList.toggle('primary', isSettings);
    if (isFb) loadList().catch((e) => e.authError && showLogin(e.message));
    else if (isRules) loadRulesAdmin().catch((e) => e.authError && showLogin(e.message));
    else loadSettingsAdmin().catch((e) => e.authError && showLogin(e.message));
  }
  $('tabFeedbackBtn').addEventListener('click', () => switchTab('feedback'));
  $('tabRulesBtn').addEventListener('click', () => switchTab('rules'));
  $('tabSettingsBtn').addEventListener('click', () => switchTab('settings'));

  function renderAiSettings(ai) {
    if (!ai) return;
    const badge = $('cfgAiBadge');
    badge.className = 'badge ' + (ai.enabled ? 'b-done' : 'b-pending');
    badge.textContent = ai.enabled ? ('已启用 · ' + (ai.apiKeySource === 'admin' ? '后台配置' : '环境变量')) : '未配置密钥';
    $('cfgAiApiKey').value = '';
    $('cfgAiKeyHint').textContent = ai.hasApiKey
      ? ('当前已保存密钥：' + ai.apiKeyMasked + '（来源：' + (ai.apiKeySource === 'admin' ? '管理后台加密存库' : '服务端 .env') + '；留空保存则保持不变）')
      : '当前未保存 DeepSeek API Key，填写后点击「保存 DeepSeek 配置」立即启用';
    $('cfgAiBaseUrl').value = ai.baseUrl || 'https://api.deepseek.com/v1';
    $('cfgAiModel').value = ai.model || 'deepseek-flash';
    $('cfgAiAutoPublish').value = ai.autoPublish || 'all';
    $('cfgAiMinConf').value = String(ai.minConfidence !== undefined ? ai.minConfidence : 0.72);
    $('cfgAiMaxRetries').value = String(ai.maxRetries !== undefined ? ai.maxRetries : 1);
    $('cfgAiAutoAnalyze').checked = ai.autoAnalyze !== false;
  }

  function renderMailSettings(mail) {
    if (!mail) return;
    const badge = $('cfgMailBadge');
    if (mail.ready) {
      badge.className = 'badge b-done';
      badge.textContent = '已启用并就绪';
    } else if (mail.enabled) {
      badge.className = 'badge b-pending';
      badge.textContent = '配置不完整';
    } else {
      badge.className = 'badge b-ignored';
      badge.textContent = '未启用';
    }
    $('cfgMailEnabled').checked = Boolean(mail.enabled);
    $('cfgMailHost').value = mail.host || '';
    $('cfgMailPort').value = String(mail.port || 465);
    $('cfgMailSecure').value = mail.secure || 'ssl';
    $('cfgMailUser').value = mail.username || '';
    $('cfgMailPass').value = '';
    $('cfgMailPassHint').textContent = mail.hasPassword
      ? ('当前已保存授权码：' + mail.passwordMasked + '（来源：' + (mail.passwordSource === 'admin' ? '管理后台加密存库' : '服务端 .env') + '；留空保存则保持不变）')
      : '当前未保存 SMTP 授权码 / 密码';
    $('cfgMailFrom').value = mail.from || '';
    $('cfgMailTo').value = mail.to || '';
    $('cfgMailAdminUrl').value = mail.adminUrl || (window.location.origin + '/');
    $('cfgMailOnPublished').checked = mail.notifyOnPublished !== false;
    $('cfgMailOnManual').checked = mail.notifyOnManualNeeded !== false;

    const stEl = $('cfgMailLastStatus');
    if (mail.lastSentAt > 0) {
      stEl.className = mail.lastOk ? 'msg-ok' : 'msg-err';
      stEl.textContent = (mail.lastOk ? '最近发信成功：' : '最近发信失败：')
        + fmtTime(mail.lastSentAt)
        + (mail.lastSubject ? (' · ' + mail.lastSubject) : '')
        + (!mail.lastOk && mail.lastError ? (' · ' + mail.lastError) : '');
    } else {
      stEl.className = 'muted';
      stEl.textContent = '尚未发送过通知邮件。配置完成后建议点「发送测试邮件」验证。';
    }
  }

  async function loadSettingsAdmin() {
    $('cfgAiMsg').textContent = '';
    $('cfgMailMsg').textContent = '';
    const data = await apiFetch('/v1/admin/adapt-settings');
    renderAiSettings(data.ai);
    renderMailSettings(data.mail);
  }

  function applySmtpPreset(host, port, secure) {
    $('cfgMailHost').value = host;
    $('cfgMailPort').value = String(port);
    $('cfgMailSecure').value = secure;
    $('cfgMailEnabled').checked = true;
    $('cfgMailMsg').className = 'muted';
    $('cfgMailMsg').textContent = '已填入 ' + host + ':' + port + '，请补全邮箱账号、授权码与收件人邮箱后保存或测试。';
  }
  $('presetQqMailBtn').addEventListener('click', () => applySmtpPreset('smtp.qq.com', 465, 'ssl'));
  $('preset163MailBtn').addEventListener('click', () => applySmtpPreset('smtp.163.com', 465, 'ssl'));
  $('presetAliMailBtn').addEventListener('click', () => applySmtpPreset('smtp.qiye.aliyun.com', 465, 'ssl'));
  $('presetGmailBtn').addEventListener('click', () => applySmtpPreset('smtp.gmail.com', 465, 'ssl'));

  $('cfgAiSaveBtn').addEventListener('click', async () => {
    $('cfgAiSaveBtn').disabled = true;
    try {
      const payload = {
        baseUrl: $('cfgAiBaseUrl').value.trim(),
        model: $('cfgAiModel').value.trim(),
        autoPublish: $('cfgAiAutoPublish').value,
        minConfidence: Number($('cfgAiMinConf').value.trim()),
        maxRetries: Number($('cfgAiMaxRetries').value.trim()),
        autoAnalyze: $('cfgAiAutoAnalyze').checked,
      };
      const newKey = $('cfgAiApiKey').value.trim();
      if (newKey) payload.apiKey = newKey;
      const res = await apiFetch('/v1/admin/adapt-settings/ai', {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(payload),
      });
      renderAiSettings(res.ai);
      await loadAiStatus().catch(() => {});
      $('cfgAiMsg').className = 'msg-ok';
      $('cfgAiMsg').textContent = 'DeepSeek 配置已加密保存并即时生效';
    } catch (err) {
      $('cfgAiMsg').className = 'msg-err';
      $('cfgAiMsg').textContent = '保存失败：' + err.message;
    } finally {
      $('cfgAiSaveBtn').disabled = false;
    }
  });

  $('cfgAiTestBtn').addEventListener('click', async () => {
    $('cfgAiTestBtn').disabled = true;
    $('cfgAiMsg').className = 'muted';
    $('cfgAiMsg').textContent = '正在向 DeepSeek API 发送连通测试请求…';
    try {
      const payload = {
        baseUrl: $('cfgAiBaseUrl').value.trim(),
        model: $('cfgAiModel').value.trim(),
      };
      const key = $('cfgAiApiKey').value.trim();
      if (key) payload.apiKey = key;
      const res = await apiFetch('/v1/admin/adapt-settings/ai/test', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(payload),
      });
      $('cfgAiMsg').className = 'msg-ok';
      $('cfgAiMsg').textContent = '连通成功！模型 ' + (res.model || payload.model) + ' 耗时 ' + res.elapsedMs + ' ms（回复：' + (res.reply || 'OK') + '）';
    } catch (err) {
      $('cfgAiMsg').className = 'msg-err';
      $('cfgAiMsg').textContent = err.message;
    } finally {
      $('cfgAiTestBtn').disabled = false;
    }
  });

  $('cfgAiClearKeyBtn').addEventListener('click', async () => {
    if (!confirm('确认清除已保存的 DeepSeek API Key？清除后自动解析将暂停。')) return;
    $('cfgAiClearKeyBtn').disabled = true;
    try {
      const res = await apiFetch('/v1/admin/adapt-settings/ai', {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ clearApiKey: true }),
      });
      renderAiSettings(res.ai);
      await loadAiStatus().catch(() => {});
      $('cfgAiMsg').className = 'msg-ok';
      $('cfgAiMsg').textContent = '已清除 DeepSeek API Key';
    } catch (err) {
      $('cfgAiMsg').className = 'msg-err';
      $('cfgAiMsg').textContent = '清除失败：' + err.message;
    } finally {
      $('cfgAiClearKeyBtn').disabled = false;
    }
  });

  function collectMailFormPayload() {
    const payload = {
      enabled: $('cfgMailEnabled').checked,
      host: $('cfgMailHost').value.trim(),
      port: Number($('cfgMailPort').value.trim() || 465),
      secure: $('cfgMailSecure').value,
      username: $('cfgMailUser').value.trim(),
      from: $('cfgMailFrom').value.trim(),
      to: $('cfgMailTo').value.trim(),
      adminUrl: $('cfgMailAdminUrl').value.trim(),
      notifyOnPublished: $('cfgMailOnPublished').checked,
      notifyOnManualNeeded: $('cfgMailOnManual').checked,
    };
    const pass = $('cfgMailPass').value.trim();
    if (pass) payload.password = pass;
    return payload;
  }

  $('cfgMailSaveBtn').addEventListener('click', async () => {
    $('cfgMailSaveBtn').disabled = true;
    try {
      const res = await apiFetch('/v1/admin/adapt-settings/mail', {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(collectMailFormPayload()),
      });
      renderMailSettings(res.mail);
      await loadAiStatus().catch(() => {});
      $('cfgMailMsg').className = 'msg-ok';
      $('cfgMailMsg').textContent = '邮件通知配置已加密保存并即时生效';
    } catch (err) {
      $('cfgMailMsg').className = 'msg-err';
      $('cfgMailMsg').textContent = '保存失败：' + err.message;
    } finally {
      $('cfgMailSaveBtn').disabled = false;
    }
  });

  $('cfgMailTestBtn').addEventListener('click', async () => {
    $('cfgMailTestBtn').disabled = true;
    $('cfgMailMsg').className = 'muted';
    $('cfgMailMsg').textContent = '正在连接 SMTP 服务器并发送测试邮件…';
    try {
      const res = await apiFetch('/v1/admin/adapt-settings/mail/test', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(collectMailFormPayload()),
      });
      if (res.mail) renderMailSettings(res.mail);
      $('cfgMailMsg').className = 'msg-ok';
      $('cfgMailMsg').textContent = '测试邮件已发送至 ' + (res.recipients || []).join(', ') + '，请查收收件箱';
    } catch (err) {
      $('cfgMailMsg').className = 'msg-err';
      $('cfgMailMsg').textContent = err.message;
      await loadSettingsAdmin().catch(() => {});
    } finally {
      $('cfgMailTestBtn').disabled = false;
    }
  });

  $('cfgMailClearPassBtn').addEventListener('click', async () => {
    if (!confirm('确认清除已保存的 SMTP 授权码 / 密码？')) return;
    $('cfgMailClearPassBtn').disabled = true;
    try {
      const res = await apiFetch('/v1/admin/adapt-settings/mail', {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ clearPassword: true }),
      });
      renderMailSettings(res.mail);
      $('cfgMailMsg').className = 'msg-ok';
      $('cfgMailMsg').textContent = '已清除已保存的 SMTP 授权码';
    } catch (err) {
      $('cfgMailMsg').className = 'msg-err';
      $('cfgMailMsg').textContent = '清除失败：' + err.message;
    } finally {
      $('cfgMailClearPassBtn').disabled = false;
    }
  });

  function suggestNextRulesVersion(currentVer) {
    const d = new Date();
    const prefix = d.getFullYear() + '.' + String(d.getMonth() + 1).padStart(2, '0') + '.' + String(d.getDate()).padStart(2, '0');
    const m = String(currentVer || '').match(/^(\d{4}\.\d{2}\.\d{2})\.(\d+)$/);
    if (m && m[1] === prefix) return prefix + '.' + (Number(m[2]) + 1);
    return prefix + '.1';
  }

  async function loadRulesAdmin() {
    const data = await apiFetch('/v1/admin/academic-rules');
    const latest = data.latest || {};
    $('ruleStatVer').textContent = latest.rulesVersion || '-';
    $('ruleStatSchools').textContent = String(latest.extraSchoolsCount || 0);
    $('ruleStatAliases').textContent = String(latest.aliasRulesCount || 0);
    $('ruleStatScripts').textContent = String(latest.scriptsCount || 0);
    if (!$('ruleVersionInput').value.trim()) {
      $('ruleVersionInput').value = suggestNextRulesVersion(latest.rulesVersion);
    }
    const editablePack = {
      extraSchools: (latest.pack && latest.pack.extraSchools) || [],
      examHeaderAliases: (latest.pack && latest.pack.examHeaderAliases) || {},
      gradeHeaderAliases: (latest.pack && latest.pack.gradeHeaderAliases) || {},
      schoolAcademicScripts: (latest.pack && latest.pack.schoolAcademicScripts) || [],
    };
    $('ruleJsonInput').value = JSON.stringify(editablePack, null, 2);

    const histBox = $('ruleHistoryContainer');
    histBox.textContent = '';
    const history = data.history || [];
    if (history.length === 0) {
      const empty = document.createElement('div');
      empty.className = 'muted';
      empty.style.padding = '20px 8px';
      empty.textContent = '尚未发布过热更新版本，当前使用内置基线。';
      histBox.appendChild(empty);
      return;
    }
    for (const h of history) {
      const card = document.createElement('div');
      card.className = 'list-item';
      card.style.cursor = 'default';
      const top = document.createElement('div');
      top.className = 'row';
      top.style.justifyContent = 'space-between';
      const v = document.createElement('strong');
      v.className = 'mono';
      v.textContent = h.rulesVersion;
      top.appendChild(v);
      const delBtn = document.createElement('button');
      delBtn.className = 'danger';
      delBtn.style.padding = '3px 9px';
      delBtn.style.fontSize = '11.5px';
      delBtn.textContent = '删除';
      delBtn.addEventListener('click', async () => {
        if (!confirm('确认删除版本 ' + h.rulesVersion + '？')) return;
        await apiFetch('/v1/admin/academic-rules/' + h.id, { method: 'DELETE' });
        await loadRulesAdmin();
      });
      top.appendChild(delBtn);
      card.appendChild(top);
      const note = document.createElement('div');
      note.style.marginTop = '4px';
      note.textContent = h.changelog || '（无说明）';
      card.appendChild(note);
      const meta = document.createElement('div');
      meta.className = 'muted';
      meta.style.marginTop = '4px';
      meta.textContent = '高校 ' + h.extraSchoolsCount + ' · 别名 ' + h.aliasRulesCount + ' · 脚本 ' + h.scriptsCount + ' · ' + fmtTime(h.createdAt);
      card.appendChild(meta);
      histBox.appendChild(card);
    }
  }

  $('ruleLoadSampleBtn').addEventListener('click', () => {
    const sample = {
      extraSchools: [
        {
          id: 'SAMPLE_UNIV',
          name: '示例大学',
          initial: 'S',
          adapters: [
            {
              adapterId: 'SAMPLE_UNIV_UNDERGRAD',
              adapterName: '示例大学本科教务',
              category: 'BACHELOR_AND_ASSOCIATE',
              importUrl: 'https://jw.sample.edu.cn/',
              description: '热更新新增高校示例',
              maintainer: 'UniversityToDo',
              inlineScript: ''
            }
          ]
        }
      ],
      examHeaderAliases: {
        location: ['试室名称', '考室'],
        seat: ['考位号']
      },
      gradeHeaderAliases: {
        score: ['折合总评', '最终总评'],
        courseNature: ['修读类别']
      },
      schoolAcademicScripts: [
        {
          id: 'sample-univ-academic',
          schoolName: '示例大学',
          hostPattern: 'jw.sample.edu.cn',
          examPagePath: '/kwgl/kscx_cxXsksxxIndex.html',
          gradePagePath: '/cjcx/cjcx_cxDgXscj.html',
          examScript: '',
          gradeScript: '',
          note: '示例自定义路径'
        }
      ]
    };
    $('ruleJsonInput').value = JSON.stringify(sample, null, 2);
  });

  $('ruleFormatBtn').addEventListener('click', () => {
    try {
      const obj = JSON.parse($('ruleJsonInput').value);
      $('ruleJsonInput').value = JSON.stringify(obj, null, 2);
      $('rulePublishMsg').className = 'msg-ok';
      $('rulePublishMsg').textContent = 'JSON 格式校验通过';
    } catch (e) {
      $('rulePublishMsg').className = 'msg-err';
      $('rulePublishMsg').textContent = 'JSON 语法错误：' + e.message;
    }
  });

  $('rulePublishBtn').addEventListener('click', async () => {
    $('rulePublishBtn').disabled = true;
    try {
      const ver = $('ruleVersionInput').value.trim();
      if (!ver) throw new Error('请填写资源版本号');
      const bodyObj = JSON.parse($('ruleJsonInput').value);
      bodyObj.rulesVersion = ver;
      bodyObj.changelog = $('ruleChangelogInput').value.trim();
      const res = await apiFetch('/v1/admin/academic-rules', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(bodyObj),
      });
      $('rulePublishMsg').className = 'msg-ok';
      $('rulePublishMsg').textContent = '已发布热更新版本 ' + res.published.rulesVersion;
      $('ruleVersionInput').value = suggestNextRulesVersion(res.published.rulesVersion);
      $('ruleChangelogInput').value = '';
      await loadRulesAdmin();
    } catch (e) {
      $('rulePublishMsg').className = 'msg-err';
      $('rulePublishMsg').textContent = '发布失败：' + e.message;
    } finally {
      $('rulePublishBtn').disabled = false;
    }
  });

  $('refreshBtn').addEventListener('click', () => {
    if (activeTab === 'rules') loadRulesAdmin().catch((e) => e.authError && showLogin(e.message));
    else if (activeTab === 'settings') loadSettingsAdmin().catch((e) => e.authError && showLogin(e.message));
    else loadList().catch((e) => e.authError && showLogin(e.message));
  });
  $('searchBtn').addEventListener('click', () => loadList().catch((e) => e.authError && showLogin(e.message)));
  $('filterQuery').addEventListener('keydown', (e) => { if (e.key === 'Enter') loadList(); });
  $('filterStatus').addEventListener('change', () => loadList());
  $('filterCategory').addEventListener('change', () => loadList());
  $('logoutBtn').addEventListener('click', () => {
    token = '';
    sessionStorage.removeItem(TOKEN_KEY);
    currentId = null;
    currentDetail = null;
    showLogin('');
  });

  $('saveStatusBtn').addEventListener('click', async () => {
    if (!currentId) return;
    $('saveStatusBtn').disabled = true;
    try {
      await apiFetch('/v1/admin/adapt-feedback/' + currentId, {
        method: 'PATCH',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          status: $('editStatus').value,
          adminNote: $('editAdminNote').value,
        }),
      });
      $('saveMsg').textContent = '已保存';
      await loadDetail(currentId);
    } catch (err) {
      $('saveMsg').textContent = '保存失败：' + err.message;
    } finally {
      $('saveStatusBtn').disabled = false;
    }
  });

  $('deleteBtn').addEventListener('click', async () => {
    if (!currentId || !confirm('确认删除该条适配申请？删除后不可恢复。')) return;
    await apiFetch('/v1/admin/adapt-feedback/' + currentId, { method: 'DELETE' });
    currentId = null;
    currentDetail = null;
    $('detailView').classList.add('hidden');
    $('detailEmpty').classList.remove('hidden');
    await loadList();
  });

  $('dlHtmlBtn').addEventListener('click', () => downloadCurrent('html').catch((e) => alert(e.message)));
  $('dlJsonBtn').addEventListener('click', () => downloadCurrent('json').catch((e) => alert(e.message)));
  $('copyHtmlBtn').addEventListener('click', async () => {
    if (!currentDetail || !currentDetail.html) return;
    try {
      await navigator.clipboard.writeText(currentDetail.html);
      $('saveMsg').textContent = '已复制脱敏 HTML 到剪贴板';
    } catch (_) {
      $('saveMsg').textContent = '浏览器拒绝剪贴板访问，请使用下载按钮';
    }
  });

  $('aiRunBtn').addEventListener('click', async () => {
    if (!currentId) return;
    $('aiRunBtn').disabled = true;
    $('aiActionMsg').className = 'muted';
    $('aiActionMsg').textContent = '正在调用 DeepSeek 分析并执行离线沙箱试跑，请稍候…';
    try {
      const payload = {
        model: $('aiModelSelect').value,
      };
      const pubMode = $('aiPublishModeSelect').value;
      if (pubMode) payload.autoPublish = pubMode;
      const res = await apiFetch('/v1/admin/adapt-feedback/' + currentId + '/ai-analyze', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(payload),
      });
      $('aiActionMsg').className = res.job && (res.job.status === 'published' || res.job.status === 'verified_draft') ? 'msg-ok' : 'msg-err';
      $('aiActionMsg').textContent = res.job && res.job.status === 'published'
        ? ('已通过安全审计与沙箱试跑，并自动热发布版本 ' + res.job.publishedRulesVersion)
        : (res.job && res.job.status === 'verified_draft'
          ? '已通过离线校验，草稿已就绪，可点击「一键合入并热发布」'
          : ('分析完成但未通过自动发布校验：' + ((res.job && res.job.errorMessage) || '请查看下方诊断')));
      await loadAiStatus().catch(() => {});
      await loadDetail(currentId);
    } catch (err) {
      $('aiActionMsg').className = 'msg-err';
      $('aiActionMsg').textContent = 'AI 解析失败：' + err.message;
    } finally {
      $('aiRunBtn').disabled = !(aiStatusCache && aiStatusCache.enabled);
    }
  });

  $('aiPublishDraftBtn').addEventListener('click', async () => {
    if (!currentLatestJob || !currentLatestJob.id) return;
    if (!confirm('确认将此已校验草稿增量合入最新规则包并热发布给全部客户端？')) return;
    $('aiPublishDraftBtn').disabled = true;
    try {
      const res = await apiFetch('/v1/admin/adapt-ai/jobs/' + currentLatestJob.id + '/publish', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({}),
      });
      $('aiActionMsg').className = 'msg-ok';
      $('aiActionMsg').textContent = '已增量热发布版本 ' + res.published.rulesVersion;
      await loadAiStatus().catch(() => {});
      await loadDetail(currentId);
    } catch (err) {
      $('aiActionMsg').className = 'msg-err';
      $('aiActionMsg').textContent = '发布失败：' + err.message;
    } finally {
      $('aiPublishDraftBtn').disabled = false;
    }
  });

  $('aiRollbackBtn').addEventListener('click', async () => {
    if (!currentLatestJob || !currentLatestJob.publishedPackId) return;
    if (!confirm('确认回滚删除自动发布的版本 ' + currentLatestJob.publishedRulesVersion + '？客户端下次拉取将自动回到上一版本。')) return;
    $('aiRollbackBtn').disabled = true;
    try {
      await apiFetch('/v1/admin/academic-rules/' + currentLatestJob.publishedPackId, { method: 'DELETE' });
      await apiFetch('/v1/admin/adapt-feedback/' + currentId, {
        method: 'PATCH',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          status: 'in_progress',
          adminNote: ((currentDetail && currentDetail.adminNote) ? currentDetail.adminNote + '\\n' : '') + '[已回滚自动版本 ' + currentLatestJob.publishedRulesVersion + ']',
        }),
      });
      $('aiActionMsg').className = 'msg-ok';
      $('aiActionMsg').textContent = '已回滚版本 ' + currentLatestJob.publishedRulesVersion;
      await loadAiStatus().catch(() => {});
      await loadDetail(currentId);
    } catch (err) {
      $('aiActionMsg').className = 'msg-err';
      $('aiActionMsg').textContent = '回滚失败：' + err.message;
    } finally {
      $('aiRollbackBtn').disabled = false;
    }
  });

  if (token) {
    Promise.all([loadList(), loadAiStatus().catch(() => {})]).then(() => showApp('已认证')).catch((err) => {
      token = '';
      sessionStorage.removeItem(TOKEN_KEY);
      showLogin(err.message);
    });
  } else {
    showLogin('');
  }
})();
</script>
</body>
</html>`;
}

module.exports = { renderFeedbackAdminHtml };
