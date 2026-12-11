using System;
using System.IO;

namespace M30TestApp.Core.Common;

public static class AppPaths
{
    private static string _baseDir = AppContext.BaseDirectory;
    private static string? _dataRoot;

    /// <summary>程序目录（exe 所在目录）。改动后数据根目录缓存失效。</summary>
    public static string BaseDir
    {
        get => _baseDir;
        set
        {
            _baseDir = value;
            _dataRoot = null;
        }
    }

    public static string SettingDir => Path.Combine(BaseDir, "setting");
    public static string TestConfigDir => Path.Combine(SettingDir, "TestConfig");
    public static string SupportDir => Path.Combine(BaseDir, "support");

    /// <summary>
    /// 数据 / 日志的根目录。
    ///
    /// 默认就是程序目录（`&lt;exe&gt;\data`、`&lt;exe&gt;\log`）。唯一例外：程序被
    /// 直接解压到**桌面根目录**运行时，data / log 会散落在桌面上（现场很常见，
    /// 老板要求「桌面不要生成数据」），这时统一改放到
    /// `我的文档\M30TestApp\` 下 —— 桌面只留程序本身，数据始终在文件夹里。
    /// </summary>
    private static string DataRoot => _dataRoot ??= ResolveDataRoot();

    private static string ResolveDataRoot()
    {
        var baseDir = Path.TrimEndingDirectorySeparator(BaseDir);

        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (!string.IsNullOrWhiteSpace(desktop))
        {
            var desk = Path.TrimEndingDirectorySeparator(desktop);
            if (string.Equals(baseDir, desk, StringComparison.OrdinalIgnoreCase))
            {
                var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                if (!string.IsNullOrWhiteSpace(docs))
                    return Path.Combine(docs, "M30TestApp");
            }
        }

        return baseDir;
    }

    public static string DataDir => Path.Combine(DataRoot, "data");
    public static string LogDir => Path.Combine(DataRoot, "log");

    public static string CommandIni => Path.Combine(SettingDir, "Command.ini");
    public static string SettingIni => Path.Combine(SettingDir, "Setting.ini");
    public static string ConfigIni => Path.Combine(SettingDir, "Config.ini");
    public static string SlotCsv => Path.Combine(SettingDir, "工位对应表.csv");

    public static void EnsureDirs()
    {
        foreach (var d in new[] { SettingDir, TestConfigDir, SupportDir, DataDir, LogDir })
            Directory.CreateDirectory(d);
    }
}
