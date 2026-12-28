using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

/// <summary>
/// 统一包装桌面端独立弹窗 <see cref="NativeWebDialog"/> 与移动端内嵌 <see cref="NativeWebView"/>，
/// 屏蔽 <c>Avalonia.Controls.IWebView</c> 为内部接口的限制，让教务抓取、考试/成绩读取与桥接脚本共用一套代码。
/// </summary>
public sealed class JwWebViewHandle
{
    public NativeWebDialog? Dialog { get; }
    public NativeWebView? View { get; }

    public JwWebViewHandle(NativeWebDialog dialog) => Dialog = dialog;
    public JwWebViewHandle(NativeWebView view) => View = view;

    public Task<string?> InvokeScript(string script) =>
        View is not null ? View.InvokeScript(script) : Dialog!.InvokeScript(script);

    public void Navigate(Uri url)
    {
        if (View is not null) View.Navigate(url);
        else Dialog!.Navigate(url);
    }

    public NativeWebViewCookieManager? TryGetCookieManager() =>
        View is not null ? View.TryGetCookieManager() : Dialog!.TryGetCookieManager();

    public bool Wraps(object? target) =>
        target is not null && (ReferenceEquals(View, target) || ReferenceEquals(Dialog, target));

    public static implicit operator JwWebViewHandle(NativeWebDialog dialog) => new(dialog);
    public static implicit operator JwWebViewHandle(NativeWebView view) => new(view);
}

/// <summary>教务导入的结果（用于界面提示）。</summary>
public sealed record JwFetchResult(bool Success, string Message, int Added, int Updated, int Skipped);


/// <summary>
/// 「这一页现在能不能跑脚本」的闸门。
/// <para>
/// <b>为什么需要它</b>：<see cref="NativeWebView"/> / <see cref="NativeWebDialog"/> 的
/// <c>InvokeScript</c> 在**任何页面加载完成之前**调用会直接失败——不是挂起、也不是返回 null，
/// 而是返回一个 <b>已处于 Faulted 状态</b>的任务：
/// </para>
/// <code>
/// System.AggregateException: One or more errors occurred.
///  (Unable to invoke script before any page was loaded. Listen for NavigationCompleted event.)
///   ---> System.InvalidOperationException: Unable to invoke script before any page was loaded.
///        Listen for NavigationCompleted event.
/// </code>
/// <para>
/// 实测（<c>--jwcheck</c>，本地页）：<c>Show()</c> 之后立刻 <c>InvokeScript</c> 即得到上面的异常，
/// 同一个弹窗在 <c>NavigationCompleted</c> 之后再调用则正常返回。
/// 而在页面跳转把脚本执行上下文销毁时，在飞的脚本任务会以
/// <see cref="TaskCanceledException"/>（"A task was canceled."）结束。
/// 两者都不是「页面里没有悬浮球」，所以调用方必须能区分「页面没就绪」与「页面已就绪但球丢了」，
/// 否则只能在每一次轮询里盲目地撞一次异常。
/// </para>
/// <para>
/// 由持有弹窗的视图在 <c>NavigationStarted</c> / <c>NavigationCompleted</c> 上维护，
/// 注入循环读取。**所有成员只在 UI 线程访问**（与 WebView 同一约束），因此不需要加锁。
/// </para>
/// </summary>
public sealed class PageReadyGate
{
    /// <summary>
    /// 适配器创建后至少等这么久还没有 <c>NavigationCompleted</c>，就允许试一次。
    /// <para>
    /// 兜底：万一「创建 → 首次导航完成」这条链断了（导航被吞、加载超时未回调），
    /// 闸门不能永远关着把功能锁死。此时试一次的代价只是又撞一次上面那个异常（已被收敛），
    /// 而永远不试的代价是悬浮球再也不会出现。
    /// </para>
    /// </summary>
    private static readonly TimeSpan AdapterOnlyGrace = TimeSpan.FromSeconds(2);

    private readonly Stopwatch _sinceAdapterCreated = Stopwatch.StartNew();
    private bool _sawAdapter;
    private bool _navigationCompleted;
    private bool? _lastLoggedReady;

    /// <summary>弹窗/控件的适配器已经建好（能够接受导航与脚本调用）。</summary>
    public void MarkAdapterCreated()
    {
        _sawAdapter = true;
        _sinceAdapterCreated.Restart();
        LogHeld("适配器已创建，等待首次页面加载完成");
    }

    /// <summary>重开弹窗：一切回到「还没有任何页面」的初始状态。</summary>
    public void Reset()
    {
        _sawAdapter = false;
        _navigationCompleted = false;
        _lastLoggedReady = null;
        _sinceAdapterCreated.Restart();
    }

    /// <summary>页面开始跳转：脚本上下文即将被销毁，先关闸。</summary>
    public void MarkNavigating()
    {
        if (_navigationCompleted) LogHeld("页面开始跳转，暂停注入");
        _navigationCompleted = false;
    }

    /// <summary>页面加载完成：脚本可以安全执行了。</summary>
    public void MarkReady()
    {
        _navigationCompleted = true;
        if (_lastLoggedReady != true) JwCaptureService.Log("闸门：页面已就绪，开始注入悬浮球");
        _lastLoggedReady = true;
    }

    /// <summary>是否已经至少完成一次导航；登录流程用它禁止首轮加载前的所有脚本调用。</summary>
    public bool HasCompletedNavigation => _navigationCompleted;

    /// <summary>当前是否允许执行脚本。</summary>
    public bool IsReady =>
        _navigationCompleted || (_sawAdapter && _sinceAdapterCreated.Elapsed > AdapterOnlyGrace);

    /// <summary>
    /// 真正下发到 WebView 的 <c>InvokeScript</c> 次数。
    /// <para>
    /// 与 <see cref="SkippedNotReady"/> 一起把「页面没就绪就注入」这条不变量变成可断言的数字：
    /// 什么时候 <see cref="InvokeAttempts"/> 都不该在页面为「未就绪」时增长——
    /// 那正是 <c>InvalidOperationException: Unable to invoke script before any page was loaded</c> 的来源。
    /// </para>
    /// </summary>
    public int InvokeAttempts { get; private set; }

    /// <summary>因「页面尚未加载完成」而被拦下的脚本调用次数（这些调用没有下发到 WebView）。</summary>
    public int SkippedNotReady { get; private set; }

    /// <summary>
    /// 记一次脚本调用尝试，并回答「是否允许真正下发」。
    /// <para>
    /// <b>必须在调用 <c>InvokeScript</c> 之前问</b>：返回 false 时调用方不得下发（见 <see cref="WebViewTarget.EvalAsync"/>）。
    /// </para>
    /// </summary>
    internal bool TryCountInvoke()
    {
        if (!IsReady)
        {
            SkippedNotReady++;
            return false;
        }

        InvokeAttempts++;
        return true;
    }

    /// <summary>清零计数（回归断言前调用）。</summary>
    public void ResetCounters()
    {
        InvokeAttempts = 0;
        SkippedNotReady = 0;
    }

    /// <summary>闸门日志去抖：只在状态翻转时说一次，避免 1 秒一轮刷满日志。</summary>
    private void LogHeld(string reason)
    {
        if (_lastLoggedReady == false) return;
        _lastLoggedReady = false;
        JwCaptureService.Log($"闸门：{reason}");
    }
}


/// <summary>
/// 教务系统课表导入：在教务页注入「一键获取课表」悬浮球，用户登录并导航到课表页后点它抓取当前页。
/// <para>
/// 用户可以在账号页选择加密保存凭据并一键登录；登录态优先复用学校 WebView 会话。
/// 抓取阶段只读取已打开的页面（与「浏览器插件抓取当前页」是同一性质），不提交课表或修改远端数据。
/// </para>
/// <para>
/// <b>与旧项目（Electron）的关键差异</b>：那边 <c>executeJavaScript</c> 会 await Promise，
/// 所以悬浮球脚本可以直接 `return new Promise(...)` 把「点击」传回来。
/// 而 Avalonia 的 <see cref="NativeWebView.InvokeScript"/> **不会等待 Promise**
/// （本项目已实测：等待中的 Promise 会被序列化成 <c>{}</c>），
/// 因此这里改成：脚本**同步返回**当前点击标志，C# 侧**轮询**该标志。
/// 这与批改网/雨课堂登录探测用的是同一个模式。
/// </para>
/// <para>
/// **所有成员只能在 UI 线程访问**（<see cref="NativeWebView"/> 是 COM/STA 控件）；
/// 续体一旦被切到线程池，<c>InvokeScript</c> 永远不会返回。
/// 因此下面的循环一律用 <c>ConfigureAwait(true)</c>。
/// </para>
/// </summary>
public static class JwCaptureService
{
    /// <summary>悬浮球容器 id（同时承载「一键申请反馈」与「一键获取课表」两枚胶囊）。</summary>
    private const string DockId = "__hrJwDock";

    /// <summary>悬浮球元素 id（加前缀避免与教务页自身元素冲突）。</summary>
    private const string BallId = "__hrJwBall";

    /// <summary>点击标志的全局变量名。</summary>
    private const string ClickFlag = "__hrJwBallClicked";

    /// <summary>一键申请反馈浮球元素 id。</summary>
    private const string FeedbackBallId = "__hrJwFbBall";

    /// <summary>一键申请反馈浮球点击标志。</summary>
    private const string FeedbackClickFlag = "__hrJwFbClicked";

    /// <summary>轮询间隔。悬浮球只是取页面，1 秒的点击延迟可以接受。</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    /// <summary>单次 InvokeScript 的超时：页面跳转或 WebView 未就绪时它可能长时间不返回。</summary>
    private static readonly TimeSpan ScriptTimeout = TimeSpan.FromSeconds(3);

    /// <summary>悬浮球默认文案。</summary>
    public const string DefaultLabel = "一键获取课表";

    /// <summary>一键申请反馈浮球默认文案。</summary>
    public const string DefaultFeedbackLabel = "一键申请反馈";

    /// <summary>一键申请反馈点击后的即时文案。</summary>
    private const string FeedbackBusyLabel = "正在发送反馈…";

    /// <summary>把运行日志写到数据目录（只在 UNIVERSITYTODOS_JW_DEBUG=1 时启用）。</summary>
    public static void Log(string message) => JwLog.Log(message);

    /// <summary>
    /// 创建悬浮球（不存在时）并绑定点击监听的 JS 片段。
    /// <para>
    /// 点击时先自行把文案改成「正在获取课表…」再置标志——即时反馈，
    /// 不必等 C# 侧下一轮轮询才发现被点了。
    /// </para>
    /// <para>
    /// <b>不在这里读/清点击标志</b>：创建与探测是两件事。点击标志的消费必须只有一处
    /// （<see cref="BuildProbeScript"/>），否则每轮注入都会把「已点击」重新置位或提前清掉。
    /// </para>
    /// </summary>
    private static string EnsureDockJs() =>
        $"var dock=document.getElementById({JsonStr(DockId)});" +
        "if(!dock){dock=document.createElement('div');" +
        $"dock.id={JsonStr(DockId)};" +
        "Object.assign(dock.style,{position:'fixed',right:'20px',bottom:'24px',zIndex:'2147483647'," +
        "display:'flex',flexDirection:'column',alignItems:'flex-end',gap:'8px',pointerEvents:'none'});" +
        "(document.body||document.documentElement).appendChild(dock);}";

    private static string CreateBallJs(string label) =>
        EnsureDockJs() +
        "b=document.createElement('button');b.id=ID;b.type='button';" +
        "Object.assign(b.style,{pointerEvents:'auto',maxWidth:'340px',padding:'10px 16px',borderRadius:'999px'," +
        "border:'1px solid #2564CF',background:'#2564CF',color:'#fff',fontSize:'13px',lineHeight:'1.4'," +
        "boxShadow:'0 4px 12px rgba(0,0,0,0.25)',cursor:'pointer',whiteSpace:'normal',textAlign:'left'});" +
        "dock.appendChild(b);" +
        $"b.textContent={JsonStr(label)};" +
        $"b.addEventListener('click',function(){{window[FLAG]=true;b.textContent={JsonStr(BusyLabel)};}});";

    private static string CreateFeedbackBallJs(string label) =>
        EnsureDockJs() +
        "fb=document.createElement('button');fb.id=FBID;fb.type='button';" +
        "Object.assign(fb.style,{pointerEvents:'auto',maxWidth:'340px',padding:'8px 14px',borderRadius:'999px'," +
        "border:'1px solid rgba(100,116,139,0.45)',background:'rgba(255,255,255,0.96)',color:'#1e293b'," +
        "fontSize:'12.5px',lineHeight:'1.4',boxShadow:'0 3px 10px rgba(0,0,0,0.16)',cursor:'pointer'," +
        "whiteSpace:'normal',textAlign:'left'});" +
        "if(dock.firstChild){dock.insertBefore(fb,dock.firstChild);}else{dock.appendChild(fb);}" +
        $"fb.textContent={JsonStr(label)};" +
        $"fb.addEventListener('click',function(){{window[FBFLAG]=true;fb.textContent={JsonStr(FeedbackBusyLabel)};}});";

    /// <summary>
    /// 注入（创建或复用）悬浮球并设置文案；<b>只读取、不消费</b>点击标志。
    /// <para>用于「设置文案」这类显式调用（含首次注入）。轮询请用 <see cref="BuildProbeScript"/>。</para>
    /// </summary>
    internal static string BuildInjectScript(string label) =>
        "(() => {" +
        $"var ID={JsonStr(BallId)}, FLAG={JsonStr(ClickFlag)};" +
        "var b=document.getElementById(ID);" +
        $"if(!b){{{CreateBallJs(label)}}}" +
        $"b.textContent={JsonStr(label)};" +
        "return String(window[FLAG]);})()";

    /// <summary>
    /// 探测一次点击并**消费**标志（读后立即清零），同时保证球体存在、但不重置文案。
    /// <para>
    /// 为什么必须消费：原先的探测脚本只做 <c>if(window[FLAG]!==true){window[FLAG]=false;}</c>，
    /// 点击后标志永远保持 true，轮询每秒都把它当成一次新点击 —— 表现为点一次按钮后
    /// 每秒重复抓取并导入课表，直到关闭窗口。这里改成「读即清零」，一次点击只处理一次。
    /// </para>
    /// <para>
    /// 也不能像原先那样每轮 <c>b.textContent=默认文案</c>：那会把上一轮的结果文案
    /// 在 1 秒内重置掉。文本只在创建球体或显式调用 <see cref="SetLabelAsync"/> 时改变。
    /// </para>
    /// </summary>
    internal static string BuildProbeScript() =>
        "(() => {" +
        $"var ID={JsonStr(BallId)}, FLAG={JsonStr(ClickFlag)};" +
        "var b=document.getElementById(ID);" +
        $"if(!b){{{CreateBallJs(DefaultLabel)}}}" +
        "var clicked=window[FLAG]===true;" +
        "window[FLAG]=false;" +
        "return String(clicked);})()";

    /// <summary>点击后的即时文案。</summary>
    private const string BusyLabel = "正在获取课表…";

    /// <summary>只改文案（不改标志、不重建元素）。</summary>
    internal static string BuildLabelScript(string label) =>
        "(() => {" +
        $"var b=document.getElementById({JsonStr(BallId)});" +
        $"if(b){{b.textContent={JsonStr(label)};}}" +
        "return 'ok';})()";

    /// <summary>注入（创建或复用）「一键申请反馈」浮球并设置文案。</summary>
    internal static string BuildFeedbackInjectScript(string label) =>
        "(() => {" +
        $"var FBID={JsonStr(FeedbackBallId)}, FBFLAG={JsonStr(FeedbackClickFlag)};" +
        "var fb=document.getElementById(FBID);" +
        $"if(!fb){{{CreateFeedbackBallJs(label)}}}" +
        $"fb.textContent={JsonStr(label)};" +
        "return String(window[FBFLAG]);})()";

    /// <summary>探测一次「一键申请反馈」浮球是否被点击并消费标志，同时保证浮球存在。</summary>
    internal static string BuildFeedbackProbeScript() =>
        "(() => {" +
        $"var FBID={JsonStr(FeedbackBallId)}, FBFLAG={JsonStr(FeedbackClickFlag)};" +
        "var fb=document.getElementById(FBID);" +
        $"if(!fb){{{CreateFeedbackBallJs(DefaultFeedbackLabel)}}}" +
        "var clicked=window[FBFLAG]===true;" +
        "window[FBFLAG]=false;" +
        "return String(clicked);})()";

    /// <summary>只改「一键申请反馈」浮球文案。</summary>
    internal static string BuildFeedbackLabelScript(string label) =>
        "(() => {" +
        $"var fb=document.getElementById({JsonStr(FeedbackBallId)});" +
        $"if(fb){{fb.textContent={JsonStr(label)};}}" +
        "return 'ok';})()";

    /// <summary>读取当前页 HTML（只读，不做任何修改）。</summary>
    internal static string BuildCaptureScript() =>
        "(() => { try { return document.documentElement.outerHTML; } catch (e) { return ''; } })()";

    /// <summary>读取当前页 URL（用于自动识别教务系统类型）。</summary>
    internal static string BuildUrlCaptureScript() =>
        "(() => { try { return String(location.href || ''); } catch (e) { return ''; } })()";

    /// <summary>深度读取当前页及全部可访问同源 iframe/frame 的 HTML（强智/青果/旧正方常把成绩和考试表嵌在 iframe 中）。</summary>
    internal static string BuildDeepHtmlCaptureScript() =>
        "(() => { try { " +
        "var parts = [document.documentElement ? document.documentElement.outerHTML : '']; " +
        "function walk(win) { " +
        "  try { var fs = win.frames; for (var i = 0; i < fs.length; i++) { " +
        "    try { var d = fs[i].document; if (d && d.documentElement) { parts.push(d.documentElement.outerHTML); walk(fs[i]); } } catch (_) {} " +
        "  } } catch (_) {} " +
        "} walk(window); " +
        "return parts.join('\\n<!--__UTODO_FRAME__-->\\n'); " +
        "} catch (e) { return ''; } })()";

    /// <summary>把用户自定义 JS 适配脚本（兼容小爱/拾光 JSON 返回格式）包装成同步返回 JSON 字符串的脚本。</summary>
    internal static string BuildAdapterExecutionScript(string userScript) =>
        "(() => { try { var __r = (function(){\n" + userScript + "\n})();" +
        "if (typeof __r === 'undefined' && typeof window.__utodoAdapterResult !== 'undefined') __r = window.__utodoAdapterResult;" +
        "if (typeof __r === 'string') return __r;" +
        "if (__r == null) return '';" +
        "return JSON.stringify(__r);" +
        "} catch (e) { return '__UTODO_ERR__:' + (e && e.message ? e.message : String(e)); } })()";

    private static string JsonStr(string value) =>
        System.Text.Json.JsonSerializer.Serialize(value, AppJsonContext.Default.String);

    internal static string BuildCredentialLoginScript(string account, string password) =>
        "(()=>{" +
        "var p=document.querySelector('input[type=password]');if(!p)return '';" +
        "var f=p.form||document;" +
        "var a=f.querySelector('input[placeholder=\"请输入学工号\"],input[name*=user i],input[name*=account i],input[name*=login i],input[type=text],input[type=number]');" +
        "if(!a)return '';" +
        $"a.value={JsonStr(account)};p.value={JsonStr(password)};" +
        "a.dispatchEvent(new Event('input',{bubbles:true}));p.dispatchEvent(new Event('input',{bubbles:true}));" +
        "a.dispatchEvent(new Event('change',{bubbles:true}));p.dispatchEvent(new Event('change',{bubbles:true}));" +
        "var b=f.querySelector('button[type=submit],input[type=submit]');" +
        "if(!b){var candidates=Array.from(f.querySelectorAll('button,input[type=button]'));b=candidates.find(x=>((x.textContent||x.value||'').includes('登录')));}" +
        "if(!b)return '';b.click();return 'submitted';})()";

    /// <summary>
    /// 教务系统 / 高校统一身份认证智能填表脚本：
    /// 兼容正方（#yhm/#mm/#dl）、强智、树维、CAS 与 Vue/React 受控输入框；
    /// 检测到可见图形验证码或滑块控件时**绝不自动提交或绕过验证**，仅填好学号密码并停在可见 WebView 等待用户人工完成验证。
    /// </summary>
    internal static string BuildJwCredentialLoginScript(string account, string password, bool allowAutoSubmit) =>
        "(()=>{" +
        "function vis(el){if(!el)return false;var s=window.getComputedStyle(el);if(s.display==='none'||s.visibility==='hidden'||parseFloat(s.opacity)===0)return false;var r=el.getBoundingClientRect();return r.width>4&&r.height>4;}" +
        "function setVal(el,v){var proto=Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype,'value');if(proto&&proto.set)proto.set.call(el,v);else el.value=v;el.dispatchEvent(new Event('input',{bubbles:true}));el.dispatchEvent(new Event('change',{bubbles:true}));el.dispatchEvent(new Event('blur',{bubbles:true}));}" +
        "var p=Array.from(document.querySelectorAll('#mm,#pwd,#password,#userPassword,input[name=\"mm\"],input[type=\"password\"]')).find(vis);" +
        "if(!p)return '';" +
        "var scope=p.form||p.closest('form,.login-box,.login-form,.el-form,.ant-form')||document;" +
        "var aSel='#yhm,#username,#userAccount,#j_username,input[name=\"yhm\"],input[placeholder*=\"学工号\"],input[placeholder*=\"学号\"],input[placeholder*=\"账号\"],input[placeholder*=\"用户名\"],input[name*=\"user\" i],input[name*=\"account\" i],input[name*=\"login\" i],input[type=\"text\"],input[type=\"number\"]';" +
        "var a=Array.from(scope.querySelectorAll(aSel)).find(x=>x!==p&&vis(x)&&!/yzm|captcha|verify|code/i.test((x.id||'')+' '+(x.name||'')+' '+(x.placeholder||'')));" +
        "if(!a)a=Array.from(document.querySelectorAll(aSel)).find(x=>x!==p&&vis(x)&&!/yzm|captcha|verify|code/i.test((x.id||'')+' '+(x.name||'')+' '+(x.placeholder||'')));" +
        "if(!a)return '';" +
        $"setVal(a,{JsonStr(account)});setVal(p,{JsonStr(password)});" +
        "var capInput=Array.from(document.querySelectorAll('#yzm,#captcha,#verifyCode,#vcode,input[name*=\"yzm\" i],input[name*=\"captcha\" i],input[name*=\"verify\" i],input[placeholder*=\"验证码\"]')).find(vis);" +
        "var capWidget=Array.from(document.querySelectorAll('#yzmPic,img[src*=\"yzm\" i],img[src*=\"captcha\" i],img[src*=\"kaptcha\" i],#nc_1_n1z,.nc-container,.geetest_widget,.yidun_slider,.tcaptcha-transform,.slide-verify,.verify-bar-area,[class*=\"captcha\" i],[class*=\"slider-verify\" i]')).find(vis);" +
        "if(capInput||capWidget){if(capInput){try{capInput.focus();}catch(e){}}return 'captcha';}" +
        (allowAutoSubmit
            ? "if(window.__utJwCredSubmitted)return 'filled';" +
              "var b=Array.from(scope.querySelectorAll('#dl,#login_submit,#submitBtn,button[type=\"submit\"],input[type=\"submit\"]')).find(vis);" +
              "if(!b){b=Array.from(scope.querySelectorAll('button,input[type=\"button\"],a.btn,a[id*=\"login\" i]')).find(x=>vis(x)&&/登\\s*录|sign\\s*in|login/i.test((x.textContent||x.value||'').trim()));}" +
              "if(!b)return 'filled';window.__utJwCredSubmitted=true;b.click();return 'submitted';"
            : "return 'filled';") +
        "})()";

    /// <summary>检测当前页面是否已离开登录表单并处于已登录态（无可见密码输入框且页面有正文内容）。</summary>
    internal static string BuildJwAuthenticatedProbeScript() =>
        "(()=>{" +
        "function vis(el){if(!el)return false;var s=window.getComputedStyle(el);if(s.display==='none'||s.visibility==='hidden'||parseFloat(s.opacity)===0)return false;var r=el.getBoundingClientRect();return r.width>4&&r.height>4;}" +
        "var hasPwd=Array.from(document.querySelectorAll('input[type=\"password\"]')).some(vis);" +
        "if(hasPwd)return 'login';" +
        "var text=(document.body&&document.body.innerText||'').trim();" +
        "if(text.length<20)return 'loading';" +
        "return 'authed';})()";

    /// <summary>在 UI 线程上执行一段脚本并取回字符串结果；超时或异常返回 null（支持内嵌 WebView 与独立弹窗）。</summary>
    public static Task<string?> TryEvalAsync(JwWebViewHandle webView, string script, CancellationToken ct = default) =>
        TryEvalCoreAsync(() => webView.InvokeScript(script), ct);

    /// <summary>
    /// 执行脚本的公共部分。
    /// <para>
    /// 内嵌 <see cref="NativeWebView"/> 与独立 <see cref="NativeWebDialog"/> 的
    /// <c>InvokeScript</c> 签名一致，但两者没有暴露这些成员的公共同接口，
    /// 所以用传入委托来收敛，而不是 <c>dynamic</c>——保留编译期类型检查。
    /// </para>
    /// <para>
    /// <b>超时后必须继续 await 原任务</b>：脚本任务以异常（页面未加载完成 /
    /// 跳转导致 <c>TaskCanceledException</c>）或成功结束时，没人 await 它就会被算作
    /// 「未观察的任务异常」，冒到 <c>TaskScheduler.UnobservedTaskException</c>，
    /// 在调试器里表现为莫名其妙的「A task was canceled.」。
    /// 返回值仍然按超时处理（null），但异常一定被吃掉。
    /// </para>
    /// </summary>
    private static async Task<string?> TryEvalCoreAsync(Func<Task<string?>> invoke, CancellationToken ct)
    {
        try
        {
            var task = invoke();
            // linkCts：脚本正常返回时立刻取消计时器，避免每轮轮询都留一个 3 秒的定时器。
            using var linkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var timeout = Task.Delay(ScriptTimeout, linkCts.Token);
            var finished = await Task.WhenAny(task, timeout).ConfigureAwait(true);
            if (!ReferenceEquals(finished, task))
            {
                // 超时或取消：脚本与延时任务都要观察，再返回 null。
                _ = task.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
                timeout.Observe();
                Log($"eval: 超时（{ScriptTimeout.TotalSeconds:0.#}s 未返回）");
                return null;
            }

            linkCts.Cancel();
            // 取消后不再 await 它：必须观察，否则会在 GC 时变成未观察的取消异常。
            timeout.Observe();
            // await 原任务：异常在这里被观察并收敛，不留未观察异常。
            // 同步抛错（适配器已销毁）也会被下面的 catch 接住。
            return UnwrapScriptResult(await task.ConfigureAwait(true));
        }
        catch (Exception ex)
        {
            // 页面未加载完成（InvalidOperationException）、正在跳转（TaskCanceledException）、
            // 适配器尚未创建 / 已销毁——都归为「这次拿不到」，由调用方决定下一步。
            Log($"eval: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 拆掉 WebView 给脚本返回值套上的 JSON 壳，还原成脚本**真正**返回的文本。
    /// <para>
    /// <b>实测结论（<c>--jwcheck</c> 探针，本地页）</b>：本框架的 <c>InvokeScript</c> 会把脚本
    /// 返回值序列化成 JSON 字符串交给 C#，而它自己的脚本外壳本身又是一层
    /// <c>JSON.stringify(...)</c>，于是带引号/换行的返回值会被**编两层**：
    /// </para>
    /// <code>
    /// 脚本 return 'ok'                        -> "ok"                    （一层）
    /// 脚本 return 200 / true                  -> 200 / true              （原样，非字符串）
    /// 脚本 return {a:'&lt;b&gt;'}                 -> {"a":"\u003Cb>"}        （对象的 JSON 文本）
    /// 脚本 return '&lt;div class="x"&gt;中&lt;/div&gt;'  -> "\u003Cdiv class=\"x\">中\u003C/div>"   ← 两层：外层 JSON 字符串 + 内层转义
    /// </code>
    /// <para>
    /// 不拆会怎样：抓到的页面 HTML 变成「满篇 <c>\u003C</c>、一个尖括号都没有」的字符串
    /// （实测在真实教务页上就是如此，179KB 的快照里 <c>&lt;html</c> 出现 0 次），
    /// 解析器自然一条课都读不出来——且**没有任何警告**，因为那些标记压根没进解析器。
    /// </para>
    /// <para>
    /// 拆壳是幂等的：只在「首尾都是双引号且能解成字符串」时才拆，拆到不能再拆为止；
    /// 裸数字、布尔、对象的 JSON 文本都不受影响（首字符不是引号）。
    /// </para>
    /// </summary>
    /// <remarks>internal 是为了让离线自检（jsoncheck）能直接断言拆壳结果，见 JsonSelfTest。</remarks>
    internal static string? UnwrapScriptResult(string? raw)
    {
        var value = raw;
        // 最多拆三层：防御性上限，避免畸形输入上反复解析。
        for (var depth = 0; depth < 3; depth++)
        {
            if (value is null || value.Length < 2 || value[0] != '"' || value[^1] != '"') return value;

            string? decoded;
            try
            {
                decoded = System.Text.Json.JsonSerializer.Deserialize(value, AppJsonContext.Default.String);
            }
            catch (System.Text.Json.JsonException)
            {
                // 首尾是引号但其实不是 JSON 字符串（例如脚本返回 "a"b"）：原样返回。
                return value;
            }

            if (decoded is null || decoded == value) return value;
            value = decoded;
        }

        return value;
    }

    /// <summary>
    /// 把 <c>InvokeScript</c> 的返回归一成脚本真正返回的字符串。
    /// <para>
    /// 不同适配器的返回形态不一致：有的给 <c>"ok"</c>（带引号的 JSON 字符串），
    /// 有的给 <c>ok</c> 裸串；布尔也可能是 <c>true</c>/<c>"true"</c>。
    /// 这里统一去引号再判等，避免因形态差异漏判点击。
    /// </para>
    /// </summary>
    private static string Normalize(string? raw) => (raw ?? string.Empty).Trim().Trim('"');

    /// <summary>探测一次「悬浮球是否被点击」（支持内嵌 WebView 与独立弹窗）。首次调用会创建球体。</summary>
    public static async Task<bool> WasClickedAsync(JwWebViewHandle webView, CancellationToken ct = default) =>
        Normalize(await TryEvalAsync(webView, BuildProbeScript(), ct).ConfigureAwait(true)) == "true";

    /// <summary>
    /// 注入（创建或复用）悬浮球，并返回当前点击标志。
    /// <para>
    /// 与只是「更新文案」的 <see cref="SetLabelAsync"/> 区分开：创建球体这件事不该藏在探测里，
    /// 否则测试与调用方都容易误以为 <c>SetLabelAsync</c> 会把球建出来。
    /// </para>
    /// </summary>
    public static Task<string?> InjectBallAsync(JwWebViewHandle webView, string? label = null, CancellationToken ct = default) =>
        TryEvalAsync(webView, BuildInjectScript(label ?? DefaultLabel), ct);

    /// <summary>更新悬浮球文案（处理中/结果反馈）。</summary>
    public static Task SetLabelAsync(JwWebViewHandle webView, string label, CancellationToken ct = default) =>
        TryEvalAsync(webView, BuildLabelScript(label), ct);

    /// <summary>读取当前页 HTML（无闸门版）。</summary>
    public static async Task<string?> CapturePageAsync(JwWebViewHandle webView, CancellationToken ct = default)
    {
        var raw = await TryEvalAsync(webView, BuildCaptureScript(), ct).ConfigureAwait(true);
        return string.IsNullOrEmpty(raw) ? null : raw;
    }

    /// <summary>
    /// 读取当前页 HTML（带页面就绪闸门，支持内嵌 WebView 与独立弹窗）。
    /// <para>
    /// 页面没加载完成时**立即返回 null，且完全不调用 <c>InvokeScript</c>**——
    /// 那种调用必定失败（见 <see cref="PageReadyGate"/>），只会污染调试器的异常输出。
    /// </para>
    /// </summary>
    public static async Task<string?> CapturePageAsync(JwWebViewHandle webView, PageReadyGate gate, CancellationToken ct = default)
    {
        var raw = await new WebViewTarget(webView, gate).CapturePageAsync(ct).ConfigureAwait(true);
        return string.IsNullOrEmpty(raw) ? null : raw;
    }

    /// <summary>读取当前页 URL 及包含同源 iframe 的完整 HTML（供通用考试与成绩表头语义解析使用）。</summary>
    public static async Task<(string Url, string Html)> CaptureDeepPageAsync(
        JwWebViewHandle webView, PageReadyGate gate, CancellationToken ct = default)
    {
        var target = new WebViewTarget(webView, gate);
        var url = await target.CaptureUrlAsync(ct).ConfigureAwait(true);
        var html = await target.EvalAsync(BuildDeepHtmlCaptureScript(), ct).ConfigureAwait(true) ?? string.Empty;
        return (url, html);
    }

    /// <summary>
    /// 常驻的悬浮球轮询循环（支持内嵌 WebView 与独立弹窗、自定义初始文案与可选「一键申请反馈」浮球回调）。
    /// </summary>
    public static Task RunBallLoopAsync(
        JwWebViewHandle webView,
        PageReadyGate? gate,
        Func<Task<string>> onClicked,
        CancellationToken ct,
        string? initialLabel = null,
        Func<Task<string>>? onFeedbackClicked = null,
        string? initialFeedbackLabel = null) =>
        RunBallLoopAsync(new WebViewTarget(webView, gate), onClicked, ct, initialLabel, onFeedbackClicked, initialFeedbackLabel);

    private static async Task RunBallLoopAsync(
        WebViewTarget target,
        Func<Task<string>> onClicked,
        CancellationToken ct,
        string? initialLabel = null,
        Func<Task<string>>? onFeedbackClicked = null,
        string? initialFeedbackLabel = null)
    {
        Log("ball: 循环开始");
        var label = string.IsNullOrWhiteSpace(initialLabel) ? DefaultLabel : initialLabel.Trim();
        var feedbackLabel = string.IsNullOrWhiteSpace(initialFeedbackLabel) ? DefaultFeedbackLabel : initialFeedbackLabel.Trim();
        var labelInjected = false;
        var feedbackInjected = false;
        var pausedLogged = false;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!target.IsPageReady)
                {
                    if (!pausedLogged)
                    {
                        pausedLogged = true;
                        labelInjected = false;
                        feedbackInjected = false;
                        Log("ball: 页面尚未就绪，暂停注入");
                    }
                    await Task.Delay(PollInterval, ct).ConfigureAwait(true);
                    continue;
                }
                pausedLogged = false;

                if (!labelInjected && label != DefaultLabel)
                {
                    await target.EvalAsync(BuildInjectScript(label), ct).ConfigureAwait(true);
                    labelInjected = true;
                }
                if (onFeedbackClicked is not null && !feedbackInjected)
                {
                    await target.EvalAsync(BuildFeedbackInjectScript(feedbackLabel), ct).ConfigureAwait(true);
                    feedbackInjected = true;
                }

                var clicked = await target.WasClickedAsync(ct).ConfigureAwait(true);
                if (clicked)
                {
                    Log("ball: 检测到点击");
                    await target.SetLabelAsync(BusyLabel, ct).ConfigureAwait(true);
                    string message;
                    try
                    {
                        message = await onClicked().ConfigureAwait(true);
                    }
                    catch (Exception ex)
                    {
                        message = $"获取失败：{ex.Message}";
                        Log($"ball: 处理异常 {ex.GetType().Name}: {ex.Message}");
                    }
                    label = message;
                    await target.SetLabelAsync(label, ct).ConfigureAwait(true);

                    // 处理完等一轮再重新注入：给页面一点时间稳住文案，
                    // 同时避免上一轮的点击标志被立刻重读成新的点击。
                    await Task.Delay(PollInterval, ct).ConfigureAwait(true);
                    continue;
                }

                if (onFeedbackClicked is not null)
                {
                    var fbClicked = await target.WasFeedbackClickedAsync(ct).ConfigureAwait(true);
                    if (fbClicked)
                    {
                        Log("ball: 检测到一键反馈点击");
                        await target.SetFeedbackLabelAsync(FeedbackBusyLabel, ct).ConfigureAwait(true);
                        string fbMessage;
                        try
                        {
                            fbMessage = await onFeedbackClicked().ConfigureAwait(true);
                        }
                        catch (Exception ex)
                        {
                            fbMessage = $"反馈失败：{ex.Message}";
                            Log($"ball: 反馈处理异常 {ex.GetType().Name}: {ex.Message}");
                        }
                        feedbackLabel = fbMessage;
                        await target.SetFeedbackLabelAsync(feedbackLabel, ct).ConfigureAwait(true);
                        await Task.Delay(PollInterval, ct).ConfigureAwait(true);
                        continue;
                    }
                }

                await Task.Delay(PollInterval, ct).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止（含 WebView 以 TaskCanceledException 结束脚本任务的情况）。
        }
        catch (ObjectDisposedException)
        {
            // 窗口/适配器已经销毁，循环随之结束。
            Log("ball: 适配器已销毁，循环结束");
        }
        finally
        {
            Log("ball: 循环结束");
        }
    }

    /// <summary>
    /// 抓取目标抽象：内嵌 <see cref="NativeWebView"/> 与独立 <see cref="NativeWebDialog"/>
    /// 的脚本能力一致，但没有暴露这些成员的公共同接口，因此在这里收敛成一处，
    /// 让注入/轮询/抓取那套逻辑只写一份。
    /// </summary>
    private readonly struct WebViewTarget
    {
        private readonly JwWebViewHandle _webView;
        private readonly PageReadyGate? _gate;

        public WebViewTarget(JwWebViewHandle webView, PageReadyGate? gate = null) { _webView = webView; _gate = gate; }

        /// <summary>页面是否已经可以跑脚本（没传闸门时按「可以」处理，保持旧行为）。</summary>
        public bool IsPageReady => _gate?.IsReady ?? true;

        public Task<string?> EvalAsync(string script, CancellationToken ct)
        {
            // 第二道闸：即使调用方忘了先看 IsPageReady，也绝不在页面就绪前调用 InvokeScript。
            // （页面未加载完成时 InvokeScript 必定失败，见 PageReadyGate 的实测记录。）
            if (_gate is not null && !_gate.TryCountInvoke())
            {
                Log("eval: 跳过（页面尚未加载完成）");
                return Task.FromResult<string?>(null);
            }

            return TryEvalAsync(_webView, script, ct);
        }

        public async Task<bool> WasClickedAsync(CancellationToken ct) =>
            Normalize(await EvalAsync(BuildProbeScript(), ct).ConfigureAwait(true)) == "true";

        public async Task<bool> WasFeedbackClickedAsync(CancellationToken ct) =>
            Normalize(await EvalAsync(BuildFeedbackProbeScript(), ct).ConfigureAwait(true)) == "true";

        public async Task SetLabelAsync(string label, CancellationToken ct) =>
            await EvalAsync(BuildLabelScript(label), ct).ConfigureAwait(true);

        public async Task SetFeedbackLabelAsync(string label, CancellationToken ct) =>
            await EvalAsync(BuildFeedbackLabelScript(label), ct).ConfigureAwait(true);

        public async Task<string?> CapturePageAsync(CancellationToken ct)
        {
            var raw = await EvalAsync(BuildCaptureScript(), ct).ConfigureAwait(true);
            return string.IsNullOrEmpty(raw) ? null : raw;
        }

        public async Task<string?> CaptureDeepPageAsync(CancellationToken ct)
        {
            var raw = await EvalAsync(BuildDeepHtmlCaptureScript(), ct).ConfigureAwait(true);
            return string.IsNullOrEmpty(raw) ? await CapturePageAsync(ct).ConfigureAwait(true) : raw;
        }

        public async Task<string> CaptureUrlAsync(CancellationToken ct)
        {
            var raw = await EvalAsync(BuildUrlCaptureScript(), ct).ConfigureAwait(true);
            return (raw ?? string.Empty).Trim();
        }
    }

    /// <summary>
    /// 把抓到的页面 HTML 存一份到数据目录（<c>jw-last-capture.html</c>）。
    /// <para>
    /// 用途是**排查解析失败**：各校正方页面的表格结构（合并单元格、附加行、嵌套层次）
    /// 差异很大，光凭截图无法确定；留着这份原始快照就能离线复现并按真实结构修解析。
    /// 抓取失败时用户把这份文件发来即可定位。
    /// </para>
    /// <para>只存页面结构，不含账号口令；文件在用户自己的数据目录里。</para>
    /// </summary>
    private static void SaveSnapshot(string html)
    {
        try
        {
            var path = Path.Combine(AppPaths.DataDirectory, "jw-last-capture.html");
            File.WriteAllText(path, html, new System.Text.UTF8Encoding(false));
            Log($"snapshot: 已保存到 {path}");
        }
        catch (Exception ex)
        {
            Log($"snapshot: 保存失败 {ex.Message}");
        }
    }

    /// <summary>
    /// 抓取当前页 → 解析 → 合并导入。返回给用户看的提示文案。
    /// <para>
    /// 失败时把原因说清楚（「未识别出课表结构」而不是笼统的「失败」），
    /// 因为最常见的失败原因是「用户还没导航到课表页」。
    /// </para>
    /// </summary>
    public static async Task<JwFetchResult> FetchAndImportAsync(
        JwWebViewHandle webView,
        Func<ScheduleFile> getSchedule,
        Func<ScheduleFile, ScheduleMergeResult, Task> saveAsync,
        int term,
        CancellationToken ct = default) =>
        await FetchAndImportCoreAsync(new WebViewTarget(webView), getSchedule, saveAsync, term, ct).ConfigureAwait(true);

    /// <summary>
    /// 抓取当前页 → 解析 → 合并导入（带页面就绪闸门，支持内嵌 WebView 与独立弹窗）。
    /// </summary>
    /// <param name="pageGate">
    /// 页面就绪闸门。页面没加载完成时**连脚本都不会发**，直接返回「请确认页面已加载完成」，
    /// 而不是去撞 WebView 那条「Unable to invoke script before any page was loaded」。
    /// </param>
    public static async Task<JwFetchResult> FetchAndImportAsync(
        JwWebViewHandle webView,
        PageReadyGate pageGate,
        Func<ScheduleFile> getSchedule,
        Func<ScheduleFile, ScheduleMergeResult, Task> saveAsync,
        int term,
        CancellationToken ct = default) =>
        await FetchAndImportCoreAsync(new WebViewTarget(webView, pageGate), getSchedule, saveAsync, term, ct)
            .ConfigureAwait(true);

    /// <summary>在已登录的教务页面内运行自定义 JS 适配脚本（兼容小爱 AISchedule / 拾光标准 JSON 输出）并导入课表。</summary>
    public static Task<JwFetchResult> RunAdapterScriptAsync(
        JwWebViewHandle webView,
        PageReadyGate pageGate,
        string scriptSource,
        Func<ScheduleFile> getSchedule,
        Func<ScheduleFile, ScheduleMergeResult, Task> saveAsync,
        int term,
        CancellationToken ct = default) =>
        RunAdapterScriptCoreAsync(new WebViewTarget(webView, pageGate), scriptSource, getSchedule, saveAsync, term, ct);

    private static async Task<JwFetchResult> RunAdapterScriptCoreAsync(
        WebViewTarget target,
        string scriptSource,
        Func<ScheduleFile> getSchedule,
        Func<ScheduleFile, ScheduleMergeResult, Task> saveAsync,
        int term,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(scriptSource))
            return new JwFetchResult(false, "请先粘贴或选择 JS 适配脚本。", 0, 0, 0);

        var raw = await target.EvalAsync(BuildAdapterExecutionScript(scriptSource), ct).ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(raw))
            return new JwFetchResult(false, "脚本未返回任何课表 JSON（请确认脚本 return 课程数组或含 courses 字段的对象）。", 0, 0, 0);
        if (raw.StartsWith("__UTODO_ERR__:", StringComparison.Ordinal))
            return new JwFetchResult(false, $"脚本执行报错：{raw["__UTODO_ERR__:".Length..]}", 0, 0, 0);

        var current = getSchedule();
        var parsed = UniversalJwParser.ParseAdapterScriptJson(raw, term, current.Periods);
        if (parsed.Items.Count == 0)
        {
            var why = parsed.Warnings.Count > 0 ? string.Join("；", parsed.Warnings) : "未解析出课程";
            return new JwFetchResult(false, $"适配脚本结果无效（{why}）。", 0, 0, 0);
        }

        if (parsed.InferredPeriods.Count > 0 && current.Items.Count == 0)
        {
            current.Periods = Timetable.ClonePeriods(parsed.InferredPeriods);
            current.PeriodSchedules = Timetable.NormalizePeriodSchedules(current.PeriodSchedules, current.Periods);
            current.PeriodSchedules[0].Periods = Timetable.ClonePeriods(current.Periods);
        }
        if (parsed.InferredTotalWeeks is > 0 and <= Timetable.MaxWeek)
            current.TotalWeeks = parsed.InferredTotalWeeks.Value;

        var (merged, result) = ScheduleMerge.SyncImportedTerm(current.Items, parsed.Items, term);
        current.Items = merged;
        await saveAsync(current, result).ConfigureAwait(true);

        var warningNote = parsed.Warnings.Count > 0 ? $"，{parsed.Warnings.Count} 条未能识别" : string.Empty;
        return new JwFetchResult(true,
            $"已通过自定义脚本导入：{result}{warningNote}。",
            result.Added, result.Updated, result.Skipped);
    }

    private static async Task<JwFetchResult> FetchAndImportCoreAsync(
        WebViewTarget target,
        Func<ScheduleFile> getSchedule,
        Func<ScheduleFile, ScheduleMergeResult, Task> saveAsync,
        int term,
        CancellationToken ct)
    {
        var pageUrl = await target.CaptureUrlAsync(ct).ConfigureAwait(true);
        var html = await target.CaptureDeepPageAsync(ct).ConfigureAwait(true);
        if (string.IsNullOrEmpty(html))
        {
            return new JwFetchResult(false, "读取当前页失败，请确认页面已加载完成后重试", 0, 0, 0);
        }
        Log($"capture: {html.Length} 字符 url={pageUrl}");
        SaveSnapshot(html);

        var current = getSchedule();
        var parsed = UniversalJwParser.ParseAuto(pageUrl, html, term, current.Periods);
        Log($"parse: [{parsed.SystemLabel}] {parsed.Items.Count} 条，警告 {parsed.Warnings.Count} 条");

        if (parsed.Items.Count == 0)
        {
            var why = parsed.Warnings.Count > 0 ? string.Join("；", parsed.Warnings) : "页面中没有课表数据";
            return new JwFetchResult(false, $"未获取到课程（{why}）。请先进入课表查询页再点悬浮球，或尝试 WakeUp / ICS / JS 适配脚本导入。", 0, 0, 0);
        }

        var shouldApplyPeriods = parsed.InferredPeriods.Count > 0
            && (current.Items.Count == 0 || parsed.Items.Any(i => i.EndPeriod > current.Periods.Count));
        if (shouldApplyPeriods)
        {
            current.Periods = Timetable.ClonePeriods(parsed.InferredPeriods);
            var profiles = Timetable.NormalizePeriodSchedules(current.PeriodSchedules, current.Periods);
            profiles[0].Periods = Timetable.ClonePeriods(parsed.InferredPeriods);
            current.PeriodSchedules = profiles;
        }
        if (parsed.InferredTotalWeeks is > 0 and <= Timetable.MaxWeek)
            current.TotalWeeks = parsed.InferredTotalWeeks.Value;

        var (merged, result) = ScheduleMerge.SyncImportedTerm(current.Items, parsed.Items, term);
        current.Items = merged;
        await saveAsync(current, result).ConfigureAwait(true);

        var extras = new System.Collections.Generic.List<string>();
        if (shouldApplyPeriods) extras.Add($"同步了 {parsed.InferredPeriods.Count} 节作息");
        if (parsed.Warnings.Count > 0) extras.Add($"{parsed.Warnings.Count} 条提示");
        var extraNote = extras.Count > 0 ? $"（{string.Join("，", extras)}）" : string.Empty;
        return new JwFetchResult(true,
            $"已识别{parsed.SystemLabel}并导入：{result}{extraNote}。可再次点击以合并最新课表。",
            result.Added, result.Updated, result.Skipped);
    }
}
