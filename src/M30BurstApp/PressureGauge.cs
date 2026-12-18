using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO.Ports;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace M30BurstApp;

/// <summary>
/// 压力表 CWY122（陕西创威）通讯协议，见《压力表自定义通讯协议+MODBUS-RTU通讯协议》。
///
/// 串口：RS232，9600 8N1，默认从机地址 1（上电约 6 秒后才能通讯）。
/// 自定义协议（ASCII，无换行）：
///   · 方法四 :AA0183 → 回 ":AA0583XXXXXXXX"，XXXXXXXX = 4 字节 IEEE754 单精度浮点 hex（默认用它）
///   · 方法二 :AA0181 → 回 12 字节 ASCII 压力值，如 "+0.00000MPaG"
///   · 方法一 :AA0188 → 回 22 字节：压力 12 字节 + 电流 10 字节
/// MODBUS-RTU：
///   · 功能码 03H 读保持寄存器，从机回 4 字节（2 寄存器）IEEE754 单精度浮点。
/// 自动探测按 方法四 → 方法二 → 方法一 → MODBUS03 顺序试，第一个能解析的回包即锁定。
/// </summary>
public enum GaugeProtocol
{
    Auto = 0,
    FloatHex = 1,
    AsciiPressure = 2,
    AsciiBoth = 3,
    Modbus03 = 4,
}

public sealed class PressureGauge : IDisposable
{
    private readonly string _portName;
    private readonly int _baud;
    private readonly string _parity;
    private readonly int _address;
    private readonly int _modbusReg;
    private readonly object _gate = new();
    private SerialPort? _port;

    public GaugeProtocol ActiveProtocol { get; private set; } = GaugeProtocol.Auto;
    public string LastRaw { get; private set; } = "";
    public string LastUnit { get; private set; } = "MPa";

    public PressureGauge(string portName, int baud, string parity, int address, int modbusReg)
    {
        _portName = NormalizePortName(portName);
        _baud = baud > 0 ? baud : 9600;
        _parity = string.IsNullOrWhiteSpace(parity) ? "N" : parity.Trim();
        _address = address is >= 1 and <= 247 ? address : 1;
        _modbusReg = Math.Max(0, modbusReg);
    }

    public string PortName => _portName;

    public static string ProtocolName(GaugeProtocol p) => p switch
    {
        GaugeProtocol.FloatHex => "浮点 :0183",
        GaugeProtocol.AsciiPressure => "ASCII :0181",
        GaugeProtocol.AsciiBoth => "压力+电流 :0188",
        GaugeProtocol.Modbus03 => "MODBUS 03",
        _ => "自动",
    };

    public static GaugeProtocol ParseProtocol(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        "floathex" => GaugeProtocol.FloatHex,
        "asciipressure" => GaugeProtocol.AsciiPressure,
        "asciiboth" => GaugeProtocol.AsciiBoth,
        "modbus03" => GaugeProtocol.Modbus03,
        _ => GaugeProtocol.Auto,
    };

    public void Open()
    {
        lock (_gate)
        {
            if (_port is { IsOpen: true }) return;
            OpenCore();
        }
    }

    /// <summary>打开后探测协议（或校验指定协议）。失败抛 InvalidOperationException。</summary>
    public void Probe(GaugeProtocol preferred, Action<string>? log = null)
    {
        lock (_gate)
        {
            EnsureOpenCore();

            if (preferred != GaugeProtocol.Auto)
            {
                if (TryReadCore(preferred, out var v, out var raw, out var unit))
                {
                    ActiveProtocol = preferred;
                    LastRaw = raw;
                    LastUnit = unit;
                    log?.Invoke($"压力表协议 {ProtocolName(preferred)} 读取成功：{raw} → {v.ToString("G7", CultureInfo.InvariantCulture)} {unit}");
                    return;
                }
                throw new InvalidOperationException(
                    $"压力表按 {ProtocolName(preferred)} 读取失败（回包：{DisplayRaw(LastRaw)}），请检查串口/波特率/地址");
            }

            foreach (var proto in new[] { GaugeProtocol.FloatHex, GaugeProtocol.AsciiPressure, GaugeProtocol.AsciiBoth, GaugeProtocol.Modbus03 })
            {
                if (TryReadCore(proto, out var v, out var raw, out var unit))
                {
                    ActiveProtocol = proto;
                    LastRaw = raw;
                    LastUnit = unit;
                    log?.Invoke($"自动探测压力表协议：{ProtocolName(proto)}，回包 {raw} → {v.ToString("G7", CultureInfo.InvariantCulture)} {unit}");
                    return;
                }
                Thread.Sleep(120);
            }

            throw new InvalidOperationException(
                $"压力表无响应（{_portName} {_baud} 地址 {_address}）：确认接线/串口/波特率/地址，压力表上电后需等待约 6 秒才能通讯");
        }
    }

    /// <summary>读一次压力值（按当前协议），返回原始值 + 回包单位。</summary>
    public double Read()
    {
        lock (_gate)
        {
            EnsureOpenCore();
            if (ActiveProtocol == GaugeProtocol.Auto)
                throw new InvalidOperationException("压力表尚未探测协议");
            if (!TryReadCore(ActiveProtocol, out var value, out var raw, out var unit))
                throw new InvalidOperationException(
                    $"压力表读取失败（{ProtocolName(ActiveProtocol)}），回包：{DisplayRaw(raw)}");
            LastRaw = raw;
            LastUnit = unit;
            return value;
        }
    }

    private void EnsureOpenCore()
    {
        if (_port is { IsOpen: true }) return;
        OpenCore();
    }

    private void OpenCore()
    {
        CloseCore();
        var port = new SerialPort(_portName, _baud, ParseParity(_parity), 8, StopBits.One)
        {
            ReadTimeout = 300,
            WriteTimeout = 800,
            DtrEnable = true,
            RtsEnable = true,
        };
        try
        {
            port.Open();
        }
        catch (UnauthorizedAccessException ex)
        {
            port.Dispose();
            throw new InvalidOperationException($"串口 {_portName} 打不开（被其它程序占用或权限不足）", ex);
        }
        catch (System.IO.IOException ex)
        {
            port.Dispose();
            throw new InvalidOperationException($"串口 {_portName} 不存在或已断开", ex);
        }
        catch (Exception ex)
        {
            port.Dispose();
            throw new InvalidOperationException($"串口 {_portName} 打开失败：{ex.Message}", ex);
        }
        _port = port;
    }

    private void CloseCore()
    {
        try { if (_port is { IsOpen: true }) _port.Close(); } catch { }
        try { _port?.Dispose(); } catch { }
        _port = null;
    }

    private string AddrHex => _address.ToString("X2", CultureInfo.InvariantCulture);

    private bool TryReadCore(GaugeProtocol proto, out double value, out string raw, out string unit)
    {
        value = double.NaN;
        raw = "";
        unit = "MPa";

        switch (proto)
        {
            case GaugeProtocol.FloatHex:
            {
                var bytes = Exchange(Encoding.ASCII.GetBytes($":{AddrHex}0183"), 12, 320);
                raw = Encoding.ASCII.GetString(bytes).Trim('\0', ' ', '\r', '\n');
                LastRaw = raw;
                if (!TryParseFloatFrame(raw, out value)) return false;
                unit = "MPa";
                return true;
            }
            case GaugeProtocol.AsciiPressure:
            {
                var bytes = Exchange(Encoding.ASCII.GetBytes($":{AddrHex}0181"), 12, 320);
                raw = Encoding.ASCII.GetString(bytes).Trim('\0', ' ', '\r', '\n');
                LastRaw = raw;
                return TryParseAsciiFrame(raw, out value, out unit);
            }
            case GaugeProtocol.AsciiBoth:
            {
                var bytes = Exchange(Encoding.ASCII.GetBytes($":{AddrHex}0188"), 22, 420);
                raw = Encoding.ASCII.GetString(bytes).Trim('\0', ' ', '\r', '\n');
                LastRaw = raw;
                var head = raw.Length >= 12 ? raw[..12] : raw;
                return TryParseAsciiFrame(head, out value, out unit);
            }
            case GaugeProtocol.Modbus03:
            {
                var frame = BuildModbusRead(_address, _modbusReg, 2);
                var bytes = Exchange(frame, 9, 380);
                raw = bytes.Length == 0 ? "" : BitConverter.ToString(bytes).Replace("-", " ");
                LastRaw = raw;
                return TryParseModbus(bytes, out value);
            }
            default:
                return false;
        }
    }

    /// <summary>发送请求并等够 expectBytes 字节（或超时）。</summary>
    private byte[] Exchange(byte[] request, int expectBytes, int timeoutMs)
    {
        var port = _port!;
        try { port.DiscardInBuffer(); } catch { }
        port.Write(request, 0, request.Length);

        var sw = Stopwatch.StartNew();
        var buf = new List<byte>(expectBytes + 8);
        var tmp = new byte[256];
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var n = port.BytesToRead;
            if (n > 0)
            {
                var got = port.Read(tmp, 0, Math.Min(n, tmp.Length));
                for (var i = 0; i < got; i++) buf.Add(tmp[i]);
                if (buf.Count >= expectBytes) break;
            }
            else
            {
                Thread.Sleep(1);
            }
        }

        // 清掉可能粘在后面的多余字节，避免污染下一帧
        try { if (port.BytesToRead > 0) port.DiscardInBuffer(); } catch { }
        return buf.ToArray();
    }

    // ─── 解析 ───────────────────────────────────────────────────────────────

    /// <summary>方法四：":010583XXXXXXXX"，XXXXXXXX 为 IEEE754 单精度 4 字节的 hex 文本。</summary>
    private static bool TryParseFloatFrame(string raw, out double value)
    {
        value = double.NaN;
        if (raw.Length < 12) return false;
        var tail = raw[^8..];
        if (!Regex.IsMatch(tail, "^[0-9A-Fa-f]{8}$")) return false;

        byte[] b;
        try { b = Convert.FromHexString(tail); }
        catch { return false; }

        var big = BinaryPrimitives.ReadSingleBigEndian(b);
        var little = BinaryPrimitives.ReadSingleLittleEndian(b);
        if (Plausible(big)) { value = big; return true; }
        if (Plausible(little)) { value = little; return true; }
        return false;
    }

    /// <summary>方法一/二：ASCII 压力串，如 "+0.00000MPaG"（末尾 G/D/A 是表压/差压/绝压）。</summary>
    private static bool TryParseAsciiFrame(string raw, out double value, out string unit)
    {
        value = double.NaN;
        unit = "MPa";
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var m = Regex.Match(raw, @"([+-]?\d+(?:\.\d+)?)\s*([A-Za-z]+)");
        if (!m.Success) return false;
        if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return false;
        unit = NormalizeUnit(m.Groups[2].Value);
        return true;
    }

    private static string NormalizeUnit(string u)
    {
        if (u.Contains("kPa", StringComparison.OrdinalIgnoreCase)) return "kPa";
        if (u.Contains("MPa", StringComparison.OrdinalIgnoreCase)) return "MPa";
        if (u.Contains("Pa", StringComparison.OrdinalIgnoreCase)) return "Pa";
        if (u.Contains("bar", StringComparison.OrdinalIgnoreCase)) return "bar";
        if (u.Contains("psi", StringComparison.OrdinalIgnoreCase)) return "psi";
        return u;
    }

    private static bool TryParseModbus(byte[] bytes, out double value)
    {
        value = double.NaN;
        if (bytes.Length < 7) return false;
        if (bytes[1] != 0x03) return false;

        var byteCount = bytes[2];
        if (byteCount < 4 || bytes.Length < 3 + byteCount + 2) return false;

        var crc = Crc16(bytes, 3 + byteCount);
        if (bytes[3 + byteCount] != (byte)(crc & 0xFF) || bytes[4 + byteCount] != (byte)(crc >> 8))
            return false;

        var b = bytes.AsSpan(3, 4);
        // 浮点字节序：ABCD（大端）/ CDAB（字交换）/ DCBA（小端）都试，取合理值
        var abcd = BinaryPrimitives.ReadSingleBigEndian(b);
        var cdab = BinaryPrimitives.ReadSingleBigEndian(new byte[] { b[2], b[3], b[0], b[1] });
        var dcba = BinaryPrimitives.ReadSingleBigEndian(new byte[] { b[3], b[2], b[1], b[0] });
        if (Plausible(abcd)) { value = abcd; return true; }
        if (Plausible(cdab)) { value = cdab; return true; }
        if (Plausible(dcba)) { value = dcba; return true; }
        return false;
    }

    private static bool Plausible(double v) =>
        !double.IsNaN(v) && !double.IsInfinity(v) && Math.Abs(v) <= 1e7;

    private static string DisplayRaw(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "无响应";
        return raw.Length > 40 ? raw[..40] + "…" : raw;
    }

    // ─── 单位换算（压力表回包单位 → 界面显示单位） ────────────────────────────

    public static double ConvertPressure(double value, string fromUnit, string toUnit)
    {
        if (string.IsNullOrWhiteSpace(fromUnit) || string.IsNullOrWhiteSpace(toUnit)) return value;
        if (string.Equals(fromUnit, toUnit, StringComparison.OrdinalIgnoreCase)) return value;
        var pa = ToPa(value, fromUnit);
        if (double.IsNaN(pa)) return value;
        return FromPa(pa, toUnit);
    }

    private static double ToPa(double v, string unit) => unit.ToLowerInvariant() switch
    {
        "pa" => v,
        "kpa" => v * 1e3,
        "mpa" => v * 1e6,
        "bar" => v * 1e5,
        "psi" => v * 6894.757,
        _ => double.NaN,
    };

    private static double FromPa(double pa, string unit) => unit.ToLowerInvariant() switch
    {
        "pa" => pa,
        "kpa" => pa / 1e3,
        "mpa" => pa / 1e6,
        "bar" => pa / 1e5,
        "psi" => pa / 6894.757,
        _ => pa,
    };

    // ─── MODBUS 帧 / CRC ────────────────────────────────────────────────────

    private static byte[] BuildModbusRead(int addr, int reg, int count)
    {
        var data = new byte[]
        {
            (byte)addr, 0x03,
            (byte)(reg >> 8), (byte)(reg & 0xFF),
            (byte)(count >> 8), (byte)(count & 0xFF),
        };
        var crc = Crc16(data, data.Length);
        return data.Concat(new[] { (byte)(crc & 0xFF), (byte)(crc >> 8) }).ToArray();
    }

    private static ushort Crc16(byte[] data, int length)
    {
        ushort crc = 0xFFFF;
        for (var i = 0; i < length; i++)
        {
            crc ^= data[i];
            for (var bit = 0; bit < 8; bit++)
                crc = (ushort)((crc & 1) != 0 ? (crc >> 1) ^ 0xA001 : crc >> 1);
        }
        return crc;
    }

    // ─── 辅助 ───────────────────────────────────────────────────────────────

    private static string NormalizePortName(string? port)
    {
        var p = (port ?? "").Trim();
        if (p.Length == 0) return "COM1";
        // 现场有时只填数字：3 → COM3
        if (int.TryParse(p, out var n) && n > 0) return "COM" + n.ToString(CultureInfo.InvariantCulture);
        return p.ToUpperInvariant();
    }

    private static Parity ParseParity(string value) => value.ToUpperInvariant() switch
    {
        "O" or "ODD" => Parity.Odd,
        "E" or "EVEN" => Parity.Even,
        "M" or "MARK" => Parity.Mark,
        "S" or "SPACE" => Parity.Space,
        _ => Parity.None,
    };

    public void Close()
    {
        lock (_gate) CloseCore();
    }

    public void Dispose() => Close();
}
