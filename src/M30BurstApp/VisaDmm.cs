using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using Ivi.Visa.Interop;

namespace M30BurstApp;

/// <summary>
/// 34461 万用表（Keysight 34461A / 同系列 VISA 仪器），和主程序同一套方法：
///   · NI-VISA COM（Ivi.Visa.Interop）打开资源，地址支持 GPIB（GPIB0::22::INSTR）和 USB（USB0::0x2A8D::0x1301::...::INSTR）
///   · 配置：CONF:VOLT（Channel 为空）或 CONF:VOLT (@201)（带扫描卡时，和主程序 Command.ini 一致）
///   · 读数：READ?（可在界面改，比如 MEAS:VOLT:DC?）
/// 返回单位 V，界面按 mV 显示（×1000）。
/// </summary>
public sealed class VisaDmm : IDisposable
{
    private readonly string _address;
    private readonly string _channel;
    private readonly string _readCommand;
    private readonly double _nplc;
    private readonly int _timeoutMs;
    private readonly object _gate = new();
    private ResourceManager? _rm;
    private FormattedIO488? _io;

    public string Idn { get; private set; } = "";

    public VisaDmm(string address, string channel, string readCommand, double nplc, int timeoutMs)
    {
        _address = (address ?? "").Trim();
        _channel = (channel ?? "").Trim();
        _readCommand = string.IsNullOrWhiteSpace(readCommand) ? "READ?" : readCommand.Trim();
        _nplc = nplc;
        _timeoutMs = timeoutMs > 0 ? timeoutMs : 5000;
    }

    public void Open()
    {
        lock (_gate)
        {
            if (_io is not null) return;
            if (string.IsNullOrWhiteSpace(_address))
                throw new InvalidOperationException("未填写 34461 的 VISA 地址（GPIB0::22::INSTR 或 USB0::...::INSTR）");

            _rm = new ResourceManager();
            try
            {
                var session = (IMessage)_rm.Open(_address, AccessMode.NO_LOCK, 2000, string.Empty);
                session.Timeout = _timeoutMs;
                _io = new FormattedIO488 { IO = session };
            }
            catch (Exception ex)
            {
                _io = null;
                _rm = null;
                throw new InvalidOperationException(
                    $"34461 打不开（VISA 地址 {_address}）：确认地址正确、仪器已上电、NI-VISA 已安装。{ex.Message}", ex);
            }

            try { _io.WriteString("*CLS", true); } catch { }
            try { Idn = QueryCore("*IDN?"); } catch { Idn = ""; }
        }
    }

    /// <summary>配置直流电压档；Channel 为空走单机 CONF:VOLT，填了通道号走 CONF:VOLT (@xxx)。</summary>
    public void ConfigureVoltage()
    {
        lock (_gate)
        {
            if (_io is null) throw new InvalidOperationException("34461 未打开");
            var cmd = string.IsNullOrWhiteSpace(_channel) ? "CONF:VOLT" : $"CONF:VOLT (@{_channel})";
            _io.WriteString(cmd, true);
            if (_nplc > 0)
                _io.WriteString($"SENS:VOLT:NPLC {_nplc.ToString("G4", CultureInfo.InvariantCulture)}", true);
        }
    }

    /// <summary>发读数指令（默认 READ?）并解析返回电压（V）。</summary>
    public double ReadVoltage()
    {
        lock (_gate)
        {
            if (_io is null) throw new InvalidOperationException("34461 未打开");
            _io.WriteString(_readCommand, true);
            var reply = (_io.ReadString() ?? "").Trim();
            var m = Regex.Match(reply, @"[-+]?(?:\d+(?:\.\d*)?|\.\d+)(?:[Ee][-+]?\d+)?");
            if (!m.Success || !double.TryParse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                throw new InvalidOperationException($"34461 返回值无法解析：{reply}");
            return v;
        }
    }

    private string QueryCore(string command)
    {
        _io!.WriteString(command, true);
        return (_io.ReadString() ?? "").Trim();
    }

    /// <summary>枚举当前 VISA 资源（GPIB + USB），供界面「扫描 VISA」用；无 NI-VISA 时返回空。</summary>
    public static string[] ScanResources()
    {
        var list = new List<string>();
        try
        {
            var rm = new ResourceManager();
            foreach (var pattern in new[] { "GPIB?*INSTR", "USB?*INSTR" })
            {
                try
                {
                    var arr = rm.FindRsrc(pattern);
                    if (arr is not Array a) continue;
                    foreach (var item in a)
                    {
                        var s = Convert.ToString(item)?.Trim();
                        if (!string.IsNullOrWhiteSpace(s) && !list.Contains(s)) list.Add(s);
                    }
                }
                catch
                {
                    // 某种总线枚举失败不影响另一种
                }
            }
        }
        catch
        {
            // NI-VISA 未安装 / COM 未注册：静默返回空，仍可手填地址
        }
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list.ToArray();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            try { _io?.IO?.Close(); } catch { }
            _io = null;
            _rm = null;
        }
    }
}
