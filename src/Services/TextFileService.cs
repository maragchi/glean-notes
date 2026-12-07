using System.IO;
using System.Text;

namespace MemoPadCm6.Services;

/// <summary>文件编码。对应状态栏显示，保存时按原样写回。</summary>
public enum TextEncodingKind
{
    Ansi,
    Utf16LE,
    Utf16BE,
    Utf8,
    Utf8Bom,
}

/// <summary>换行符。</summary>
public enum LineEndingKind
{
    Crlf,
    Lf,
    Cr,
}

public static class TextEncodingKindExtensions
{
    public static string DisplayName(this TextEncodingKind kind) => kind switch
    {
        TextEncodingKind.Ansi => "ANSI",
        TextEncodingKind.Utf16LE => "UTF-16 LE",
        TextEncodingKind.Utf16BE => "UTF-16 BE",
        TextEncodingKind.Utf8 => "UTF-8",
        TextEncodingKind.Utf8Bom => "UTF-8 (带 BOM)",
        _ => kind.ToString(),
    };

    public static string DisplayName(this LineEndingKind kind) => kind switch
    {
        LineEndingKind.Crlf => "CRLF",
        LineEndingKind.Lf => "LF",
        LineEndingKind.Cr => "CR",
        _ => kind.ToString(),
    };

    public static string NewLine(this LineEndingKind kind) => kind switch
    {
        LineEndingKind.Lf => "\n",
        LineEndingKind.Cr => "\r",
        _ => "\r\n",
    };

    /// <summary>
    /// 原版用的是 932（日文 Shift_JIS）；中文 Windows 的 ANSI 是 936（GBK）。
    /// 迁移到中文环境时修正为 936，否则 GBK 文本会被读成乱码。
    /// </summary>
    public static Encoding ToEncoding(this TextEncodingKind kind) => kind switch
    {
        TextEncodingKind.Ansi => Encoding.GetEncoding(936),
        TextEncodingKind.Utf16LE => new UnicodeEncoding(bigEndian: false, byteOrderMark: true),
        TextEncodingKind.Utf16BE => new UnicodeEncoding(bigEndian: true, byteOrderMark: true),
        TextEncodingKind.Utf8Bom => new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
        _ => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
    };
}

/// <summary>读到的正文 + 判定出的编码与换行。</summary>
public sealed record TextFileContent(string Text, TextEncodingKind Encoding, LineEndingKind LineEnding);

/// <summary>
/// 文本读写。BOM 优先，无 BOM 时验证 UTF-8 是否合法，不合法按 ANSI(GBK) 处理。
/// 与记事本行为对齐。
/// </summary>
public static class TextFileService
{
    public static TextFileContent Read(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var kind = DetectEncoding(bytes);
        var encoding = kind.ToEncoding();
        var text = encoding.GetString(bytes);
        if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
        // 换行判定要基于原文；但交给编辑器前必须统一成 LF。
        // 原因：CodeMirror 只认 \n 与 \r\n，单独的 \r（老 Mac 风格）会被当成普通字符，
        // 导致文件里本来是两行的内容在编辑器里粘成一行。
        var lineEnding = DetectLineEnding(text);
        return new TextFileContent(NormalizeToLf(text), kind, lineEnding);
    }

    /// <summary>把 CRLF / CR 全部统一成 LF（编辑器内部表示）。</summary>
    public static string NormalizeToLf(string text)
    {
        if (text.IndexOf('\r') < 0) return text;
        return text.Replace("\r\n", "\n").Replace('\r', '\n');
    }

    public static void Write(string path, string text, TextEncodingKind encoding, LineEndingKind lineEnding)
    {
        var normalized = NormalizeToCrlf(text).Replace("\r\n", lineEnding.NewLine());
        var enc = encoding.ToEncoding();
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        var preamble = enc.GetPreamble();
        if (preamble.Length > 0) stream.Write(preamble, 0, preamble.Length);
        var body = enc.GetBytes(normalized);
        stream.Write(body, 0, body.Length);
    }

    /// <summary>把 LF、CR 统一成 CRLF（编辑器内部表示）。</summary>
    public static string NormalizeToCrlf(string text)
    {
        if (text.IndexOf('\r') < 0 && text.IndexOf('\n') < 0) return text;
        var sb = new StringBuilder(text.Length + 16);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\r')
            {
                sb.Append("\r\n");
                if (i + 1 < text.Length && text[i + 1] == '\n') i++;
            }
            else if (c == '\n')
            {
                sb.Append("\r\n");
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    public static TextEncodingKind DetectEncoding(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return TextEncodingKind.Utf8Bom;
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return TextEncodingKind.Utf16LE;
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return TextEncodingKind.Utf16BE;
        return IsValidUtf8(bytes) ? TextEncodingKind.Utf8 : TextEncodingKind.Ansi;
    }

    private static bool IsValidUtf8(byte[] bytes)
    {
        try
        {
            new UTF8Encoding(false, throwOnInvalidBytes: true).GetCharCount(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>按首次出现的换行判定；没有换行按 CRLF。</summary>
    public static LineEndingKind DetectLineEnding(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r') return i + 1 < text.Length && text[i + 1] == '\n' ? LineEndingKind.Crlf : LineEndingKind.Cr;
            if (text[i] == '\n') return LineEndingKind.Lf;
        }
        return LineEndingKind.Crlf;
    }
}
