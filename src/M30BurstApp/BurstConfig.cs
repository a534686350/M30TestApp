using System;
using System.IO;
using System.Text;

namespace M30BurstApp;

/// <summary>
/// 正面爆破小程序配置（setting\Burst.ini，exe 同目录）。
/// 独立小程序不依赖主程序的方案 / 工位表，所有参数都在这里。
/// </summary>
public sealed class BurstConfig
{
    // ─── 基本参数 ───────────────────────────────────────────────────────────
    public string SerialNo { get; set; } = "";
    public double SampleHz { get; set; } = 10;       // 0 = 不限速
    public double DropPercent { get; set; } = 30;
    public string PressureUnit { get; set; } = "MPa";
    public bool Simulate { get; set; }

    // ─── 压力表 CWY122（RS232 自定义协议 / MODBUS-RTU） ─────────────────────
    public string GaugePort { get; set; } = "COM1";
    public int GaugeBaud { get; set; } = 9600;
    public string GaugeParity { get; set; } = "N";
    public int GaugeAddress { get; set; } = 1;
    public string GaugeProtocol { get; set; } = "Auto";
    public int GaugeModbusReg { get; set; } = 0;

    // ─── 34461 万用表（VISA：GPIB / USB） ───────────────────────────────────
    public string DmmAddress { get; set; } = "GPIB0::22::INSTR";
    public string DmmChannel { get; set; } = "";
    public string DmmReadCommand { get; set; } = "READ?";
    public double DmmNplc { get; set; } = 0;          // 0 = 不改
    public int DmmTimeoutMs { get; set; } = 5000;

    public static BurstConfig Load()
    {
        var cfg = new BurstConfig();
        var path = BurstPaths.ConfigPath;
        try
        {
            if (!File.Exists(path))
            {
                cfg.Save();
                return cfg;
            }

            var section = "";
            foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith(";") || line.StartsWith("#")) continue;
                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    section = line[1..^1].Trim();
                    continue;
                }
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var key = line[..eq].Trim();
                var val = line[(eq + 1)..].Trim().Trim('"');
                Apply(cfg, section, key, val);
            }
        }
        catch
        {
            // 配置读坏了就用默认值，不影响启动
        }
        return cfg;
    }

    private static void Apply(BurstConfig c, string section, string key, string val)
    {
        var sk = (section + "." + key).ToLowerInvariant();
        switch (sk)
        {
            case "app.serialno": c.SerialNo = val; break;
            case "app.samplehz": c.SampleHz = ParseDouble(val, c.SampleHz); break;
            case "app.droppercent": c.DropPercent = ParseDouble(val, c.DropPercent); break;
            case "app.pressureunit": if (val.Length > 0) c.PressureUnit = val; break;
            case "app.simulate": c.Simulate = val == "1" || val.Equals("true", StringComparison.OrdinalIgnoreCase); break;

            case "pressuregauge.port": c.GaugePort = val; break;
            case "pressuregauge.baud": c.GaugeBaud = ParseInt(val, c.GaugeBaud); break;
            case "pressuregauge.parity": if (val.Length > 0) c.GaugeParity = val; break;
            case "pressuregauge.address": c.GaugeAddress = ParseInt(val, c.GaugeAddress); break;
            case "pressuregauge.protocol": if (val.Length > 0) c.GaugeProtocol = val; break;
            case "pressuregauge.modbusreg": c.GaugeModbusReg = ParseInt(val, c.GaugeModbusReg); break;

            case "dmm.address": c.DmmAddress = val; break;
            case "dmm.channel": c.DmmChannel = val; break;
            case "dmm.readcommand": if (val.Length > 0) c.DmmReadCommand = val; break;
            case "dmm.nplc": c.DmmNplc = ParseDouble(val, c.DmmNplc); break;
            case "dmm.timeoutms": c.DmmTimeoutMs = ParseInt(val, c.DmmTimeoutMs); break;
        }
    }

    public void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(BurstPaths.ConfigPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var sb = new StringBuilder();
            sb.AppendLine("; 正面爆破测试小程序配置");
            sb.AppendLine("[App]");
            sb.AppendLine($"SerialNo = \"{SerialNo}\"");
            sb.AppendLine($"SampleHz = \"{SampleHz.ToString("G6", System.Globalization.CultureInfo.InvariantCulture)}\"");
            sb.AppendLine($"DropPercent = \"{DropPercent.ToString("G6", System.Globalization.CultureInfo.InvariantCulture)}\"");
            sb.AppendLine($"PressureUnit = \"{PressureUnit}\"");
            sb.AppendLine($"Simulate = \"{(Simulate ? "1" : "0")}\"");
            sb.AppendLine();
            sb.AppendLine("; 压力表 CWY122：RS232，9600 8N1，默认从机地址 1");
            sb.AppendLine("; Protocol: Auto / FloatHex / AsciiPressure / AsciiBoth / Modbus03");
            sb.AppendLine("[PressureGauge]");
            sb.AppendLine($"Port = \"{GaugePort}\"");
            sb.AppendLine($"Baud = \"{GaugeBaud}\"");
            sb.AppendLine($"Parity = \"{GaugeParity}\"");
            sb.AppendLine($"Address = \"{GaugeAddress}\"");
            sb.AppendLine($"Protocol = \"{GaugeProtocol}\"");
            sb.AppendLine($"ModbusReg = \"{GaugeModbusReg}\"");
            sb.AppendLine();
            sb.AppendLine("; 34461 万用表：VISA 地址（GPIB0::22::INSTR 或 USB0::0x2A8D::0x1301::...::INSTR）");
            sb.AppendLine("; Channel 空 = CONF:VOLT；填 201 = CONF:VOLT (@201)");
            sb.AppendLine("[Dmm]");
            sb.AppendLine($"Address = \"{DmmAddress}\"");
            sb.AppendLine($"Channel = \"{DmmChannel}\"");
            sb.AppendLine($"ReadCommand = \"{DmmReadCommand}\"");
            sb.AppendLine($"Nplc = \"{DmmNplc.ToString("G6", System.Globalization.CultureInfo.InvariantCulture)}\"");
            sb.AppendLine($"TimeoutMs = \"{DmmTimeoutMs}\"");
            File.WriteAllText(BurstPaths.ConfigPath, sb.ToString(), new UTF8Encoding(false));
        }
        catch
        {
            // 写配置失败不阻断采集
        }
    }

    private static double ParseDouble(string s, double fallback) =>
        double.TryParse(s, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : fallback;

    private static int ParseInt(string s, int fallback) =>
        int.TryParse(s, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : fallback;
}

/// <summary>小程序自己的路径约定：配置在 exe\setting，数据在 exe\data\正面爆破（桌面根目录运行时放我的文档）。</summary>
public static class BurstPaths
{
    public static string BaseDir => AppContext.BaseDirectory;

    private static string? _dataRoot;

    private static string DataRoot
    {
        get
        {
            if (_dataRoot is not null) return _dataRoot;
            var baseDir = Path.TrimEndingDirectorySeparator(BaseDir);
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (!string.IsNullOrWhiteSpace(desktop) &&
                string.Equals(baseDir, Path.TrimEndingDirectorySeparator(desktop), StringComparison.OrdinalIgnoreCase))
            {
                var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                if (!string.IsNullOrWhiteSpace(docs))
                {
                    _dataRoot = Path.Combine(docs, "M30BurstApp");
                    return _dataRoot;
                }
            }
            _dataRoot = baseDir;
            return _dataRoot;
        }
    }

    public static string ConfigPath => Path.Combine(BaseDir, "setting", "Burst.ini");
    public static string DataDir => Path.Combine(DataRoot, "data", "正面爆破");
    public static string LogDir => Path.Combine(DataRoot, "log");
}
