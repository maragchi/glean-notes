using System.Text.Json;

namespace MemoPadCm6.Services;

/// <summary>
/// 持久化设置，存 %APPDATA%\MemoPadCm6\settings.json。
/// 与旧版 %APPDATA%\MemoPad 分开，避免两套程序互相覆盖。
/// </summary>
public sealed class AppSettings
{
    public string FontFamily { get; set; } = "\"Microsoft YaHei UI\", \"Microsoft YaHei\", \"Segoe UI\", sans-serif";
    /// <summary>字号，单位 pt（与旧版语义一致）。</summary>
    public double FontSize { get; set; } = 11;
    /// <summary>行高，单位 px。</summary>
    public double LineHeight { get; set; } = 26;
    /// <summary>
    /// 用户自选字体的源文件路径。有值时会复制成 custom.ttf 再由 @font-face 加载，
    /// 因为装在用户字体目录里的字体，WebView2（Chromium）常常枚举不到、按名字匹配不上。
    /// </summary>
    public string? CustomFontFile { get; set; }
    /// <summary>自定义字体的版本号，换字体时更新，免得 Chromium 命中旧缓存。</summary>
    public string? CustomFontVersion { get; set; }
    public string BackgroundColor { get; set; } = "#F2F2F0";
    public string ForegroundColor { get; set; } = "#333333";
    public bool RainbowMode { get; set; } = true;
    /// <summary>正文行是否启用斑马纹（交替行浅底，便于分行）。</summary>
    public bool ZebraLines { get; set; } = false;
    /// <summary>正文是否居中限宽（像文档页那样两侧留白）。关掉就铺满窗口。</summary>
    public bool ContentMaxWidth { get; set; } = true;
    public int ZoomPercent { get; set; } = 100;
    public string? NotesDirectory { get; set; }
    /// <summary>置顶的笔记（完整路径），侧栏顶部单独一组，不受「最近」条数限制。</summary>
    public List<string> PinnedNotes { get; set; } = new();
    /// <summary>上次打开的笔记，下次启动直接接着看。</summary>
    public string? LastFile { get; set; }
    public int WindowWidth { get; set; } = 1000;
    public int WindowHeight { get; set; } = 700;
    public bool WindowMaximized { get; set; }
    public bool ShowStatusBar { get; set; } = true;
}

public static class SettingsService
{
    private static readonly string Dir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MemoPadCm6");

    private static readonly string FilePath = Path.Combine(Dir, "settings.json");

    private static readonly JsonSerializerOptions Opts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var s = JsonSerializer.Deserialize<AppSettings>(json, Opts);
                if (s is not null) return s;
            }
        }
        catch
        {
            // 设置文件损坏时退回默认值，不影响笔记
        }
        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(settings, Opts));
        }
        catch
        {
            // 写设置失败不该阻塞编辑
        }
    }
}
