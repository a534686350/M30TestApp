using System;
using System.Collections.Generic;
using System.IO.Ports;
using M30TestApp.Core.Common;
using M30TestApp.Core.Config;

namespace M30TestApp.Core.Devices.Hw;

/// <summary>
/// 同一个 COM 口全局只保留一个 <see cref="SerialPort"/> 实例（引用计数）。
///
/// 现场症状：电路板自动测试一开始就报「串口冲突 / 拒绝访问」，
/// 退回老版本又正常。根因是「电路板（通道切换）」和「采集卡（DAC）」在
/// 现场接在同一块 USB 转串口板的同一个 COM 口上 —— 两个设备各自 new 一个
/// <see cref="SerialPort"/> 去 Open，第二个必然抛
/// <c>UnauthorizedAccessException: Access to the port 'COMx' is denied</c>。
///
/// 老版本没有设备预检窗口，不会把两块板依次打开，所以「没事」；
/// 现在预检、初始化、手动调试都会主动 Open，冲突就暴露出来了。
///
/// 这里按端口名做共享：谁先 Open 谁真正建实例，后来者复用同一个对象，
/// 引用计数归零时才 Close + Dispose。这样无论打开顺序如何都不会再冲突，
/// 且两套指令仍走同一个物理串口（现场本来就是一个口）。
/// </summary>
internal static class SharedSerialPort
{
    private sealed class Entry
    {
        public SerialPort Port = null!;
        public int RefCount;
    }

    private static readonly Dictionary<string, Entry> Pool = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    /// <summary>取端口实例：已打开则复用并计数 +1，否则新建并 Open。</summary>
    public static SerialPort Acquire(DeviceProfile profile, int readTimeoutMs = 2000)
    {
        var key = KeyOf(profile);
        lock (Gate)
        {
            if (Pool.TryGetValue(key, out var existing))
            {
                if (existing.Port.IsOpen)
                {
                    existing.RefCount++;
                    return existing.Port;
                }

                // 端口被外部异常关闭（拔线/驱动重载）：丢掉重建
                try { existing.Port.Dispose(); } catch { /* 已坏 */ }
                Pool.Remove(key);
            }

            var port = new SerialPort(
                profile.Address,
                profile.Baud,
                SerialHelpers.ParseParity(profile.Parity),
                profile.DataBits,
                SerialHelpers.ParseStopBits(profile.StopBits))
            {
                ReadTimeout = readTimeoutMs,
                WriteTimeout = 2000,
                DtrEnable = true,
                RtsEnable = true
            };

            port.Open();   // 打不开直接抛，由上层转成人话
            Pool[key] = new Entry { Port = port, RefCount = 1 };
            return port;
        }
    }

    /// <summary>归还端口：计数 -1，最后一个归还者才真正关闭。</summary>
    public static void Release(SerialPort? port)
    {
        if (port is null) return;

        lock (Gate)
        {
            string? key = null;
            foreach (var kv in Pool)
            {
                if (ReferenceEquals(kv.Value.Port, port)) { key = kv.Key; break; }
            }

            if (key is null)
            {
                // 不是池里的对象（老实例/外部创建），直接销毁
                try { port.Dispose(); } catch { /* 忽略 */ }
                return;
            }

            var entry = Pool[key];
            entry.RefCount--;
            if (entry.RefCount > 0) return;

            Pool.Remove(key);
            try { if (entry.Port.IsOpen) entry.Port.Close(); } catch { /* 忽略 */ }
            try { entry.Port.Dispose(); } catch { /* 忽略 */ }
        }
    }

    /// <summary>按端口名做键 —— 同口不同参数在物理上不可能共存，一律共用先打开的那个。</summary>
    private static string KeyOf(DeviceProfile p) => p.Address.Trim().ToUpperInvariant();

    /// <summary>参数与已打开实例不一致时记一条警告（不阻断，现场同口基本同参数）。</summary>
    public static void WarnIfMismatch(DeviceProfile profile, SerialPort port)
    {
        if (!string.Equals(profile.Address.Trim(), port.PortName, StringComparison.OrdinalIgnoreCase) ||
            profile.Baud != port.BaudRate)
        {
            AppLog.Warn("Serial",
                $"串口 {profile.Address} 已被其它设备以 {port.BaudRate} 打开，" +
                $"本次配置为 {profile.Baud} —— 共用已有实例（同口不能两套参数）");
        }
    }
}
