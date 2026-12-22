using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

/// <summary>执行拾光高校适配脚本的结果（含可选作息与开学日期建议）。</summary>
public sealed record ShiguangRunResult(
    bool Success,
    string Message,
    int Added,
    int Updated,
    int Skipped,
    List<PeriodSlot>? SuggestedPeriods = null,
    string? SuggestedTermStartDate = null,
    int? SuggestedTotalWeeks = null);

/// <summary>
/// WebView 内的 <c>window.shiguangBridge</c> / <c>window.shiguangBridgePromise</c>
/// （兼 V1 <c>AndroidBridge</c>）运行时垫片与异步轮询采集器。
/// <para>
/// 为什么采用「页内原生风格交互弹层 + C# 轮询状态」：
/// Avalonia 的 <see cref="NativeWebDialog.InvokeScript"/> 不等待 JS Promise，
/// 且部分高校适配脚本在执行过程中需要弹出学期选择（<c>showSingleSelection</c>）、
/// 分享口令输入（<c>showPrompt</c> + 全局校验函数）或操作确认（<c>showAlert</c>）。
/// 将这些桥接调用映射为 WebView 页内模态层后，Windows 与 Android 双端零死锁、完全一致。
/// </para>
/// </summary>
public static class ShiguangBridgeRuntime
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(3);

    /// <summary>构造注入 <c>window.shiguangBridge</c> 与 <c>window.shiguangBridgePromise</c> 垫片的 JS。</summary>
    internal static string BuildBridgeShimScript() => """
(() => {
  const STATE_KEY = '__utodoSgState';
  window[STATE_KEY] = {
    started: true,
    completed: false,
    cancelled: false,
    error: null,
    coursesJson: null,
    timeSlotsJson: null,
    configJson: null,
    comboScheduleJson: null,
    lastToast: ''
  };

  function showPageToast(msg) {
    try {
      window[STATE_KEY].lastToast = String(msg || '');
      let host = document.getElementById('__utodoSgToast');
      if (!host) {
        host = document.createElement('div');
        host.id = '__utodoSgToast';
        Object.assign(host.style, {
          position: 'fixed', left: '50%', bottom: '76px', transform: 'translateX(-50%)',
          zIndex: '2147483647', maxWidth: '82%', padding: '9px 16px', borderRadius: '999px',
          background: 'rgba(24,24,27,0.90)', color: '#fff', fontSize: '13px', lineHeight: '1.4',
          boxShadow: '0 6px 20px rgba(0,0,0,0.28)', pointerEvents: 'none', transition: 'opacity .2s'
        });
        (document.body || document.documentElement).appendChild(host);
      }
      host.textContent = String(msg || '');
      host.style.opacity = '1';
      clearTimeout(host.__timer);
      host.__timer = setTimeout(() => { host.style.opacity = '0'; }, 2800);
    } catch (_) {}
  }

  function createModal(title, bodyEl, confirmText, cancelText, onConfirm, onCancel) {
    const old = document.getElementById('__utodoSgModal');
    if (old) old.remove();
    const mask = document.createElement('div');
    mask.id = '__utodoSgModal';
    Object.assign(mask.style, {
      position: 'fixed', inset: '0', zIndex: '2147483647',
      background: 'rgba(0,0,0,0.48)', display: 'flex', alignItems: 'center', justifyContent: 'center',
      padding: '16px', fontFamily: 'system-ui, -apple-system, sans-serif'
    });
    const card = document.createElement('div');
    Object.assign(card.style, {
      width: 'min(400px, 92vw)', maxHeight: '80vh', overflow: 'auto',
      background: '#ffffff', color: '#18181b', borderRadius: '14px', padding: '18px 20px',
      boxShadow: '0 16px 40px rgba(0,0,0,0.28)', boxSizing: 'border-box'
    });
    const h = document.createElement('div');
    h.textContent = String(title || '提示');
    Object.assign(h.style, { fontSize: '16px', fontWeight: '600', marginBottom: '10px' });
    card.appendChild(h);
    card.appendChild(bodyEl);

    const actions = document.createElement('div');
    Object.assign(actions.style, {
      display: 'flex', justifyContent: 'flex-end', gap: '8px', marginTop: '14px'
    });
    const btnCancel = document.createElement('button');
    btnCancel.type = 'button';
    btnCancel.textContent = cancelText || '取消';
    Object.assign(btnCancel.style, {
      padding: '7px 14px', borderRadius: '8px', border: '1px solid #d4d4d8',
      background: '#fff', color: '#3f3f46', fontSize: '13px', cursor: 'pointer'
    });
    btnCancel.onclick = () => { mask.remove(); onCancel(); };

    const btnOk = document.createElement('button');
    btnOk.type = 'button';
    btnOk.textContent = confirmText || '确定';
    Object.assign(btnOk.style, {
      padding: '7px 14px', borderRadius: '8px', border: 'none',
      background: '#2564CF', color: '#fff', fontSize: '13px', fontWeight: '600', cursor: 'pointer'
    });
    btnOk.onclick = () => {
      if (onConfirm() !== false) mask.remove();
    };

    actions.appendChild(btnCancel);
    actions.appendChild(btnOk);
    card.appendChild(actions);
    mask.appendChild(card);
    (document.body || document.documentElement).appendChild(mask);
  }

  const bridgePromise = {
    showAlert(title, content, confirmText) {
      return new Promise((resolve) => {
        const p = document.createElement('div');
        p.textContent = String(content || '');
        Object.assign(p.style, { fontSize: '13px', lineHeight: '1.55', color: '#3f3f46', whiteSpace: 'pre-wrap' });
        createModal(title, p, confirmText || '确定', '取消',
          () => { resolve(true); return true; },
          () => { window[STATE_KEY].cancelled = true; resolve(false); });
      });
    },
    showPrompt(title, tip, defaultText, validatorFnName) {
      return new Promise((resolve) => {
        const box = document.createElement('div');
        const tipEl = document.createElement('div');
        tipEl.textContent = String(tip || '');
        Object.assign(tipEl.style, { fontSize: '12.5px', color: '#52525b', marginBottom: '8px', whiteSpace: 'pre-wrap' });
        const input = document.createElement('input');
        input.type = 'text';
        input.value = defaultText == null ? '' : String(defaultText);
        Object.assign(input.style, {
          width: '100%', padding: '8px 10px', borderRadius: '8px', border: '1px solid #d4d4d8',
          fontSize: '13px', boxSizing: 'border-box', outline: 'none'
        });
        const err = document.createElement('div');
        Object.assign(err.style, { fontSize: '12px', color: '#dc2626', marginTop: '6px', display: 'none' });
        box.appendChild(tipEl);
        box.appendChild(input);
        box.appendChild(err);
        createModal(title, box, '确定', '取消',
          () => {
            const val = input.value;
            if (validatorFnName && typeof window[validatorFnName] === 'function') {
              const msg = window[validatorFnName](val);
              if (msg && typeof msg === 'string') {
                err.textContent = msg;
                err.style.display = 'block';
                return false;
              }
            }
            resolve(val);
            return true;
          },
          () => { window[STATE_KEY].cancelled = true; resolve(null); });
        setTimeout(() => input.focus(), 30);
      });
    },
    showSingleSelection(title, itemsJson, defaultIndex) {
      return new Promise((resolve) => {
        let items = [];
        try { items = JSON.parse(String(itemsJson || '[]')); } catch (_) { items = []; }
        let selected = (typeof defaultIndex === 'number' && defaultIndex >= 0 && defaultIndex < items.length) ? defaultIndex : 0;
        const list = document.createElement('div');
        Object.assign(list.style, { display: 'flex', flexDirection: 'column', gap: '6px', maxHeight: '260px', overflowY: 'auto' });
        const rows = [];
        items.forEach((label, idx) => {
          const row = document.createElement('div');
          row.textContent = String(label);
          const applyStyle = () => {
            Object.assign(row.style, {
              padding: '9px 12px', borderRadius: '8px', fontSize: '13px', cursor: 'pointer',
              border: idx === selected ? '1.5px solid #2564CF' : '1px solid #e4e4e7',
              background: idx === selected ? '#eff6ff' : '#fafafa',
              color: idx === selected ? '#1d4ed8' : '#27272a',
              fontWeight: idx === selected ? '600' : '400'
            });
          };
          applyStyle();
          row.onclick = () => { selected = idx; rows.forEach(fn => fn()); };
          rows.push(applyStyle);
          list.appendChild(row);
        });
        createModal(title, list, '确定', '取消',
          () => { resolve(items.length > 0 ? selected : null); return true; },
          () => { window[STATE_KEY].cancelled = true; resolve(null); });
      });
    },
    saveImportedCourses(jsonStr) {
      window[STATE_KEY].coursesJson = typeof jsonStr === 'string' ? jsonStr : JSON.stringify(jsonStr);
      return Promise.resolve(true);
    },
    savePresetTimeSlots(jsonStr) {
      window[STATE_KEY].timeSlotsJson = typeof jsonStr === 'string' ? jsonStr : JSON.stringify(jsonStr);
      return Promise.resolve(true);
    },
    saveCourseConfig(jsonStr) {
      window[STATE_KEY].configJson = typeof jsonStr === 'string' ? jsonStr : JSON.stringify(jsonStr);
      return Promise.resolve(true);
    },
    saveComboSchedule(jsonStr) {
      window[STATE_KEY].comboScheduleJson = typeof jsonStr === 'string' ? jsonStr : JSON.stringify(jsonStr);
      return Promise.resolve(true);
    }
  };

  const bridgeSync = {
    showToast: showPageToast,
    notifyTaskCompletion() { window[STATE_KEY].completed = true; },
    saveImportedCourses(jsonStr) { bridgePromise.saveImportedCourses(jsonStr); return true; },
    savePresetTimeSlots(jsonStr) { bridgePromise.savePresetTimeSlots(jsonStr); return true; },
    saveCourseConfig(jsonStr) { bridgePromise.saveCourseConfig(jsonStr); return true; },
    saveComboSchedule(jsonStr) { bridgePromise.saveComboSchedule(jsonStr); return true; }
  };

  window.shiguangBridge = bridgeSync;
  window.shiguangBridgePromise = bridgePromise;
  window.AndroidBridge = bridgeSync;
  window.AndroidBridgePromise = bridgePromise;
  return 'ready';
})()
""";

    /// <summary>将高校适配 JS 脚本包进异步自执行函数并捕获顶层异常与返回值。</summary>
    internal static string BuildAdapterLaunchScript(string adapterJs) =>
        "(() => { " +
        "const __st = window.__utodoSgState || (window.__utodoSgState = { started: true, completed: false, error: null }); " +
        "(async () => { try {\n" + adapterJs + "\n" +
        "} catch (e) { __st.error = (e && e.message) ? e.message : String(e); __st.completed = true; } })(); " +
        "return 'launched'; })()";

    /// <summary>轮询采集当前桥接状态 JSON。</summary>
    internal static string BuildPollStateScript() =>
        "(() => { try { return window.__utodoSgState ? JSON.stringify(window.__utodoSgState) : ''; } catch (e) { return ''; } })()";

    /// <summary>
    /// 在已打开的教务弹窗内注入 <c>shiguangBridge</c> 并运行指定高校适配脚本，
    /// 轮询等待用户完成页内弹窗交互与脚本回传课程数据，然后合并落盘。
    /// </summary>
    public static async Task<ShiguangRunResult> RunShiguangAdapterAsync(
        NativeWebDialog dialog,
        PageReadyGate pageGate,
        string adapterJs,
        string adapterLabel,
        Func<ScheduleFile> getSchedule,
        Func<ScheduleFile, ScheduleMergeResult, Task> saveAsync,
        int term,
        Action<string>? onProgress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(adapterJs))
            return new ShiguangRunResult(false, "高校适配脚本内容为空。", 0, 0, 0);

        if (!pageGate.IsReady)
            return new ShiguangRunResult(false, "教务页面还在加载中，请等页面完全显示后再点导入。", 0, 0, 0);

        // 1. 注入 shiguangBridge 垫片
        var shimRes = await JwCaptureService.TryEvalAsync(dialog, BuildBridgeShimScript(), ct).ConfigureAwait(true);
        if (string.IsNullOrEmpty(shimRes))
            return new ShiguangRunResult(false, "无法向当前页面注入桥接环境，请确认页面已加载完成。", 0, 0, 0);

        // 2. 启动适配脚本（异步执行，可能弹出学期选择/输入框/提示框）
        var launchRes = await JwCaptureService.TryEvalAsync(dialog, BuildAdapterLaunchScript(adapterJs), ct).ConfigureAwait(true);
        if (string.IsNullOrEmpty(launchRes))
            return new ShiguangRunResult(false, $"启动「{adapterLabel}」脚本失败，请重试。", 0, 0, 0);

        onProgress?.Invoke($"正在运行「{adapterLabel}」适配脚本，请在教务窗口中按提示操作…");

        // 3. 轮询等待脚本调用 saveImportedCourses / notifyTaskCompletion 或报错/跳转
        var deadline = DateTimeOffset.UtcNow + MaxWait;
        string? coursesJson = null;
        string? timeSlotsJson = null;
        string? configJson = null;
        string? scriptError = null;
        string? lastToast = null;
        var cancelled = false;
        var completed = false;
        var missingTicks = 0;

        while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            await Task.Delay(PollInterval, ct).ConfigureAwait(true);

            // 若脚本内部触发了 window.location 跳转，页面重新加载期间闸门会关闭
            if (!pageGate.IsReady) continue;

            var raw = await JwCaptureService.TryEvalAsync(dialog, BuildPollStateScript(), ct).ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(raw))
            {
                missingTicks++;
                // 页面跳转导致脚本上下文被重置（例如脚本自动跳去课表页）：提示用户在新页面再次点击导入
                if (missingTicks >= 4)
                {
                    return new ShiguangRunResult(
                        false,
                        "页面已跳转到新地址，请等待新页面加载完成后再次点击「一键获取课表 / 执行适配脚本」。",
                        0, 0, 0);
                }
                continue;
            }

            missingTicks = 0;
            try
            {
                using var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;
                if (root.TryGetProperty("lastToast", out var lt) && lt.ValueKind == JsonValueKind.String)
                {
                    var toast = lt.GetString();
                    if (!string.IsNullOrWhiteSpace(toast) && toast != lastToast)
                    {
                        lastToast = toast;
                        onProgress?.Invoke($"[{adapterLabel}] {toast}");
                    }
                }
                if (root.TryGetProperty("coursesJson", out var cj) && cj.ValueKind == JsonValueKind.String)
                    coursesJson = cj.GetString();
                if (root.TryGetProperty("timeSlotsJson", out var tj) && tj.ValueKind == JsonValueKind.String)
                    timeSlotsJson = tj.GetString();
                if (root.TryGetProperty("configJson", out var cfg) && cfg.ValueKind == JsonValueKind.String)
                    configJson = cfg.GetString();
                if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String)
                    scriptError = err.GetString();
                if (root.TryGetProperty("cancelled", out var canc) && canc.ValueKind == JsonValueKind.True)
                    cancelled = true;
                if (root.TryGetProperty("completed", out var comp) && comp.ValueKind == JsonValueKind.True)
                    completed = true;
            }
            catch (JsonException)
            {
                // 忽略单轮畸形序列化
            }

            if (completed || !string.IsNullOrWhiteSpace(scriptError))
                break;

            // 部分脚本未调 notifyTaskCompletion 但已经 saveImportedCourses：多等 1 秒收集可能的 timeSlots/config
            if (!string.IsNullOrWhiteSpace(coursesJson))
            {
                await Task.Delay(1000, ct).ConfigureAwait(true);
                var finalRaw = await JwCaptureService.TryEvalAsync(dialog, BuildPollStateScript(), ct).ConfigureAwait(true);
                if (!string.IsNullOrWhiteSpace(finalRaw))
                {
                    try
                    {
                        using var doc2 = JsonDocument.Parse(finalRaw);
                        if (doc2.RootElement.TryGetProperty("timeSlotsJson", out var tj2) && tj2.ValueKind == JsonValueKind.String)
                            timeSlotsJson = tj2.GetString();
                        if (doc2.RootElement.TryGetProperty("configJson", out var cfg2) && cfg2.ValueKind == JsonValueKind.String)
                            configJson = cfg2.GetString();
                    }
                    catch (JsonException) { }
                }
                break;
            }

            if (cancelled)
                break;
        }

        if (!string.IsNullOrWhiteSpace(coursesJson))
        {
            var current = getSchedule();
            var parsed = ShiguangWarehouseService.ParseBridgePayload(
                coursesJson, timeSlotsJson, configJson, term, current.Periods);

            if (parsed.Items.Count == 0)
            {
                var why = parsed.Warnings.Count > 0 ? string.Join("；", parsed.Warnings) : "脚本返回了空课表";
                return new ShiguangRunResult(false, $"「{adapterLabel}」未导入到课程（{why}）。", 0, 0, 0);
            }

            var shouldApplyPeriods = parsed.Periods.Count > 0
                && (current.Items.Count == 0 || parsed.Items.Any(i => i.EndPeriod > current.Periods.Count));
            if (shouldApplyPeriods)
            {
                current.Periods = Timetable.ClonePeriods(parsed.Periods);
                var profiles = Timetable.NormalizePeriodSchedules(current.PeriodSchedules, current.Periods);
                profiles[0].Periods = Timetable.ClonePeriods(parsed.Periods);
                current.PeriodSchedules = profiles;
            }
            if (parsed.TotalWeeks is > 0 and <= Timetable.MaxWeek)
                current.TotalWeeks = parsed.TotalWeeks.Value;

            var (merged, result) = ScheduleMerge.SyncImportedTerm(current.Items, parsed.Items, term);
            current.Items = merged;
            await saveAsync(current, result).ConfigureAwait(true);

            var extras = new List<string>();
            if (shouldApplyPeriods) extras.Add($"同步了 {parsed.Periods.Count} 节作息");
            if (!string.IsNullOrWhiteSpace(parsed.TermStartDate)) extras.Add($"开学周一 {parsed.TermStartDate}");
            var extraNote = extras.Count > 0 ? $"（{string.Join("，", extras)}）" : string.Empty;

            return new ShiguangRunResult(
                true,
                $"已通过「{adapterLabel}」导入：{result}{extraNote}。",
                result.Added, result.Updated, result.Skipped,
                parsed.Periods.Count > 0 ? parsed.Periods : null,
                parsed.TermStartDate,
                parsed.TotalWeeks);
        }

        if (!string.IsNullOrWhiteSpace(scriptError))
            return new ShiguangRunResult(false, $"「{adapterLabel}」脚本报错：{scriptError}。你也可以尝试「通用六大教务解析」兜底。", 0, 0, 0);

        if (cancelled)
            return new ShiguangRunResult(false, "已取消本次脚本导入。", 0, 0, 0);

        if (!string.IsNullOrWhiteSpace(lastToast))
            return new ShiguangRunResult(false, $"脚本已结束（最后提示：{lastToast}），未收到课表数据。请确认已登录并进入课表页面，或点击「通用六大教务解析」兜底。", 0, 0, 0);

        return new ShiguangRunResult(false, "等待适配脚本回传超时。请确认已登录教务并进入课表页，或尝试「通用六大教务解析」兜底。", 0, 0, 0);
    }
}
