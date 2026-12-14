// <copyright file=McuSecurityService company="Sumarte Technology">
// Copyright (c) 2024 All Rights Reserved
// </copyright>
// <author>jack.liu@sumarte.com</author>
// <date>2026/8/26 10:03:10</date>
// <summary></summary>
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using TestingSoftware.Protocols.Diag;
using TestingSoftware.Protocols;
using TestingSoftware.Utilities;
using System.Windows;
using Serilog;

namespace TestingSoftware.Services
{
    /// <summary>
    /// Provides methods to unlock the MCU using UDS Security Access (Service 0x27).
    /// </summary>
    public class McuSecurityService
    {
        private readonly UdsService _uds;

        public const UInt16 DID_MCU_DIAG_LEVEL = 0xF186;
        public const UInt16 DID_MCU_DIAG_SESSION = 0xF189;

        /// <summary>
        /// Initializes a new instance of the <see cref="McuSecurityService"/> class.
        /// </summary>
        /// <param name="uds">The UDS service instance used for communication.</param>
        public McuSecurityService(UdsService uds)
        {
            _uds = uds ?? throw new ArgumentNullException(nameof(uds));
        }

        /// <summary>22 F1 86 读取诊断等级的最大尝试次数（首次 + 失败重试 2 次）。</summary>
        private const int DiagLevelReadAttempts = 3;

        /// <summary>读取诊断等级失败后的重试间隔（毫秒）。</summary>
        private const int DiagLevelRetryDelayMs = 120;

        /// <summary>
        /// 单次读取诊断等级（22 F1 86）。
        /// </summary>
        /// <returns>ok=false：本次通讯失败（无应答 / 应答过短 / 异常）；ok=true：level 为解析结果（解析异常按 0 处理）。</returns>
        private async Task<(bool ok, int level)> TryReadMcuLevelAsync()
        {
            try
            {
                Service22 service22 = new Service22();
                service22.Id = DID_MCU_DIAG_LEVEL;
                Pdu? pdu = await _uds.Request(service22.BuildRequest());
                if (pdu?.Data == null || pdu.Data.Length < 4)
                {
                    return (false, -1);
                }

                int level = 0;
                try
                {
                    using (var reader = new BinaryReader(new MemoryStream(pdu.Data)))
                    {
                        reader.BaseStream.Seek(3, SeekOrigin.Begin); // Skip SID + DID (3 bytes)
                        level = reader.ReadByte();
                    }
                }
                catch
                {
                    level = 0;
                }
                return (true, level);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "读取诊断等级 22 F1 86 异常");
                return (false, -1);
            }
        }

        /// <summary>
        /// 读取诊断等级，失败后重试 2 次（共 3 次尝试）。
        /// </summary>
        /// <returns>ok=false：3 次尝试均失败。</returns>
        private async Task<(bool ok, int level)> ReadMcuLevelWithRetryAsync()
        {
            for (int attempt = 1; attempt <= DiagLevelReadAttempts; attempt++)
            {
                var read = await TryReadMcuLevelAsync();
                if (read.ok)
                {
                    return read;
                }

                if (attempt < DiagLevelReadAttempts)
                {
                    Log.Warning($"读取诊断等级 22 F1 86 失败(第{attempt}次)，{DiagLevelRetryDelayMs}ms 后重试");
                    try
                    {
                        await Task.Delay(DiagLevelRetryDelayMs);
                    }
                    catch
                    {
                        // 延时被取消不影响重试判定
                    }
                }
            }

            return (false, -1);
        }

        /// <summary>
        /// Get the diagnostic security level
        /// </summary>
        /// <returns>The security level (e.g., 1 = unlocked, 0 or other = locked).</returns>
        private async Task<int> GetMcuLevel()
        {
            var read = await ReadMcuLevelWithRetryAsync();
            if (!read.ok)
            {
                Log.Warning($"读取诊断等级 22 F1 86 重试 {DiagLevelReadAttempts} 次仍失败");
                throw new Exception("通讯失败");
            }
            return read.level;
        }

        /// <summary>
        /// Get the diagnostic security level
        /// </summary>
        /// <returns>The security level (e.g., 1 = unlocked, 0 or other = locked).</returns>
        private async Task<int> GetMcuLevelNoPop()
        {
            // 与 GetMcuLevel 同一套重试策略，只是失败时不抛异常，按“读不到”返回 -1
            var read = await ReadMcuLevelWithRetryAsync();
            if (read.ok)
            {
                return read.level;
            }

            Log.Debug($"读取诊断等级 22 F1 86 重试 {DiagLevelReadAttempts} 次仍失败（按未解锁处理）");
            return -1;
        }

        /// <summary>
        /// Get MCU diagnostic session via UDS 22 service
        /// </summary>
        /// <returns></returns>
        private async Task<int> GetMcuSession()
        {
            int result = -1;

            // Project code.
            Service22 service22 = new Service22();
            service22.Id = DID_MCU_DIAG_SESSION;
            Pdu? pdu = await _uds.Request(service22.BuildRequest());
            if (pdu != null && pdu.Data != null)
            {
                try
                {
                    using (BinaryReader reader = new BinaryReader(new MemoryStream(pdu.Data)))
                    {
                        reader.BaseStream.Seek(3, SeekOrigin.Begin);
                        result = reader.ReadByte();
                    }
                }
                catch { }
            }

            return result;
        }

        /// <summary>
        /// Unlocks the MCU by entering extended session and performing Security Access (Level 1).
        /// If already unlocked, this method returns immediately.
        /// </summary>
        /// <returns>True if unlocked successfully; otherwise false.</returns>
        public async Task<bool> CheckUnlockMCUAsync()
        {
            int level = await GetMcuLevel();
            int result = 0;
            do
            {
                if (level != 1)
                {
                    Pdu request;
                    Pdu? response;
                    // Try to request a new seed.
                    Service27 service27 = new Service27();
                    service27.Subfunc = 0x01;
                    request = service27.BuildRequest();
                    response = await _uds.Request(request);
                    if (response == null || (result = service27.ParseResponse(response)) != 0 || service27.Seed == null)
                    {
                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            Log.Error("Failed to obtain the seed");
                        });
                        result = -1;
                        break;
                    }
                    service27.Key = UdsSecurityAccess.GenerateKey(service27.Seed, 0);
                    service27.Subfunc = 0x02;
                    request = service27.BuildRequest();
                    response = await _uds.Request(request);
                    if (response == null || (result = service27.ParseResponse(response)) != 0)
                    {
                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            Log.Error("Security Unlock Failed");
                        });
                        result = -1;
                        break;
                    }
                }
                return true;
            } while (false);
            return false;
        }


        /// <summary>
        /// Unlocks the MCU by entering extended session and performing Security Access (Level 1).
        /// If already unlocked, this method returns immediately.
        /// </summary>
        /// <returns>True if unlocked successfully; otherwise false.</returns>
        public async Task<bool> UnlockMCUAsync()
        {

            int result = 0;
            do
            {

                if (!_uds.Running)
                {
                    await _uds.StartAsync();
                }
                Pdu request;
                Pdu? response;


                Service10 service10 = new Service10();
                service10.Subfunc = Service10.EXTENDED_DIAG_SESSION;
                request = service10.BuildRequest();
                response = await _uds.Request(request);
                if (response == null || (result = service10.ParseResponse(response)) != 0)
                {
                    result = -1;
                    break;
                }
                // Try to request a new seed.
                Service27 service27 = new Service27();
                service27.Subfunc = 0x01;
                request = service27.BuildRequest();
                response = await _uds.Request(request);
                if (response == null || (result = service27.ParseResponse(response)) != 0 || service27.Seed == null)
                {
                    Application.Current.Dispatcher.Invoke(() =>
                    {
                        Log.Error("Failed to obtain the seed");
                    });
                    result = -1;
                    break;
                }
                service27.Key = UdsSecurityAccess.GenerateKey(service27.Seed, 0);
                service27.Subfunc = 0x02;
                request = service27.BuildRequest();
                response = await _uds.Request(request);
                if (response == null || (result = service27.ParseResponse(response)) != 0)
                {
                    Application.Current.Dispatcher.Invoke(() =>
                    {
                        Log.Error("Security Unlock Failed");
                    });
                    result = -1;
                    break;
                }
                return true;
            } while (false);
            return false;
        }
        /// <summary>
        /// Unlocks the MCU by entering extended session and performing Security Access (Level 1).
        /// If already unlocked, this method returns immediately.
        /// </summary>
        /// <returns>True if unlocked successfully; otherwise false.</returns>
        public async Task<bool> UnlockLicenseMCUAsync()
        {

            do
            {

                if (!_uds.Running)
                {
                    await _uds.StartAsync();
                }
                int result = 0;
                Pdu request;
                Pdu? response;

                int session = await GetMcuSession();
                if (session < 0)
                    break;

                if (session != 0x03)
                {
                    Service10 service10 = new Service10();
                    service10.Subfunc = Service10.EXTENDED_DIAG_SESSION;
                    request = service10.BuildRequest();
                    response = await _uds.Request(request);
                    if (response == null || (result = service10.ParseResponse(response)) != 0)
                    {
                        result = -1;
                        break;
                    }
                }
                // Try to request a new seed.
                Service27 service27 = new Service27();
                service27.Subfunc = 0x71;
                request = service27.BuildRequest();
                response = await _uds.Request(request);
                if (response == null || (service27.ParseResponse(response)) != 0 || service27.Seed == null)
                {
                    Application.Current.Dispatcher.Invoke(() =>
                    {
                        Log.Error("Failed to obtain the seed");
                    });
                    break;
                }
                service27.Key = UdsSecurityAccess.GenerateKey(service27.Seed, 2);
                service27.Subfunc = 0x72;
                request = service27.BuildRequest();
                response = await _uds.Request(request);
                if (response == null || (service27.ParseResponse(response)) != 0)
                {
                    Application.Current.Dispatcher.Invoke(() =>
                    {
                        Log.Error("Security Unlock Failed");
                    }); ;
                    break;
                }

                return true;
            } while (false);
            return false;
        }

        /// <summary>
        /// Unlocks the MCU by entering extended session and performing Security Access (Level 1).
        /// If already unlocked, this method returns immediately.
        /// </summary>
        /// <returns>True if unlocked successfully; otherwise false.</returns>
        public async Task<bool> UnlockMCUNoPopAsync()
        {
            int result = 0;

            int level = await GetMcuLevelNoPop();
            if (level < 0)
            {
                // 部分固件不支持读诊断等级（22 F1 86 无应答，现场 ECU 只答 22 F1 89 会话）：
                // 不直接判失败，按“未解锁”继续尝试进扩展会话 + 27 安全访问。
                Log.Debug("安全访问：读取诊断等级（22 F1 86）无应答，按未解锁继续尝试");
                level = 0;
            }

            do
            {
                if (level != 1)
                {
                    Pdu request;
                    Pdu? response;
                    int session = await GetMcuSession();
                    if (session < 0)
                        break;

                    if (session != 0x03)
                    {
                        Service10 service10 = new Service10();
                        service10.Subfunc = Service10.EXTENDED_DIAG_SESSION;
                        request = service10.BuildRequest();
                        response = await _uds.Request(request);
                        if (response == null || (result = service10.ParseResponse(response)) != 0)
                        {
                            result = -1;
                            break;
                        }
                    }
                    // Try to request a new seed.
                    Service27 service27 = new Service27();
                    service27.Subfunc = 0x01;
                    request = service27.BuildRequest();
                    response = await _uds.Request(request);
                    if (response == null || (result = service27.ParseResponse(response)) != 0 || service27.Seed == null)
                    {
                        result = -1;
                        break;
                    }
                    service27.Key = UdsSecurityAccess.GenerateKey(service27.Seed, 0);
                    service27.Subfunc = 0x02;
                    request = service27.BuildRequest();
                    response = await _uds.Request(request);
                    if (response == null || (result = service27.ParseResponse(response)) != 0)
                    {
                        result = -1;
                        break;
                    }
                }

                return true;
            } while (false);

            return false;
        }
    }
}
