using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace UniversityTodos.Services;

/// <summary>解码后的原始 RGB24 像素帧，用于非 JPEG 图片（PNG/WebP）写入 PDF 的 FlateDecode 路径。</summary>
public readonly record struct RawRgbImage(int Width, int Height, byte[] RgbBytes);

/// <summary>
/// 纯 C# 零依赖多页 PDF 合成器（100% Trim / AOT 安全，桌面端与 Android 端共用）。
/// <para>
/// - 对于雨课堂最常见的 JPEG 幻灯片：直接解析 SOF 帧头提取像素宽高与色彩通道，
///   以 <c>/Filter /DCTDecode</c> 原样直嵌，零重压缩、画质 100% 无损且速度极快；
/// - 对于 PNG / WebP 等非 JPEG 图片：可通过调用方提供的 <c>rawRgbDecoder</c> 解码为 RGB24 后
///   经 <see cref="ZLibStream"/> 以 <c>/Filter /FlateDecode</c> 无损写入。
/// </para>
/// </summary>
public static class SimplePdfBuilder
{
    /// <summary>幻灯片基准页宽（点，720pt = 10 英寸，16:9 下为 720×405pt，与标准 PowerPoint 一致）。</summary>
    private const double TargetWidthPt = 720.0;

    /// <summary>根据文件魔数推断图片扩展名。</summary>
    public static string DetectImageExtension(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return ".jpg";
        if (bytes.Length >= 8
            && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
            && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
            return ".png";
        if (bytes.Length >= 12
            && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
            return ".webp";
        return ".jpg";
    }

    /// <summary>
    /// 尝试从 JPEG 字节流解析真实像素宽高与色彩通道数（1=灰度，3=RGB，4=CMYK）。
    /// 支持 Baseline (SOF0)、Extended (SOF1)、Progressive (SOF2) 等标准帧头。
    /// </summary>
    public static bool TryReadJpegHeader(
        ReadOnlySpan<byte> data,
        out int width,
        out int height,
        out int components)
    {
        width = 0;
        height = 0;
        components = 3;

        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8)
            return false;

        var offset = 2;
        while (offset + 1 < data.Length)
        {
            if (data[offset] != 0xFF)
            {
                offset++;
                continue;
            }

            while (offset < data.Length && data[offset] == 0xFF)
                offset++;

            if (offset >= data.Length) break;
            var marker = data[offset++];

            // 无长度字段的独立标记（SOI / EOI / TEM / RST0..7）
            if (marker == 0xD9 || marker == 0xDA) break; // EOI 或 SOS（图像数据开始）
            if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD8)) continue;

            if (offset + 2 > data.Length) break;
            var segLen = (data[offset] << 8) | data[offset + 1];
            if (segLen < 2 || offset + segLen > data.Length) break;

            // SOF0..SOF3, SOF5..SOF7, SOF9..SOF11, SOF13..SOF15（排除 DHT=0xC4, JPG=0xC8, DAC=0xCC）
            var isSof = marker is (>= 0xC0 and <= 0xCF)
                        and not (0xC4 or 0xC8 or 0xCC);
            if (isSof && segLen >= 8)
            {
                height = (data[offset + 3] << 8) | data[offset + 4];
                width = (data[offset + 5] << 8) | data[offset + 6];
                components = data[offset + 7];
                return width > 0 && height > 0;
            }

            offset += segLen;
        }

        return false;
    }

    /// <summary>
    /// 将多张幻灯片图片合成为标准单文件多页 PDF，并写入目标流。
    /// </summary>
    /// <param name="pages">按页序排列的图片字节数组列表。</param>
    /// <param name="output">输出流（不必支持 Seek）。</param>
    /// <param name="rawRgbDecoder">可选：非 JPEG 图片转 RGB24 回调（例如上层 Avalonia Bitmap 解码）。</param>
    /// <returns>实际成功写入 PDF 的页数。</returns>
    public static int WritePdf(
        IReadOnlyList<byte[]> pages,
        Stream output,
        Func<byte[], RawRgbImage?>? rawRgbDecoder = null)
    {
        ArgumentNullException.ThrowIfNull(pages);
        ArgumentNullException.ThrowIfNull(output);

        var prepared = new List<PreparedPage>(pages.Count);
        foreach (var bytes in pages)
        {
            if (bytes is null || bytes.Length == 0) continue;

            if (TryReadJpegHeader(bytes, out var w, out var h, out var comps))
            {
                var colorSpace = comps switch
                {
                    1 => "/DeviceGray",
                    4 => "/DeviceCMYK",
                    _ => "/DeviceRGB",
                };
                prepared.Add(new PreparedPage(w, h, colorSpace, "/DCTDecode", bytes, comps == 4));
                continue;
            }

            if (rawRgbDecoder?.Invoke(bytes) is { Width: > 0, Height: > 0, RgbBytes.Length: > 0 } raw)
            {
                var compressed = ZlibCompress(raw.RgbBytes);
                prepared.Add(new PreparedPage(raw.Width, raw.Height, "/DeviceRGB", "/FlateDecode", compressed, false));
            }
        }

        if (prepared.Count == 0)
            throw new InvalidOperationException("没有可写入 PDF 的有效幻灯片图片。");

        // 对象编号规划：
        //   1 = Catalog
        //   2 = Pages
        //   对第 i 页（0 基）：
        //     imgObj     = 3 + i * 3
        //     contentObj = 4 + i * 3
        //     pageObj    = 5 + i * 3
        var totalObjects = 2 + prepared.Count * 3;
        var offsets = new long[totalObjects + 1];

        using var buffer = new MemoryStream();
        WriteAscii(buffer, "%PDF-1.4\n%\xE2\xE3\xCF\xD3\n");

        // 1: Catalog
        offsets[1] = buffer.Position;
        WriteAscii(buffer, "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");

        // 2: Pages
        offsets[2] = buffer.Position;
        var kids = new StringBuilder();
        for (var i = 0; i < prepared.Count; i++)
        {
            if (i > 0) kids.Append(' ');
            kids.Append(5 + i * 3).Append(" 0 R");
        }
        WriteAscii(buffer, $"2 0 obj\n<< /Type /Pages /Count {prepared.Count} /Kids [{kids}] >>\nendobj\n");

        // 每页 3 个对象：Image XObject + Content Stream + Page
        for (var i = 0; i < prepared.Count; i++)
        {
            var page = prepared[i];
            var imgObj = 3 + i * 3;
            var contentObj = 4 + i * 3;
            var pageObj = 5 + i * 3;

            var pageWidthPt = TargetWidthPt;
            var pageHeightPt = Math.Round(TargetWidthPt * page.Height / page.Width, 2);
            var wStr = pageWidthPt.ToString("0.##", CultureInfo.InvariantCulture);
            var hStr = pageHeightPt.ToString("0.##", CultureInfo.InvariantCulture);

            // Image XObject
            offsets[imgObj] = buffer.Position;
            var decodeEntry = page.IsCmyk ? " /Decode [1 0 1 0 1 0 1 0]" : string.Empty;
            WriteAscii(
                buffer,
                $"{imgObj} 0 obj\n" +
                $"<< /Type /XObject /Subtype /Image /Width {page.Width} /Height {page.Height} " +
                $"/ColorSpace {page.ColorSpace} /BitsPerComponent 8 /Filter {page.Filter}{decodeEntry} " +
                $"/Length {page.StreamData.Length} >>\nstream\n");
            buffer.Write(page.StreamData, 0, page.StreamData.Length);
            WriteAscii(buffer, "\nendstream\nendobj\n");

            // Content Stream：把图像铺满整个页面
            var contentText = $"q\n{wStr} 0 0 {hStr} 0 0 cm\n/Im0 Do\nQ\n";
            var contentBytes = Encoding.ASCII.GetBytes(contentText);
            offsets[contentObj] = buffer.Position;
            WriteAscii(buffer, $"{contentObj} 0 obj\n<< /Length {contentBytes.Length} >>\nstream\n");
            buffer.Write(contentBytes, 0, contentBytes.Length);
            WriteAscii(buffer, "endstream\nendobj\n");

            // Page
            offsets[pageObj] = buffer.Position;
            WriteAscii(
                buffer,
                $"{pageObj} 0 obj\n" +
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {wStr} {hStr}] " +
                $"/Resources << /ProcSet [/PDF /ImageB /ImageC /ImageI] /XObject << /Im0 {imgObj} 0 R >> >> " +
                $"/Contents {contentObj} 0 R >>\nendobj\n");
        }

        var xrefOffset = buffer.Position;
        WriteAscii(buffer, $"xref\n0 {totalObjects + 1}\n");
        WriteAscii(buffer, "0000000000 65535 f \n");
        for (var obj = 1; obj <= totalObjects; obj++)
            WriteAscii(buffer, $"{offsets[obj]:0000000000} 00000 n \n");

        WriteAscii(
            buffer,
            $"trailer\n<< /Size {totalObjects + 1} /Root 1 0 R >>\n" +
            $"startxref\n{xrefOffset}\n%%EOF\n");

        buffer.Position = 0;
        buffer.CopyTo(output);
        return prepared.Count;
    }

    private static byte[] ZlibCompress(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(raw, 0, raw.Length);
        return ms.ToArray();
    }

    private static void WriteAscii(Stream stream, string text)
    {
        var bytes = Encoding.Latin1.GetBytes(text);
        stream.Write(bytes, 0, bytes.Length);
    }

    private readonly record struct PreparedPage(
        int Width,
        int Height,
        string ColorSpace,
        string Filter,
        byte[] StreamData,
        bool IsCmyk);
}
