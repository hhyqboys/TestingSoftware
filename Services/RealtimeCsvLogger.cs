// <copyright file=RealtimeCsvLogger company="Sumarte Technology">
// Copyright (c) 2026 All Rights Reserved
// </copyright>
// <summary>
// 实时监控数据落盘：按蓝牙地址 + SN 命名，逐帧毫秒级追加 CSV。
// 写文件全部在后台定时线程完成，采集侧只做入队，不阻塞接收帧与界面刷新。
// </summary>
using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace TestingSoftware.Services
{
    /// <summary>
    /// 实时数据 CSV 记录器（异步落盘）。
    /// 文件名 <c>RT_{MAC}_{SN}_{yyyyMMdd_HHmmss}.csv</c>，保存在
    /// <c>%LOCALAPPDATA%\TestingSoftware\RealtimeCsv</c>。
    /// </summary>
    public class RealtimeCsvLogger : IDisposable
    {
        /// <summary>表头：事件列为“开始测试/测试成功/测试失败”，数据行只填测量值。</summary>
        private const string Header =
            "时间,时间戳(ms),蓝牙地址,SN,事件,详情,帧号,母线电流(A),转速(RPM),电机温度(℃),故障码,历史故障码,Iq(A),Id(A),相电流(A),MCU温度(℃),母线电压(V),电机状态,档位";

        /// <summary>刷盘周期（毫秒）：兼顾数据落盘及时性与磁盘压力。</summary>
        private const int FlushIntervalMs = 500;

        /// <summary>队列上限：写盘受阻（文件被占用等）时丢弃新数据，防止内存无限增长。</summary>
        private const int MaxQueueLength = 20000;

        private sealed class CsvContext
        {
            public CsvContext(string mac, string sn)
            {
                Mac = mac;
                Sn = sn;
            }

            public string Mac { get; }

            public string Sn { get; }
        }

        private sealed class CsvEntry
        {
            public CsvEntry(CsvContext context, string line)
            {
                Context = context;
                Line = line;
            }

            public CsvContext Context { get; }

            public string Line { get; }
        }

        private readonly ConcurrentQueue<CsvEntry> _queue = new ConcurrentQueue<CsvEntry>();
        private readonly object _ioLock = new object();

        /// <summary>当前记录上下文；采集线程只读该引用，换 SN 时整体替换。</summary>
        private volatile CsvContext _context = new CsvContext(string.Empty, string.Empty);

        private Timer? _pumpTimer;

        private StreamWriter? _writer;
        private string _filePath = string.Empty;
        private string _openMac = string.Empty;
        private string _openSn = string.Empty;
        private bool _disposed;

        public RealtimeCsvLogger()
        {
            _pumpTimer = new Timer(_ => Pump(), null, FlushIntervalMs, FlushIntervalMs);
        }

        /// <summary>当前文件名（尚未创建时为空串）。</summary>
        public string CurrentFilePath
        {
            get
            {
                lock (_ioLock) return _filePath;
            }
        }

        /// <summary>
        /// 设置记录上下文（MAC + SN）；任一变化，后续数据写入新文件。
        /// 同一台设备的多次测试会因启动时间不同而各自成文件。
        /// </summary>
        public void SetContext(string bluetoothAddress, string sn)
        {
            string mac = NormalizeMac(bluetoothAddress);
            string snText = (sn ?? string.Empty).Trim();

            CsvContext current = _context;
            if (mac == current.Mac && snText == current.Sn) return;

            _context = new CsvContext(mac, snText);
        }

        /// <summary>
        /// 追加一帧实时数据：仅拼字符串入队，文件写入由后台线程完成（不阻塞采集与 UI）。
        /// </summary>
        public void Append(
            long frameIndex,
            double busCurrent,
            double motorSpeed,
            double motorTemperature,
            uint faultCode,
            uint historicalFaultCode,
            double iqCurrent,
            double idCurrent,
            double phaseCurrent,
            double mcuTemperature,
            double busVoltage,
            string? motorState = null,
            string? gearState = null)
        {
            if (_disposed) return;

            CsvContext context = _context;
            if (context.Mac.Length == 0 && context.Sn.Length == 0) return;

            // 磁盘跟不上时宁可丢数据，也不让队列与采集线程失控
            if (_queue.Count >= MaxQueueLength) return;

            try
            {
                StringBuilder line = new StringBuilder(160);
                AppendPrefix(line, context, string.Empty, string.Empty);
                line.Append(',')
                    .Append(frameIndex).Append(',')
                    .Append(Format(busCurrent, "F2")).Append(',')
                    .Append(Format(motorSpeed, "F0")).Append(',')
                    .Append(Format(motorTemperature, "F1")).Append(',')
                    .Append($"0x{faultCode:X4}").Append(',')
                    .Append($"0x{historicalFaultCode:X4}").Append(',')
                    .Append(Format(iqCurrent, "F2")).Append(',')
                    .Append(Format(idCurrent, "F2")).Append(',')
                    .Append(Format(phaseCurrent, "F2")).Append(',')
                    .Append(Format(mcuTemperature, "F1")).Append(',')
                    .Append(Format(busVoltage, "F1")).Append(',')
                    .Append(Escape(motorState ?? string.Empty)).Append(',')
                    .Append(Escape(gearState ?? string.Empty));

                _queue.Enqueue(new CsvEntry(context, line.ToString()));
            }
            catch (Exception)
            {
                // 拼串失败不能影响实时监控主流程
            }
        }

        /// <summary>
        /// 追加一条流程事件（开始测试 / 测试成功 / 测试失败），测量列留空。
        /// </summary>
        public void AppendEvent(string eventName, string detail)
        {
            if (_disposed) return;

            CsvContext context = _context;
            if (context.Mac.Length == 0 && context.Sn.Length == 0) return;

            try
            {
                StringBuilder line = new StringBuilder(160);
                AppendPrefix(line, context, eventName ?? string.Empty, detail ?? string.Empty);
                _queue.Enqueue(new CsvEntry(context, line.ToString()));
            }
            catch (Exception)
            {
                // 忽略
            }
        }

        /// <summary>立即排空队列并刷盘（测试结束 / 退出前调用）。</summary>
        public void Flush()
        {
            Pump();
        }

        /// <summary>关闭当前文件（换 SN / 退出时用）。</summary>
        public void Close()
        {
            lock (_ioLock)
            {
                CloseWriterLocked();
            }
        }

        private static void AppendPrefix(StringBuilder line, CsvContext context, string eventName, string detail)
        {
            string time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
            long stamp = DateTimeOffset.Now.ToUnixTimeMilliseconds();

            line.Append(time).Append(',')
                .Append(stamp).Append(',')
                .Append(Escape(context.Mac)).Append(',')
                .Append(Escape(context.Sn)).Append(',')
                .Append(Escape(eventName)).Append(',')
                .Append(Escape(detail));
        }

        /// <summary>后台写盘：一次排空队列，按上下文自动切文件。</summary>
        private void Pump()
        {
            if (_disposed || _queue.IsEmpty) return;

            lock (_ioLock)
            {
                StringBuilder batch = new StringBuilder(4096);
                try
                {
                    while (_queue.TryDequeue(out CsvEntry? entry) && entry != null)
                    {
                        EnsureWriterLocked(entry.Context);
                        batch.AppendLine(entry.Line);
                    }

                    if (_writer != null && batch.Length > 0)
                    {
                        _writer.Write(batch.ToString());
                        _writer.Flush();
                    }
                }
                catch (Exception)
                {
                    // 文件被占用 / 磁盘异常：丢弃本批，下次重新打开，绝不影响采集
                    CloseWriterLocked();
                }
            }
        }

        private void EnsureWriterLocked(CsvContext context)
        {
            if (_writer != null && context.Mac == _openMac && context.Sn == _openSn) return;

            CloseWriterLocked();

            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TestingSoftware",
                "RealtimeCsv");
            Directory.CreateDirectory(dir);

            string macPart = Sanitize(context.Mac.Length > 0 ? context.Mac.Replace(":", string.Empty) : "NO_MAC");
            string snPart = Sanitize(context.Sn.Length > 0 ? context.Sn : "NO_SN");
            string name = $"RT_{macPart}_{snPart}_{DateTime.Now:yyyyMMdd_HHmmss}.csv";

            _filePath = Path.Combine(dir, name);
            _openMac = context.Mac;
            _openSn = context.Sn;

            bool isNew = !File.Exists(_filePath);
            FileStream stream = new FileStream(_filePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            _writer = new StreamWriter(stream, new UTF8Encoding(true));

            if (isNew)
            {
                _writer.WriteLine(Header);
            }
        }

        private void CloseWriterLocked()
        {
            if (_writer == null) return;

            try
            {
                _writer.Flush();
                _writer.Dispose();
            }
            catch (Exception)
            {
                // 关闭失败忽略：文件可能被 Excel 打开
            }
            finally
            {
                _writer = null;
                _openMac = string.Empty;
                _openSn = string.Empty;
            }
        }

        /// <summary>MAC 统一成 AA:BB:CC:DD:EE:FF（输入为 12 位十六进制时自动补冒号）。</summary>
        private static string NormalizeMac(string address)
        {
            string text = (address ?? string.Empty).Trim().ToUpperInvariant().Replace("-", string.Empty);
            string hex = text.Replace(":", string.Empty);
            if (hex.Length == 12 && IsHex(hex))
            {
                StringBuilder sb = new StringBuilder(17);
                for (int i = 0; i < 12; i += 2)
                {
                    if (i > 0) sb.Append(':');
                    sb.Append(hex, i, 2);
                }

                return sb.ToString();
            }

            return text;
        }

        private static bool IsHex(string text)
        {
            foreach (char c in text)
            {
                bool ok = (c >= '0' && c <= '9') || (c >= 'A' && c <= 'F');
                if (!ok) return false;
            }

            return true;
        }

        /// <summary>文件名里不能出现 : / \ 等字符。</summary>
        private static string Sanitize(string text)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            StringBuilder sb = new StringBuilder(text.Length);
            foreach (char c in text)
            {
                sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
            }

            string result = sb.ToString().Replace(':', '_');
            return result.Length == 0 ? "NA" : result;
        }

        private static string Escape(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            if (value.IndexOfAny(new[] { ',', '"' }) >= 0)
            {
                return "\"" + value.Replace("\"", "\"\"") + "\"";
            }

            return value;
        }

        private static string Format(double value, string format)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return string.Empty;
            return value.ToString(format, CultureInfo.InvariantCulture);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _pumpTimer?.Dispose();
            _pumpTimer = null;

            // 退出前把剩余队列落盘
            lock (_ioLock)
            {
                if (!_queue.IsEmpty)
                {
                    StringBuilder batch = new StringBuilder(4096);
                    try
                    {
                        while (_queue.TryDequeue(out CsvEntry? entry) && entry != null)
                        {
                            EnsureWriterLocked(entry.Context);
                            batch.AppendLine(entry.Line);
                        }

                        if (_writer != null && batch.Length > 0)
                        {
                            _writer.Write(batch.ToString());
                        }
                    }
                    catch (Exception)
                    {
                        // 忽略
                    }
                }

                CloseWriterLocked();
            }
        }
    }
}
