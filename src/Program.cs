using System.Text;

namespace MemoPadCm6;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // ANSI(GBK, 936) 解码需要这条注册，否则 GetEncoding(936) 会抛
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        string? file = null;
        string? shot = null;
        string? insertText = null;
        string? imagePath = null;
        var saveTest = false;
        var shotZoom = 0;
        var shotLine = 0;
        var shotDelay = 3500;
        string[]? extraTabs = null;
        var finalTab = 0;
        var winShot = false;
        var scrollTest = false;
        var previewIndex = -1;

        if (args.Length >= 4 && args[0] == "--preview")
        {
            // 点图放大验证：--preview <笔记> <输出png> <第几张图（从0数）> [缩放]
            file = args[1];
            shot = args[2];
            int.TryParse(args[3], out previewIndex);
            if (args.Length >= 5) int.TryParse(args[4], out shotZoom);
        }
        else if (args.Length >= 4 && args[0] == "--scrolltest")
        {
            // 滚动位置保持验证：--scrolltest <笔记A> <笔记B> <输出png>
            file = args[1];
            extraTabs = new[] { args[2] };
            shot = args[3];
            scrollTest = true;
        }
        else if (args.Length >= 5 && args[0] == "--tabwin")
        {
            // 整窗截图（含菜单/标签栏）：--tabwin <笔记A> <笔记B> <输出png> <停在第几个>
            file = args[1];
            extraTabs = new[] { args[2] };
            shot = args[3];
            int.TryParse(args[4], out finalTab);
            winShot = true;
            shotDelay = 2000;
        }
        else if (args.Length >= 5 && args[0] == "--tabtest")
        {
            // 多标签切换验证：--tabtest <笔记A> <笔记B> <输出png> <停在第几个> [等待毫秒]
            file = args[1];
            extraTabs = new[] { args[2] };
            shot = args[3];
            int.TryParse(args[4], out finalTab);
            if (args.Length >= 6) int.TryParse(args[5], out shotDelay);
        }
        else if (args.Length >= 3 && args[0] == "--shot")
        {
            // 后台截图验证：--shot <笔记路径> <输出png> [缩放百分比] [光标行号] [等待毫秒]
            file = args[1];
            shot = args[2];
            if (args.Length >= 4) int.TryParse(args[3], out shotZoom);
            if (args.Length >= 5) int.TryParse(args[4], out shotLine);
            if (args.Length >= 6) int.TryParse(args[5], out shotDelay);
        }
        else if (args.Length >= 3 && args[0] == "--imgtest")
        {
            // 插入图片链路验证：--imgtest <笔记副本> <图片路径>
            file = args[1];
            imagePath = args[2];
            saveTest = true;
        }
        else if (args.Length >= 2 && args[0] == "--savetest")
        {
            // 保存往返验证：--savetest <笔记路径> [在文首插入的文字]
            file = args[1];
            saveTest = true;
            if (args.Length >= 3) insertText = args[2];
        }
        else if (args.Length > 0 && File.Exists(args[0]))
        {
            // 命令行上给几个文件就开几个标签：一次把整个笔记目录铺开
            var files = new List<string>();
            foreach (var a in args)
            {
                if (a.StartsWith("--")) continue;
                if (File.Exists(a)) files.Add(a);
            }
            if (files.Count > 0)
            {
                file = files[0];
                if (files.Count > 1)
                {
                    var rest = new string[files.Count - 1];
                    for (var i = 1; i < files.Count; i++) rest[i - 1] = files[i];
                    extraTabs = rest;
                }
            }
        }

        Application.Run(new MainForm(file, shot, saveTest, insertText, shotZoom, imagePath,
            shotLine, shotDelay, extraTabs, finalTab, winShot, scrollTest, previewIndex));
    }
}
