using System.Collections.Specialized;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using MemoPadCm6.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace MemoPadCm6;

/// <summary>
/// CM6 版主窗口：WebView2 填充整个客户区，编辑全部交给 CodeMirror 6。
/// C# 只负责三件事——读文件（正确解码）、写文件（按原编码原换行）、撑起菜单和状态栏。
/// </summary>
public sealed class MainForm : Form
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly WebView2 _web = new();
    private readonly MenuStrip _menu = new();
    private readonly StatusStrip _status = new();
    private readonly ToolStripStatusLabel _lblChars = new() { Text = "0 字符", AutoSize = true };
    private readonly ToolStripStatusLabel _lblSep1 = new() { Text = "  |  ", AutoSize = true };
    private readonly ToolStripStatusLabel _lblLines = new() { Text = "0 行", AutoSize = true };
    private readonly ToolStripStatusLabel _lblSep2 = new() { Text = "  |  ", AutoSize = true };
    private readonly ToolStripStatusLabel _lblZoom = new() { Text = "100%", AutoSize = true };
    private readonly ToolStripStatusLabel _lblSep3 = new() { Text = "  |  ", AutoSize = true };
    private readonly ToolStripStatusLabel _lblEncoding = new() { Text = "UTF-8", AutoSize = true };
    private readonly ToolStripStatusLabel _lblSep4 = new() { Text = "  |  ", AutoSize = true };
    private readonly ToolStripStatusLabel _lblEol = new() { Text = "CRLF", AutoSize = true };

    private readonly AppSettings _settings;
    private readonly StringBuilder _saveBuffer = new();
    private readonly List<string> _outbox = new();
    private const int LoadChunkSize = 60000;

    // 标题栏上直接显示这一版是什么时候打的，免得新旧窗口分不清
    private static readonly string BuildTag =
        "CM6 " + System.IO.File.GetLastWriteTime(
            System.Diagnostics.Process.GetCurrentProcess().MainModule!.FileName!)
            .ToString("MM-dd HH:mm");

    private string? _filePath;
    private TextEncodingKind _encoding = TextEncodingKind.Utf8;
    private LineEndingKind _lineEnding = LineEndingKind.Crlf;
    private bool _webReady;
    private bool _dirty;
    private bool _closingConfirmed;
    private bool _closingQuiet;
    private readonly string? _shotPath;
    private readonly bool _saveTest;
    private readonly string? _insertText;
    private readonly string? _imagePath;
    private readonly int _shotLine;
    private readonly int _shotDelay;
    private readonly string[]? _extraTabs;
    private readonly int _finalTab;
    private bool _winShot;
    private bool _scrollTest;
    private bool _scrollDone;
    private int _previewIndex = -1;
    private bool _previewDone;
    private bool _shotDone;
    private bool _saveTestDone;
    private bool _autoTestStarted;

    // 未命名笔记的自动落盘：停手 0.9 秒，就用正文开头几个字当文件名存进笔记目录
    private System.Windows.Forms.Timer? _autoTimer;
    private System.Windows.Forms.Timer? _popWatch;
    private int _autoTabId = -1;

    // 图片内存缓存：同一张图被预取和首次渲染同时要来时，只读一次盘、只编码一次
    private readonly Dictionary<string, string> _imgMem = new();
    private long _imgMemBytes;
    private readonly DateTime _t0 = DateTime.Now;

    // ---------------------------------------------------------------- 标签页
    private sealed class TabItem
    {
        public int Id;
        public string? FilePath;
        public bool Dirty;
        public TextEncodingKind Encoding = TextEncodingKind.Utf8;
        public LineEndingKind LineEnding = LineEndingKind.Crlf;
    }

    private readonly List<TabItem> _tabs = new();
    private readonly FlowLayoutPanel _tabBar = new()
    {
        Dock = DockStyle.Top,
        Height = 36,
        AutoScroll = true,
        WrapContents = false,
        FlowDirection = FlowDirection.LeftToRight,
        Padding = new Padding(4, 3, 4, 0),
        BackColor = Color.FromArgb(0xE8, 0xE8, 0xE4)
    };
    private readonly ToolTip _tabTip = new() { InitialDelay = 600, ReshowDelay = 400, AutoPopDelay = 8000 };
    private int _activeId;
    private int _nextTabId = 1;

    private TabItem? ActiveTab
    {
        get
        {
            foreach (var t in _tabs) if (t.Id == _activeId) return t;
            return _tabs.Count > 0 ? _tabs[0] : null;
        }
    }

    private bool SilentMode => _shotPath is not null || _saveTest;

    public MainForm(string? initialFile, string? shotPath = null, bool saveTest = false,
                    string? insertText = null, int shotZoom = 0, string? imagePath = null,
                    int shotLine = 0, int shotDelay = 3500,
                    string[]? extraTabs = null, int finalTab = 0, bool winShot = false,
                    bool scrollTest = false, int previewIndex = -1)
    {
        _settings = SettingsService.Load();
        _shotPath = shotPath;
        _saveTest = saveTest;
        _insertText = insertText;
        _imagePath = imagePath;
        _shotLine = shotLine;
        _shotDelay = shotDelay;
        _extraTabs = extraTabs;
        _finalTab = finalTab;
        _winShot = winShot;
        _scrollTest = scrollTest;
        _previewIndex = previewIndex;
        if (shotZoom > 0) _settings.ZoomPercent = shotZoom;

        Text = "拾字 · " + BuildTag;
        StartPosition = FormStartPosition.CenterScreen;
        Width = Math.Max(600, _settings.WindowWidth);
        Height = Math.Max(400, _settings.WindowHeight);
        MinimumSize = new Size(560, 360);
        if (_settings.WindowMaximized) WindowState = FormWindowState.Maximized;

        if ((_shotPath is not null || _saveTest) && Environment.GetEnvironmentVariable("MEMOPAD_LIVE") != "1")
        {
            // 静默模式：屏幕右下角、几乎全透明、不抢焦点，跑完自动关
            StartPosition = FormStartPosition.Manual;
            Width = 1000;
            Height = 700;
            var area = Screen.PrimaryScreen!.WorkingArea;
            Location = new Point(area.Right - Width - 20, area.Bottom - Height - 20);
            ShowInTaskbar = false;
            Opacity = 0.01;
        }

        BuildUi();

        Load += async (_, _) =>
        {
            var start = initialFile;
            if (start is null && !SilentMode)
            {
                // 没带文件参数：接着上次那篇打开，省得每次都手动找
                var last = _settings.LastFile;
                if (!string.IsNullOrEmpty(last) && File.Exists(last)) start = last;
            }
            await BootAsync(start);
        };
        FormClosing += OnFormClosing;
    }

    // ---------------------------------------------------------------- 界面

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            if ((_shotPath is not null || _saveTest)
                && Environment.GetEnvironmentVariable("MEMOPAD_LIVE") != "1")
                cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
            return cp;
        }
    }

    /// <summary>静默模式下把异常写进 .log，而不是弹模态框卡在看不见的地方。</summary>
    private void Log(string message)
    {
        if (!SilentMode && Environment.GetEnvironmentVariable("MEMOPAD_AUTOTEST") != "1") return;
        try
        {
            var logPath = _shotPath is not null
                ? _shotPath + ".log"
                : Path.Combine(AppContext.BaseDirectory, "savetest.log");
            File.AppendAllText(logPath,
                $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}", Encoding.UTF8);
        }
        catch
        {
            // 日志本身失败就算了
        }
    }

    private void BuildUi()
    {
        _web.Dock = DockStyle.Fill;

        _status.Items.AddRange(new ToolStripItem[]
        {
            _lblChars, _lblSep1, _lblLines, _lblSep2, _lblZoom,
            _lblSep3, _lblEncoding, _lblSep4, _lblEol
        });
        _status.Dock = DockStyle.Bottom;
        _status.SizingGrip = false;
        _status.Visible = _settings.ShowStatusBar;

        BuildMenu();

        // 后台先把今天的天气拉回来，这样第一次新建笔记就不用等网络
        _ = Task.Run(() => { try { WeatherText(); } catch { } });

        // 新版界面把菜单、状态栏、标签栏都搬进 WebView 里画了，
        // 原生的三件套只留作快捷键和功能入口，不再显示。
        _menu.Visible = false;
        _status.Visible = false;
        _tabBar.Visible = false;

        // 顺序：Fill 先加，Top/Bottom 后加压住它
        Controls.Add(_web);
        Controls.Add(_status);
        Controls.Add(_tabBar);
        Controls.Add(_menu);
        MainMenuStrip = _menu;
    }

    private void BuildMenu()
    {
        var file = new ToolStripMenuItem("文件(&F)");
        file.DropDownItems.Add(MenuItem("新建(&N)", Keys.Control | Keys.N, NewDocument));
        file.DropDownItems.Add(MenuItem("打开(&O)...", Keys.Control | Keys.O, OpenDialog));
        file.DropDownItems.Add(MenuItem("笔记列表(&L)...  Ctrl+L", Keys.None, ShowNoteList));
        file.DropDownItems.Add(MenuItem("关闭当前标签(&W)", Keys.Control | Keys.W,
            () => { if (_activeId != 0) CloseTab(_activeId, true); }));
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add(MenuItem("保存(&S)", Keys.Control | Keys.S, SaveFromMenu));
        file.DropDownItems.Add(MenuItem("另存为(&A)...", Keys.Control | Keys.Shift | Keys.S, SaveAsFromMenu));
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add(MenuItem("退出(&X)", Keys.None, Close));

        var insert = new ToolStripMenuItem("插入(&I)");
        insert.DropDownItems.Add(MenuItem("日期天气(&D)  Ctrl+D", Keys.Control | Keys.D, InsertDateLine));
        insert.DropDownItems.Add(MenuItem("序号 1.2.3(&N)  选中行", Keys.None,
            () => SendJs("window.memo.numberLines('toggle')")));
        insert.DropDownItems.Add(MenuItem("图片(&P)...", Keys.None, InsertImageDialog));
        insert.DropDownItems.Add(new ToolStripSeparator());
        insert.DropDownItems.Add(MenuItem("图片用法说明(&H)", Keys.None, ShowImageHelp));

        var view = new ToolStripMenuItem("查看(&V)");        view.DropDownItems.Add(MenuItem("放大(&I)", Keys.Control | Keys.OemPeriod, () => ZoomBy(10)));
        view.DropDownItems.Add(MenuItem("缩小(&O)", Keys.Control | Keys.OemMinus, () => ZoomBy(-10)));
        view.DropDownItems.Add(MenuItem("重置缩放(&0)", Keys.Control | Keys.D0, ZoomReset));
        view.DropDownItems.Add(new ToolStripSeparator());

        var rainbow = new ToolStripMenuItem("彩虹模式(&R)")
        {
            CheckOnClick = true,
            Checked = _settings.RainbowMode
        };
        rainbow.CheckedChanged += (_, _) =>
        {
            _settings.RainbowMode = rainbow.Checked;
            PushSettings();
        };
        view.DropDownItems.Add(rainbow);

        view.DropDownItems.Add(MenuItem("字体(&T)…", Keys.None, ShowFontDialog));
        view.DropDownItems.Add(MenuItem("状态栏(&B)", Keys.None, ToggleStatusBar));

        var maxWidth = new ToolStripMenuItem("正文居中限宽")
        {
            CheckOnClick = true,
            Checked = _settings.ContentMaxWidth
        };
        maxWidth.CheckedChanged += (_, _) =>
        {
            _settings.ContentMaxWidth = maxWidth.Checked;
            PushSettings();
        };
        view.DropDownItems.Add(maxWidth);

        view.DropDownItems.Add(MenuItem("背景色(&C)…", Keys.None, ShowBackgroundDialog));

        var zebra = new ToolStripMenuItem("行条纹(&Z)")
        {
            CheckOnClick = true,
            Checked = _settings.ZebraLines
        };
        zebra.CheckedChanged += (_, _) =>
        {
            _settings.ZebraLines = zebra.Checked;
            PushSettings();
        };
        view.DropDownItems.Add(zebra);

        var help = new ToolStripMenuItem("帮助(&H)");
        help.DropDownItems.Add(MenuItem("关于(&A)", Keys.None, ShowAbout));

        _menu.Items.AddRange(new ToolStripItem[] { file, insert, view, help });
        _menu.Dock = DockStyle.Top;
    }

    private static ToolStripMenuItem MenuItem(string text, Keys shortcut, Action action)
    {
        var item = new ToolStripMenuItem(text);
        if (shortcut != Keys.None) item.ShortcutKeys = shortcut;
        item.Click += (_, _) => action();
        return item;
    }

    // ---------------------------------------------------------------- 字体

    /// <summary>
    /// 「查看 → 字体…」：改字体族和字号，行高按字号等比跟走。
    /// 基准是 11pt 字配 26px 行高，所以行高 = 字号 * 26 / 11。
    /// </summary>
    private void ShowFontDialog()
    {
        using var current = new Font(PrimaryFontName(_settings.FontFamily), (float)_settings.FontSize,
            FontStyle.Regular, GraphicsUnit.Point);
        using var dlg = new FontDialog
        {
            FontMustExist = true,
            ShowEffects = false,        // 只开放字体和字号，粗斜体不接
            AllowVerticalFonts = false,
            Font = current
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        ApplyFont((int)Math.Round(dlg.Font.SizeInPoints), dlg.Font.Name);
        UseFontFile(FindFontFile(dlg.Font.FontFamily.Name));
        PushSettings();
        SaveWindowState();
    }

    /// <summary>字号和行高一起改；行高按基准 11pt : 26px 等比换算。</summary>
    private void ApplyFont(int sizePt, string? familyName)
    {
        sizePt = Math.Max(6, Math.Min(72, sizePt));
        _settings.FontSize = sizePt;
        _settings.LineHeight = Math.Round(sizePt * 26.0 / 11.0);
        if (!string.IsNullOrWhiteSpace(familyName))
            _settings.FontFamily = "\"" + familyName + "\", \"Microsoft YaHei UI\", sans-serif";
    }

    /// <summary>弹出取色器，改应用背景色。</summary>
    private void ShowBackgroundDialog()
    {
        using var dlg = new ColorDialog
        {
            FullOpen = false,
            Color = ParseHexColor(_settings.BackgroundColor)
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        _settings.BackgroundColor = ColorToHex(dlg.Color);
        PushSettings();
        SaveWindowState();
    }

    private static Color ParseHexColor(string? hex)
    {
        try { return ColorTranslator.FromHtml(hex ?? "#F2F2F0"); }
        catch { return Color.FromArgb(0xF2, 0xF2, 0xF0); }
    }

    private static string ColorToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    /// <summary>设置里存的是 CSS 字体栈，取第一个族名给 FontDialog 当初始值。</summary>
    private static string PrimaryFontName(string family)
    {
        if (string.IsNullOrWhiteSpace(family)) return "Microsoft YaHei UI";
        var first = family.Split(',')[0].Trim().Trim('"');
        return first.Length > 0 ? first : "Microsoft YaHei UI";
    }

    // ---------------------------------------------------------------- 自定义字体文件

    private static string FontsDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "MemoPadCm6", "fonts");

    /// <summary>
    /// 单个 ttf/otf 文件才能直接嵌进页面。.ttc 是字体集合，@font-face 不认，
    /// 这类字体（微软雅黑、宋体等）本来 Chromium 也能按名字枚举到，不需要嵌。
    /// </summary>
    private static bool CanEmbedFontFile(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext == ".ttf" || ext == ".otf";
    }

    /// <summary>按 GDI+ 报的族名，从注册表字体项里找出字体文件。</summary>
    private static string? FindFontFile(string familyName)
    {
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
                using var key = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts");
                if (key is null) continue;
                foreach (var name in key.GetValueNames())
                {
                    var clean = name.Replace(" (TrueType)", "").Replace(" (OpenType)", "").Trim();
                    if (!string.Equals(clean, familyName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (key.GetValue(name) is not string value || value.Length == 0) continue;
                    var path = Path.IsPathRooted(value) ? value : Path.Combine(@"C:\Windows\Fonts", value);
                    if (File.Exists(path)) return path;
                }
            }
            catch
            {
                // 某个注册表分支读不到不影响继续找
            }
        }
        return null;
    }

    /// <summary>
    /// 记住这次用的字体文件。只有落在"用户字体目录"的字体才走 @font-face，
    /// 因为这类字体 Chromium 经常枚举不到；系统字体直接按名字就能用。
    /// </summary>
    private void UseFontFile(string? file)
    {
        if (file is not null && CanEmbedFontFile(file))
        {
            _settings.CustomFontFile = file;
            _settings.CustomFontVersion = DateTime.Now.Ticks.ToString();
            PrepareCustomFont();
            return;
        }
        _settings.CustomFontFile = null;
        _settings.CustomFontVersion = null;
    }

    /// <summary>把自选字体复制到程序自己的 fonts 目录，供 @font-face 加载。</summary>
    private void PrepareCustomFont()
    {
        if (string.IsNullOrEmpty(_settings.CustomFontFile)) return;
        try
        {
            var src = new FileInfo(_settings.CustomFontFile);
            if (!src.Exists) return;
            Directory.CreateDirectory(FontsDir);
            var dstPath = Path.Combine(FontsDir, "custom.ttf");
            var dst = new FileInfo(dstPath);
            if (!dst.Exists || dst.Length != src.Length || dst.LastWriteTimeUtc < src.LastWriteTimeUtc)
            {
                File.Copy(src.FullName, dstPath, true);
                Log("custom font: 已复制 " + src.Name + " → " + dstPath);
            }
        }
        catch (Exception ex)
        {
            Log("custom font 复制失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 启动时兜底：设置里的字体如果就在用户字体目录里，自动按文件走 @font-face，
    /// 用户不用为了让它生效再重新选一次。
    /// </summary>
    private void EnsureCustomFont()
    {
        if (!string.IsNullOrEmpty(_settings.CustomFontFile))
        {
            PrepareCustomFont();
            return;
        }
        var name = PrimaryFontName(_settings.FontFamily);
        var file = FindFontFile(name);
        Log("custom font: 查族名 [" + name + "] → " + (file ?? "(未找到)"));
        if (file is null || !CanEmbedFontFile(file)) return;
        _settings.CustomFontFile = file;
        _settings.CustomFontVersion = DateTime.Now.Ticks.ToString();
        PrepareCustomFont();
    }

    // ---------------------------------------------------------------- 启动

    private async Task BootAsync(string? initialFile)
    {
        try
        {
            Log("boot: 开始创建 WebView2 环境");
            var env = await CoreWebView2Environment.CreateAsync(
                null, Path.Combine(AppContext.BaseDirectory, ".wv2data"));
            Log("boot: 环境就绪");

            await _web.EnsureCoreWebView2Async(env);
            Log("boot: CoreWebView2 就绪");

            var core = _web.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsZoomControlEnabled = false;

            core.SetVirtualHostNameToFolderMapping(
                "app",
                Path.Combine(AppContext.BaseDirectory, "webassets"),
                CoreWebView2HostResourceAccessKind.Allow);

            // 自定义字体目录：即使现在没有字体文件也先建好并挂上，
            // 页面里的 @font-face 指向固定的 https://memoform/custom.ttf
            Directory.CreateDirectory(FontsDir);
            EnsureCustomFont();
            core.SetVirtualHostNameToFolderMapping(
                "memoform",
                FontsDir,
                CoreWebView2HostResourceAccessKind.Allow);
            Log("custom font: 文件=" + (_settings.CustomFontFile ?? "(无)") + " 目录=" + FontsDir);

            core.WebMessageReceived += OnWebMessage;
            core.NavigationCompleted += (_, e) =>
                Log($"导航完成 success={e.IsSuccess} http={e.HttpStatusCode} web={e.WebErrorStatus}");
            core.ProcessFailed += (_, e) =>
                Log("WebView2 进程异常: " + e.ProcessFailedKind);
            _web.DefaultBackgroundColor = Color.FromArgb(0xF2, 0xF2, 0xF0);

            core.Navigate("https://app/editor.html");
            Log("boot: 已导航到 editor.html");

            // 验证用：MEMOPAD_FONT_PT / MEMOPAD_FONT_NAME 直接套用和字体对话框同一套换算
            var fontPtEnv = Environment.GetEnvironmentVariable("MEMOPAD_FONT_PT");
            if (!string.IsNullOrEmpty(fontPtEnv) && int.TryParse(fontPtEnv, out var testPt))
            {
                ApplyFont(testPt, Environment.GetEnvironmentVariable("MEMOPAD_FONT_NAME"));
                Log($"fonttest: 字号 {testPt}pt，行高 {_settings.LineHeight}px，字体 {_settings.FontFamily}");
            }

            if (!string.IsNullOrEmpty(initialFile) && File.Exists(initialFile))
            {
                OpenFile(initialFile, navigateFirst: true);
            }
            else
            {
                AddTab(null, "");
            }

            if (_extraTabs is not null)
            {
                foreach (var p in _extraTabs)
                {
                    if (!string.IsNullOrEmpty(p) && File.Exists(p))
                        OpenFile(p, navigateFirst: false);
                }
            }

            // 验证用：最后停在指定的第几个标签
            if (_finalTab > 0 && _finalTab <= _tabs.Count)
                ActivateTab(_tabs[_finalTab - 1].Id, silent: true);

            Log("已打开标签: " + _tabs.Count + " 个");
        }
        catch (Exception ex)
        {
            Log("boot 失败: " + ex);
            if (!SilentMode)
            {
                MessageBox.Show(this,
                    "WebView2 初始化失败：" + ex.Message + "\n\n请确认已安装 WebView2 Runtime（Windows 11 一般自带）。",
                    "拾字", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            Close();
        }
    }

    // ---------------------------------------------------------------- JS 消息

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
            Log("收到消息: " + type + (type is "stats" or "touch" ? "" : " " + e.WebMessageAsJson.Substring(0, Math.Min(80, e.WebMessageAsJson.Length))));

            switch (type)
            {
                case "boot":
                case "ready":
                    _webReady = true;
                    FlushOutbox();
                    SendNoteList();
                    SendTabsList();

                    if (type == "ready" && _scrollTest && !_scrollDone)
                    {
                        _scrollDone = true;
                        _ = RunScrollTestAsync();
                    }
                    if (type == "ready" && _previewIndex >= 0 && !_previewDone)
                    {
                        _previewDone = true;
                        _ = RunPreviewShotAsync();
                    }
                    if (type == "ready" && _shotPath is not null && !_shotDone && _previewIndex < 0)
                    {
                        _shotDone = true;
                        // 截图前把光标放到指定行，用来验证「光标所在行露源码」
                        if (_shotLine > 0)
                        {
                            _ = _web.CoreWebView2.ExecuteScriptAsync(
                                $"window.memo.gotoLine({_shotLine})");
                        }
                        // 等图片解码、字体就位后再抓图
                        _ = RunJsProbeAsync();
                        var timer = new System.Windows.Forms.Timer { Interval = _shotDelay };
                        timer.Tick += async (_, _) =>
                        {
                            timer.Stop();
                            timer.Dispose();
                            await CaptureAsync(_shotPath);
                            _closingConfirmed = true;
                            _dirty = false;
                            Close();
                        };
                        timer.Start();
                    }
                    if (type == "ready" && !_autoTestStarted && !SilentMode
                        && Environment.GetEnvironmentVariable("MEMOPAD_AUTOTEST") == "1")
                    {
                        _autoTestStarted = true;
                        var testLine = Environment.GetEnvironmentVariable("MEMOPAD_AUTOTEST_TEXT")
                                       ?? "自动保存测试 标题行";
                        // 自动保存自测：新建一页 → 光标行写一句话 → 等自动落盘 → 退出
                        NewDocument();
                        var t1 = new System.Windows.Forms.Timer { Interval = 500 };
                        t1.Tick += (_, _) =>
                        {
                            t1.Stop();
                            t1.Dispose();
                            SendJs("window.memo.insertLineAtCursor("
                                   + JsonSerializer.Serialize(testLine, JsonOpts) + ", true)");
                        };
                        t1.Start();

                        var t2 = new System.Windows.Forms.Timer { Interval = 4000 };
                        t2.Tick += async (_, _) =>
                        {
                            t2.Stop();
                            t2.Dispose();
                            var shot = Environment.GetEnvironmentVariable("MEMOPAD_AUTOTEST_SHOT");
                            if (!string.IsNullOrEmpty(shot))
                            {
                                try { await CaptureAsync(shot); } catch { }
                            }
                            Log("autotest: 结束");
                            _closingConfirmed = true;
                            Close();
                        };
                        t2.Start();
                    }
                    if (type == "ready" && _saveTest && !_saveTestDone)
                    {
                        _saveTestDone = true;
                        Log("savetest: ready，提交保存往返");

                        if (_imagePath is not null)
                        {
                            try
                            {
                                var bytes = File.ReadAllBytes(_imagePath);
                                var ext = Path.GetExtension(_imagePath).TrimStart('.').ToLowerInvariant();
                                if (string.IsNullOrEmpty(ext)) ext = "png";
                                var rel = SaveImageToAttachments(bytes, ext);
                                if (rel is not null)
                                {
                                    SendInsertImageRef(rel);
                                    Log("imgtest: 已插入引用 " + rel);
                                }
                            }
                            catch (Exception ex)
                            {
                                Log("imgtest 失败: " + ex.Message);
                            }
                        }
                        else if (_insertText is not null)
                        {
                            var insertJs = "window.memo.insertAtStart("
                                     + JsonSerializer.Serialize(_insertText) + ")";
                            _ = _web.CoreWebView2.ExecuteScriptAsync(insertJs);
                            Log($"savetest: 已在文首插入 {_insertText.Length} 字符");
                        }

                        var timer = new System.Windows.Forms.Timer { Interval = 600 };
                        timer.Tick += (_, _) =>
                        {
                            timer.Stop();
                            timer.Dispose();
                            SaveFromMenu();
                        };
                        timer.Start();
                    }
                    break;

                case "jsLog":
                    Log("js: " + (root.TryGetProperty("msg", out var jsMsg) ? jsMsg.GetString() : ""));
                    break;

                case "marks":
                {
                    var tabId = root.TryGetProperty("id", out var idEl) ? idEl.GetInt32() : 0;
                    var tab = _tabs.FirstOrDefault(x => x.Id == tabId);
                    if (tab?.FilePath is not null
                        && root.TryGetProperty("marks", out var marksEl)
                        && marksEl.ValueKind == JsonValueKind.Array)
                    {
                        var list = new List<(int Start, int Length, int Color)>();
                        foreach (var me in marksEl.EnumerateArray())
                        {
                            list.Add((
                                me.TryGetProperty("s", out var s) ? s.GetInt32() : 0,
                                me.TryGetProperty("l", out var l) ? l.GetInt32() : 0,
                                me.TryGetProperty("c", out var c) ? c.GetInt32() : 0));
                        }
                        MarkStore.Save(tab.FilePath, list);
                    }
                    break;
                }
                case "dirty":
                    {
                        var d = root.GetProperty("dirty").GetBoolean();
                        var id = root.TryGetProperty("id", out var idt) ? idt.GetInt32() : _activeId;
                        // 只认当前激活标签的消息，切标签途中的漏报直接丢掉
                        if (id == _activeId) SetDirty(d);
                        else
                        {
                            foreach (var tab in _tabs) if (tab.Id == id) tab.Dirty = d;
                            RebuildTabBar();
                        }
                        if (d && id == _activeId) ScheduleAutoSave();
                    }
                    break;

                case "touch":
                    // 每敲几个字来一条，只用来重置「停手」计时器，不写日志、不动界面
                    if (root.TryGetProperty("id", out var touchId) && touchId.GetInt32() == _activeId)
                        ScheduleAutoSave();
                    break;

                case "showNoteList":
                    // 从 WebView 回调里不能直接弹模态窗，挪到 UI 线程异步执行
                    BeginInvoke(new Action(ShowNoteList));
                    break;

                case "listNotes":
                    SendNoteList();
                    break;

                case "searchNotes":
                    {
                        // 侧栏搜索：除了标题/预览，还要扫正文，交给后台线程别卡界面
                        var kw = root.TryGetProperty("kw", out var kt) ? (kt.GetString() ?? "") : "";
                        var seq = root.TryGetProperty("seq", out var st2) ? st2.GetInt32() : 0;
                        System.Threading.Tasks.Task.Run(() => SearchNotesToPage(kw, seq));
                    }
                    break;

                case "backlinks":
                    {
                        var bname = root.TryGetProperty("name", out var bn) ? (bn.GetString() ?? "") : "";
                        var bpath = root.TryGetProperty("path", out var bp) ? (bp.GetString() ?? "") : "";
                        var bseq = root.TryGetProperty("seq", out var bsq) ? bsq.GetInt32() : 0;
                        System.Threading.Tasks.Task.Run(() => BacklinksToPage(bname, bpath, bseq));
                    }
                    break;

                case "openNote":
                    {
                        var p = root.TryGetProperty("path", out var pt) ? pt.GetString() : null;
                        if (!string.IsNullOrEmpty(p) && File.Exists(p))
                            BeginInvoke(new Action(() => OpenFile(p!, true)));
                    }
                    break;

                case "openNoteByName":
                    {
                        // [[标题]] 点开：全盘按标题找，找不到就照这个名字新建一篇
                        var nm = root.TryGetProperty("name", out var nt) ? nt.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(nm))
                            BeginInvoke(new Action(() => OpenNoteByName(nm!)));
                    }
                    break;

                case "noteAction":
                    {
                        // 置顶 / 归档 / 恢复 / 删除，单条和批量走同一条通道
                        var op = root.TryGetProperty("op", out var ot) ? ot.GetString() : null;
                        var paths = new List<string>();
                        if (root.TryGetProperty("paths", out var ps) && ps.ValueKind == JsonValueKind.Array)
                            foreach (var pe in ps.EnumerateArray())
                            {
                                var s = pe.GetString();
                                if (!string.IsNullOrEmpty(s)) paths.Add(s!);
                            }
                        if (!string.IsNullOrEmpty(op) && paths.Count > 0)
                            BeginInvoke(new Action(() => RunNoteAction(op!, paths)));
                    }
                    break;

                case "renameNote":
                    {
                        var p = root.TryGetProperty("path", out var pt) ? pt.GetString() : null;
                        if (!string.IsNullOrEmpty(p))
                            BeginInvoke(new Action(() => RenameNote(p!)));
                    }
                    break;

                case "newNote":
                    BeginInvoke(new Action(NewDocument));
                    break;

                case "deleteActive":
                    BeginInvoke(new Action(DeleteActiveNote));
                    break;

                case "insertDate":
                    BeginInvoke(new Action(InsertDateLine));
                    break;

                case "openDialog":
                    BeginInvoke(new Action(OpenDialog));
                    break;

                case "insertImage":
                    BeginInvoke(new Action(InsertImageDialog));
                    break;

                case "fontDialog":
                    BeginInvoke(new Action(ShowFontDialog));
                    break;

                case "showHelp":
                    BeginInvoke(new Action(ShowImageHelp));
                    break;

                case "menu":
                    {
                        var mx = root.TryGetProperty("x", out var xt) ? xt.GetInt32() : 10;
                        var my = root.TryGetProperty("y", out var yt) ? yt.GetInt32() : 10;
                        BeginInvoke(new Action(() => ShowPopMenu(mx, my)));
                    }
                    break;

                case "pageClick":
                    // 网页里点了空白处：原生下拉菜单收不到 WebView 的点击，得靠这条消息收起
                    BeginInvoke(new Action(ClosePopMenus));
                    break;

                case "activateTabById":
                    {
                        var tid = root.TryGetProperty("id", out var td) ? td.GetInt32() : 0;
                        BeginInvoke(new Action(() => { if (tid != 0) ActivateTab(tid); }));
                    }
                    break;

                case "closeTabById":
                    {
                        var tid = root.TryGetProperty("id", out var td2) ? td2.GetInt32() : 0;
                        BeginInvoke(new Action(() => { if (tid != 0) CloseTab(tid, true); }));
                    }
                    break;

                case "stats":
                    var chars = root.GetProperty("chars").GetInt32();
                    var lines = root.GetProperty("lines").GetInt32();
                    _lblChars.Text = $"{chars:N0} 字符";
                    _lblLines.Text = $"{lines:N0} 行";
                    if (_saveTest) Log($"stats: 字符={chars} 行={lines}");
                    break;

                case "zoom":
                    var pct = root.GetProperty("percent").GetInt32();
                    _lblZoom.Text = pct + "%";
                    _settings.ZoomPercent = pct;
                    break;

                case "saveBegin":
                    _saveBuffer.Clear();
                    break;

                case "saveChunk":
                    _saveBuffer.Append(root.GetProperty("data").GetString());
                    break;

                case "saveEnd":
                    DoSave();
                    break;

                case "pasteImage":
                    {
                        var pdu = root.TryGetProperty("dataUrl", out var pduEl) ? pduEl.GetString() : null;
                        var pmime = root.TryGetProperty("mime", out var pmEl) ? pmEl.GetString() : "image/png";
                        if (!string.IsNullOrEmpty(pdu))
                            BeginInvoke(new Action(() => _ = HandlePasteImageAsync(pdu!, pmime)));
                    }
                    break;

                case "pasteNative":
                    BeginInvoke(new Action(HandlePasteNative));
                    break;

                case "needImage":
                    HandleNeedImage(root);
                    break;

                case "copyImage":
                    {
                        var crel = root.TryGetProperty("path", out var crelEl) ? crelEl.GetString() : null;
                        if (!string.IsNullOrEmpty(crel))
                            BeginInvoke(new Action(() => CopyImageToClipboard(crel!)));
                    }
                    break;

                case "saveImage":
                    {
                        var srel = root.TryGetProperty("path", out var srelEl) ? srelEl.GetString() : null;
                        if (!string.IsNullOrEmpty(srel))
                            BeginInvoke(new Action(() => SaveImageAs(srel!)));
                    }
                    break;

                case "prefetchImages":
                    HandlePrefetchImages(root);
                    break;

                case "jsError":
                    Log("JS 错误: " + (root.TryGetProperty("msg", out var jm) ? jm.GetString() : "?")
                        + " | " + (root.TryGetProperty("stack", out var js) ? js.GetString() : ""));
                    break;
            }
        }
        catch (Exception ex)
        {
            Log("处理消息失败: " + ex);
            if (!SilentMode)
            {
                MessageBox.Show(this, "处理编辑器消息失败：" + ex.Message,
                    "拾字", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }

    /// <summary>直接执行一段页面 JS（页面已就绪时才执行）。</summary>
    private void SendJs(string script)
    {
        if (!_webReady) return;
        try
        {
            _ = _web.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch (Exception ex)
        {
            Log($"SendJs 失败: {ex.Message}");
        }
    }

    private void SendJson(string json)
    {
        if (!_webReady)
        {
            // 页面还没起好，先排队；等 boot/ready 后一次性发出去
            _outbox.Add(json);
            return;
        }
        try
        {
            _web.CoreWebView2.PostWebMessageAsJson(json);
        }
        catch (Exception ex)
        {
            Log($"SendJson 失败: {ex.Message} len={json.Length}");
            if (!SilentMode)
            {
                MessageBox.Show(this, "向编辑器传送内容失败：" + ex.Message,
                    "拾字", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }

    private void FlushOutbox()
    {
        var pending = _outbox.ToArray();
        _outbox.Clear();
        foreach (var json in pending) SendJson(json);
    }

    /// <summary>
    /// 把某个标签的正文分块送进页面。整段 900KB 一次性塞进 WebMessage 会超限，
    /// 分 60KB 一块、顺序发送，页面端按 id 拼回原文。
    /// </summary>
    private void SendOpenTab(int id, string text, string? filePath, int cursor = 0)
    {
        var marks = MarkStore.Load(filePath);
        Log($"tabBegin id={id} marks={marks.Count} file={filePath ?? "(null)"}");
        var tabBeginJson = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["type"] = "tabBegin",
            ["id"] = id,
            ["title"] = filePath is null ? "未命名" : Path.GetFileName(filePath),
            ["dirty"] = false,
            ["cursor"] = cursor,
            ["baseUrl"] = "https://notes/",
            ["settings"] = BuildJsSettings(),
            ["zoom"] = _settings.ZoomPercent,
            ["marks"] = marks.Select(m => new Dictionary<string, int>
            {
                ["s"] = m.Start,
                ["l"] = m.Length,
                ["c"] = m.Color
            }).ToList()
        }, JsonOpts);
        Log("tabBegin json tail: " + tabBeginJson.Substring(Math.Max(0, tabBeginJson.Length - 320)));
        SendJson(tabBeginJson);

        for (var i = 0; i < text.Length; i += LoadChunkSize)
        {
            var piece = text.Substring(i, Math.Min(LoadChunkSize, text.Length - i));
            SendJson(JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["type"] = "tabChunk",
                ["id"] = id,
                ["data"] = piece
            }, JsonOpts));
        }

        SendJson(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["type"] = "tabEnd",
            ["id"] = id
        }, JsonOpts));
    }

    /// <summary>切到某个标签：镜像字段（路径、编码、脏标记）跟着走。</summary>
    private void ActivateTab(int id, bool silent = false)
    {
        _activeId = id;
        var t = ActiveTab;
        if (t is null) return;

        _filePath = t.FilePath;
        _encoding = t.Encoding;
        _lineEnding = t.LineEnding;
        _dirty = t.Dirty;

        if (t.FilePath is not null)
            MapNotesDir(Path.GetDirectoryName(t.FilePath)!);

        SendJson(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["type"] = "activateTab",
            ["id"] = id
        }, JsonOpts));

        UpdateEncodingLabels();
        UpdateTitle();
        RebuildTabBar();

        // 切回一个还没保存的未命名标签：给它重新排一次自动落盘
        if (t.FilePath is null && t.Dirty) ScheduleAutoSave();
    }

    private static string TabName(TabItem t) =>
        t.FilePath is null ? "未命名" : Path.GetFileName(t.FilePath);

    private void RebuildTabBar()
    {
        var scale = DeviceDpi / 96f;

        _tabBar.SuspendLayout();
        foreach (Control c in _tabBar.Controls) c.Dispose();
        _tabBar.Controls.Clear();

        var created = new List<TabBarButton>(_tabs.Count);
        foreach (var t in _tabs)
        {
            var active = t.Id == _activeId;
            var btn = new TabBarButton(t.Id, (t.Dirty ? "* " : "") + TabName(t), active, scale);
            btn.Selecting += id => BeginInvoke((Action)(() => ActivateTab(id)));
            btn.CloseRequested += id => BeginInvoke((Action)(() => CloseTab(id, true)));
            _tabTip.SetToolTip(btn, t.FilePath ?? TabName(t));
            created.Add(btn);
        }
        _tabBar.Controls.AddRange(created.ToArray());
        AdjustTabBarHeight();
        _tabBar.ResumeLayout();

        // 当前标签滚进视野（一次开几十个时，选中的那个未必在左边）
        var activeBtn = _tabBar.Controls.OfType<TabBarButton>().FirstOrDefault(b => b.TabId == _activeId);
        if (activeBtn is not null)
        {
            _tabBar.ScrollControlIntoView(activeBtn);
            // ScrollControlIntoView 有时只滚到刚好贴边，右端的 ✕ 被切掉半截，补一点
            var hs = _tabBar.HorizontalScroll;
            var over = activeBtn.Right + 6 - _tabBar.ClientSize.Width;
            if (hs.Visible && over > 0) hs.Value = Math.Min(hs.Maximum, hs.Value + over);
        }

        SendTabsList();
    }

    /// <summary>把标签列表发给页面，交给 WebView 画成胶囊条。</summary>
    private void SendTabsList()
    {
        var items = _tabs.Select(t => new Dictionary<string, object>
        {
            ["i"] = t.Id,
            ["t"] = TabName(t),
            ["d"] = t.Dirty,
            ["a"] = t.Id == _activeId,
            ["p"] = t.FilePath ?? ""
        }).ToList();

        SendJson(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["type"] = "tabsList",
            ["items"] = items
        }, JsonOpts));
    }

    /// <summary>归档目录：笔记目录下的「归档」子目录，随时能挪回来。</summary>
    private string ArchiveDir() => Path.Combine(NotesDir(), "归档");

    private static readonly string[] NoteExts = { ".md", ".markdown", ".mdown", ".mkd", ".txt" };

    private List<string> PinnedNotes
    {
        get
        {
            if (_settings.PinnedNotes is null) _settings.PinnedNotes = new List<string>();
            return _settings.PinnedNotes;
        }
    }

    private static Dictionary<string, object> NoteEntry(FileInfo f, bool pinned) => new()
    {
        ["n"] = f.Name,
        ["p"] = f.FullName,
        ["m"] = f.LastWriteTime.ToString("MM-dd HH:mm"),
        ["s"] = f.Length,
        ["v"] = PeekHead(f.FullName),
        ["pin"] = pinned
    };

    /// <summary>把笔记目录清单发给页面，填左侧栏的「置顶 / 最近 / 归档」三块。</summary>
    private void SendNoteList()
    {
        var dir = NotesDir();
        var pinned = new HashSet<string>(PinnedNotes, StringComparer.OrdinalIgnoreCase);
        List<Dictionary<string, object>> items;
        List<Dictionary<string, object>> arch;
        try
        {
            var files = Directory.GetFiles(dir)
                .Where(p => NoteExts.Contains(Path.GetExtension(p).ToLowerInvariant()))
                .Select(p => new FileInfo(p))
                .OrderByDescending(f => f.LastWriteTime)
                .ToList();

            // 置顶的全部带上，剩下的按时间补齐，别让置顶的笔记被 60 条截断挤掉
            var pins = files.Where(f => pinned.Contains(f.FullName)).ToList();
            var rest = files.Where(f => !pinned.Contains(f.FullName)).Take(80).ToList();
            items = pins.Select(f => NoteEntry(f, true))
                        .Concat(rest.Select(f => NoteEntry(f, false)))
                        .ToList();
        }
        catch
        {
            items = new List<Dictionary<string, object>>();
        }

        try
        {
            var adir = ArchiveDir();
            arch = Directory.Exists(adir)
                ? Directory.GetFiles(adir)
                    .Where(p => NoteExts.Contains(Path.GetExtension(p).ToLowerInvariant()))
                    .Select(p => new FileInfo(p))
                    .OrderByDescending(f => f.LastWriteTime)
                    .Take(200)
                    .Select(f => NoteEntry(f, false))
                    .ToList()
                : new List<Dictionary<string, object>>();
        }
        catch
        {
            arch = new List<Dictionary<string, object>>();
        }

        SendJson(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["type"] = "noteList",
            ["dir"] = dir,
            ["items"] = items,
            ["arch"] = arch
        }, JsonOpts));
    }

    /// <summary>按标题打开笔记：先比文件名，再比首行（标题就是首行）；都没有就新建一篇。</summary>
    private void OpenNoteByName(string name)
    {
        name = name.Trim();
        if (name.Length == 0) return;
        try
        {
            foreach (var d in new[] { NotesDir(), ArchiveDir() })
            {
                if (!Directory.Exists(d)) continue;
                var files = Directory.GetFiles(d)
                    .Where(p => NoteExts.Contains(Path.GetExtension(p).ToLowerInvariant()));
                foreach (var p in files)
                {
                    if (string.Equals(Path.GetFileNameWithoutExtension(p), name, StringComparison.OrdinalIgnoreCase))
                    {
                        OpenFile(p, true);
                        return;
                    }
                    var head = PeekHead(p);
                    var firstLine = head.Split('\n')[0].Trim();
                    if (string.Equals(firstLine, name, StringComparison.OrdinalIgnoreCase))
                    {
                        OpenFile(p, true);
                        return;
                    }
                }
            }

            // 没这篇：按名字落一个新文件，内容先放标题
            foreach (var ch in Path.GetInvalidFileNameChars()) name = name.Replace(ch, '_');
            var dir = NotesDir();
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, name + ".txt");
            int n = 2;
            while (File.Exists(path)) path = Path.Combine(dir, name + " (" + n++ + ").txt");
            File.WriteAllText(path, name + Environment.NewLine, new UTF8Encoding(false));
            Log("新建笔记(链接): " + path);
            OpenFile(path, true);
        }
        catch (Exception ex)
        {
            Log("按标题打开失败: " + ex.Message);
        }
    }

    /// <summary>按关键字扫一遍笔记正文（含归档），把命中的笔记条目回给页面。</summary>
    private void SearchNotesToPage(string kw, int seq)
    {
        var items = new List<Dictionary<string, object>>();
        var pinned = new HashSet<string>(PinnedNotes, StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!string.IsNullOrEmpty(kw))
            {
                var found = new List<FileInfo>();
                foreach (var d in new[] { NotesDir(), ArchiveDir() })
                {
                    if (!Directory.Exists(d)) continue;
                    foreach (var p in Directory.GetFiles(d))
                    {
                        if (!NoteExts.Contains(Path.GetExtension(p).ToLowerInvariant())) continue;
                        if (Path.GetFileName(p).IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            found.Add(new FileInfo(p));
                            continue;
                        }
                        try
                        {
                            var text = ReadAllTextShared(p);
                            if (text.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0) found.Add(new FileInfo(p));
                        }
                        catch { /* 单个文件读不了就跳过 */ }
                    }
                }

                items = found
                    .OrderByDescending(f => f.LastWriteTime)
                    .Take(300)
                    .Select(f => NoteEntry(f, pinned.Contains(f.FullName)))
                    .ToList();
            }
        }
        catch (Exception ex)
        {
            Log($"搜索失败: {ex.Message}");
        }

        var json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["type"] = "searchResult",
            ["kw"] = kw,
            ["seq"] = seq,
            ["items"] = items
        }, JsonOpts);

        try { BeginInvoke(new Action(() => SendJson(json))); } catch { }
    }

    /// <summary>反向链接：扫全部笔记，看谁写了 [[name]]（也可写成 [[文件名]]）。</summary>
    private void BacklinksToPage(string name, string selfPath, int seq)
    {
        var items = new List<Dictionary<string, object>>();
        try
        {
            var key = (name ?? "").Trim();
            var selfBase = string.IsNullOrEmpty(selfPath)
                ? "" : Path.GetFileNameWithoutExtension(selfPath).Trim();
            if (key.Length > 0 || selfBase.Length > 0)
            {
                var re = new System.Text.RegularExpressions.Regex(@"\[\[([^\[\]\r\n|]+)(?:\|[^\[\]\r\n]*)?\]\]");
                foreach (var d in new[] { NotesDir(), ArchiveDir() })
                {
                    if (!Directory.Exists(d)) continue;
                    foreach (var p in Directory.GetFiles(d))
                    {
                        if (!NoteExts.Contains(Path.GetExtension(p).ToLowerInvariant())) continue;
                        if (!string.IsNullOrEmpty(selfPath) &&
                            string.Equals(p, selfPath, StringComparison.OrdinalIgnoreCase)) continue;
                        string text;
                        try { text = ReadAllTextShared(p); }
                        catch { continue; }
                        if (text.IndexOf("[[", StringComparison.Ordinal) < 0) continue;

                        var n = 0;
                        foreach (System.Text.RegularExpressions.Match m in re.Matches(text))
                        {
                            var t = m.Groups[1].Value.Trim();
                            if ((key.Length > 0 && string.Equals(t, key, StringComparison.OrdinalIgnoreCase))
                                || (selfBase.Length > 0 && string.Equals(t, selfBase, StringComparison.OrdinalIgnoreCase)))
                                n++;
                        }
                        if (n == 0) continue;
                        var fi = new FileInfo(p);
                        items.Add(new Dictionary<string, object>
                        {
                            ["p"] = fi.FullName,
                            ["title"] = PeekHead(fi.FullName) ?? fi.Name,
                            ["c"] = n,
                            ["m"] = fi.LastWriteTime.ToString("MM-dd HH:mm")
                        });
                    }
                }
            }
            items = items
                .OrderByDescending(x => (int)x["c"])
                .ThenByDescending(x => (string)x["m"], StringComparer.Ordinal)
                .Take(40)
                .ToList();
        }
        catch (Exception ex)
        {
            Log("反向链接扫描失败: " + ex.Message);
        }

        var json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["type"] = "backlinksResult",
            ["name"] = name ?? "",
            ["path"] = selfPath ?? "",
            ["seq"] = seq,
            ["items"] = items
        }, JsonOpts);
        Log($"反向链接: name=「{name}」命中 {items.Count} 篇");

        try { BeginInvoke(new Action(() => SendJson(json))); } catch { }
    }

    /// <summary>读全文，允许别的程序同时占着文件。</summary>
    private static string ReadAllTextShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs, Encoding.UTF8, true);
        return sr.ReadToEnd();
    }

    // ---------------------------------------------------------------- 侧栏笔记操作
    // 置顶只动设置文件；归档=移到「归档」子目录；删除=进回收站。都是可回退的，没有硬删。

    private void RunNoteAction(string op, List<string> paths)
    {
        switch (op)
        {
            case "pin":
                foreach (var p in paths)
                    if (!PinnedNotes.Any(x => string.Equals(x, p, StringComparison.OrdinalIgnoreCase)))
                        PinnedNotes.Add(p);
                SettingsService.Save(_settings);
                SendNoteList();
                break;

            case "unpin":
                PinnedNotes.RemoveAll(x => paths.Any(p => string.Equals(p, x, StringComparison.OrdinalIgnoreCase)));
                SettingsService.Save(_settings);
                SendNoteList();
                break;

            case "archive":
                if (!PrepareNotes(paths)) return;
                ForgetPinned(paths);
                MoveNotes(paths, ArchiveDir());
                SendNoteList();
                break;

            case "restore":
                if (!PrepareNotes(paths)) return;
                MoveNotes(paths, NotesDir());
                SendNoteList();
                break;

            case "delete":
                {
                    // 不再弹确认框：直接进回收站，想还原去回收站找
                    if (!PrepareNotes(paths)) return;
                    ForgetPinned(paths);
                    DeleteToRecycle(paths);
                    SendNoteList();
                }
                break;
        }
    }

    /// <summary>侧栏菜单「重命名」：改名不改目录，保留原扩展名；打开中的标签同步到新路径。</summary>
    private void RenameNote(string path)
    {
        if (!File.Exists(path)) return;

        var open = _tabs
            .Where(t => t.FilePath is not null &&
                        string.Equals(t.FilePath, path, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var dirty = open.Where(t => t.Dirty).ToList();
        if (dirty.Count > 0)
        {
            var msg = $"「{Path.GetFileName(path)}」还有没保存的改动，先保存吗？";
            var r = MessageBox.Show(this, msg, "拾字", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (r == DialogResult.Cancel) return;
            if (r == DialogResult.Yes)
                foreach (var t in dirty)
                {
                    ActivateTab(t.Id, silent: true);
                    if (!SaveActiveTab()) return;
                }
        }

        var name = ShowInputDialog("重命名笔记", "新的笔记名称：", Path.GetFileNameWithoutExtension(path));
        if (string.IsNullOrEmpty(name)) return;
        name = SanitizeFileName(name);
        if (name.Length == 0) return;

        var dir = Path.GetDirectoryName(path)!;
        var ext = Path.GetExtension(path);
        var target = UniquePath(dir, name + ext);

        try
        {
            File.Move(path, target);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "重命名失败：" + ex.Message, "拾字", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        // 置顶记录里的旧路径换新
        for (var i = 0; i < PinnedNotes.Count; i++)
            if (string.Equals(PinnedNotes[i], path, StringComparison.OrdinalIgnoreCase))
                PinnedNotes[i] = target;
        SettingsService.Save(_settings);

        // 打开中的标签继续写新路径
        foreach (var t in open) t.FilePath = target;
        if (string.Equals(_filePath, path, StringComparison.OrdinalIgnoreCase)) _filePath = target;

        SendNoteList();
    }

    /// <summary>极简输入框：返回填的内容；取消返回 null。</summary>
    private string? ShowInputDialog(string title, string label, string defaultValue)
    {
        using var form = new Form
        {
            Text = title,
            Width = 380,
            Height = 150,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false,
            MinimizeBox = false
        };
        var lbl = new Label { Left = 12, Top = 12, Width = 340, Text = label };
        var box = new TextBox { Left = 12, Top = 38, Width = 340, Text = defaultValue };
        var ok = new Button { Text = "确定", DialogResult = DialogResult.OK, Left = 202, Top = 74, Width = 75 };
        var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, Left = 283, Top = 74, Width = 75 };
        form.Controls.AddRange(new Control[] { lbl, box, ok, cancel });
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        if (form.ShowDialog(this) != DialogResult.OK) return null;
        return box.Text.Trim();
    }

    private static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var sb = new StringBuilder();
        foreach (var ch in name.Trim())
            sb.Append(Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch);
        return sb.ToString().Trim('.', ' ');
    }

    /// <summary>顶栏的垃圾桶：删掉当前这篇笔记，走回收站；没存过盘的新笔记只关标签。</summary>
    private void DeleteActiveNote()
    {
        var t = ActiveTab;
        if (t is null) return;

        var isNew = string.IsNullOrEmpty(t.FilePath);
        // 不再弹确认框：已落盘的直接进回收站（可还原），没落盘的只关标签

        if (isNew)
        {
            CloseTab(t.Id, false);
            return;
        }

        var path = t.FilePath!;
        CloseTab(t.Id, false);
        ForgetPinned(new List<string> { path });
        DeleteToRecycle(new List<string> { path });
        SendNoteList();
    }

    private void ForgetPinned(List<string> paths)    {
        if (PinnedNotes.RemoveAll(x => paths.Any(p => string.Equals(p, x, StringComparison.OrdinalIgnoreCase))) > 0)
            SettingsService.Save(_settings);
    }

    /// <summary>
    /// 动文件之前先收拾还开着这些文件的标签：有未保存改动先问一句，问完就把标签关掉，
    /// 否则标签会继续往旧路径写，归档/删除立刻失效。
    /// </summary>
    private bool PrepareNotes(List<string> paths)
    {
        var hit = _tabs
            .Where(t => t.FilePath is not null && paths.Any(p => string.Equals(p, t.FilePath, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (hit.Count == 0) return true;

        var dirty = hit.Where(t => t.Dirty).ToList();
        if (dirty.Count > 0)
        {
            var msg = dirty.Count == 1
                ? $"「{Path.GetFileName(dirty[0].FilePath!)}」还有没保存的改动，先保存吗？"
                : $"有 {dirty.Count} 篇笔记还有没保存的改动，先保存吗？";
            var r = MessageBox.Show(this, msg, "拾字", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (r == DialogResult.Cancel) return false;
            if (r == DialogResult.Yes)
            {
                foreach (var t in dirty)
                {
                    ActivateTab(t.Id, silent: true);
                    if (!SaveActiveTab()) return false;
                }
            }
        }

        foreach (var t in hit) CloseTab(t.Id, false);
        return true;
    }

    /// <summary>重名时补 (2)(3)，不覆盖目标目录里的同名笔记。</summary>
    private static string UniquePath(string dir, string name)
    {
        var full = Path.Combine(dir, name);
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        var n = 2;
        while (File.Exists(full))
        {
            full = Path.Combine(dir, $"{stem} ({n}){ext}");
            n++;
        }
        return full;
    }

    private void MoveNotes(List<string> paths, string targetDir)
    {
        try
        {
            Directory.CreateDirectory(targetDir);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "没法创建目录：" + ex.Message, "拾字", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        foreach (var p in paths)
        {
            try
            {
                if (!File.Exists(p)) continue;
                var dest = UniquePath(targetDir, Path.GetFileName(p));
                File.Move(p, dest);
                Log($"移动 {p} -> {dest}");
            }
            catch (Exception ex)
            {
                Log($"移动失败 {p}：{ex.Message}");
                MessageBox.Show(this, $"移动「{Path.GetFileName(p)}」失败：{ex.Message}", "拾字",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);

    /// <summary>走资源管理器那套删除，直接进回收站；不行才退回真删。</summary>
    private void DeleteToRecycle(List<string> paths)
    {
        var alive = paths.Where(File.Exists).ToList();
        if (alive.Count == 0) return;

        try
        {
            var op = new SHFILEOPSTRUCT
            {
                hwnd = Handle,
                wFunc = 3,                       // FO_DELETE
                pFrom = string.Join("\0", alive) + "\0\0",
                fFlags = 0x40 | 0x10 | 0x04 | 0x400   // 允许撤销 | 不再问 | 静默 | 不弹错误框
            };
            var r = SHFileOperation(ref op);
            Log($"回收站删除 {alive.Count} 个，ret={r}");
            if (r == 0) return;
        }
        catch (Exception ex)
        {
            Log("回收站删除失败，改用直接删除：" + ex.Message);
        }

        foreach (var p in alive)
        {
            try { File.Delete(p); }
            catch (Exception ex) { Log($"删除失败 {p}：{ex.Message}"); }
        }
    }

    private ContextMenuStrip? _popMenu;
    private static readonly Font PopFont = new("Microsoft YaHei UI", 10f, FontStyle.Regular, GraphicsUnit.Point);

    /// <summary>下拉菜单的配色表：白底、浅灰细边、悬停淡蓝，不用系统那套灰 3D。</summary>
    private sealed class FlatColorTable : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Color.White;
        public override Color MenuItemSelected => Color.FromArgb(237, 243, 255);
        public override Color MenuItemSelectedGradientBegin => Color.FromArgb(237, 243, 255);
        public override Color MenuItemSelectedGradientEnd => Color.FromArgb(237, 243, 255);
        public override Color MenuItemPressedGradientBegin => Color.FromArgb(237, 243, 255);
        public override Color MenuItemPressedGradientEnd => Color.FromArgb(237, 243, 255);
        public override Color MenuItemBorder => Color.Transparent;
        public override Color MenuBorder => Color.FromArgb(226, 229, 234);
        public override Color SeparatorDark => Color.FromArgb(240, 241, 243);
        public override Color SeparatorLight => Color.FromArgb(240, 241, 243);
        public override Color ImageMarginGradientBegin => Color.White;
        public override Color ImageMarginGradientMiddle => Color.White;
        public override Color ImageMarginGradientEnd => Color.White;
        public override Color CheckBackground => Color.FromArgb(237, 243, 255);
        public override Color CheckSelectedBackground => Color.FromArgb(214, 228, 255);
    }

    private sealed class FlatMenuRenderer : ToolStripProfessionalRenderer
    {
        public FlatMenuRenderer() : base(new FlatColorTable()) { RoundedEdges = false; }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = Color.FromArgb(38, 45, 58);
            base.OnRenderItemText(e);
        }

        // 默认三角改成淡灰，别是 3D 那种死灰
        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = Color.FromArgb(140, 150, 165);
            base.OnRenderArrow(e);
        }
    }

    private static readonly ToolStripRenderer PopRenderer = new FlatMenuRenderer();

    /// <summary>把任意一层下拉菜单刷成同一套样式（子菜单也是 ToolStripDropDown，得单独刷）。</summary>
    private static void StylePopup(ToolStripDropDown d)
    {
        d.Renderer = PopRenderer;   // 设 Renderer 就够，RenderMode 手工置 Custom 会抛异常
        if (d is ToolStripDropDownMenu dm) dm.ShowImageMargin = false;
        d.Padding = new Padding(8, 8, 8, 8);
        d.DropShadowEnabled = true;
        d.Font = PopFont;
        d.BackColor = Color.White;
        d.AutoClose = true;
        d.Opened += (_, _) => RoundCorner(d, 8);
    }

    private static void RoundCorner(Control c, int r)
    {
        if (c.Width <= 0 || c.Height <= 0) return;
        using var path = new GraphicsPath();
        var b = new Rectangle(0, 0, c.Width, c.Height);
        path.AddArc(b.Left, b.Top, r * 2, r * 2, 180, 90);
        path.AddArc(b.Right - r * 2 - 1, b.Top, r * 2, r * 2, 270, 90);
        path.AddArc(b.Right - r * 2 - 1, b.Bottom - r * 2 - 1, r * 2, r * 2, 0, 90);
        path.AddArc(b.Left, b.Bottom - r * 2 - 1, r * 2, r * 2, 90, 90);
        path.CloseFigure();
        c.Region = new Region(path);
    }

    /// <summary>去掉「(&F)」这种给键盘用的助记标记，弹出来的菜单只留干净的名字。</summary>
    private static string CleanMenuText(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder();
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '(' && i + 2 < s.Length && s[i + 1] == '&' && s[i + 2] == ')') { i += 2; continue; }
            if (s[i] == '(' && i + 3 < s.Length && s[i + 1] == '&' && s[i + 3] == ')') { i += 3; continue; }
            sb.Append(s[i]);
        }
        var text = sb.ToString().Trim();
        // 「笔记列表...  Ctrl+L」这种行尾快捷键提示在弹窗里会被折行，去掉
        var gap = text.LastIndexOf("  ", StringComparison.Ordinal);
        if (gap > 0) text = text.Substring(0, gap).Trim();
        return text;
    }

    /// <summary>关掉所有还开着的下拉菜单（含子菜单）。</summary>
    private void ClosePopMenus()
    {
        if (_popMenu is null) return;
        foreach (ToolStripItem it in _popMenu.Items)
            if (it is ToolStripMenuItem mi && mi.HasDropDownItems && mi.DropDown.Visible) mi.DropDown.Close();
        if (_popMenu.Visible) _popMenu.Close();
        _popWatch?.Stop();
        Log("menu closed");
    }

    /// <summary>
    /// 原生菜单收不到 WebView 里的那一下点击（点空白常常被菜单自己吞掉），
    /// 所以菜单开着时盯一下鼠标：在菜单外按下左键就收起。
    /// </summary>
    private void StartPopWatch()
    {
        if (_popWatch is null)
        {
            _popWatch = new System.Windows.Forms.Timer { Interval = 100 };
            _popWatch.Tick += (_, _) =>
            {
                if (_popMenu is null || !_popMenu.Visible) { _popWatch.Stop(); return; }
                if (Control.MouseButtons != MouseButtons.Left) return;

                var p = Cursor.Position;
                var r = _popMenu.RectangleToScreen(_popMenu.ClientRectangle);
                r.Inflate(8, 8);
                if (r.Contains(p)) return;

                foreach (ToolStripItem it in _popMenu.Items)
                {
                    if (it is not ToolStripMenuItem mi || !mi.HasDropDownItems || !mi.DropDown.Visible) continue;
                    var r2 = mi.DropDown.RectangleToScreen(mi.DropDown.ClientRectangle);
                    r2.Inflate(8, 8);
                    if (r2.Contains(p)) return;
                }

                ClosePopMenus();
                _popWatch.Stop();
            };
        }
        _popWatch.Start();
    }

    /// <summary>读文件开头一小段，给侧栏做正文预览用。非 UTF-8（如 GBK）一律返回空，宁可显示文件名也不显示乱码。</summary>
    private static string PeekHead(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var bytes = new byte[1100];
            int n = fs.Read(bytes, 0, bytes.Length);
            if (n <= 0) return "";
            string? s = null;
            try { s = new UTF8Encoding(false, true).GetString(bytes, 0, n); }
            catch
            {
                // 常见原因是结尾的多字节字符被 1100 字节截断，去掉尾部 1~3 字节再试
                for (int cut = 1; cut <= 3 && s is null; cut++)
                {
                    if (n - cut <= 0) break;
                    try { s = new UTF8Encoding(false, true).GetString(bytes, 0, n - cut); } catch { }
                }
            }
            if (s is null) return "";
            return s.Length > 400 ? s.Substring(0, 400) : s;
        }
        catch
        {
            return "";
        }
    }

    /// <summary>顶栏「更多」按钮：把主菜单的条目原样复制一份弹出来。再点一次就收起。</summary>
    private void ShowPopMenu(int x, int y)
    {
        Log($"menu 进入 x={x} y={y}");
        // 同一个按钮再点一次 = 收起，而不是重开
        if (_popMenu is not null && _popMenu.Visible) { ClosePopMenus(); return; }

        try
        {
        if (_popMenu is null)
        {
            _popMenu = new ContextMenuStrip();
            StylePopup(_popMenu);

            void StyleItem(ToolStripMenuItem it)
            {
                it.Font = PopFont;
                it.ForeColor = Color.FromArgb(38, 45, 58);
                it.ShowShortcutKeys = false;   // 「笔记列表… Ctrl+L」会折成两行，弹窗里只留名字
                it.Padding = new Padding(14, 7, 14, 7);
            }

            void CopyItems(ToolStripItemCollection src, ToolStripItemCollection dst)
            {
                foreach (ToolStripItem it in src)
                {
                    if (it is ToolStripSeparator) { dst.Add(new ToolStripSeparator()); continue; }
                    if (it is not ToolStripMenuItem mi) continue;

                    if (mi.DropDownItems.Count == 0)
                    {
                        var leaf = new ToolStripMenuItem(CleanMenuText(mi.Text));
                        leaf.Click += (_, _) => { mi.PerformClick(); ClosePopMenus(); };
                        dst.Add(leaf);
                        StyleItem(leaf);   // 挂到集合里再定尺寸，否则布局会把宽度改回去
                        continue;
                    }

                    var top = new ToolStripMenuItem(CleanMenuText(mi.Text));
                    CopyItems(mi.DropDownItems, top.DropDownItems);
                    // DropDown 是懒创建的：先有子项，再拿它刷样式，否则拿到的是 null
                    if (top.DropDown is ToolStripDropDown td) StylePopup(td);
                    dst.Add(top);
                    StyleItem(top);
                }
            }

            CopyItems(_menu.Items, _popMenu.Items);
            _popMenu.Closed += (_, _) =>
            {
                // 根菜单一收，子菜单也一起收，避免留下孤儿浮窗
                foreach (ToolStripItem it in _popMenu.Items)
                    if (it is ToolStripMenuItem mi && mi.HasDropDownItems && mi.DropDown.Visible) mi.DropDown.Close();
                _popWatch?.Stop();
            };
        }

        _popMenu.Show(_web, new Point(Math.Max(0, x), Math.Max(0, y)));
        // 贴着窗口右边缘时往左挪，别被切掉
        var wa = Screen.FromControl(_web).WorkingArea;
        if (_popMenu.Right > wa.Right - 4) _popMenu.Left = wa.Right - _popMenu.Width - 4;
        if (_popMenu.Bottom > wa.Bottom - 4) _popMenu.Top = wa.Bottom - _popMenu.Height - 4;
        StartPopWatch();
        Log($"menu shown vis={_popMenu.Visible} size={_popMenu.Width}x{_popMenu.Height} at {_popMenu.Left},{_popMenu.Top}");
        }
        catch (Exception ex)
        {
            Log("menu 出错: " + ex);
        }
    }

    /// <summary>菜单栏隐藏后 ShortcutKeys 不再生效，快捷键在这里兜住。</summary>
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        switch (keyData)
        {
            case Keys.Control | Keys.N: NewDocument(); return true;
            case Keys.Control | Keys.O: OpenDialog(); return true;
            case Keys.Control | Keys.S: SaveFromMenu(); return true;
            case Keys.Control | Keys.Shift | Keys.S: SaveAsFromMenu(); return true;
            case Keys.Control | Keys.W:
                if (_activeId != 0) CloseTab(_activeId, true);
                return true;
            case Keys.Control | Keys.L: ShowNoteList(); return true;
            case Keys.Control | Keys.OemPeriod: ZoomBy(10); return true;
            case Keys.Control | Keys.OemMinus: ZoomBy(-10); return true;
            case Keys.Control | Keys.D0: ZoomReset(); return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    /// <summary>标签一条排不下时给横向滚动条留出 17px 的高度。</summary>
    private void AdjustTabBarHeight()
    {
        var total = 8;
        foreach (Control c in _tabBar.Controls) total += c.Width + 3;
        var want = total > _tabBar.ClientSize.Width ? 53 : 36;
        if (_tabBar.Height != want) _tabBar.Height = want;
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        AdjustTabBarHeight();
    }

    /// <summary>关掉一个标签。有未保存改动时先问一句。</summary>
    private async void CloseTab(int id, bool ask = true)
    {
        TabItem? t = null;
        foreach (var x in _tabs) if (x.Id == id) { t = x; break; }
        if (t is null) return;

        // 关标签也不再弹「先保存吗」：静默存盘后直接关
        if (ask && t.Dirty) await SaveTabQuietlyAsync(t);

        SendJson(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["type"] = "closeTab",
            ["id"] = id
        }, JsonOpts));

        var idx = _tabs.IndexOf(t);
        _tabs.Remove(t);

        if (_tabs.Count == 0)
        {
            AddTab(null, "");
            return;
        }

        if (_activeId == id)
        {
            var next = _tabs[Math.Min(idx, _tabs.Count - 1)];
            ActivateTab(next.Id, silent: true);
        }
        else
        {
            RebuildTabBar();
        }
    }

    private Dictionary<string, object> BuildJsSettings() => new()
    {
        ["fontFamily"] = _settings.FontFamily,
        ["fontSize"] = _settings.FontSize * 96.0 / 72.0,   // pt → px
        ["lineHeight"] = _settings.LineHeight,
        ["background"] = _settings.BackgroundColor,
        ["foreground"] = _settings.ForegroundColor,
        ["rainbow"] = _settings.RainbowMode,
        ["zebra"] = _settings.ZebraLines,
        ["contentMaxWidth"] = _settings.ContentMaxWidth,
        // 自定义字体文件：有值就让前端用 @font-face 直接加载这个文件，
        // 不再靠字体名匹配（用户字体目录里的字体 Chromium 往往认不出来）
        ["customFontUrl"] = string.IsNullOrEmpty(_settings.CustomFontFile)
            ? ""
            : "https://memoform/custom.ttf?v=" + (_settings.CustomFontVersion ?? "0")
    };

    private void PushSettings()
    {
        if (!_webReady) return;
        SendJson(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["type"] = "settings",
            ["settings"] = BuildJsSettings()
        }, JsonOpts));
    }

    // ---------------------------------------------------------------- 打开 / 新建

    private void OpenDialog()
    {
        using var dlg = new OpenFileDialog
        {
            Filter = "笔记文件|*.md;*.markdown;*.mdown;*.mkd;*.txt|电子书 / PDF|*.epub;*.pdf|所有文件|*.*",
            Multiselect = false
        };
        var dir = _settings.NotesDirectory ?? (Path.GetDirectoryName(_filePath) ?? "");
        if (Directory.Exists(dir)) dlg.InitialDirectory = dir;

        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            OpenFile(dlg.FileName, navigateFirst: false);
        }
    }

    /// <summary>笔记目录：优先用设置里的，其次猜坚果云那个常用路径。</summary>
    private string NotesDir()
    {
        var d = _settings.NotesDirectory;
        if (string.IsNullOrEmpty(d) || !Directory.Exists(d))
        {
            var guess = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Nutstore", "1", "我的坚果云", "笔记");
            d = Directory.Exists(guess)
                ? guess
                : (_filePath is not null ? Path.GetDirectoryName(_filePath) : null)
                  ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            _settings.NotesDirectory = d;
            SettingsService.Save(_settings);
        }
        return d!;
    }

    /// <summary>列出笔记目录里的所有笔记，双击就能切过去。</summary>
    private void ShowNoteList()
    {
        var dir = NotesDir();
        using var f = new Form
        {
            Text = "笔记列表",
            Width = 760,
            Height = 640,
            StartPosition = FormStartPosition.CenterParent,
            ShowInTaskbar = false,
            MinimizeBox = false,
            Font = new Font("Microsoft YaHei UI", 10)
        };

        var bar = new Panel { Dock = DockStyle.Top, Height = 46, Padding = new Padding(8, 10, 8, 6) };
        var search = new TextBox { Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle };
        bar.Controls.Add(search);

        var list = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            HideSelection = false,
            GridLines = false
        };
        list.Columns.Add("笔记", 430);
        list.Columns.Add("修改时间", 150);
        list.Columns.Add("大小", 100);

        var foot = new Label
        {
            Dock = DockStyle.Bottom,
            Height = 34,
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(10, 0, 10, 0),
            ForeColor = Color.FromArgb(0x66, 0x66, 0x66),
            Text = dir + "   （双击打开，Ctrl+L 再次呼出）"
        };

        void Fill(string? kw)
        {
            list.BeginUpdate();
            list.Items.Clear();
            try
            {
                var files = Directory.GetFiles(dir)
                    .Where(p =>
                    {
                        var e = Path.GetExtension(p).ToLowerInvariant();
                        return e is ".md" or ".markdown" or ".mdown" or ".mkd" or ".txt";
                    })
                    .Select(p => new FileInfo(p))
                    .OrderByDescending(p => p.LastWriteTime)
                    .ToList();

                foreach (var fi in files)
                {
                    if (!string.IsNullOrWhiteSpace(kw)
                        && fi.Name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    var it = new ListViewItem(fi.Name) { Tag = fi.FullName };
                    it.SubItems.Add(fi.LastWriteTime.ToString("MM-dd HH:mm"));
                    it.SubItems.Add(fi.Length < 1024 ? fi.Length + " B" : (fi.Length / 1024) + " KB");
                    list.Items.Add(it);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(f, "读取笔记目录失败：" + ex.Message, "拾字",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            list.EndUpdate();
        }

        void Open(string path)
        {
            f.Close();
            OpenFile(path, navigateFirst: false);
        }

        search.TextChanged += (_, _) => Fill(search.Text.Trim());
        list.DoubleClick += (_, _) =>
        {
            if (list.SelectedItems.Count > 0) Open((string)list.SelectedItems[0].Tag!);
        };
        list.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && list.SelectedItems.Count > 0)
                Open((string)list.SelectedItems[0].Tag!);
            else if (e.KeyCode == Keys.Escape) f.Close();
        };

        Fill(null);
        f.Controls.Add(list);
        f.Controls.Add(bar);
        f.Controls.Add(foot);
        f.ShowDialog(this);
    }

    private void OpenFile(string path, bool navigateFirst)
    {
        if (!File.Exists(path))
        {
            MessageBox.Show(this, "文件不存在：" + path, "拾字",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var ext = Path.GetExtension(path).ToLowerInvariant();

        // MOBI / AZW3（KF8）纯 .NET 解析成本高，本轮先不接；提示转 EPUB。
        if (ext is ".mobi" or ".azw3" or ".azw" or ".kf8")
        {
            MessageBox.Show(this,
                "暂不支持 MOBI / AZW3 导入。可先用 Calibre 把它转成 EPUB，再打开。",
                "拾字", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        // EPUB / PDF：抽成纯文本，落一篇新笔记再打开。
        if (ext is ".epub" or ".pdf")
        {
            ImportEbook(path);
            return;
        }

        // 这篇已经开着，直接切过去，不重复建标签
        foreach (var t in _tabs)
        {
            if (t.FilePath is not null
                && string.Equals(t.FilePath, path, StringComparison.OrdinalIgnoreCase))
            {
                ActivateTab(t.Id);
                return;
            }
        }

        TextFileContent content;
        try
        {
            content = TextFileService.Read(path);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "读取文件失败：" + ex.Message, "拾字",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        // 记住这篇，下次启动直接接着看（验证模式不写回，免得被测试文件带偏）
        if (!SilentMode)
        {
            _settings.LastFile = path;
            _settings.NotesDirectory ??= Path.GetDirectoryName(path);
            SettingsService.Save(_settings);
        }

        var tab = new TabItem
        {
            Id = _nextTabId++,
            FilePath = path,
            Encoding = content.Encoding,
            LineEnding = content.LineEnding,
            Dirty = false
        };
        _tabs.Add(tab);

        SendOpenTab(tab.Id, content.Text, path);
        ActivateTab(tab.Id, silent: true);
    }

    /// <summary>把 EPUB / PDF 抽成纯文本，在笔记目录落一篇新笔记并打开。</summary>
    private void ImportEbook(string sourcePath)
    {
        try
        {
            var ext = Path.GetExtension(sourcePath).ToLowerInvariant();
            EbookImport import = ext == ".epub"
                ? EpubImporter.Import(sourcePath)
                : PdfImporter.Import(sourcePath);

            var dir = NotesDir();
            Directory.CreateDirectory(dir);

            var baseName = AutoFileName(string.IsNullOrWhiteSpace(import.Title)
                ? Path.GetFileNameWithoutExtension(sourcePath) : import.Title);
            var notePath = UniqueNotesPath(dir, baseName);

            var header = import.Title + "\n（导入自 " + Path.GetFileName(sourcePath) + "）\n\n";
            File.WriteAllText(notePath, header + import.Text, new UTF8Encoding(false));
            Log($"电子书导入: {sourcePath} -> {notePath}（{import.Text.Length} 字）");
            OpenFile(notePath, navigateFirst: true);
        }
        catch (Exception ex)
        {
            Log("电子书导入失败: " + ex.Message);
            MessageBox.Show(this, "导入失败：" + ex.Message, "拾字",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static string WeekCn()
    {
        string[] names = { "星期日", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六" };
        return names[(int)DateTime.Now.DayOfWeek];
    }

    private static readonly HttpClient WxHttp = new() { Timeout = TimeSpan.FromSeconds(4) };
    private static string _wxDay = "";
    private static string _wxText = "";

    /// <summary>WMO 天气代码翻译成中文（只取常见的那几十个）。</summary>
    private static string WmoText(int code) => code switch
    {
        0 => "晴",
        1 => "晴间多云",
        2 => "多云",
        3 => "阴",
        45 or 48 => "雾",
        51 or 53 or 55 => "毛毛雨",
        56 or 57 => "冻雨",
        61 => "小雨",
        63 => "中雨",
        65 => "大雨",
        66 or 67 => "冻雨",
        71 => "小雪",
        73 => "中雪",
        75 => "大雪",
        77 => "雪粒",
        80 => "阵雨",
        81 => "强阵雨",
        82 => "暴阵雨",
        85 or 86 => "阵雪",
        95 => "雷阵雨",
        96 or 99 => "雷阵雨夹冰雹",
        _ => "未知"
    };

    /// <summary>
    /// 今天的天气短句，如「多云 2~10℃」。取不到就返回空串，只写日期和星期。
    /// 用 Open-Meteo 免费接口，不需要 key；坐标默认常州，改城市就改这两个数。
    /// </summary>
    private static string WeatherText()
    {
        var today = DateTime.Now.ToString("yyyy-MM-dd");
        if (_wxDay == today && _wxText.Length > 0) return _wxText;
        try
        {
            var url = "https://api.open-meteo.com/v1/forecast?latitude=31.8109&longitude=119.9742"
                    + "&current=temperature_2m,weather_code"
                    + "&daily=temperature_2m_max,temperature_2m_min"
                    + "&timezone=Asia%2FShanghai&forecast_days=1";
            var json = WxHttp.GetStringAsync(url).GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(json);
            var code = doc.RootElement.GetProperty("current").GetProperty("weather_code").GetInt32();
            var daily = doc.RootElement.GetProperty("daily");
            var hi = daily.GetProperty("temperature_2m_max")[0].GetDouble();
            var lo = daily.GetProperty("temperature_2m_min")[0].GetDouble();
            var s = $"{WmoText(code)} {lo:0}~{hi:0}℃";
            _wxDay = today;
            _wxText = s;
            return s;
        }
        catch (Exception ex)
        {
            DiagLog("天气获取失败：" + ex.GetType().Name + " " + ex.Message);
            return "";
        }
    }

    /// <summary>笔记开头那行：2026-12-02 星期三 多云 2~10℃</summary>
    private static string DateLine()
    {
        var s = DateTime.Now.ToString("yyyy-MM-dd") + " " + WeekCn();
        var w = WeatherText();
        if (w.Length > 0) s += " " + w;
        return s;
    }

    private void NewDocument()
    {
        // 新建笔记先在开头写上日期、星期和今天天气，光标停在下一行直接开写
        var line = DateLine();
        AddTab(null, line + "\n\n", line.Length + 2);
    }

    /// <summary>开一个新标签。path 为空就是新建的空白文档。</summary>
    private void AddTab(string? path, string text, int cursor = 0)
    {
        var tab = new TabItem { Id = _nextTabId++, FilePath = path, Dirty = false };
        _tabs.Add(tab);
        SendOpenTab(tab.Id, text, path, cursor);
        ActivateTab(tab.Id, silent: true);
    }

    /// <summary>插入日期天气：把字符串发给页面，由页面插到光标处。</summary>
    private void InsertDateLine()
    {
        var line = DateLine();
        SendJs("window.memo.insertLineAtCursor(" + JsonSerializer.Serialize(line, JsonOpts) + ", false);");
    }

    /// <summary>笔记库根目录（设置里的笔记目录）。</summary>
    private string NotesRoot() => Path.GetFullPath(NotesDir());

    /// <summary>
    /// 当前笔记是否落在笔记库内（含任意子目录，比如「归档」）。
    /// 是的话附件统一放库根的 attachments，附件也按库根解析。
    /// </summary>
    private bool NoteInLibrary(out string noteDir, out string root)
    {
        root = NotesRoot();
        noteDir = _filePath is not null
            ? Path.GetFullPath(Path.GetDirectoryName(_filePath)!)
            : root;

        if (!Directory.Exists(noteDir)) return false;

        var guard = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return (noteDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar)
            .StartsWith(guard, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 附件该放哪：库内笔记统一放库根 attachments（归档后不会跟着笔记漂流丢图），
    /// 库外笔记仍然放笔记同目录。
    /// </summary>
    private string AttachmentsDir()
    {
        if (_filePath is null) return "";
        return NoteInLibrary(out var noteDir, out var root)
            ? Path.Combine(root, "attachments")
            : Path.Combine(noteDir, "attachments");
    }

    /// <summary>
    /// 把页面给的相对路径解析成磁盘上的真实文件。
    /// 先看笔记同目录，再逐级往上找到库根——归档到子目录后，引用写的还是 attachments/xxx。
    /// 每一步都要求结果落在这一级目录之内，挡住 ../ 越界。
    /// </summary>
    private string? ResolveAttachment(string rel)
    {
        if (_filePath is null || string.IsNullOrEmpty(rel)) return null;

        var noteDir = Path.GetFullPath(Path.GetDirectoryName(_filePath)!);
        NoteInLibrary(out _, out var root);
        var rootFull = Path.GetFullPath(root);

        var dirs = new List<string> { noteDir };
        var cur = noteDir;
        while (!string.Equals(cur, rootFull, StringComparison.OrdinalIgnoreCase))
        {
            var up = Path.GetDirectoryName(cur);
            if (string.IsNullOrEmpty(up) || up.Length >= cur.Length) break;
            cur = up;
            dirs.Add(cur);
            if (dirs.Count > 8) break;   // 库外深目录不必一直往上翻
        }

        var tail = rel.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
        foreach (var baseDir in dirs)
        {
            string full;
            try
            {
                full = Path.GetFullPath(Path.Combine(baseDir, tail));
            }
            catch
            {
                continue;
            }

            var guard = baseDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(guard, StringComparison.OrdinalIgnoreCase)) continue;
            if (File.Exists(full)) return full;
        }
        return null;
    }

    private void MapNotesDir(string dir)
    {
        try
        {
            _web.CoreWebView2.ClearVirtualHostNameToFolderMapping("notes");
        }
        catch
        {
            // 首次没有该映射，忽略
        }

        // 诊断钩子已移除：正常运行时永远使用真实目录
        // 笔记在库内时映射到库根：归档笔记引用写的还是 attachments/xxx，映射到笔记目录会 404
        var mapTo = dir;
        if (_filePath is not null &&
            string.Equals(
                Path.GetFullPath(Path.GetDirectoryName(_filePath)!),
                Path.GetFullPath(dir),
                StringComparison.OrdinalIgnoreCase) &&
            NoteInLibrary(out _, out var root))
        {
            mapTo = root;
        }

        try
        {
            _web.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "notes", mapTo, CoreWebView2HostResourceAccessKind.Allow);
            DiagLog("notes -> " + mapTo);
        }
        catch (Exception ex)
        {
            DiagLog("notes 映射失败 " + mapTo + "：" + ex.Message);
        }
    }

    /// <summary>映射诊断日志，写到 %APPDATA%\MemoPadCm6\map.log，正常使用时也会记录。</summary>
    private static void DiagLog(string message)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MemoPadCm6");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "map.log"),
                $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}", Encoding.UTF8);
        }
        catch
        {
            // 诊断日志写不了不影响主流程
        }
    }

    // ---------------------------------------------------------------- 保存

    private void SaveFromMenu()
    {
        if (_webReady) _web.CoreWebView2.ExecuteScriptAsync("window.memo.save()");
    }

    private void SaveAsFromMenu()
    {
        if (!_webReady) return;
        // 先把编辑器里的文本取回来，再走另存为
        _ = SaveAsAsync();
    }

    private async Task SaveAsAsync()
    {
        var text = await GetEditorTextAsync();
        if (text is null) return;
        _saveBuffer.Clear();
        _saveBuffer.Append(text);
        if (!SaveAs()) return;
        DoSave();
    }

    private void DoSave() => SaveActiveTab();

    /// <summary>本次运行里已经留过 .bak 的文件，避免每次自动保存都重写一遍。</summary>
    private readonly HashSet<string> _bakDone = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>「图片另存为」上次选的目录，下一次默认打开这里。</summary>
    private string _lastSaveDir = "";

    /// <summary>写入前先留一版：磁盘上已有旧内容且和这次要写的不一样时，复制成 名字.ext.bak。</summary>
    private void BackupBeforeWrite(string path, string newText)
    {
        try
        {
            if (!File.Exists(path)) return;
            if (_bakDone.Contains(path)) return;   // 本次运行已经留过，后面不再覆盖
            var bak = path + ".bak";
            // 先比一下内容：没真改动就不必动备份
            string old;
            try { old = File.ReadAllText(path); }
            catch { old = null!; }
            if (old is not null && old == newText) return;
            File.Copy(path, bak, true);
            _bakDone.Add(path);
            Log("保存前备份: " + bak);
        }
        catch (Exception ex)
        {
            Log("备份失败: " + ex.Message);
        }
    }

    /// <summary>保存当前激活的标签。返回 false 表示用户取消或失败。</summary>
    private bool SaveActiveTab()
    {
        var tab = ActiveTab;
        if (tab is null) return false;
        if (tab.FilePath is null && !SaveAs()) return false;

        try
        {
            BackupBeforeWrite(tab.FilePath!, _saveBuffer.ToString());
            TextFileService.Write(tab.FilePath!, _saveBuffer.ToString(), tab.Encoding, tab.LineEnding);
            tab.Dirty = false;
            _dirty = false;
            UpdateTitle();
            RebuildTabBar();

            SendJson(JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["type"] = "saved",
                ["id"] = tab.Id
            }, JsonOpts));
            SendNoteList();

            if (_saveTest)
            {
                Log($"savetest: 已写入 {tab.FilePath}，{_saveBuffer.Length} 字符");
                _closingConfirmed = true;
                _dirty = false;
                BeginInvoke(new Action(Close));
            }
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "保存失败：" + ex.Message, "拾字",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
    }

    // ------------------------------------------------------------ 未命名笔记自动落盘

    /// <summary>重置「停手」计时器。只在当前标签还没路径（新建未命名）时才启动。</summary>
    private void ScheduleAutoSave()
    {
        if (SilentMode || !_webReady) return;
        var t = ActiveTab;
        if (t is null || t.FilePath is not null) return;

        _autoTabId = t.Id;
        if (_autoTimer is null)
        {
            _autoTimer = new System.Windows.Forms.Timer { Interval = 900 };
            _autoTimer.Tick += async (_, _) =>
            {
                _autoTimer.Stop();
                // 停手期间切走了标签就不动手，切回来 ActivateTab 会重新排一次
                if (_autoTabId != _activeId) return;
                await AutoSaveUntitledAsync();
            };
        }
        _autoTimer.Stop();
        _autoTimer.Start();
    }

    /// <summary>把当前未命名标签按「正文开头几个字」存成文件。返回 true 表示确实写了盘。</summary>
    private async Task<bool> AutoSaveUntitledAsync()
    {
        var tab = ActiveTab;
        if (tab is null || tab.FilePath is not null || !_webReady || SilentMode) return false;

        var text = await GetEditorTextAsync();
        if (text is null) return false;
        // 取文本期间用户可能已经手动保存或已经切走
        if (tab.FilePath is not null || tab.Id != _activeId) return false;

        var head = FirstBodyLine(text);
        if (head is null) return false;   // 只剩新建时那行日期，还没有真正要记的内容

        var dir = NotesDir();
        var path = UniqueNotesPath(dir, AutoFileName(head));
        try
        {
            TextFileService.Write(path, text, tab.Encoding, tab.LineEnding);
        }
        catch (Exception ex)
        {
            DiagLog("自动保存失败 " + path + "：" + ex.Message);
            return false;
        }

        tab.FilePath = path;
        _filePath = path;
        tab.Dirty = false;
        _dirty = false;

        MapNotesDir(dir);
        UpdateTitle();
        RebuildTabBar();
        SendTabsList();
        SendNoteList();
        SendJson(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["type"] = "saved",
            ["id"] = tab.Id
        }, JsonOpts));
        Log("自动保存: " + path);
        return true;
    }

    /// <summary>正文第一行非空文本，没有就返回 null。</summary>
    private static string? FirstNonEmptyLine(string text)
    {
        foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var s = raw.Trim();
            if (s.Length > 0) return s;
        }
        return null;
    }

    /// <summary>正文第一行「真内容」：跳过开头空行和新建时自动写的日期行；图片引用行不算。</summary>
    private static string? FirstBodyLine(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var i = 0;
        while (i < lines.Length && lines[i].Trim().Length == 0) i++;
        // 新建笔记开头是「2026-12-02 星期三 晴 11~23℃」，连插几行也不当内容
        while (i < lines.Length && System.Text.RegularExpressions.Regex.IsMatch(
                   lines[i].Trim(), @"^\d{4}-\d{2}-\d{2}\s*星期"))
        {
            i++;
            while (i < lines.Length && lines[i].Trim().Length == 0) i++;
        }

        for (; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("![")) continue;
            return line;
        }
        return null;
    }

    /// <summary>把一行正文削成合法文件名：去掉 markdown 前缀和非法字符，最多 16 个字。</summary>
    private static string AutoFileName(string line)
    {
        var s = line.TrimStart('#', '>', '-', '*', '+', ' ');
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            if (ch is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|' or '\t')
                sb.Append(' ');
            else
                sb.Append(ch);
        }
        var name = System.Text.RegularExpressions.Regex
            .Replace(sb.ToString(), @"\s+", " ")
            .Trim().Trim('.', ' ');
        if (name.Length > 16) name = name[..16].TrimEnd('.', ' ');
        return name.Length == 0 ? "随手记" : name;
    }

    /// <summary>同目录重名就加「 2」「 3」，绝不覆盖已有笔记。</summary>
    private static string UniqueNotesPath(string dir, string baseName)
    {
        var ext = ".txt";
        var path = Path.Combine(dir, baseName + ext);
        if (!File.Exists(path)) return path;
        for (var i = 2; i < 500; i++)
        {
            path = Path.Combine(dir, $"{baseName} {i}{ext}");
            if (!File.Exists(path)) return path;
        }
        return Path.Combine(dir, $"{baseName} {DateTime.Now:HHmmss}{ext}");
    }

    private bool SaveAs()
    {
        using var dlg = new SaveFileDialog
        {
            Filter = "笔记文件|*.md;*.txt|所有文件|*.*",            FileName = _filePath is null ? "未命名.md" : Path.GetFileName(_filePath),
            DefaultExt = "md"
        };
        var dir = _settings.NotesDirectory ?? (_filePath is null ? "" : Path.GetDirectoryName(_filePath)!);
        if (Directory.Exists(dir)) dlg.InitialDirectory = dir;

        if (dlg.ShowDialog(this) != DialogResult.OK) return false;

        _filePath = dlg.FileName;
        if (ActiveTab is { } at) at.FilePath = dlg.FileName;
        MapNotesDir(Path.GetDirectoryName(_filePath)!);
        UpdateTitle();
        RebuildTabBar();
        return true;
    }

    /// <summary>当前标签还没落盘时，先把正文存成一个文件，好让图片有目录可放。返回 false 表示存不下。</summary>
    private async Task<bool> EnsureActiveNoteFileAsync()
    {
        var tab = ActiveTab;
        if (tab is null) return false;
        if (tab.FilePath is not null)
        {
            _filePath = tab.FilePath;
            return true;
        }

        var text = await GetEditorTextAsync();
        if (text is null) return false;
        if (tab.FilePath is not null) { _filePath = tab.FilePath; return true; }  // 取文本期间已经存过了

        var dir = NotesDir();
        var head = FirstBodyLine(text);
        // 正文还没有真内容就退回第一行（多半是新建时那行日期），起名别叫「随手记」
        var firstLine = FirstNonEmptyLine(text);
        var baseName = head is not null ? AutoFileName(head)
                     : firstLine is not null ? AutoFileName(firstLine)
                     : "未命名-" + DateTime.Now.ToString("yyyyMMdd-HHmm");
        var path = UniqueNotesPath(dir, baseName);
        try
        {
            TextFileService.Write(path, text, tab.Encoding, tab.LineEnding);
        }
        catch (Exception ex)
        {
            DiagLog("贴图前落盘失败 " + path + "：" + ex.Message);
            MessageBox.Show(this, "这篇笔记没能先存到磁盘，图片插不进来：\n" + ex.Message,
                "拾字", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }

        tab.FilePath = path;
        _filePath = path;
        tab.Dirty = false;
        _dirty = false;

        MapNotesDir(dir);
        UpdateTitle();
        RebuildTabBar();
        SendTabsList();
        SendNoteList();
        SendJson(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["type"] = "saved",
            ["id"] = tab.Id
        }, JsonOpts));
        Log("贴图前自动落盘: " + path);
        return true;
    }

    private async Task<string?> GetEditorTextAsync()
    {
        try
        {
            var raw = await _web.CoreWebView2.ExecuteScriptAsync("window.memo.getText()");
            return JsonSerializer.Deserialize<string>(raw);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "读取编辑器内容失败：" + ex.Message, "拾字",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return null;
        }
    }

    // ---------------------------------------------------------------- 缩放 / 状态

    private void ZoomBy(int delta)
    {
        _settings.ZoomPercent = Math.Clamp(_settings.ZoomPercent + delta, 20, 600);
        if (_webReady)
            _web.CoreWebView2.ExecuteScriptAsync($"window.memo.zoomTo({_settings.ZoomPercent})");
        _lblZoom.Text = _settings.ZoomPercent + "%";
    }

    private void ZoomReset()
    {
        _settings.ZoomPercent = 100;
        if (_webReady) _web.CoreWebView2.ExecuteScriptAsync("window.memo.zoomTo(100)");
        _lblZoom.Text = "100%";
    }

    private void ToggleStatusBar()
    {
        _settings.ShowStatusBar = !_settings.ShowStatusBar;
        _status.Visible = _settings.ShowStatusBar;
    }

    private void SetDirty(bool value)
    {
        _dirty = value;
        if (ActiveTab is { } t) t.Dirty = value;
        UpdateTitle();
        RebuildTabBar();
    }

    private void UpdateTitle()
    {
        var name = ActiveTab is { } t ? TabName(t) : "未命名";
        Text = (_dirty ? "* " : "") + name + " - 拾字";
    }

    private void UpdateEncodingLabels()
    {
        _lblEncoding.Text = _encoding.DisplayName();
        _lblEol.Text = _lineEnding.DisplayName();
    }

    private void ShowAbout()
    {
        MessageBox.Show(this,
            "拾字 Glean（CodeMirror 6 内核）\n\n" +
            "正文渲染由 CodeMirror 6 负责，C# 只做文件读写与窗口外壳。\n" +
            "缩放走 GPU 合成，不重排文字。\n\n" +
            "笔记存储格式与旧版一致：纯文本 + 附件目录。",
            "关于 拾字", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>截图前跑一段外部脚本（MEMOPAD_JS），用来无鼠标验证交互，结果写日志。</summary>
    private async Task RunJsProbeAsync()
    {
        var js = Environment.GetEnvironmentVariable("MEMOPAD_JS");
        if (string.IsNullOrEmpty(js)) return;
        try
        {
            var r = await _web.CoreWebView2.ExecuteScriptAsync(js);
            Log("MEMOPAD_JS: " + (r.Length > 700 ? r.Substring(0, 700) : r));
        }
        catch (Exception ex)
        {
            Log("MEMOPAD_JS 失败: " + ex.Message);
        }
    }

    /// <summary>验证「点图放大」：按序号点开第 n 张图，悬一会儿再截图。</summary>
    private async Task RunPreviewShotAsync()
    {
        try
        {
            await Task.Delay(900);
            var ok = await _web.CoreWebView2.ExecuteScriptAsync(
                $"window.memo.preview({_previewIndex})");
            Log($"preview: 打开第 {_previewIndex} 张，返回 {ok}");
            await Task.Delay(800);
            var probe = await _web.CoreWebView2.ExecuteScriptAsync(
                "(function(){var i=document.getElementById('lb-img');" +
                "return JSON.stringify({w:i.naturalWidth,h:i.naturalHeight," +
                "t:i.style.transform,vw:window.innerWidth,vh:window.innerHeight," +
                "cw:i.getBoundingClientRect().width,ch:i.getBoundingClientRect().height});})()");
            Log("preview 尺寸: " + probe);
            if (_shotPath is not null) await CaptureAsync(_shotPath);
        }
        catch (Exception ex)
        {
            Log("preview 失败: " + ex);
        }

        _closingConfirmed = true;
        _dirty = false;
        Close();
    }

    /// <summary>验证「切走再切回」时滚动位置是否保住：滚到 600 行 → 切另一个标签 → 切回来 → 比对 scrollTop。</summary>
    private async Task RunScrollTestAsync()
    {
        try
        {
            await Task.Delay(1200);

            // 先确保停在第一个标签（长文档）上，再滚过去
            if (_tabs.Count >= 1) ActivateTab(_tabs[0].Id);
            await Task.Delay(350);

            await _web.CoreWebView2.ExecuteScriptAsync("window.memo.gotoLine(600)");
            await Task.Delay(300);

            var probe = "(document.querySelector('.cm-scroller')||{}).scrollTop||0";
            var before = await _web.CoreWebView2.ExecuteScriptAsync(probe);
            Log($"scrolltest: 滚到 600 行，scrollTop={before}");

            if (_tabs.Count >= 2)
            {
                ActivateTab(_tabs[1].Id);
                await Task.Delay(250);
                ActivateTab(_tabs[0].Id);
                await Task.Delay(400);
            }

            var after = await _web.CoreWebView2.ExecuteScriptAsync(probe);
            Log($"scrolltest: 切回来后 scrollTop={after}");

            if (_shotPath is not null) await CaptureAsync(_shotPath);
        }
        catch (Exception ex)
        {
            Log("scrolltest 失败: " + ex);
        }

        _closingConfirmed = true;
        _dirty = false;
        Close();
    }

    private async Task CaptureAsync(string path)
    {
        try
        {
            if (_winShot)
            {
                // 整个窗体（菜单 + 标签栏 + 状态栏）。WebView2 区域通常截不到内容，
                // 这里只用来看控件外观，正文另用 CapturePreviewAsync 验。
                using var bmp = new Bitmap(Width, Height);
                DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height));
                bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
                return;
            }

            await using var fs = File.Create(path);
            await _web.CoreWebView2.CapturePreviewAsync(
                CoreWebView2CapturePreviewImageFormat.Png, fs);
        }
        catch (Exception ex)
        {
            File.WriteAllText(path + ".error.txt", ex.ToString(), Encoding.UTF8);
        }
    }

    // ---------------------------------------------------------------- 插入图片

    private async void InsertImageDialog()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "选择要插入的图片",
            Filter = "图片文件|*.png;*.jpg;*.jpeg;*.gif;*.webp;*.bmp|所有文件|*.*"
        };

        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        // 没落盘的笔记先自动存一个文件，用户不用先手动保存（取消选图时不白建文件）
        if (!await EnsureActiveNoteFileAsync()) return;

        try
        {
            var bytes = File.ReadAllBytes(dlg.FileName);
            var ext = Path.GetExtension(dlg.FileName).TrimStart('.').ToLowerInvariant();
            if (string.IsNullOrEmpty(ext)) ext = "png";

            var rel = SaveImageToAttachments(bytes, ext);
            if (rel is null) return;
            SendInsertImageRef(rel);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "插入图片失败：" + ex.Message, "拾字",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    /// <summary>
    /// 把图片字节写进附件目录（库内笔记 = 笔记库根 / attachments），
    /// 重名自动加序号，返回页面可用的相对路径。
    /// 返回 null 表示当前笔记还没保存、没有落脚点。
    /// </summary>
    private string? SaveImageToAttachments(byte[] bytes, string ext)
    {
        if (_filePath is null) return null;

        var dir = AttachmentsDir();
        Directory.CreateDirectory(dir);

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var name = $"图片-{stamp}.{ext}";
        var full = Path.Combine(dir, name);
        var n = 2;
        while (File.Exists(full))
        {
            name = $"图片-{stamp}-{n}.{ext}";
            full = Path.Combine(dir, name);
            n++;
        }

        File.WriteAllBytes(full, bytes);
        Log($"图片已落盘 {full}（{bytes.Length} 字节）");

        // 落盘的目录必须和页面取图的映射目录一致，否则页面会 404
        var noteDir = Path.GetDirectoryName(_filePath)!;
        MapNotesDir(noteDir);

        return "attachments/" + name;
    }

    /// <summary>支持粘贴 / 播放的视频扩展名（小写，不带点）。</summary>
    private static readonly HashSet<string> VideoExts = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp4", "mov", "m4v", "webm", "avi", "mkv", "mpg", "mpeg", "ts"
    };

    private static bool IsVideoFile(string path)
    {
        var ext = Path.GetExtension(path).TrimStart('.');
        return VideoExts.Contains(ext);
    }

    /// <summary>
    /// 把剪贴板里复制过来的视频文件复制进「笔记同目录 / attachments」，
    /// 重名自动加序号，返回页面可用的相对路径。返回 null 表示当前笔记还没保存。
    /// </summary>
    private string? SaveVideoToAttachments(string sourcePath)
    {
        if (_filePath is null) return null;

        var dir = AttachmentsDir();
        Directory.CreateDirectory(dir);

        var ext = Path.GetExtension(sourcePath).TrimStart('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(ext)) ext = "mp4";
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var name = $"视频-{stamp}.{ext}";
        var full = Path.Combine(dir, name);
        var n = 2;
        while (File.Exists(full))
        {
            name = $"视频-{stamp}-{n}.{ext}";
            full = Path.Combine(dir, name);
            n++;
        }

        File.Copy(sourcePath, full, true);
        var len = new FileInfo(full).Length;
        Log($"视频已落盘 {full}（{len} 字节）");

        // 落盘的目录必须和页面取视频的映射目录一致，否则页面会 404
        MapNotesDir(Path.GetDirectoryName(_filePath)!);

        return "attachments/" + name;
    }

    /// <summary>
    /// 页面按 URL 取图失败时走这条路：直接读磁盘文件，转成内联数据回传，
    /// 绕开虚拟主机映射带来的各种路径问题（中文、云盘、盘符）。
    /// </summary>
    private void HandleNeedImage(JsonElement root)
    {
        var rel = root.TryGetProperty("path", out var p) ? p.GetString() : null;
        if (string.IsNullOrEmpty(rel) || _filePath is null)
        {
            SendImageFail(rel);
            return;
        }

        try
        {
            var full = ResolveAttachment(rel);
            if (full is null || !File.Exists(full))
            {
                Log($"needImage: 找不到附件 {rel}");
                SendImageFail(rel);
                return;
            }

            var info = new FileInfo(full);
            if (info.Length > 2 * 1024 * 1024)
            {
                Log($"needImage: 文件过大 {info.Length} 字节，跳过内联");
                SendImageFail(rel);
                return;
            }

            var bytes = File.ReadAllBytes(full);
            SendImageData(rel, full, bytes);
            Log($"needImage: 内联回传 {full}（{bytes.Length} 字节，打开后 {(DateTime.Now - _t0).TotalMilliseconds:F0}ms）");
        }
        catch (Exception ex)
        {
            Log("needImage 失败: " + ex.Message);
            SendImageFail(rel);
        }
    }

    /// <summary>把图片本体放进剪贴板，可以直接粘进微信 / Word / 聊天框。</summary>
    private void CopyImageToClipboard(string rel)
    {
        try
        {
            var rel2 = rel.Replace('/', Path.DirectorySeparatorChar);
            var full = ResolveAttachment(rel2);
            if (full is null)
            {
                Log("复制图片: 找不到文件 " + rel);
                return;
            }

            // 先读成内存里的一份，避免剪贴板一直锁着原文件
            if (IsVideoFile(full))
            {
                // 视频没法位图复制：把附件原文件本身放进剪贴板，粘到资源管理器 / 聊天框就是一个视频文件
                var drop = new StringCollection { full };
                for (var i = 0; i < 5; i++)
                {
                    try
                    {
                        Clipboard.SetFileDropList(drop);
                        Log("复制视频文件: " + full);
                        return;
                    }
                    catch (System.Runtime.InteropServices.ExternalException)
                    {
                        Thread.Sleep(60);
                    }
                }
                Log("复制视频: 剪贴板被别的程序占着，没复制成功 " + rel);
                return;
            }
            using var src = Image.FromFile(full);
            var bmp = new Bitmap(src.Width, src.Height);
            using (var g = Graphics.FromImage(bmp))
                g.DrawImage(src, 0, 0, src.Width, src.Height);

            for (var i = 0; i < 5; i++)
            {
                try
                {
                    Clipboard.SetImage(bmp);
                    Log("复制图片: " + full);
                    return;
                }
                catch (System.Runtime.InteropServices.ExternalException)
                {
                    Thread.Sleep(60);
                }
            }
            Log("复制图片: 剪贴板被别的程序占着，没复制成功 " + rel);
        }
        catch (Exception ex)
        {
            Log("复制图片失败: " + ex.Message);
        }
    }

    /// <summary>图片「另存为」：弹保存对话框，把附件原文件复制到用户选的位置。</summary>
    private void SaveImageAs(string rel)
    {
        try
        {
            var rel2 = rel.Replace('/', Path.DirectorySeparatorChar);
            var full = ResolveAttachment(rel2);
            if (full is null)
            {
                Log("另存为: 找不到文件 " + rel);
                return;
            }

            var ext = Path.GetExtension(full);
            if (string.IsNullOrWhiteSpace(ext)) ext = ".png";
            var filter = ext.ToLowerInvariant() switch
            {
                ".jpg" or ".jpeg" => "JPEG 图片|*.jpg;*.jpeg",
                ".gif" => "GIF 图片|*.gif",
                ".bmp" => "BMP 图片|*.bmp",
                ".webp" => "WebP 图片|*.webp",
                ".mp4" => "视频 (MP4)|*.mp4",
                ".mov" => "视频 (MOV)|*.mov",
                ".m4v" => "视频 (M4V)|*.m4v",
                ".webm" => "视频 (WebM)|*.webm",
                ".avi" => "视频 (AVI)|*.avi",
                ".mkv" => "视频 (MKV)|*.mkv",
                _ => IsVideoFile(full) ? "视频文件|*.mp4;*.mov;*.m4v;*.webm;*.avi;*.mkv" : "PNG 图片|*.png"
            };
            filter += "|所有文件|*.*";

            using var dlg = new SaveFileDialog
            {
                Title = "图片另存为",
                Filter = filter,
                DefaultExt = ext.TrimStart('.'),
                AddExtension = true,
                FileName = Path.GetFileName(full),
                InitialDirectory = Directory.Exists(_lastSaveDir)
                    ? _lastSaveDir
                    : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
            };
            if (dlg.ShowDialog(this) != DialogResult.OK)
            {
                Log("另存为: 用户取消 " + rel);
                return;
            }

            _lastSaveDir = Path.GetDirectoryName(dlg.FileName) ?? _lastSaveDir;
            if (string.Equals(Path.GetFullPath(dlg.FileName), Path.GetFullPath(full),
                    StringComparison.OrdinalIgnoreCase))
            {
                Log("另存为: 目标就是原文件，跳过");
                return;
            }
            File.Copy(full, dlg.FileName, true);
            Log("另存为: " + full + " -> " + dlg.FileName);
        }
        catch (Exception ex)
        {
            Log("另存为失败: " + ex.Message);
            if (!SilentMode)
                MessageBox.Show(this, "保存图片失败：" + ex.Message, "拾字",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>打开文档后一次性把引用到的图片读好发过去，滚到那一行时不用再等。</summary>
    private void HandlePrefetchImages(JsonElement root)
    {
        if (_filePath is null) return;

        try
        {
            var paths = root.GetProperty("paths").EnumerateArray().ToArray();
            long total = 0;
            var count = 0;

            foreach (var e in paths)
            {
                var rel = e.GetString();
                if (string.IsNullOrEmpty(rel)) continue;

                try
                {
                    var full = ResolveAttachment(rel);
                    if (full is null || !File.Exists(full)) continue;

                    var len = new FileInfo(full).Length;
                    if (len > 1024 * 1024) continue;              // 单张超过 1MB 就不预取
                    if (total + len > 3 * 1024 * 1024) continue;  // 总量封顶，避免拖慢打开

                    total += len;
                    SendImageData(rel, full, File.ReadAllBytes(full));
                    count++;
                }
                catch
                {
                    // 单张失败不影响其它
                }
            }

            Log($"预取图片 {count} 张，共 {total} 字节");
        }
        catch (Exception ex)
        {
            Log("预取图片失败: " + ex.Message);
        }
    }

    private void SendImageData(string rel, string fullPath, byte[] bytes)
    {
        if (_imgMem.TryGetValue(rel, out var hit))
        {
            SendJson(JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["type"] = "imageData",
                ["path"] = rel,
                ["dataUrl"] = hit
            }, JsonOpts));
            return;
        }

        var mime = Path.GetExtension(fullPath).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            ".svg" => "image/svg+xml",
            _ => "image/png"
        };

        var dataUrl = "data:" + mime + ";base64," + Convert.ToBase64String(bytes);
        if (_imgMemBytes + dataUrl.Length <= 12L * 1024 * 1024)
        {
            _imgMem[rel] = dataUrl;
            _imgMemBytes += dataUrl.Length;
        }

        SendJson(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["type"] = "imageData",
            ["path"] = rel,
            ["dataUrl"] = dataUrl
        }, JsonOpts));
    }

    private void SendImageFail(string? rel)
    {
        SendJson(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["type"] = "imageFail",
            ["path"] = rel ?? ""
        }, JsonOpts));
    }

    private void SendInsertImageRef(string relPath, bool fromPaste = false)
    {
        SendJson(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["type"] = "insertImageRef",
            ["path"] = relPath,
            ["fromPaste"] = fromPaste
        }, JsonOpts));
        SaveSoon();
    }

    /// <summary>插完图立刻让页面回传全文存一次，免得引用只停在内存里。</summary>
    private void SaveSoon(int delayMs = 400)
    {
        var timer = new System.Windows.Forms.Timer { Interval = delayMs };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            timer.Dispose();
            SaveFromMenu();
        };
        timer.Start();
    }

    /// <summary>页面把剪贴板里的图片以 dataURL 发过来，这里解码落盘并回插引用。</summary>
    private async Task HandlePasteImageAsync(string dataUrl, string? mime)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Log($"[paste] 收到 dataUrl {dataUrl.Length} 字符 mime={mime}");
        // 还没落盘的笔记先自动存一个文件，用户不用手动保存
        if (!await EnsureActiveNoteFileAsync()) return;
        Log($"[paste] 笔记文件就绪 {sw.ElapsedMilliseconds}ms");

        if (string.IsNullOrEmpty(dataUrl)) return;

        var comma = dataUrl.IndexOf(',');
        if (comma < 0) return;

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(dataUrl[(comma + 1)..]);
        }
        catch
        {
            Log("粘贴图片：base64 解码失败");
            return;
        }
        Log($"[paste] base64 解码 {bytes.Length} 字节 {sw.ElapsedMilliseconds}ms");

        var ext = mime switch
        {
            "image/jpeg" => "jpg",
            "image/gif" => "gif",
            "image/webp" => "webp",
            "image/bmp" => "bmp",
            _ => "png"
        };

        var rel = SaveImageToAttachments(bytes, ext);
        if (rel is null) return;
        Log($"[paste] 落盘完成 {sw.ElapsedMilliseconds}ms");
        SendInsertImageRef(rel, true);
        Log($"[paste] 已回插 {sw.ElapsedMilliseconds}ms");
    }

    /// <summary>
    /// 右键菜单里的「粘贴」：不经过网页的 clipboard.read（WebView2 里要授权、还可能直接卡住），
    /// 直接在宿主读剪贴板。有图就先落盘插图；只有文字才把文字发回页面替换选区。
    /// </summary>
    private async void HandlePasteNative()
    {
        try
        {
            if (Clipboard.ContainsImage())
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                if (!await EnsureActiveNoteFileAsync()) return;
                using var src = Clipboard.GetImage();
                if (src is null) return;
                using var ms = new MemoryStream();
                src.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                Log($"[pasteNative] 读剪贴板 {src.Width}x{src.Height} {sw.ElapsedMilliseconds}ms");
                var rel = SaveImageToAttachments(ms.ToArray(), "png");
                if (rel is null) return;
                Log($"[pasteNative] 落盘完成 {sw.ElapsedMilliseconds}ms");
                SendInsertImageRef(rel, false);
                Log($"[pasteNative] 已回插 {sw.ElapsedMilliseconds}ms");
                return;
            }
            if (Clipboard.ContainsFileDropList())
            {
                var files = Clipboard.GetFileDropList();
                foreach (string? f in files)
                {
                    if (string.IsNullOrWhiteSpace(f) || !File.Exists(f)) continue;
                    if (!IsVideoFile(f)) continue;
                    if (!await EnsureActiveNoteFileAsync()) return;
                    var rel = SaveVideoToAttachments(f);
                    if (rel is null) return;
                    SendInsertImageRef(rel, false);
                    Log($"[pasteNative] 视频已回插 {rel}");
                }
                return;
            }
            if (Clipboard.ContainsText())
            {
                SendJson("{\"type\":\"insertText\",\"text\":" +
                         JsonSerializer.Serialize(Clipboard.GetText()) + "}");
            }
        }
        catch (Exception ex)
        {
            Log("右键粘贴失败: " + ex.Message);
        }
    }

    private void ShowImageHelp()
    {
        MessageBox.Show(this,
            "在正文里插图有三种办法：\n\n" +
            "一、菜单「插入 → 图片...」\n" +
            "    选一张图，程序自动复制到笔记旁边的 attachments 目录，\n" +
            "    并在光标处生成引用。\n\n" +
            "二、直接粘贴\n" +
            "    截图后按 Ctrl+V，图片自动落盘并插入。\n\n" +
            "三、手写语法（放在独立一行才生效）\n" +
            "    ![[图片.png]]          原尺寸\n" +
            "    ![[图片.png|300]]      限定宽 300\n" +
            "    ![[图片.png|640x480]]  限定宽高\n" +
            "    ![](attachments/a.png) 相对路径写法\n\n" +
            "图片文件放在「笔记同目录 / attachments」里就能被找到。\n" +
            "引用的那一行要保持单独占一行，混在文字中间不会渲染。",
            "图片用法", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    // ---------------------------------------------------------------- 关闭

    private int DirtyCount()
    {
        var n = 0;
        foreach (var t in _tabs) if (t.Dirty) n++;
        return n;
    }

    private bool ConfirmDiscard()
    {
        var n = DirtyCount();
        if (n == 0) return true;
        var r = MessageBox.Show(this,
            $"还有 {n} 个标签没保存，继续的话这些改动会丢。要继续吗？",
            "拾字", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
        return r == DialogResult.OK;
    }

    private async void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_closingConfirmed)
        {
            SaveWindowState();
            return;
        }

        // 关窗不再问「要不要保存」：先静默把脏标签写盘，再直接关。
        if (DirtyCount() > 0 && !_closingQuiet)
        {
            e.Cancel = true;
            _closingQuiet = true;
            try
            {
                await SaveAllTabsQuietlyAsync();
            }
            catch (Exception ex)
            {
                DiagLog("关闭前静默保存异常：" + ex.Message);
            }
            _closingQuiet = false;
        }

        _closingConfirmed = true;
        SaveWindowState();
        Close();
    }

    /// <summary>读某个标签的最新正文：激活标签走编辑器，其它标签走它自己的状态槽。</summary>
    private async Task<string?> GetTabTextAsync(int id)
    {
        if (!_webReady) return null;
        try
        {
            var js = id == _activeId
                ? "window.memo.getText()"
                : $"window.memo.tabText({id})";
            var raw = await _web.CoreWebView2.ExecuteScriptAsync(js);
            return JsonSerializer.Deserialize<string?>(raw);
        }
        catch (Exception ex)
        {
            DiagLog($"读取标签 {id} 正文失败：{ex.Message}");
            return null;
        }
    }

    /// <summary>关窗/关标签用：存盘但不弹任何提示。返回是否存成功（空笔记算成功）。</summary>
    private async Task<bool> SaveTabQuietlyAsync(TabItem tab)
    {
        if (!tab.Dirty) return true;

        var text = await GetTabTextAsync(tab.Id);
        if (text is null) return false;

        var path = tab.FilePath;
        if (path is null)
        {
            // 还没落过盘的新笔记：按正文开头取名；只有日期行/空白的就不建文件
            var head = FirstBodyLine(text);
            if (head is null)
            {
                tab.Dirty = false;
                return true;
            }
            path = UniqueNotesPath(NotesDir(), AutoFileName(head));
        }

        try
        {
            BackupBeforeWrite(path, text);
            TextFileService.Write(path, text, tab.Encoding, tab.LineEnding);
        }
        catch (Exception ex)
        {
            DiagLog("关闭时保存失败 " + path + "：" + ex.Message);
            return false;
        }

        tab.FilePath = path;
        tab.Dirty = false;
        if (tab.Id == _activeId)
        {
            _filePath = path;
            _dirty = false;
        }
        Log("关闭前静默保存: " + path);
        return true;
    }

    private async Task SaveAllTabsQuietlyAsync()
    {
        foreach (var t in _tabs.ToList())
        {
            if (!t.Dirty) continue;
            await SaveTabQuietlyAsync(t);
        }
        if (!SilentMode) SendNoteList();
    }

    private void SaveWindowState()
    {
        // 静默验证模式不写回设置，避免把测试用的缩放/窗口尺寸留成用户默认值
        if (SilentMode) return;

        if (WindowState == FormWindowState.Normal)
        {
            _settings.WindowWidth = Width;
            _settings.WindowHeight = Height;
        }
        _settings.WindowMaximized = WindowState == FormWindowState.Maximized;
        SettingsService.Save(_settings);
    }
}

/// <summary>
/// 标签栏上的一个标签。外观照旧版 MemoPad：未选中的贴着标签条底色，选中的白底、
/// 悬停浅灰，圆角只压上边；右侧一枚独立的 ✕，鼠标移上去变红。
/// 文件名太长时从中间省略，头尾都留住，一眼能分辨是哪一个。
/// </summary>
internal sealed class TabBarButton : Button
{
    private static readonly Font TabFont = new("Microsoft YaHei UI", 9.75f);

    private static readonly Color BarBack = Color.FromArgb(0xE8, 0xE8, 0xE4);
    private static readonly Color SelectedBack = Color.White;
    private static readonly Color HoverBack = Color.FromArgb(0xD2, 0xD2, 0xCB);
    private static readonly Color TextOn = Color.FromArgb(0x1F, 0x1F, 0x1F);
    private static readonly Color TextOff = Color.FromArgb(0x45, 0x45, 0x40);
    private static readonly Color CloseRed = Color.FromArgb(0xC4, 0x2B, 0x1C);

    private readonly float _scale;
    private readonly string _title;
    private bool _selected;
    private bool _hover;
    private bool _closeHover;

    public TabBarButton(int tabId, string title, bool selected, float scale)
    {
        TabId = tabId;
        _title = title;
        _selected = selected;
        _scale = scale <= 0 ? 1f : scale;

        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
               | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Text = string.Empty;
        BackColor = BarBack;
        ForeColor = TextOn;
        Font = TabFont;
        Cursor = Cursors.Hand;
        Height = S(33);
        Width = MeasureWidth(_title);
        Margin = new Padding(S(3), 0, 0, 0);
        AccessibleRole = AccessibleRole.PageTab;
        AccessibleName = title;
        AccessibleDescription = title;
    }

    public int TabId { get; }

    public event Action<int>? Selecting;
    public event Action<int>? CloseRequested;

    private int S(int v) => (int)Math.Round(v * _scale);

    private int MeasureWidth(string text)
    {
        var w = TextRenderer.MeasureText(text, Font, new Size(int.MaxValue, S(40)),
            TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width;
        return Math.Clamp(w + S(48), S(120), S(300));
    }

    private Rectangle CloseRect()
    {
        var side = S(20);
        return new Rectangle(Width - S(6) - side, (Height - side) / 2, side, side);
    }

    private static GraphicsPath RoundTop(Rectangle r, int radius)
    {
        var d = Math.Max(2, radius * 2);
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddLine(r.Right, r.Y + radius, r.Right, r.Bottom);
        p.AddLine(r.Right, r.Bottom, r.X, r.Bottom);
        p.AddLine(r.X, r.Bottom, r.X, r.Y + radius);
        p.CloseFigure();
        return p;
    }

    private static GraphicsPath Round(Rectangle r, int radius)
    {
        var d = Math.Max(2, radius * 2);
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BarBack);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        if (_selected || _hover)
        {
            using var path = RoundTop(new Rectangle(0, 0, Width, Height), S(6));
            using var brush = new SolidBrush(_selected ? SelectedBack : HoverBack);
            g.FillPath(brush, path);
        }

        var close = CloseRect();
        var textRect = new Rectangle(S(11), 0, Math.Max(0, close.X - S(7) - S(11)), Height);
        TextRenderer.DrawText(g, _title, Font, textRect, _selected ? TextOn : TextOff,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine
            | TextFormatFlags.NoPrefix | TextFormatFlags.PathEllipsis);

        if (_closeHover)
        {
            using var path = Round(close, S(4));
            using var brush = new SolidBrush(CloseRed);
            g.FillPath(brush, path);
        }
        TextRenderer.DrawText(g, "✕", Font, close,
            _closeHover ? Color.White : (_selected ? TextOn : TextOff),
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        Invalidate();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        _closeHover = false;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var onClose = CloseRect().Contains(e.Location);
        if (onClose != _closeHover)
        {
            _closeHover = onClose;
            Invalidate();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            if (CloseRect().Contains(e.Location)) CloseRequested?.Invoke(TabId);
            else Selecting?.Invoke(TabId);
        }
        base.OnMouseDown(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Middle) CloseRequested?.Invoke(TabId);
        base.OnMouseUp(e);
    }
}


