using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace UniversityTodos.Models;

/// <summary>学习通课程资料条目类型。</summary>
public enum ChaoxingMaterialKind
{
    /// <summary>文件夹（可点击下钻浏览子目录）。</summary>
    Folder,

    /// <summary>可下载文件（PPT/PDF/Word/压缩包/音视频等）。</summary>
    File,

    /// <summary>外部网址或引用链接。</summary>
    Link,

    /// <summary>超星在线阅读 / 图书资源。</summary>
    Reading,
}

/// <summary>一条学习通课程资料记录（文件、文件夹、外链或在线阅读）。</summary>
public sealed class ChaoxingMaterialItem
{
    /// <summary>超星资料条目 ID（文件下载或文件夹下钻的核心标识）。</summary>
    public string DataId { get; init; } = string.Empty;

    /// <summary>资料名称（文件夹名或含扩展名的文件名）。</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>条目类型。</summary>
    public ChaoxingMaterialKind Kind { get; init; } = ChaoxingMaterialKind.File;

    /// <summary>小写扩展名（不含点，如 <c>pdf</c>、<c>pptx</c>；文件夹为空）。</summary>
    public string FileExtension { get; init; } = string.Empty;

    /// <summary>文件大小可读文案（如 <c>2.4 MB</c>）。</summary>
    public string SizeText { get; init; } = string.Empty;

    /// <summary>可选精确字节数。</summary>
    public long? SizeBytes { get; init; }

    /// <summary>上传者 / 创建人（如老师姓名）。</summary>
    public string Uploader { get; init; } = string.Empty;

    /// <summary>上传或修改时间文案（如 <c>2026-10-12 14:30</c>）。</summary>
    public string UploadTimeText { get; init; } = string.Empty;

    /// <summary>超星子目录或单项校验参数 <c>enc</c>。</summary>
    public string? Enc { get; init; }

    /// <summary>超星云盘对象 ID（存在时可兜底直连 <c>d0.ananas.chaoxing.com/download/{objectId}</c>）。</summary>
    public string? ObjectId { get; init; }

    /// <summary>页面直接给出的下载地址（可空；为空时由 <c>downloadData</c> 参数动态拼装）。</summary>
    public string? DownloadUrl { get; init; }

    /// <summary>网页打开/预览地址（外链、阅读或浏览器兜底）。</summary>
    public string? OpenUrl { get; init; }

    /// <summary>所属课程三元组。</summary>
    public long CourseId { get; init; }
    public long ClazzId { get; init; }
    public long PersonId { get; init; }

    public bool IsFolder => Kind == ChaoxingMaterialKind.Folder;
    public bool IsLink => Kind == ChaoxingMaterialKind.Link;
    public bool CanDownload => Kind == ChaoxingMaterialKind.File
                               && (!string.IsNullOrWhiteSpace(DataId)
                                   || !string.IsNullOrWhiteSpace(ObjectId)
                                   || !string.IsNullOrWhiteSpace(DownloadUrl));

    /// <summary>从文件名提取安全小写扩展名（不含点）。</summary>
    public static string ExtractExtension(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return string.Empty;
        var clean = fileName.Trim();
        var q = clean.IndexOfAny(['?', '#']);
        if (q >= 0) clean = clean[..q];
        var ext = Path.GetExtension(clean).TrimStart('.').Trim().ToLowerInvariant();
        return ext.Length is >= 1 and <= 10 && ext.All(char.IsLetterOrDigit) ? ext : string.Empty;
    }

    /// <summary>按资料类型/扩展名分类（用于筛选：all / folder / document / media）。</summary>
    public string CategoryKey => Kind switch
    {
        ChaoxingMaterialKind.Folder => "folder",
        ChaoxingMaterialKind.Link or ChaoxingMaterialKind.Reading => "document",
        _ => FileExtension switch
        {
            "pdf" or "ppt" or "pptx" or "doc" or "docx" or "xls" or "xlsx" or "txt" or "md" or "csv" or "rtf" or "epub" or "caj" => "document",
            "mp4" or "mkv" or "avi" or "mov" or "webm" or "flv" or "mp3" or "wav" or "m4a" or "aac"
                or "zip" or "rar" or "7z" or "tar" or "gz" or "png" or "jpg" or "jpeg" or "gif" or "webp" or "bmp" => "media",
            _ => "document",
        },
    };
}

/// <summary>单次拉取学习通课程资料目录的解析结果。</summary>
public sealed class ChaoxingMaterialPageResult
{
    public required IReadOnlyList<ChaoxingMaterialItem> Items { get; init; }

    /// <summary>从课程首页或本次请求中解析出的带签名资料页基址（缓存供同课子文件夹下钻复用）。</summary>
    public string? CourseDataBaseUrl { get; init; }

    /// <summary>当前资料页中携带的页面级 <c>enc</c> / <c>stuenc</c> 校验串。</summary>
    public string? PageEnc { get; init; }

    /// <summary>实际访问成功的资料页地址（供「在浏览器打开」兜底）。</summary>
    public string? PageUrl { get; init; }
}
