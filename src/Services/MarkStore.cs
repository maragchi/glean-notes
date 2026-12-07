using System.Text.Json;

namespace MemoPadCm6.Services;

/// <summary>
/// 行内标记（荧光笔）的侧车持久化：正文旁边一个同名 .marks.json。
/// v1 是旧版 MemoPad 的 UTF-8 字节偏移；v2 起记字符偏移（编辑器内部位置就是字符位置，中文不用再换算）。
/// 读到 v1 时按字节折成字符位置，所以旧标记文件照样能用。
/// </summary>
public static class MarkStore
{
    public sealed class MarkFile
    {
        public int Version { get; set; } = 2;
        public List<MarkEntry> Marks { get; set; } = new();
    }

    public sealed class MarkEntry
    {
        public int S { get; set; }
        public int L { get; set; }
        public int C { get; set; }
    }

    public static string SidecarPath(string textPath) => textPath + ".marks.json";

    /// <summary>侧车字段名大小写不敏感：旧版写 PascalCase，手工/脚本生成的可能是小写。</summary>
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>读出标记，统一按字符位置返回。文件不存在、损坏都返回空，绝不影响正文打开。</summary>
    public static List<(int Start, int Length, int Color)> Load(string? textPath)
    {
        var result = new List<(int, int, int)>();
        if (string.IsNullOrEmpty(textPath)) return result;

        MarkFile? file;
        try
        {
            var path = SidecarPath(textPath);
            if (!File.Exists(path)) return result;
            file = JsonSerializer.Deserialize<MarkFile>(File.ReadAllText(path), JsonOpts);
        }
        catch
        {
            return result;
        }

        if (file?.Marks is null || file.Marks.Count == 0) return result;

        // v1 的 S/L 是旧版按文件原始字节记的偏移，而编辑器里的文本已把 CRLF 折成 LF，
        // 所以要换算成归一化后的字符位置；非 UTF-8 的旧口径不可靠，宁可不显示也不乱标。
        byte[]? bytes = null;
        var bom = 0;
        if (file.Version < 2)
        {
            try
            {
                bytes = File.ReadAllBytes(textPath);
                var kind = TextFileService.DetectEncoding(bytes);
                if (kind is not (TextEncodingKind.Utf8 or TextEncodingKind.Utf8Bom)) return result;
                bom = kind == TextEncodingKind.Utf8Bom ? 3 : 0;
            }
            catch { return result; }
        }

        foreach (var m in file.Marks)
        {
            if (m.L <= 0) continue;
            var s = m.S;
            var l = m.L;
            if (bytes is not null)
            {
                var cs = LegacyByteToCharIndex(bytes, bom, m.S);
                var ce = LegacyByteToCharIndex(bytes, bom, m.S + m.L);
                s = cs;
                l = ce - cs;
            }
            if (l <= 0) continue;
            result.Add((s, l, Math.Clamp(m.C, 0, 4)));
        }
        return result;
    }

    /// <summary>写标记（字符位置，v2）。一段都没有就删掉侧车文件，不留空壳。</summary>
    public static void Save(string textPath, IReadOnlyList<(int Start, int Length, int Color)> marks)
    {
        try
        {
            var path = SidecarPath(textPath);
            if (marks.Count == 0)
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }

            var file = new MarkFile { Version = 2 };
            foreach (var m in marks)
            {
                if (m.Length <= 0) continue;
                file.Marks.Add(new MarkEntry
                {
                    S = m.Start,
                    L = m.Length,
                    C = Math.Clamp(m.Color, 0, 4)
                });
            }
            File.WriteAllText(path, JsonSerializer.Serialize(file, JsonOpts));
        }
        catch
        {
            // 侧车写失败不能影响正文
        }
    }

    /// <summary>
    /// 旧版（v1）字节偏移 → 编辑器里的字符位置。
    /// 顺带把 CRLF 折成 LF：每个被删掉的 \r 让后续位置前移一位。
    /// </summary>
    private static int LegacyByteToCharIndex(byte[] bytes, int bom, int bytePos)
    {
        var bodyLen = bytes.Length - bom;
        if (bodyLen <= 0) return 0;
        var offset = Math.Max(0, Math.Min(bytePos - bom, bodyLen));

        var i = 0;
        var ch = 0;
        while (i < offset && i < bodyLen)
        {
            var c = bytes[bom + i];
            var len = c < 0x80 ? 1 : (c & 0xE0) == 0xC0 ? 2 : (c & 0xF0) == 0xE0 ? 3 : 4;
            var isCrlf = c == 0x0D && i + 1 < bodyLen && bytes[bom + i + 1] == 0x0A;
            i += len;
            ch += len == 4 ? 2 : 1;
            if (isCrlf) ch--;          // \r\n 归一化成一个 \n
        }
        return ch;
    }
}
