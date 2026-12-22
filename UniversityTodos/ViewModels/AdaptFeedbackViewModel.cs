using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using UniversityTodos.Services;

namespace UniversityTodos.ViewModels;

/// <summary>
/// 高校教务适配申请（脱敏 HTML 样本抓取、预览、一键提交与本地导出）ViewModel。
/// </summary>
public sealed partial class AdaptFeedbackViewModel : ViewModelBase
{
    private string _rawHtml = string.Empty;
    private string _rawUrl = string.Empty;
    private int _frameCount = 1;

    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    private string _schoolName = string.Empty;

    /// <summary>0=课表，1=考试信息，2=成绩与学分，3=其他。</summary>
    [ObservableProperty]
    private int _categoryIndex;

    [ObservableProperty]
    private string _pageUrl = string.Empty;

    [ObservableProperty]
    private string _parserNote = string.Empty;

    [ObservableProperty]
    private string _userNote = string.Empty;

    [ObservableProperty]
    private string _contact = string.Empty;

    [ObservableProperty]
    private bool _maskNumericScores = true;

    [ObservableProperty]
    private bool _previewExpanded;

    [ObservableProperty]
    private string _sanitizedHtml = string.Empty;

    [ObservableProperty]
    private string _redactionSummary = "尚未抓取页面 HTML。";

    [ObservableProperty]
    private bool _isSubmitting;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private bool _submitSucceeded;

    [ObservableProperty]
    private string _lastTicketNo = string.Empty;

    public bool HasCapturedHtml => !string.IsNullOrWhiteSpace(SanitizedHtml);
    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);
    public bool CanSubmit => HasCapturedHtml && !string.IsNullOrWhiteSpace(SchoolName) && !IsSubmitting;

    public string HtmlSizeText => HasCapturedHtml
        ? $"脱敏后 {SanitizedHtml.Length / 1024.0:0.0} KB（含 {_frameCount} 个页面帧）"
        : "未载入 HTML 样本";

    public string PreviewText => SanitizedHtml.Length <= 8000
        ? SanitizedHtml
        : SanitizedHtml[..8000] + $"\n\n…（预览仅展示前 8000 字符，完整提交共 {SanitizedHtml.Length} 字符）";

    public string CategoryKey => CategoryIndex switch
    {
        0 => "schedule",
        1 => "exam",
        2 => "grade",
        _ => "other",
    };

    public string SuggestedExportFileName
    {
        get
        {
            var school = string.IsNullOrWhiteSpace(SchoolName) ? "未命名高校" : SchoolName.Trim();
            return YktPptViewModel.SanitizeFileName($"适配样本-{school}-{CategoryKey}") + ".json";
        }
    }

    partial void OnSchoolNameChanged(string value) => OnPropertyChanged(nameof(CanSubmit));
    partial void OnIsSubmittingChanged(bool value) => OnPropertyChanged(nameof(CanSubmit));
    partial void OnStatusMessageChanged(string value) => OnPropertyChanged(nameof(HasStatusMessage));
    partial void OnMaskNumericScoresChanged(bool value) => ReapplyRedaction();

    partial void OnSanitizedHtmlChanged(string value)
    {
        OnPropertyChanged(nameof(HasCapturedHtml));
        OnPropertyChanged(nameof(CanSubmit));
        OnPropertyChanged(nameof(HtmlSizeText));
        OnPropertyChanged(nameof(PreviewText));
    }

    /// <summary>打开适配申请面板，并按当前教务场景预填默认信息。</summary>
    public void Open(string? schoolName, int categoryIndex, string? fallbackUrl, string? parserNote)
    {
        CategoryIndex = Math.Clamp(categoryIndex, 0, 3);
        MaskNumericScores = CategoryIndex == 2; // 成绩页默认遮蔽具体分数，保留表格结构
        if (!string.IsNullOrWhiteSpace(schoolName))
            SchoolName = schoolName.Trim();
        ParserNote = (parserNote ?? string.Empty).Trim();
        StatusMessage = string.Empty;
        SubmitSucceeded = false;
        LastTicketNo = string.Empty;
        PreviewExpanded = false;

        if (!string.IsNullOrWhiteSpace(fallbackUrl))
            _rawUrl = fallbackUrl.Trim();

        ReapplyRedaction();
        IsOpen = true;
    }

    public void Close() => IsOpen = false;

    /// <summary>准备一键直传的脱敏样本（不弹表单覆盖层，供教务窗口「一键申请反馈」浮球直接发送）。</summary>
    public void PrepareDirectCapture(
        string? schoolName,
        int categoryIndex,
        string? rawUrl,
        string rawHtml,
        string? parserNote,
        string? userNote = "通过教务窗口一键申请反馈浮球提交")
    {
        CategoryIndex = Math.Clamp(categoryIndex, 0, 3);
        MaskNumericScores = CategoryIndex == 2;
        if (!string.IsNullOrWhiteSpace(schoolName))
            SchoolName = schoolName.Trim();
        ParserNote = (parserNote ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(userNote))
            UserNote = userNote.Trim();
        ApplyCapturedPage(rawHtml, rawUrl);
        if (string.IsNullOrWhiteSpace(SchoolName))
            SchoolName = "未命名高校";
    }

    /// <summary>载入原始抓取到的 HTML 与 URL，并立即执行本地隐私脱敏。</summary>
    public void ApplyCapturedPage(string rawHtml, string? rawUrl)
    {
        _rawHtml = rawHtml ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(rawUrl))
            _rawUrl = rawUrl.Trim();
        SubmitSucceeded = false;
        LastTicketNo = string.Empty;
        ReapplyRedaction();

        // 若学校名尚未填写且有教务域名，顺手填入主机名提示用户修改。
        if (string.IsNullOrWhiteSpace(SchoolName) && Uri.TryCreate(PageUrl, UriKind.Absolute, out var uri))
            SchoolName = uri.Host;

        StatusMessage = HasCapturedHtml
            ? "已抓取当前页面并完成本地隐私脱敏，检查无误后即可提交。"
            : "未能抓取到有效 HTML，请确认教务窗口已打开目标页面后再试。";
    }

    /// <summary>尝试从本地最近一次抓取失败快照 <c>jw-last-capture.html</c> 载入。</summary>
    public bool TryLoadLastCaptureSnapshot()
    {
        try
        {
            var path = Path.Combine(AppPaths.DataDirectory, "jw-last-capture.html");
            if (!File.Exists(path)) return false;
            var html = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(html)) return false;
            ApplyCapturedPage(html, _rawUrl);
            StatusMessage = "已自动载入最近一次教务抓取快照并完成本地脱敏。";
            return true;
        }
        catch
        {
            return false;
        }
    }

    public AdaptFeedbackRequest BuildRequest() => new()
    {
        SchoolName = SchoolName.Trim(),
        Category = CategoryKey,
        PageUrl = PageUrl.Trim(),
        ParserNote = ParserNote.Trim(),
        UserNote = UserNote.Trim(),
        Contact = Contact.Trim(),
        AppVersion = GetAppVersion(),
        Platform = OperatingSystem.IsAndroid() ? "Android"
            : OperatingSystem.IsWindows() ? "Windows"
            : OperatingSystem.IsMacOS() ? "macOS"
            : "Linux",
        FrameCount = _frameCount,
        RedactionSummary = RedactionSummary,
        Html = SanitizedHtml,
    };

    /// <summary>提交脱敏适配样本到反馈服务器。</summary>
    public async Task<AdaptFeedbackResponse> SubmitAsync(string? baseUrl = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(SchoolName))
        {
            StatusMessage = "请先填写学校名称。";
            return new AdaptFeedbackResponse { Ok = false, Error = StatusMessage };
        }
        if (!HasCapturedHtml)
        {
            StatusMessage = "请先点「抓取当前教务页」或「导入本地 .html」载入需要适配的页面。";
            return new AdaptFeedbackResponse { Ok = false, Error = StatusMessage };
        }

        IsSubmitting = true;
        SubmitSucceeded = false;
        StatusMessage = "正在通过加密通道上传脱敏页面样本…";
        try
        {
            var resp = await AdaptFeedbackService.SubmitAsync(BuildRequest(), baseUrl, ct: ct).ConfigureAwait(true);
            if (resp.Ok)
            {
                SubmitSucceeded = true;
                LastTicketNo = resp.TicketNo;
                StatusMessage = string.IsNullOrWhiteSpace(resp.Message)
                    ? $"提交成功！工单号：{resp.TicketNo}"
                    : resp.Message;
            }
            else
            {
                StatusMessage = string.IsNullOrWhiteSpace(resp.Error) ? "提交失败，请稍后重试。" : resp.Error;
            }
            return resp;
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    private void ReapplyRedaction()
    {
        if (string.IsNullOrWhiteSpace(_rawHtml))
        {
            SanitizedHtml = string.Empty;
            PageUrl = AdaptFeedbackService.SanitizeUrl(_rawUrl, out _);
            _frameCount = 1;
            RedactionSummary = "尚未抓取页面 HTML（可点下方按钮抓取当前教务页，或导入本地 .html 文件）。";
            return;
        }

        var result = AdaptFeedbackService.RedactHtmlAndUrl(_rawHtml, _rawUrl, MaskNumericScores);
        _frameCount = result.FrameCount;
        PageUrl = result.SanitizedUrl;
        RedactionSummary = result.Summary;
        SanitizedHtml = result.SanitizedHtml;
    }

    private static string GetAppVersion()
    {
        var asm = typeof(AdaptFeedbackViewModel).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plus = info.IndexOf('+');
            return plus > 0 ? info[..plus] : info;
        }
        return asm.GetName().Version?.ToString() ?? "unknown";
    }
}
