using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security;
using System.Text;

namespace UniversityTodos.Services;

/// <summary>
/// 纯 C# 零依赖标准 OOXML <c>.pptx</c> 构建器（100% Trim / AOT 安全，桌面端与 Android 端共用）。
/// <para>
/// - 原样无损嵌入 JPEG / PNG 图片（媒体项使用 Stored 无二次压缩，速度极快）；
/// - 自动根据首张幻灯片像素比例计算标准 PowerPoint EMU 画布尺寸（16:9 → 12192000×6858000，4:3 → 9144000×6858000）；
/// - 合并多堂不同比例课件时，单页图片按等比居中缩放适配画布，不会拉伸变形；
/// - 严格遵循 OOXML 最小完整包结构（含 slideMaster / slideLayout / theme / docProps），
///   确保 PowerPoint / WPS / LibreOffice / Keynote 直接双击打开无修复警告。
/// </para>
/// </summary>
public static class SimplePptxBuilder
{
    private const long DefaultHeightEmu = 6_858_000L; // 7.5 inches
    private const long DefaultWidthEmu = 12_192_000L; // 13.333 inches (16:9)
    private const long MinWidthEmu = 6_858_000L;
    private const long MaxWidthEmu = 18_288_000L;

    /// <summary>尝试解析 PNG IHDR 头的像素宽高。</summary>
    public static bool TryReadPngHeader(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (data.Length < 24) return false;
        if (data[0] != 0x89 || data[1] != 0x50 || data[2] != 0x4E || data[3] != 0x47
            || data[4] != 0x0D || data[5] != 0x0A || data[6] != 0x1A || data[7] != 0x0A)
            return false;
        if (data[12] != (byte)'I' || data[13] != (byte)'H' || data[14] != (byte)'D' || data[15] != (byte)'R')
            return false;

        width = (data[16] << 24) | (data[17] << 16) | (data[18] << 8) | data[19];
        height = (data[20] << 24) | (data[21] << 16) | (data[22] << 8) | data[23];
        return width > 0 && height > 0;
    }

    /// <summary>
    /// 将多张幻灯片图片合成为标准单文件 <c>.pptx</c> 并写入 <paramref name="output"/>。
    /// </summary>
    /// <param name="pages">按页序排列的图片字节数组。</param>
    /// <param name="output">目标输出流（不必支持 Seek，内部缓冲后顺序写入）。</param>
    /// <param name="title">写入文档属性 <c>docProps/core.xml</c> 的演示文稿标题。</param>
    /// <param name="nonStandardToPng">可选：非 JPEG/PNG 图片（如 WebP）转为 PNG 字节的回调。</param>
    /// <returns>实际写入的幻灯片页数。</returns>
    public static int WritePptx(
        IReadOnlyList<byte[]> pages,
        Stream output,
        string? title = null,
        Func<byte[], byte[]?>? nonStandardToPng = null)
    {
        ArgumentNullException.ThrowIfNull(pages);
        ArgumentNullException.ThrowIfNull(output);

        var prepared = new List<PreparedSlide>(pages.Count);
        foreach (var raw in pages)
        {
            if (raw is null || raw.Length == 0) continue;

            if (SimplePdfBuilder.TryReadJpegHeader(raw, out var jw, out var jh, out _))
            {
                prepared.Add(new PreparedSlide(raw, "jpg", "image/jpeg", jw, jh));
                continue;
            }

            if (TryReadPngHeader(raw, out var pw, out var ph))
            {
                prepared.Add(new PreparedSlide(raw, "png", "image/png", pw, ph));
                continue;
            }

            if (nonStandardToPng?.Invoke(raw) is { Length: > 0 } converted
                && TryReadPngHeader(converted, out var cw, out var ch))
            {
                prepared.Add(new PreparedSlide(converted, "png", "image/png", cw, ch));
            }
        }

        if (prepared.Count == 0)
            throw new InvalidOperationException("没有可写入 PPTX 的有效幻灯片图片。");

        // 以首张幻灯片确定整个演示文稿画布尺寸。
        var first = prepared[0];
        var slideCy = DefaultHeightEmu;
        var slideCx = first.Width > 0 && first.Height > 0
            ? Math.Clamp((long)Math.Round((double)slideCy * first.Width / first.Height), MinWidthEmu, MaxWidthEmu)
            : DefaultWidthEmu;

        var safeTitle = EscapeXml(string.IsNullOrWhiteSpace(title) ? "雨课堂历史课件" : title.Trim());
        var utcNow = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");

        var hasJpg = false;
        var hasPng = false;
        foreach (var s in prepared)
        {
            if (s.Extension == "jpg") hasJpg = true;
            else if (s.Extension == "png") hasPng = true;
        }

        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteTextEntry(zip, "[Content_Types].xml", BuildContentTypesXml(prepared.Count, hasJpg, hasPng));
            WriteTextEntry(zip, "_rels/.rels", RootRelsXml);
            WriteTextEntry(zip, "docProps/core.xml", BuildCorePropsXml(safeTitle, utcNow));
            WriteTextEntry(zip, "docProps/app.xml", BuildAppPropsXml(prepared.Count));
            WriteTextEntry(zip, "ppt/presentation.xml", BuildPresentationXml(prepared.Count, slideCx, slideCy));
            WriteTextEntry(zip, "ppt/_rels/presentation.xml.rels", BuildPresentationRelsXml(prepared.Count));
            WriteTextEntry(zip, "ppt/slideMasters/slideMaster1.xml", SlideMasterXml);
            WriteTextEntry(zip, "ppt/slideMasters/_rels/slideMaster1.xml.rels", SlideMasterRelsXml);
            WriteTextEntry(zip, "ppt/slideLayouts/slideLayout1.xml", SlideLayoutXml);
            WriteTextEntry(zip, "ppt/slideLayouts/_rels/slideLayout1.xml.rels", SlideLayoutRelsXml);
            WriteTextEntry(zip, "ppt/theme/theme1.xml", ThemeXml);

            for (var i = 0; i < prepared.Count; i++)
            {
                var num = i + 1;
                var slide = prepared[i];
                var mediaFile = $"image{num}.{slide.Extension}";

                WriteBinaryEntry(zip, $"ppt/media/{mediaFile}", slide.Bytes);
                WriteTextEntry(zip, $"ppt/slides/_rels/slide{num}.xml.rels", BuildSlideRelsXml(mediaFile));

                var (offX, offY, picCx, picCy) = FitPicture(slide.Width, slide.Height, slideCx, slideCy);
                WriteTextEntry(zip, $"ppt/slides/slide{num}.xml", BuildSlideXml(num, offX, offY, picCx, picCy));
            }
        }

        buffer.Position = 0;
        buffer.CopyTo(output);
        return prepared.Count;
    }

    private static (long OffX, long OffY, long Cx, long Cy) FitPicture(
        int imgW, int imgH, long canvasCx, long canvasCy)
    {
        if (imgW <= 0 || imgH <= 0)
            return (0, 0, canvasCx, canvasCy);

        var imgAspect = (double)imgW / imgH;
        var canvasAspect = (double)canvasCx / canvasCy;

        // 比例近似一致时直接全幅铺满，避免 1 EMU 级白边。
        if (Math.Abs(imgAspect - canvasAspect) <= 0.005)
            return (0, 0, canvasCx, canvasCy);

        if (imgAspect > canvasAspect)
        {
            var fitCy = Math.Clamp((long)Math.Round(canvasCx / imgAspect), 1, canvasCy);
            var offY = (canvasCy - fitCy) / 2;
            return (0, offY, canvasCx, fitCy);
        }
        else
        {
            var fitCx = Math.Clamp((long)Math.Round(canvasCy * imgAspect), 1, canvasCx);
            var offX = (canvasCx - fitCx) / 2;
            return (offX, 0, fitCx, canvasCy);
        }
    }

    private static string BuildContentTypesXml(int slideCount, bool hasJpg, bool hasPng)
    {
        var sb = new StringBuilder();
        sb.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""");
        sb.Append("""<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">""");
        sb.Append("""<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>""");
        sb.Append("""<Default Extension="xml" ContentType="application/xml"/>""");
        if (hasJpg)
            sb.Append("""<Default Extension="jpg" ContentType="image/jpeg"/>""");
        if (hasPng)
            sb.Append("""<Default Extension="png" ContentType="image/png"/>""");
        sb.Append("""<Override PartName="/ppt/presentation.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml"/>""");
        sb.Append("""<Override PartName="/ppt/slideMasters/slideMaster1.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.slideMaster+xml"/>""");
        sb.Append("""<Override PartName="/ppt/slideLayouts/slideLayout1.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.slideLayout+xml"/>""");
        sb.Append("""<Override PartName="/ppt/theme/theme1.xml" ContentType="application/vnd.openxmlformats-officedocument.theme+xml"/>""");
        sb.Append("""<Override PartName="/docProps/core.xml" ContentType="application/vnd.openxmlformats-package.core-properties+xml"/>""");
        sb.Append("""<Override PartName="/docProps/app.xml" ContentType="application/vnd.openxmlformats-officedocument.extended-properties+xml"/>""");
        for (var i = 1; i <= slideCount; i++)
        {
            sb.Append($"""<Override PartName="/ppt/slides/slide{i}.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.slide+xml"/>""");
        }
        sb.Append("</Types>");
        return sb.ToString();
    }

    private static string BuildCorePropsXml(string safeTitle, string utcNow) =>
        $"""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><cp:coreProperties xmlns:cp="http://schemas.openxmlformats.org/package/2006/metadata/core-properties" xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:dcterms="http://purl.org/dc/terms/" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"><dc:title>{safeTitle}</dc:title><dc:creator>UniversityToDo</dc:creator><dcterms:created xsi:type="dcterms:W3CDTF">{utcNow}</dcterms:created><dcterms:modified xsi:type="dcterms:W3CDTF">{utcNow}</dcterms:modified></cp:coreProperties>""";

    private static string BuildAppPropsXml(int slideCount) =>
        $"""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Properties xmlns="http://schemas.openxmlformats.org/officeDocument/2006/extended-properties"><Application>UniversityToDo</Application><Slides>{slideCount}</Slides></Properties>""";

    private static string BuildPresentationXml(int slideCount, long cx, long cy)
    {
        var sb = new StringBuilder();
        sb.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""");
        sb.Append("""<p:presentation xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships" xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main" saveSubsetFonts="1">""");
        sb.Append("""<p:sldMasterIdLst><p:sldMasterId id="2147483648" r:id="rId1"/></p:sldMasterIdLst>""");
        sb.Append("<p:sldIdLst>");
        for (var i = 0; i < slideCount; i++)
        {
            var slideId = 256 + i;
            var rId = i + 2;
            sb.Append($"""<p:sldId id="{slideId}" r:id="rId{rId}"/>""");
        }
        sb.Append("</p:sldIdLst>");
        sb.Append($"""<p:sldSz cx="{cx}" cy="{cy}"/>""");
        sb.Append("""<p:notesSz cx="6858000" cy="9144000"/>""");
        sb.Append("</p:presentation>");
        return sb.ToString();
    }

    private static string BuildPresentationRelsXml(int slideCount)
    {
        var sb = new StringBuilder();
        sb.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""");
        sb.Append("""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">""");
        sb.Append("""<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideMaster" Target="slideMasters/slideMaster1.xml"/>""");
        for (var i = 0; i < slideCount; i++)
        {
            var rId = i + 2;
            var num = i + 1;
            sb.Append($"""<Relationship Id="rId{rId}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide" Target="slides/slide{num}.xml"/>""");
        }
        sb.Append("</Relationships>");
        return sb.ToString();
    }

    private static string BuildSlideRelsXml(string mediaFile) =>
        $"""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout" Target="../slideLayouts/slideLayout1.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/image" Target="../media/{mediaFile}"/></Relationships>""";

    private static string BuildSlideXml(int slideNum, long offX, long offY, long picCx, long picCy) =>
        $"""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><p:sld xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships" xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main"><p:cSld><p:spTree><p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="0" cy="0"/><a:chOff x="0" y="0"/><a:chExt cx="0" cy="0"/></a:xfrm></p:grpSpPr><p:pic><p:nvPicPr><p:cNvPr id="2" name="Slide {slideNum}"/><p:cNvPicPr><a:picLocks noChangeAspect="1"/></p:cNvPicPr><p:nvPr/></p:nvPicPr><p:blipFill><a:blip r:embed="rId2"/><a:stretch><a:fillRect/></a:stretch></p:blipFill><p:spPr><a:xfrm><a:off x="{offX}" y="{offY}"/><a:ext cx="{picCx}" cy="{picCy}"/></a:xfrm><a:prstGeom prst="rect"><a:avLst/></a:prstGeom></p:spPr></p:pic></p:spTree></p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sld>""";

    private const string RootRelsXml =
        """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="ppt/presentation.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties" Target="docProps/core.xml"/><Relationship Id="rId3" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/extended-properties" Target="docProps/app.xml"/></Relationships>""";

    private const string SlideMasterXml =
        """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><p:sldMaster xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships" xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main"><p:cSld><p:bg><p:bgPr><a:solidFill><a:srgbClr val="FFFFFF"/></a:solidFill><a:effectLst/></p:bgPr></p:bg><p:spTree><p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="0" cy="0"/><a:chOff x="0" y="0"/><a:chExt cx="0" cy="0"/></a:xfrm></p:grpSpPr></p:spTree></p:cSld><p:clrMap bg1="lt1" tx1="dk1" bg2="lt2" tx2="dk2" accent1="accent1" accent2="accent2" accent3="accent3" accent4="accent4" accent5="accent5" accent6="accent6" hlink="hlink" folHlink="folHlink"/><p:sldLayoutIdLst><p:sldLayoutId id="2147483649" r:id="rId1"/></p:sldLayoutIdLst></p:sldMaster>""";

    private const string SlideMasterRelsXml =
        """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout" Target="../slideLayouts/slideLayout1.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/theme" Target="../theme/theme1.xml"/></Relationships>""";

    private const string SlideLayoutXml =
        """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><p:sldLayout xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships" xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main" type="blank" preserve="1"><p:cSld name="Blank"><p:spTree><p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="0" cy="0"/><a:chOff x="0" y="0"/><a:chExt cx="0" cy="0"/></a:xfrm></p:grpSpPr></p:spTree></p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sldLayout>""";

    private const string SlideLayoutRelsXml =
        """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideMaster" Target="../slideMasters/slideMaster1.xml"/></Relationships>""";

    private const string ThemeXml =
        """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><a:theme xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" name="Office Theme"><a:themeElements><a:clrScheme name="Office"><a:dk1><a:sysClr val="windowText" lastClr="000000"/></a:dk1><a:lt1><a:sysClr val="window" lastClr="FFFFFF"/></a:lt1><a:dk2><a:srgbClr val="1F497D"/></a:dk2><a:lt2><a:srgbClr val="EEECE1"/></a:lt2><a:accent1><a:srgbClr val="4F81BD"/></a:accent1><a:accent2><a:srgbClr val="C0504D"/></a:accent2><a:accent3><a:srgbClr val="9BBB59"/></a:accent3><a:accent4><a:srgbClr val="8064A2"/></a:accent4><a:accent5><a:srgbClr val="4BACC6"/></a:accent5><a:accent6><a:srgbClr val="F79646"/></a:accent6><a:hlink><a:srgbClr val="0000FF"/></a:hlink><a:folHlink><a:srgbClr val="800080"/></a:folHlink></a:clrScheme><a:fontScheme name="Office"><a:majorFont><a:latin typeface="Calibri"/><a:ea typeface=""/><a:cs typeface=""/></a:majorFont><a:minorFont><a:latin typeface="Calibri"/><a:ea typeface=""/><a:cs typeface=""/></a:minorFont></a:fontScheme><a:fmtScheme name="Office"><a:fillStyleLst><a:solidFill><a:schemeClr val="phClr"/></a:solidFill><a:solidFill><a:schemeClr val="phClr"/></a:solidFill><a:solidFill><a:schemeClr val="phClr"/></a:solidFill></a:fillStyleLst><a:lnStyleLst><a:ln w="9525"><a:solidFill><a:schemeClr val="phClr"/></a:solidFill></a:ln><a:ln w="25400"><a:solidFill><a:schemeClr val="phClr"/></a:solidFill></a:ln><a:ln w="38100"><a:solidFill><a:schemeClr val="phClr"/></a:solidFill></a:ln></a:lnStyleLst><a:effectStyleLst><a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle></a:effectStyleLst><a:bgFillStyleLst><a:solidFill><a:schemeClr val="phClr"/></a:solidFill><a:solidFill><a:schemeClr val="phClr"/></a:solidFill><a:solidFill><a:schemeClr val="phClr"/></a:solidFill></a:bgFillStyleLst></a:fmtScheme></a:themeElements></a:theme>""";

    private static void WriteTextEntry(ZipArchive zip, string path, string content)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Fastest);
        using var stream = entry.Open();
        var bytes = Encoding.UTF8.GetBytes(content);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static void WriteBinaryEntry(ZipArchive zip, string path, byte[] data)
    {
        // 图片本身已是压缩格式，用 NoCompression 避免重复压缩浪费 CPU。
        var entry = zip.CreateEntry(path, CompressionLevel.NoCompression);
        using var stream = entry.Open();
        stream.Write(data, 0, data.Length);
    }

    private static string EscapeXml(string raw) => SecurityElement.Escape(raw) ?? raw;

    private readonly record struct PreparedSlide(
        byte[] Bytes,
        string Extension,
        string ContentType,
        int Width,
        int Height);
}
