using Microsoft.Win32;
using Serilog;
using System;
using System.Collections.Generic;
using System.Linq;

namespace TestingSoftware.Services
{
    /// <summary>
    /// IO 模块串口挑选：默认取列表第一个端口很容易拿到蓝牙虚拟串口（BthModem），
    /// 这种端口在对方没连上时 Open 会成功，但一写就阻塞到 WriteTimeout 抛 "The write timed out"。
    /// 这里按注册表 DEVICEMAP\SERIALCOMM 的驱动设备名区分 USB 转串口和蓝牙/内置串口。
    /// </summary>
    public static class SerialPortScanner
    {
        /// <summary>USB 转串口驱动常用的设备名前缀（CH340=VCP、CP210x=Silabser、FTDI/CDC=USBSER、Prolific 等）。</summary>
        private static readonly string[] UsbSerialTokens = { "VCP", "SILABSER", "USBSER", "FTDIBUS", "QTECG", "PROLIFIC", "CH34" };

        /// <summary>
        /// 从候选端口里挑一个最像 USB 转串口的；一个都不像时返回 null，由调用方回退到第一个。
        /// </summary>
        public static string? PickPreferred(IEnumerable<string> ports)
        {
            try
            {
                var map = ReadDeviceMap();
                string? best = null;
                int bestScore = int.MinValue;

                foreach (string port in ports)
                {
                    if (string.IsNullOrWhiteSpace(port)) continue;

                    map.TryGetValue(port.Trim(), out string? device);
                    int score = Score(device);

                    // 同分时保持列表原有顺序（先出现者优先）
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = port;
                    }
                }

                if (best != null && bestScore > 0)
                {
                    map.TryGetValue(best, out string? dev);
                    Log.Information("IO 串口自动选择 {Port}（设备 {Device}，得分 {Score}）", best, dev ?? "未知", bestScore);
                    return best;
                }

                Log.Debug("IO 串口自动挑选：没有识别到 USB 转串口，回退到列表第一个端口");
                return null;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "IO 串口自动挑选失败，回退到列表第一个端口");
                return null;
            }
        }

        /// <summary>设备名打分：USB 转串口 +2，蓝牙 -3，主板自带串口 0，未知 0。</summary>
        private static int Score(string? device)
        {
            if (string.IsNullOrEmpty(device)) return 0;

            string upper = device.ToUpperInvariant();
            if (upper.Contains("BTHMODEM") || upper.Contains("BTHENUM")) return -3;
            if (UsbSerialTokens.Any(token => upper.Contains(token))) return 2;
            return 0;
        }

        /// <summary>读 HKLM\HARDWARE\DEVICEMAP\SERIALCOMM：值名是驱动设备路径，值是 COMx。</summary>
        private static Dictionary<string, string> ReadDeviceMap()
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
            if (key == null) return result;

            foreach (string valueName in key.GetValueNames())
            {
                if (key.GetValue(valueName) is string com && !string.IsNullOrWhiteSpace(com))
                {
                    result[com.Trim()] = valueName;
                }
            }

            return result;
        }
    }
}
