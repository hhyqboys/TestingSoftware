// <copyright file=RealtimeMonitorViewModel company="Sumarte Technology">
// Copyright (c) 2026 All Rights Reserved
// </copyright>
// <summary>
// 实时监控面板：沿用 MotorStudio 的“动态 DID + 2A 主动上传”方案，
// 由上位机下发 2C 定义动态 DID（0xF2E3），再用 2A 以快速率开启下位机周期上报，
// 上位机只被动接收周期帧，实时刷新母线电流 / 转速 / 电机温度 / 故障码。
// </summary>
using Serilog;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using TestingSoftware.Commands;
using TestingSoftware.Models;
using TestingSoftware.Protocols;
using TestingSoftware.Protocols.Diag;
using TestingSoftware.Services;
using TestingSoftware.Utilities;

namespace TestingSoftware.ViewModels
{
    /// <summary>
    /// 实时监控 ViewModel（母线电流、转速、电机温度、故障码）。
    /// </summary>
    public class RealtimeMonitorViewModel : INotifyPropertyChanged
    {
        /// <summary>
        /// 动态 DID 的标识符，与 MotorStudio 保持同一约定（高位必须是 0xF2/0xF3）。
        /// </summary>
        public const UInt16 DYNAMIC_DID = 0xF2E3;

        /// <summary>
        /// 监控通道使用的源 DID 及其数据类型。
        /// 母线电流 0x909(S16/A)、转速 0x903(S16/RPM)、电机温度 0x901(S16/Celsius)、
        /// 当前故障码 0x722(U16 位掩码)、历史故障码 0x703(U16 位掩码)、
        /// 电流 0x713(S16/A，Offset1=Iq，Offset3=Id)、
        /// MCU 温度 0x704(S16/Celsius)、母线电压 0x717(U16/V[Bus])。
        /// </summary>
        public const UInt16 DID_BUS_CURRENT = 0x909;
        public const UInt16 DID_MOTOR_SPEED = 0x903;
        public const UInt16 DID_MOTOR_TEMPERATURE = 0x901;
        public const UInt16 DID_FAULT_CODE = 0x722;
        public const UInt16 DID_HISTORICAL_FAULT_CODE = 0x703;

        /// <summary>相电流（Iq/Id 合成）所用源 DID：0x0713，Offset1=Iq，Offset3=Id。</summary>
        public const UInt16 DID_PHASE_CURRENT = 0x713;

        /// <summary>MCU 温度所用源 DID：0x0704，S16，单位 ℃（K=1）。</summary>
        public const UInt16 DID_MCU_TEMPERATURE = 0x704;

        /// <summary>母线电压所用源 DID：0x0717，U16，按 V[Bus] 仿射换算成伏。</summary>
        public const UInt16 DID_BUS_VOLTAGE = 0x717;

        /// <summary>电机状态所用源 DID：0x0701，U8，按枚举表翻译成文字（ICL_WAIT / IDLE / RUN …）。</summary>
        public const UInt16 DID_MOTOR_STATE = 0x701;

        /// <summary>档位所用源 DID：0x0D102，U8，按档位枚举表翻译成文字（P / R / N / 1~5 挡）。</summary>
        public const UInt16 DID_GEAR_POSITION = 0xD102;

        /// <summary>
        /// 电机状态枚举（与工程 XML 里 MOTOR_STATE 的 Table 一致）。
        /// </summary>
        private static readonly Dictionary<int, string> MotorStateNames = new Dictionary<int, string>
        {
            [0] = "ICL_WAIT",
            [1] = "IDLE",
            [2] = "ALIGNMENT",
            [3] = "CHARGING",
            [4] = "CALIBRATION",
            [5] = "START",
            [6] = "SWITCH_OVER",
            [7] = "RUN",
            [8] = "STOP",
            [9] = "FAULT_NOW",
            [10] = "FAULT_OVER",
            [11] = "WAIT_STOP"
        };

        /// <summary>
        /// 档位枚举（与固件 GEAR_* 定义一致）：0=PARK 1=REVERSE 2=NEUTRAL 3~7=DRIVE1~5。
        /// </summary>
        private static readonly Dictionary<int, string> GearPositionNames = new Dictionary<int, string>
        {
            [0] = "P挡",
            [1] = "R挡",
            [2] = "N挡",
            [3] = "1档",
            [4] = "2档",
            [5] = "3档",
            [6] = "4档",
            [7] = "5挡"
        };

        /// <summary>相电流曲线保留的采样点数（100ms 一帧 ≈ 30 秒窗口）。</summary>
        private const int PhaseCurrentHistoryCapacity = 300;

        /// <summary>
        /// UI 刷新最小间隔（下位机上报速率远高于屏幕刷新，必须限频，否则会压垮 UI 线程）。
        /// </summary>
        private const int UiNotifyMinIntervalMs = 100;

        /// <summary>
        /// 停止主动上传时，2A/2C 请求的超时，避免设备异常时卡住停止流程。
        /// </summary>
        private const int StopRequestTimeoutMs = 1200;

        private readonly UdsService _uds;
        private readonly McuSecurityService _securityService;
        private readonly DynamicDataIdentifier _dynamicDid = new DynamicDataIdentifier();

        /// <summary>逐帧实时数据 CSV 记录器（按蓝牙地址 + SN 命名）。</summary>
        private readonly RealtimeCsvLogger _csvLogger = new RealtimeCsvLogger();

        private CancellationTokenSource? _cts;
        private Task? _rxTask;

        private long _frameCount;
        private long _pendingFrames;
        /// <summary>最近一帧周期数据被解析的时刻（HighResolutionTimer.Milliseconds），用于判定实时数据是否新鲜。</summary>
        private long _lastFrameMs;
        private int _frameRate;
        private long _lastNotifyMs = -UiNotifyMinIntervalMs;
        private long _lastRateMs;

        private bool _isMonitoring;
        private string _monitorStatus = "未开启（点击“开始监控”或开始测试后自动开启）";

        /// <summary>实时数据是否有效：收到新帧=true；断连 / 长时间无新帧=false，界面统一显示 FF。</summary>
        private bool _dataValid;

        /// <summary>数据无效时界面显示的占位文字。</summary>
        private const string StaleText = "FF";

        /// <summary>实时数据有效期：超过该时间没有新帧，即按无效数据处理（显示 FF）。</summary>
        private const int DataStaleTimeoutMs = 2000;

        /// <summary>数据新鲜度看门狗（500ms 一次）：Windows 断连事件会晚到，这里按帧时间自行判定。</summary>
        private readonly DispatcherTimer _staleTimer;

        /// <summary>后台兜底开启周期（毫秒）：首轮重试失败后，每 5s 尝试开启一次主动上报，直到成功。</summary>
        private const int BackgroundRetryIntervalMs = 5000;

        /// <summary>后台兜底开启定时器：首轮重试失败后每 <see cref="BackgroundRetryIntervalMs"/> 重试一次。</summary>
        private DispatcherTimer? _retryTimer;

        private double _busCurrent;
        private double _motorSpeed;
        private double _motorTemperature;
        private double _iqCurrent;
        private double _idCurrent;
        private double _phaseCurrent;
        private double _phaseCurrentPeak;
        private double _mcuTemperature;
        private double _busVoltage;
        private uint _faultCode;
        private uint _historicalFaultCode;

        /// <summary>历史故障通道是否参与 2C 定义；固件不认 0x0703 时置 false，下次连接重试。</summary>
        private bool _historicalFaultChannelEnabled = true;

        /// <summary>Iq/Id（0x0713）通道是否参与 2C 定义；固件不认 0x0713 时置 false，下次连接重试。</summary>
        private bool _phaseCurrentChannelEnabled = true;

        /// <summary>MCU 温度（0x0704）通道是否参与 2C 定义；固件不认 0x0704 时置 false，下次连接重试。</summary>
        private bool _mcuTemperatureChannelEnabled = true;

        /// <summary>母线电压（0x0717）通道是否参与 2C 定义；固件不认 0x0717 时置 false，下次连接重试。</summary>
        private bool _busVoltageChannelEnabled = true;

        /// <summary>电机状态（0x0701）通道是否参与 2C 定义；固件不认 0x0701 时置 false，下次连接重试。</summary>
        private bool _motorStateChannelEnabled = true;

        /// <summary>档位（0x0D102）通道是否参与 2C 定义；固件不认 0x0D102 时置 false，下次连接重试。</summary>
        private bool _gearChannelEnabled = true;

        /// <summary>电机状态原始枚举值（0x0701，U8）。</summary>
        private int _motorState;

        /// <summary>档位原始枚举值（0x0D102，U8）。</summary>
        private int _gearPosition;

        /// <summary>母线电流历史峰值（只增不减，用于锁定仪表量程）。</summary>
        private double _busCurrentPeak;

        /// <summary>母线电压历史峰值（只增不减，用于锁定曲线量程）。</summary>
        private double _busVoltagePeak;

        /// <summary>转速历史峰值（只增不减，用于锁定仪表量程）。</summary>
        private double _motorSpeedPeak;

        /// <summary>母线电流量程余量（A）：量程 = 峰值 + 30。</summary>
        private const double BusCurrentMargin = 30d;

        /// <summary>相电流曲线量程余量（A）：量程 = 峰值 + 5。</summary>
        private const double PhaseCurrentMargin = 5d;

        /// <summary>母线电压曲线量程余量（V）：量程 = 峰值 + 10。</summary>
        private const double BusVoltageMargin = 10d;

        /// <summary>转速量程余量（RPM）：量程 = 峰值 + 200。</summary>
        private const double MotorSpeedMargin = 200d;

        /// <summary>电机温度仪表固定量程上限（℃）。</summary>
        private const double TemperatureMaximum = 200d;

        /// <summary>本次连接内是否已做过会话准备（10 03）。</summary>
        private bool _sessionPrepared;

        /// <summary>安全访问连续失败次数；达 2 次后本连接内不再重复尝试（固件可能不支持读 22 F1 86）。</summary>
        private int _securityFailures;

        /// <summary>
        /// 开启 / 停止监控的串行锁。连接成功后主流程与测试启动流程会同时调用 StartAsync，
        /// 两个 StartAsync 并发下发 2C/2A 会互相抢应答（日志里成串的 "Uds received async is null"），
        /// 这里保证同一时刻只有一个在跑。
        /// </summary>
        private readonly SemaphoreSlim _lifecycleLock = new SemaphoreSlim(1, 1);

        /// <summary>本次连接内是否已收到过 2A(快速率) 的 6A 正响应（即下位机已在上报）。</summary>
        private bool _uploadStarted;

        /// <summary>
        /// 属性变更事件。
        /// </summary>
        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>
        /// 母线电流监控通道。
        /// </summary>
        public SignalViewModel BusCurrentSignal { get; }

        /// <summary>
        /// 转速监控通道。
        /// </summary>
        public SignalViewModel MotorSpeedSignal { get; }

        /// <summary>
        /// 电机温度监控通道。
        /// </summary>
        public SignalViewModel MotorTemperatureSignal { get; }

        /// <summary>
        /// 故障码监控通道。
        /// </summary>
        public SignalViewModel FaultCodeSignal { get; }

        /// <summary>
        /// 历史故障码监控通道（0x0703）。
        /// </summary>
        public SignalViewModel HistoricalFaultCodeSignal { get; }

        /// <summary>
        /// Iq 电流监控通道（0x0713，Offset 1）。
        /// </summary>
        public SignalViewModel IqCurrentSignal { get; }

        /// <summary>
        /// Id 电流监控通道（0x0713，Offset 3）。
        /// </summary>
        public SignalViewModel IdCurrentSignal { get; }

        /// <summary>
        /// MCU 温度监控通道（0x0704）。
        /// </summary>
        public SignalViewModel McuTemperatureSignal { get; }

        /// <summary>
        /// 母线电压监控通道（0x0717）。
        /// </summary>
        public SignalViewModel BusVoltageSignal { get; }

        /// <summary>
        /// 电机状态监控通道（0x0701，U8）：界面上翻成文字显示，不画曲线。
        /// </summary>
        public SignalViewModel MotorStateSignal { get; }

        /// <summary>
        /// 档位监控通道（0x0D102，U8）：界面上翻成文字显示，与电机状态同一行，不画曲线。
        /// </summary>
        public SignalViewModel GearPositionSignal { get; }

        /// <summary>
        /// 参与动态 DID 定义的全部通道，顺序即上报解析顺序。
        /// </summary>
        public List<SignalViewModel> Signals { get; } = new List<SignalViewModel>();

        /// <summary>
        /// 开始/停止监控命令。
        /// </summary>
        public ICommand ToggleMonitorCommand { get; }

        /// <summary>
        /// 隐藏的手动开启/停止主动上报命令（连按 5 次 Ctrl 唤出按钮后使用，调试专用）。
        /// </summary>
        public ICommand ManualUploadCommand { get; }

        /// <summary>
        /// 当前检出的故障明细（每项一条，故障可能同时存在多个）。
        /// </summary>
        public ObservableCollection<string> FaultItems { get; } = new ObservableCollection<string>();

        /// <summary>
        /// 历史故障明细（来自 0x0703 位掩码，每项一条）。
        /// </summary>
        public ObservableCollection<string> HistoricalFaultItems { get; } = new ObservableCollection<string>();

        /// <summary>
        /// 相电流曲线采样点（A，√(Iq²+Id²)），保留最近 <see cref="PhaseCurrentHistoryCapacity"/> 个点。
        /// </summary>
        public ObservableCollection<double> PhaseCurrentHistory { get; } = new ObservableCollection<double>();

        /// <summary>
        /// 母线电压曲线采样点（V，来自 0x0717），保留最近 <see cref="PhaseCurrentHistoryCapacity"/> 个点。
        /// </summary>
        public ObservableCollection<double> BusVoltageHistory { get; } = new ObservableCollection<double>();

        /// <summary>
        /// 相电流曲线的采样时间，与 <see cref="PhaseCurrentHistory"/> 一一对应（X 轴时间刻度与悬停读数用）。
        /// </summary>
        public ObservableCollection<DateTime> PhaseCurrentTimes { get; } = new ObservableCollection<DateTime>();

        /// <summary>
        /// 母线电压曲线的采样时间，与 <see cref="BusVoltageHistory"/> 一一对应。
        /// </summary>
        public ObservableCollection<DateTime> BusVoltageTimes { get; } = new ObservableCollection<DateTime>();

        public RealtimeMonitorViewModel(UdsService uds, McuSecurityService securityService)
        {
            _uds = uds;
            _securityService = securityService;

            BusCurrentSignal = CreateSignal(DID_BUS_CURRENT, "母线电流", "A", SignalModel.S16);
            MotorSpeedSignal = CreateSignal(DID_MOTOR_SPEED, "转速", "RPM", SignalModel.S16);
            MotorTemperatureSignal = CreateSignal(DID_MOTOR_TEMPERATURE, "电机温度", "Celsius", SignalModel.S16);
            FaultCodeSignal = CreateSignal(DID_FAULT_CODE, "故障码", "N/A", SignalModel.U16);
            HistoricalFaultCodeSignal = CreateSignal(DID_HISTORICAL_FAULT_CODE, "历史故障码", "N/A", SignalModel.U16);
            // 同一 DID 内两路信号：Iq 在 Offset 1、Id 在 Offset 3，Length 各 2 字节（S16）
            IqCurrentSignal = CreateSignal(DID_PHASE_CURRENT, "Iq 电流", "A", SignalModel.S16, offset: 1);
            IdCurrentSignal = CreateSignal(DID_PHASE_CURRENT, "Id 电流", "A", SignalModel.S16, offset: 3);
            McuTemperatureSignal = CreateSignal(DID_MCU_TEMPERATURE, "MCU温度", "Celsius", SignalModel.S16);
            // 母线电压 LSB ≈ 2mV，取整会丢掉近 1V，这里保留小数
            BusVoltageSignal = CreateSignal(DID_BUS_VOLTAGE, "母线电压", "V[Bus]", SignalModel.U16, keepFraction: true);
            // 电机状态：U8 枚举（0x0701），界面按 MotorStateNames 翻成文字，不画曲线
            MotorStateSignal = CreateSignal(DID_MOTOR_STATE, "电机状态", "N/A", SignalModel.U8);
            // 档位：U8 枚举（0x0D102），界面按 GearPositionNames 翻成文字，与电机状态同行
            GearPositionSignal = CreateSignal(DID_GEAR_POSITION, "档位", "N/A", SignalModel.U8);

            Signals.Add(BusCurrentSignal);
            Signals.Add(MotorSpeedSignal);
            Signals.Add(MotorTemperatureSignal);
            Signals.Add(FaultCodeSignal);
            // 新通道追加在末尾：2C 动态 DID 每次开启监控都会按当前列表重建，顺序变化不影响旧帧解析
            Signals.Add(HistoricalFaultCodeSignal);
            Signals.Add(IqCurrentSignal);
            Signals.Add(IdCurrentSignal);
            Signals.Add(McuTemperatureSignal);
            Signals.Add(BusVoltageSignal);
            Signals.Add(MotorStateSignal);
            Signals.Add(GearPositionSignal);

            // 使用出厂默认标定参数（工程加载后会用工程里的 RShunt/Aop 覆盖）。
            Configure(null);

            ToggleMonitorCommand = new AsyncCommand(async _ => await ToggleAsync());
            ManualUploadCommand = new AsyncCommand(async _ => await ToggleManualUploadAsync());

            // 数据新鲜度看门狗：断链后 Windows 事件可能晚到一两分钟，界面不能一直挂着旧值
            _staleTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(500)
            };
            _staleTimer.Tick += (s, e) => CheckDataFreshness();
            _staleTimer.Start();
        }

        #region 可绑定属性

        /// <summary>
        /// 是否正在接收主动上报数据。
        /// </summary>
        public bool IsMonitoring
        {
            get => _isMonitoring;
            private set
            {
                if (_isMonitoring == value) return;
                _isMonitoring = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ToggleButtonText));
                OnPropertyChanged(nameof(ManualUploadText));
                OnPropertyChanged(nameof(ManualUploadCaption));
            }
        }

        /// <summary>
        /// 实时数据是否有效（供曲线控件做 FF 判断）。
        /// </summary>
        public bool DataValid => _dataValid;

        /// <summary>
        /// 监控按钮文字。
        /// </summary>
        public string ToggleButtonText => IsMonitoring ? "停止监控" : "开始监控";

        /// <summary>
        /// 手动上报按钮文字（调试入口：连按 5 次 Ctrl 显示）。
        /// </summary>
        public string ManualUploadText => IsMonitoring ? "停止主动上报" : "手动开启主动上报";

        /// <summary>
        /// 手动上报按钮下方的状态说明。
        /// </summary>
        public string ManualUploadCaption => IsMonitoring
            ? "调试入口：手动停止后测试流程仍会自动开启上报"
            : "调试入口：不经过测试流程，直接下发 2C 定义 + 2A 开启";

        /// <summary>
        /// 监控状态说明（下发结果、错误原因等）。
        /// </summary>
        public string MonitorStatus
        {
            get => _monitorStatus;
            private set
            {
                if (_monitorStatus == value) return;
                _monitorStatus = value;
                OnPropertyChanged();
            }
        }

        /// <summary>
        /// 母线电流显示值（A）；数据无效（断连 / 超时）显示 FF。
        /// </summary>
        public string BusCurrentText => _dataValid ? $"{_busCurrent:F1}" : StaleText;

        /// <summary>
        /// 转速显示值（RPM）；数据无效（断连 / 超时）显示 FF。
        /// </summary>
        public string MotorSpeedText => _dataValid ? $"{_motorSpeed:F0}" : StaleText;

        /// <summary>
        /// 电机温度显示值（℃）；数据无效（断连 / 超时）显示 FF。
        /// </summary>
        public string MotorTemperatureText => _dataValid ? $"{_motorTemperature:F1}" : StaleText;

        /// <summary>
        /// 故障码原始位掩码（十六进制显示）；数据无效（断连 / 超时）显示 FF。
        /// </summary>
        public string FaultCodeText => _dataValid ? $"0x{_faultCode:X4}" : StaleText;

        /// <summary>
        /// 故障码翻译结果。
        /// </summary>
        public string FaultText => !_dataValid ? "数据无效" : (_faultCode == 0 ? "无故障" : TestingSoftwareViewModel.GetFaultText(_faultCode));

        /// <summary>
        /// 是否存在故障（用于界面告警着色）；数据无效时不报警。
        /// </summary>
        public bool HasFault => _dataValid && _faultCode != 0;

        /// <summary>
        /// 历史故障码原始位掩码（十六进制显示）；数据无效（断连 / 超时）显示 FF。
        /// </summary>
        public string HistoricalFaultCodeText => !_historicalFaultChannelEnabled
            ? "N/A"
            : (_dataValid ? $"0x{_historicalFaultCode:X4}" : StaleText);

        /// <summary>
        /// 历史故障码翻译结果。
        /// </summary>
        public string HistoricalFaultText => !_historicalFaultChannelEnabled
            ? "未启用（固件不支持动态 DID 0x0703）"
            : (!_dataValid
                ? "数据无效"
                : (_historicalFaultCode == 0 ? "无历史故障" : TestingSoftwareViewModel.GetFaultText(_historicalFaultCode)));

        /// <summary>
        /// 是否存在历史故障（用于界面告警着色）；数据无效时不报警。
        /// </summary>
        public bool HasHistoricalFault => _historicalFaultChannelEnabled && _dataValid && _historicalFaultCode != 0;

        /// <summary>
        /// 相电流显示值（A，√(Iq²+Id²)）；通道未启用显示 N/A，数据无效（断连 / 超时）显示 FF。
        /// </summary>
        public string PhaseCurrentText => !_phaseCurrentChannelEnabled
            ? "N/A"
            : (_dataValid ? $"{_phaseCurrent:F2}" : StaleText);

        /// <summary>
        /// Iq 电流显示值（A）；通道未启用显示 N/A，数据无效（断连 / 超时）显示 FF。
        /// </summary>
        public string IqCurrentText => !_phaseCurrentChannelEnabled
            ? "N/A"
            : (_dataValid ? $"{_iqCurrent:F2}" : StaleText);

        /// <summary>
        /// Id 电流显示值（A）；通道未启用显示 N/A，数据无效（断连 / 超时）显示 FF。
        /// </summary>
        public string IdCurrentText => !_phaseCurrentChannelEnabled
            ? "N/A"
            : (_dataValid ? $"{_idCurrent:F2}" : StaleText);

        /// <summary>
        /// 电机温度表内 MCU 温度指针的值（℃）；通道未启用或数据无效时返回 NaN，仪表据此隐藏第二根指针。
        /// </summary>
        public double McuTemperatureValue => _mcuTemperatureChannelEnabled && _dataValid ? _mcuTemperature : double.NaN;

        /// <summary>
        /// 母线电压曲线当前值（V）；数据无效时归零。
        /// </summary>
        public double BusVoltageValue => _busVoltage;

        /// <summary>
        /// 母线电压曲线是否可显示真实数值（通道启用且数据有效）。
        /// </summary>
        public bool BusVoltageValid => _busVoltageChannelEnabled && _dataValid;

        /// <summary>
        /// 母线电压曲线量程上限（V）：历史峰值 + 10，只增不减，最低 30V。
        /// </summary>
        public double BusVoltageMaximum => Math.Max(30d, Math.Ceiling(_busVoltagePeak + BusVoltageMargin));

        /// <summary>
        /// 电机状态显示文本：通道未启用显示 N/A，数据无效显示 FF，
        /// 否则按 0x0701 的枚举表翻译（ICL_WAIT / IDLE / RUN …），未知值带上原始码。
        /// </summary>
        public string MotorStateText
        {
            get
            {
                if (!_motorStateChannelEnabled) return "N/A";
                if (!_dataValid) return StaleText;

                return MotorStateNames.TryGetValue(_motorState, out string? name)
                    ? name
                    : $"未知({_motorState})";
            }
        }

        /// <summary>电机状态是否有效（通道启用且数据有效），用于界面着色。</summary>
        public bool MotorStateValid => _motorStateChannelEnabled && _dataValid;

        /// <summary>电机状态原始枚举值（0x0701），未收到数据时为 0。</summary>
        public int MotorStateValue => _motorState;

        /// <summary>
        /// 电机状态是否属于故障态（FAULT_NOW / FAULT_OVER），界面用红色提示。
        /// </summary>
        public bool MotorStateIsFault => _motorStateChannelEnabled && _dataValid && (_motorState == 9 || _motorState == 10);

        /// <summary>
        /// 档位显示文本：通道未启用显示 N/A，数据无效显示 FF，
        /// 否则按 0x0D102 的枚举表翻译（P挡 / R挡 / N挡 / 1~5 档），未知值带上原始码。
        /// </summary>
        public string GearText
        {
            get
            {
                if (!_gearChannelEnabled) return "N/A";
                if (!_dataValid) return StaleText;

                return GearPositionNames.TryGetValue(_gearPosition, out string? gearName)
                    ? gearName
                    : $"未知({_gearPosition})";
            }
        }

        /// <summary>档位是否有效（通道启用且数据有效），用于界面着色。</summary>
        public bool GearValid => _gearChannelEnabled && _dataValid;

        /// <summary>档位原始枚举值（0x0D102），未收到数据时为 0。</summary>
        public int GearValue => _gearPosition;

        /// <summary>
        /// 相电流曲线是否可显示真实数值（通道启用且数据有效）。
        /// </summary>
        public bool PhaseCurrentValid => _phaseCurrentChannelEnabled && _dataValid;

        /// <summary>
        /// 相电流曲线当前值（A）；数据无效时归零。
        /// </summary>
        public double PhaseCurrentValue => _dataValid ? _phaseCurrent : 0;

        /// <summary>
        /// 相电流曲线量程上限（A）：历史峰值 + 5，只增不减。
        /// </summary>
        public double PhaseCurrentMaximum => Math.Max(PhaseCurrentMargin, Math.Ceiling(_phaseCurrentPeak + PhaseCurrentMargin));

        /// <summary>
        /// 上报速率显示；数据无效时显示 FF。
        /// </summary>
        public string FrameRateText => _dataValid ? $"约 {_frameRate} 帧/秒" : StaleText;

        /// <summary>
        /// 累计接收帧数显示（每次连接清零）。
        /// </summary>
        public string FrameCountText => $"累计 {_frameCount} 帧";

        #region 仪表绑定值

        /// <summary>
        /// 母线电流仪表当前值（A）；数据无效时归零，避免指针停在旧值上误导。
        /// </summary>
        public double BusCurrentValue => _dataValid ? _busCurrent : 0;

        /// <summary>
        /// 母线电流仪表量程上限（A）：历史峰值 + 30，只增不减。
        /// </summary>
        public double BusCurrentMaximum => Math.Max(BusCurrentMargin, Math.Ceiling(_busCurrentPeak + BusCurrentMargin));

        /// <summary>
        /// 转速仪表当前值（RPM）；数据无效时归零。
        /// </summary>
        public double MotorSpeedValue => _dataValid ? _motorSpeed : 0;

        /// <summary>
        /// 当前转速（RPM），直接从最近一帧 2A 周期数据取，不受 UI 限频影响，供测试判定使用。
        /// </summary>
        public double CurrentMotorSpeed => ToDouble(MotorSpeedSignal);

        /// <summary>最近一帧周期数据的解析时刻（毫秒）；0 表示还没收到过数据。</summary>
        public long LastFrameMs => _lastFrameMs;

        /// <summary>
        /// 转速仪表量程上限（RPM）：历史峰值 + 200，只增不减。
        /// </summary>
        public double MotorSpeedMaximum => Math.Max(MotorSpeedMargin, Math.Ceiling(_motorSpeedPeak + MotorSpeedMargin));

        /// <summary>
        /// 电机温度仪表当前值（℃）；数据无效时归零。
        /// </summary>
        public double MotorTemperatureValue => _dataValid ? _motorTemperature : 0;

        /// <summary>
        /// 电机温度仪表量程上限（固定 0~200℃）。
        /// </summary>
        public double MotorTemperatureMaximum => TemperatureMaximum;

        /// <summary>
        /// 故障条数/概要文字。
        /// </summary>
        public string FaultSummaryText => HasFault ? $"检出 {FaultItems.Count} 项故障" : "无故障";

        #endregion

        #endregion

        /// <summary>
        /// 用工程（或出厂默认）的采样标定参数重建各通道的换算系数。
        /// </summary>
        /// <param name="project">已加载的工程模型，可为 null。</param>
        public void Configure(TestingSoftwareModel? project)
        {
            foreach (var signal in Signals)
            {
                SignalModel model = signal._model;
                if (project != null)
                {
                    model.Aop = project.Aop;
                    model.RShunt = project.RShunt;
                    model.VbusAop = project.VbusAop;
                    model.AdcRefVolt = project.AdcRefVolt;
                    model.NominalBusVoltage = project.NominalBusVoltage;
                }

                // 按单位匹配仿射变换（A / RPM / Celsius …），与工程内信号使用同一套换算。
                model.UpdateAffine();
                model.BuildReferences();
            }
        }

        /// <summary>
        /// 设置实时数据 CSV 的记录上下文（蓝牙地址 + SN）。
        /// MAC 或 SN 变化即换新文件，文件名为 <c>RT_{MAC}_{SN}_{时间}.csv</c>。
        /// </summary>
        public void SetCsvContext(string bluetoothAddress, string sn)
        {
            _csvLogger.SetContext(bluetoothAddress, sn);
            Log.Information("实时监控：CSV 记录上下文 MAC={Mac} SN={Sn}", bluetoothAddress, sn);
        }

        /// <summary>当前实时数据 CSV 文件（未产生数据时为空串）。</summary>
        public string CsvFilePath => _csvLogger.CurrentFilePath;

        /// <summary>
        /// 记录一条测试流程事件（开始测试 / 测试成功 / 测试失败）。
        /// 只入队，不写盘，不占测试时间。
        /// </summary>
        public void CsvEvent(string eventName, string detail)
        {
            _csvLogger.AppendEvent(eventName, detail);
        }

        /// <summary>关闭 CSV 文件（换 SN / 退出程序时调用）。</summary>
        public void CloseCsv()
        {
            _csvLogger.Flush();
            _csvLogger.Close();
        }

        /// <summary>
        /// 把当前一帧写入 CSV（接收线程调用，不经过 UI 限频，时间戳精确到毫秒）。
        /// </summary>
        private void AppendCsvRow()
        {
            try
            {
                long frameIndex = Interlocked.Read(ref _frameCount);
                uint fault = (uint)Math.Max(0, (long)ToDouble(FaultCodeSignal));
                uint historicalFault = (uint)Math.Max(0, (long)ToDouble(HistoricalFaultCodeSignal));

                _csvLogger.Append(
                    frameIndex,
                    ToDouble(BusCurrentSignal),
                    ToDouble(MotorSpeedSignal),
                    ToDouble(MotorTemperatureSignal),
                    fault,
                    historicalFault,
                    ToDouble(IqCurrentSignal),
                    ToDouble(IdCurrentSignal),
                    _phaseCurrentFromFrame(),
                    ToDouble(McuTemperatureSignal),
                    ToDouble(BusVoltageSignal),
                    MotorStateNames.TryGetValue((int)Math.Round(ToDouble(MotorStateSignal), MidpointRounding.AwayFromZero), out string? stateName)
                        ? stateName
                        : string.Empty,
                    GearPositionNames.TryGetValue((int)Math.Round(ToDouble(GearPositionSignal), MidpointRounding.AwayFromZero), out string? gearName)
                        ? gearName
                        : string.Empty);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "实时监控：写入实时数据 CSV 失败");
            }
        }

        /// <summary>用当前帧解析出的 Iq/Id 现算相电流，避免依赖 UI 线程上的限频值。</summary>
        private double _phaseCurrentFromFrame()
        {
            double iq = ToDouble(IqCurrentSignal);
            double id = ToDouble(IdCurrentSignal);
            if (double.IsNaN(iq) || double.IsInfinity(iq)) iq = 0;
            if (double.IsNaN(id) || double.IsInfinity(id)) id = 0;
            return Math.Sqrt(iq * iq + id * id);
        }

        /// <summary>
        /// 切换监控状态。
        /// </summary>
        public async Task ToggleAsync()
        {
            if (IsMonitoring)
            {
                await StopAsync();
            }
            else
            {
                await StartAsync();
            }
        }

        /// <summary>
        /// 手动开启 / 停止主动上报（调试入口，不依赖测试流程）：
        /// 开启时按 15s 总时限重试，停止时走标准停止流程。
        /// </summary>
        public async Task ToggleManualUploadAsync()
        {
            if (IsMonitoring)
            {
                Log.Information("实时监控：手动停止主动上报");
                await StopAsync();
                return;
            }

            if (!_uds.Running)
            {
                MonitorStatus = "链路未连接：请先连接串口/蓝牙，再手动开启主动上报";
                Log.Warning("实时监控：手动开启主动上报失败，链路未连接");
                return;
            }

            Log.Information("实时监控：手动开启主动上报");
            int result = await StartWithRetryAsync(2, 500, ManualUploadDeadlineMs);
            if (result == 0)
            {
                MonitorStatus = "主动上报已手动开启";
            }
            else if (result == RESULT_START_TIMEOUT)
            {
                MonitorStatus = "手动开启超时，已放弃（实时信息显示 FF）";
            }
            else
            {
                MonitorStatus = $"手动开启失败（返回 {result}）";
            }
        }

        /// <summary>手动开启的总时限（毫秒），与测试流程的 15s 时限一致。</summary>
        private const int ManualUploadDeadlineMs = 15000;

        /// <summary>
        /// 下发 2C 定义动态 DID + 2A 开启主动上传，并启动周期帧接收循环。
        /// </summary>
        /// <returns>0 成功，其它为失败。</returns>
        public async Task<int> StartAsync()
        {
            return await StartAsync(0);
        }

        /// <summary>
        /// 带时限的开启：超过 deadlineMs（绝对毫秒，0 表示不限）就放弃，避免测试被卡在开启流程里。
        /// </summary>
        public async Task<int> StartAsync(long deadlineMs)
        {
            await _lifecycleLock.WaitAsync();
            try
            {
                if (IsMonitoring) return 0;
                return await StartCoreAsync(deadlineMs);
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        /// <summary>超过开启时限时返回的结果码（调用方据此提示并继续测试）。</summary>
        public const int RESULT_START_TIMEOUT = -6;

        /// <summary>
        /// 检查是否已过开启时限；过了就打一条可追溯的日志并返回 true。
        /// </summary>
        private bool DeadlineHit(long deadlineMs, string where)
        {
            if (deadlineMs <= 0 || HighResolutionTimer.Milliseconds < deadlineMs)
            {
                return false;
            }

            MonitorStatus = "主动上报开启超时，已放弃（实时信息显示 FF）";
            Log.Warning("实时监控：{Where} 处已超过开启时限，放弃开启主动上传，测试流程继续", where);
            return true;
        }

        /// <summary>真正的开启流程；调用方必须已持有 _lifecycleLock。</summary>
        private async Task<int> StartCoreAsync(long deadlineMs = 0)
        {
            if (DeadlineHit(deadlineMs, "开始"))
            {
                return RESULT_START_TIMEOUT;
            }

            // 蓝牙已连上时 UDS 接收任务可能还没起，这里补一次启动，保证能收到 2A 周期帧。
            if (!_uds.Running)
            {
                // 协议栈重启 = 新会话：扩展会话与"上报已开启"状态都归零
                _sessionPrepared = false;
                _uploadStarted = false;
                try
                {
                    await _uds.StartAsync();
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "实时监控：启动 UDS 服务失败");
                }
            }

            if (!_uds.Running)
            {
                MonitorStatus = "未连接设备，无法开启实时监控";
                return -1;
            }

            try
            {
                // 2A / 2C 只在扩展会话下被固件接受：默认会话下发直接回 7F xx 7F，
                // 日志里连接成功后连试 3 次全废就是这么来的。这里先尽力进 10 03。
                if (!_sessionPrepared)
                {
                    await TryExtendedSessionAsync();
                    _sessionPrepared = _uds.Running;
                }

                if (DeadlineHit(deadlineMs, "进扩展会话后"))
                {
                    return RESULT_START_TIMEOUT;
                }

                // 先复位下位机可能残留的周期上报与动态定义，避免长度/顺序错位；
                // 本轮上报已确认在跑时不要复位，否则和随后的 2A 互相打架。
                if (!_uploadStarted)
                {
                    await ResetPeriodDidAsync();
                }

                if (DeadlineHit(deadlineMs, "复位旧周期上报后"))
                {
                    return RESULT_START_TIMEOUT;
                }

                // 1) 由监控通道重新构建动态 DID，并下发 2C（defineDataByDataIdentifier）。
                //    历史故障（0x0703）属于后加通道：固件若不认这个源 DID 会把整条 2C 定义打回，
                //    所以失败时先摘掉它重下一次，保证电流/转速/温度/实时故障不被一起拖死。
                // 每次（重）连接都重新尝试带上全部通道：上一次连接因固件不认某个源 DID 而临时摘掉的通道，
                // 这里要先恢复，再按本次 2C 的成败重新降级——顺序必须在 2C 之前，否则会出现
                // “报文里已经没有该通道、界面却以为通道有效”的错位（相电流/母线电压只有 0 值、无曲线）。
                _historicalFaultChannelEnabled = true;
                _phaseCurrentChannelEnabled = true;
                _mcuTemperatureChannelEnabled = true;
                _busVoltageChannelEnabled = true;
                _motorStateChannelEnabled = true;
                _gearChannelEnabled = true;
                OnPropertyChanged(nameof(PhaseCurrentValid));
                OnPropertyChanged(nameof(BusVoltageValid));
                OnPropertyChanged(nameof(PhaseCurrentText));
                OnPropertyChanged(nameof(BusVoltageValue));
                OnPropertyChanged(nameof(MotorStateText));
                OnPropertyChanged(nameof(MotorStateValid));
                OnPropertyChanged(nameof(MotorStateIsFault));
                OnPropertyChanged(nameof(GearText));
                OnPropertyChanged(nameof(GearValid));

                int result;
                while (true)
                {
                    if (DeadlineHit(deadlineMs, "下发 2C 定义前"))
                    {
                        return RESULT_START_TIMEOUT;
                    }

                    _dynamicDid.Clear();
                    foreach (var signal in Signals)
                    {
                        if (signal == HistoricalFaultCodeSignal && !_historicalFaultChannelEnabled)
                        {
                            continue;
                        }

                        if ((signal == IqCurrentSignal || signal == IdCurrentSignal) && !_phaseCurrentChannelEnabled)
                        {
                            continue;
                        }

                        if (signal == McuTemperatureSignal && !_mcuTemperatureChannelEnabled)
                        {
                            continue;
                        }

                        if (signal == BusVoltageSignal && !_busVoltageChannelEnabled)
                        {
                            continue;
                        }

                        if (signal == MotorStateSignal && !_motorStateChannelEnabled)
                        {
                            continue;
                        }

                        if (signal == GearPositionSignal && !_gearChannelEnabled)
                        {
                            continue;
                        }

                        _dynamicDid.AddSignal(signal);
                    }

                    Service2c service2c = new Service2c
                    {
                        Id = DYNAMIC_DID,
                        Subfunc = Service2c.DEFINE_BY_IDENTIFIER,
                        BuildPayload = writer => _dynamicDid.BuildRequest(writer)
                    };

                    Pdu? response = await _uds.Request(service2c.BuildRequest());
                    result = response == null ? -1 : service2c.ParseResponse(response);
                    if (result == 0)
                    {
                        // 记一条“本次到底定义了哪些通道”：第二次测试没有曲线时，看这条日志就能判断
                        // 是 2C 把某些源 DID 摘掉了（界面会给 N/A），还是报文正常但数据没解析出来。
                        Log.Information(
                            "实时监控：2C 定义成功（历史故障 {Hist}，Iq/Id {Phase}，MCU温度 {Mcu}，母线电压 {Volt}，电机状态 {State}，档位 {Gear}）",
                            _historicalFaultChannelEnabled ? "已定义" : "已摘掉",
                            _phaseCurrentChannelEnabled ? "已定义" : "已摘掉",
                            _mcuTemperatureChannelEnabled ? "已定义" : "已摘掉",
                            _busVoltageChannelEnabled ? "已定义" : "已摘掉",
                            _motorStateChannelEnabled ? "已定义" : "已摘掉",
                            _gearChannelEnabled ? "已定义" : "已摘掉");
                        break;
                    }

                    if (_phaseCurrentChannelEnabled)
                    {
                        _phaseCurrentChannelEnabled = false;
                        Log.Warning("实时监控：2C 带上 Iq/Id(0x0713)定义失败(返回 {Result})，摘掉该通道后重试", result);
                        OnPropertyChanged(nameof(PhaseCurrentText));
                        OnPropertyChanged(nameof(IqCurrentText));
                        OnPropertyChanged(nameof(IdCurrentText));
                        OnPropertyChanged(nameof(PhaseCurrentValid));
                        continue;
                    }

                    if (_mcuTemperatureChannelEnabled)
                    {
                        _mcuTemperatureChannelEnabled = false;
                        Log.Warning("实时监控：2C 带上 MCU 温度(0x0704)定义失败(返回 {Result})，摘掉该通道后重试", result);
                        OnPropertyChanged(nameof(McuTemperatureValue));
                        continue;
                    }

                    if (_busVoltageChannelEnabled)
                    {
                        _busVoltageChannelEnabled = false;
                        Log.Warning("实时监控：2C 带上母线电压(0x0717)定义失败(返回 {Result})，摘掉该通道后重试", result);
                        OnPropertyChanged(nameof(BusVoltageValue));
                        OnPropertyChanged(nameof(BusVoltageValid));
                        continue;
                    }

                    if (_motorStateChannelEnabled)
                    {
                        _motorStateChannelEnabled = false;
                        Log.Warning("实时监控：2C 带上电机状态(0x0701)定义失败(返回 {Result})，摘掉该通道后重试", result);
                        OnPropertyChanged(nameof(MotorStateText));
                        OnPropertyChanged(nameof(MotorStateValid));
                        OnPropertyChanged(nameof(MotorStateIsFault));
                        continue;
                    }

                    if (_gearChannelEnabled)
                    {
                        _gearChannelEnabled = false;
                        Log.Warning("实时监控：2C 带上档位(0x0D102)定义失败(返回 {Result})，摘掉该通道后重试", result);
                        OnPropertyChanged(nameof(GearText));
                        OnPropertyChanged(nameof(GearValid));
                        continue;
                    }

                    if (_historicalFaultChannelEnabled)
                    {
                        _historicalFaultChannelEnabled = false;
                        Log.Warning("实时监控：2C 带上历史故障(0x0703)定义失败(返回 {Result})，摘掉该通道后重试", result);
                        OnPropertyChanged(nameof(HistoricalFaultCodeText));
                        OnPropertyChanged(nameof(HistoricalFaultText));
                        OnPropertyChanged(nameof(HasHistoricalFault));
                        continue;
                    }

                    MonitorStatus = $"定义动态 DID 0x{DYNAMIC_DID:X4} 失败";
                    Log.Warning("实时监控：2C 定义动态 DID 失败，返回 {Result}", result);
                    return -3;
                }

                if (!_historicalFaultChannelEnabled)
                {
                    Log.Warning("实时监控：历史故障(0x0703)通道未启用，界面显示 N/A");
                }

                if (!_phaseCurrentChannelEnabled)
                {
                    Log.Warning("实时监控：Iq/Id(0x0713)通道未启用，相电流显示 N/A");
                }

                if (!_mcuTemperatureChannelEnabled)
                {
                    Log.Warning("实时监控：MCU 温度(0x0704)通道未启用，界面显示 N/A");
                }

                if (!_busVoltageChannelEnabled)
                {
                    Log.Warning("实时监控：母线电压(0x0717)通道未启用，界面显示 N/A");
                }

                if (!_motorStateChannelEnabled)
                {
                    Log.Warning("实时监控：电机状态(0x0701)通道未启用，界面显示 N/A");
                }

                if (!_gearChannelEnabled)
                {
                    Log.Warning("实时监控：档位(0x0D102)通道未启用，界面显示 N/A");
                }

                // 2) 先把 Uds 的周期帧过滤标识设为动态 DID 低字节，
                //    否则 2A 周期帧会被当成普通应答塞进请求队列，污染后续 22 请求的应答。
                _uds.Pid = (byte)(DYNAMIC_DID & 0xFF);

                if (DeadlineHit(deadlineMs, "下发 2A 开启前"))
                {
                    _uds.Pid = 0;
                    return RESULT_START_TIMEOUT;
                }

                // 3) 下发 2A 以快速率开启下位机主动上传。
                //    本轮已经拿到过 6A（下位机正在上报）就不要再发一次：上报洪水期再发 2A 抢不到应答，
                //    这正是之前"2A 开启失败返回 -4、重试三次全废"的原因。
                if (_uploadStarted)
                {
                    Log.Information("实时监控：本轮主动上传已开启，跳过重复下发 2A");
                }
                else
                {
                    Service2a service2a = new Service2a
                    {
                        Mode = Service2a.FAST_RATE,
                        Ids = new byte[] { (byte)(DYNAMIC_DID & 0xFF) }
                    };

                    // 本版固件 2A 开启后直接进入周期上报，通常不回 6A（实测迟到 2s 左右），
                    // 用 Request2aAsync：只把 7F 2A NRC 判为失败，超时无否定响应按已下发处理。
                    var ack = await _uds.Request2aAsync(service2a.BuildRequest());
                    if (ack.Result != 0)
                    {
                        int nrc = ack.Response?.Data is { Length: >= 3 } d && d[0] == 0x7F ? d[2] : -1;
                        MonitorStatus = nrc >= 0 ? $"开启主动上传失败（NRC 0x{nrc:X2}）" : "开启主动上传失败（发送异常）";
                        Log.Warning("实时监控：2A 开启主动上传失败，结果 {Result}，NRC 0x{Nrc:X2}", ack.Result, nrc);
                        _uds.Pid = 0;
                        return -4;
                    }

                    _uploadStarted = true;
                }

                // 4) 启动接收循环，持续消费周期帧。
                //    每次（重）连接都清零帧数统计；首帧到达前数据按无效处理（显示 FF）。
                ResetStatistics();
                _lastNotifyMs = -UiNotifyMinIntervalMs;

                IsMonitoring = true;
                DisarmBackgroundRetry();
                _cts = new CancellationTokenSource();
                CancellationToken token = _cts.Token;
                _rxTask = Task.Run(() => ReceiveLoopAsync(token), token);

                MonitorStatus = $"已开启主动上传（动态 DID 0x{DYNAMIC_DID:X4}，快速率）";
                Log.Information("实时监控：动态 DID 主动上传已开启");
                return 0;
            }
            catch (Exception ex)
            {
                MonitorStatus = $"开启实时监控异常：{ex.Message}";
                Log.Error(ex, "实时监控：开启失败");
                return -5;
            }
        }

        /// <summary>
        /// 开启监控，失败后重试：默认 3 次重试、每次间隔 500ms（共 4 次尝试）。
        /// </summary>
        /// <param name="retryCount">重试次数（不含首次尝试）。</param>
        /// <param name="intervalMs">每次重试前的等待时间（毫秒）。</param>
        /// <param name="deadlineMs">总时限（毫秒，0 表示不限）；超过就放弃并返回 <see cref="RESULT_START_TIMEOUT"/>。</param>
        /// <returns>0 表示最终成功，其它为最后一次失败码。</returns>
        public async Task<int> StartWithRetryAsync(int retryCount = 3, int intervalMs = 500, int deadlineMs = 0)
        {
            long deadline = deadlineMs > 0 ? HighResolutionTimer.Milliseconds + deadlineMs : 0;

            int result = await StartAsync(deadline);
            if (result == 0)
            {
                DisarmBackgroundRetry();
                return 0;
            }
            if (result != RESULT_START_TIMEOUT)
            {
                for (int attempt = 1; attempt <= retryCount; attempt++)
                {
                    if (IsMonitoring)
                    {
                        DisarmBackgroundRetry();
                        return 0;
                    }

                    if (deadline > 0 && HighResolutionTimer.Milliseconds + intervalMs >= deadline)
                    {
                        MonitorStatus = "主动上报开启超时，已放弃（实时信息显示 FF）";
                        Log.Warning("实时监控：开启时限已到（已重试 {Attempt} 次），放弃开启主动上传，测试流程继续", attempt - 1);
                        result = RESULT_START_TIMEOUT;
                        break;
                    }

                    Log.Warning($"实时监控：开启失败（返回 {result}），{intervalMs}ms 后进行第 {attempt}/{retryCount} 次重试");
                    MonitorStatus = $"主动上传开启失败（返回 {result}），第 {attempt}/{retryCount} 次重试中…";

                    await Task.Delay(intervalMs);

                    // 连接已断开就没必要继续重试
                    if (!_uds.Running) break;

                    result = await StartAsync(deadline);
                    if (result == 0)
                    {
                        Log.Information($"实时监控：第 {attempt} 次重试成功");
                        DisarmBackgroundRetry();
                        return 0;
                    }

                    if (result == RESULT_START_TIMEOUT) break;
                }
            }

            if (IsMonitoring)
            {
                DisarmBackgroundRetry();
                return 0;
            }

            // 首轮重试（含超时）仍未开启：不阻断测试流程，后台每 5s 再试一次，直到开启成功或链路断开
            ArmBackgroundRetry(result);
            return result;
        }

        /// <summary>启动后台兜底重试定时器（已在运行时不重复启动）。</summary>
        private void ArmBackgroundRetry(int lastResult)
        {
            if (_retryTimer != null) return;

            _retryTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(BackgroundRetryIntervalMs)
            };
            _retryTimer.Tick += async (s, e) => await BackgroundRetryTickAsync();
            _retryTimer.Start();

            MonitorStatus = $"主动上报未开启（返回 {lastResult}），测试流程继续，后台每 {BackgroundRetryIntervalMs / 1000}s 重试一次";
            Log.Warning("实时监控：首轮重试结束仍未开启（返回 {Result}），后台每 {Sec}s 重试一次主动上报，直到开启成功或链路断开", lastResult, BackgroundRetryIntervalMs / 1000);
        }

        /// <summary>停止后台兜底重试定时器。</summary>
        private void DisarmBackgroundRetry()
        {
            if (_retryTimer == null) return;
            _retryTimer.Stop();
            _retryTimer = null;
        }

        /// <summary>后台兜底重试：链路在、监控未开时再尝试开启；成功或断连后退出定时器。</summary>
        private async Task BackgroundRetryTickAsync()
        {
            if (IsMonitoring)
            {
                DisarmBackgroundRetry();
                return;
            }

            if (!_uds.Running)
            {
                DisarmBackgroundRetry();
                return;
            }

            MonitorStatus = "主动上报未开启，后台 5s 后重试…";
            int result = await StartAsync(0);
            if (result == 0)
            {
                Log.Information("实时监控：后台重试开启主动上报成功");
                DisarmBackgroundRetry();
            }
        }

        /// <summary>
        /// 停止周期帧接收，并下发 2A(STOP) + 2C(清除定义) 关掉下位机主动上传。
        /// </summary>
        public async Task<int> StopAsync()
        {
            await _lifecycleLock.WaitAsync();
            try
            {
                return await StopCoreAsync();
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        /// <summary>真正的停止流程；调用方必须已持有 _lifecycleLock。</summary>
        private async Task<int> StopCoreAsync()
        {
            // 停止后台兜底重试，避免停止后定时器又把主动上报拉起来
            DisarmBackgroundRetry();

            // 先停止接收，避免解析线程与关闭命令互相干扰。
            _cts?.Cancel();
            if (_rxTask != null)
            {
                try
                {
                    await _rxTask;
                }
                catch (OperationCanceledException)
                {
                    // 正常取消
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "实时监控：接收任务退出异常");
                }
                _rxTask = null;
            }
            _cts?.Dispose();
            _cts = null;

            bool wasMonitoring = IsMonitoring;
            IsMonitoring = false;

            // 主动停止上报后保留最后一次实时数据（含曲线），不再置 FF、不再清空图表；
            // 真正的断连 / 数据超时仍由 ResetStatistics 与新鲜度看门狗负责清空。
            if (wasMonitoring)
            {
                Log.Information("实时监控：已停止主动上传，保留最后一次实时数据（不置 FF）");
            }

            // 上报已被 2A(STOP) 关掉，下次开启需要重新下发 2A
            _uploadStarted = false;

            int result = 0;
            if (_uds.Running && wasMonitoring)
            {
                result = await ResetPeriodDidAsync();
            }

            // 无论是否成功，都要清掉周期帧过滤标识，恢复普通请求应答逻辑。
            _uds.Pid = 0;

            if (wasMonitoring)
            {
                MonitorStatus = "已停止主动上传";
                Log.Information("实时监控：已停止动态 DID 主动上传");
            }

            return result;
        }

        /// <summary>
        /// 进扩展会话（10 03），尽力而为：失败仅记录，不阻断后续 2C/2A 下发。
        /// </summary>
        private async Task TryExtendedSessionAsync()
        {
            if (!_uds.Running) return;

            try
            {
                Service10 service10 = new Service10
                {
                    Subfunc = Service10.EXTENDED_DIAG_SESSION
                };
                Pdu? response = await _uds.Request(service10.BuildRequest());
                if (response == null || service10.ParseResponse(response) != 0)
                {
                    Log.Warning("实时监控：进入扩展会话未成功，继续尝试下发 2C/2A");
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "实时监控：进入扩展会话异常");
            }
        }

        /// <summary>
        /// 复位：2A(STOP) 关闭上报 + 2C(清除定义) 清空动态 DID。
        /// </summary>
        private async Task<int> ResetPeriodDidAsync()
        {
            if (!_uds.Running) return 0;

            int result = 0;
            using CancellationTokenSource timeoutCts = new CancellationTokenSource(StopRequestTimeoutMs);
            CancellationToken token = timeoutCts.Token;

            try
            {
                Service2a service2a = new Service2a
                {
                    Mode = Service2a.STOP,
                    Ids = new byte[] { (byte)(DYNAMIC_DID & 0xFF) }
                };
                var ack = await _uds.Request2aAsync(service2a.BuildRequest(), token);
                if (ack.Result != 0 && ack.Response != null)
                {
                    result = service2a.ParseResponse(ack.Response);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "实时监控：2A(STOP) 下发失败");
            }

            try
            {
                Service2c service2c = new Service2c
                {
                    Id = DYNAMIC_DID,
                    Subfunc = Service2c.CLEAR_DEFINITION,
                    SourceDataIds = new List<SourceDataId> { new SourceDataId { Id = DYNAMIC_DID } }
                };
                Pdu? response = await _uds.Request(service2c.BuildRequest(), token);
                if (response != null)
                {
                    result = Math.Min(result, service2c.ParseResponse(response));
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "实时监控：2C(CLEAR) 下发失败");
            }

            return result;
        }

        /// <summary>
        /// 周期帧接收循环：从 Uds 的周期通道取 2A 上报帧并解析。
        /// </summary>
        private async Task ReceiveLoopAsync(CancellationToken token)
        {
            // 复用同一份 2A 报文对象来解析周期帧：首字节为动态 DID 低字节时进入 ParsePayload。
            Service2a service2a = new Service2a
            {
                Ids = new byte[] { (byte)(DYNAMIC_DID & 0xFF) },
                ParsePayload = reader =>
                {
                    // 一帧里可能携带多组源 DID 数据，按定义顺序依次解析。
                    while (reader.BaseStream.Position < reader.BaseStream.Length)
                    {
                        _dynamicDid.ParseResponse(reader);
                    }
                    return 0;
                }
            };

            while (!token.IsCancellationRequested)
            {
                try
                {
                    Pdu? pdu = await _uds.ReceivePeriodicPduAsync(token);
                    if (pdu == null) continue;

                    if (service2a.ParseResponse(pdu) != 0) continue;

                    Interlocked.Increment(ref _frameCount);
                    Interlocked.Increment(ref _pendingFrames);
                    _lastFrameMs = HighResolutionTimer.Milliseconds;

                    // 先刷新界面，再入队落盘：界面响应优先，CSV 写入由后台线程完成
                    NotifyUiIfDue();
                    AppendCsvRow();
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "实时监控：解析周期上报帧失败");
                }
            }
        }

        /// <summary>
        /// 每次（重）连接时清零帧数统计与速率，并把实时值置为无效（显示 FF），
        /// 等首帧周期数据到达后自动恢复显示。
        /// </summary>
        public void ResetStatistics()
        {
            Interlocked.Exchange(ref _frameCount, 0);
            Interlocked.Exchange(ref _pendingFrames, 0);
            _frameRate = 0;
            _lastRateMs = HighResolutionTimer.Milliseconds;
            _lastFrameMs = 0;
            _faultCode = 0;
            _historicalFaultCode = 0;
            _mcuTemperature = 0;
            _busVoltage = 0;
            _phaseCurrent = 0;
            _iqCurrent = 0;
            _idCurrent = 0;
            _motorState = 0;
            _gearPosition = 0;

            // 量程按“本次连接”重新起算：否则上一轮测试的大电流/高电压峰值会把新曲线压成一条贴底的直线
            _busCurrentPeak = 0;
            _motorSpeedPeak = 0;
            _phaseCurrentPeak = 0;
            _busVoltagePeak = 0;

            // 注意：各通道的临时降级标记（历史故障 / Iq-Id / MCU 温度 / 母线电压）由 StartCoreAsync
            // 在 2C 定义之前统一恢复，这里不要改，否则会和本次实际下发的定义顺序不一致。

            InvalidateData("连接重置");

            void applyCount()
            {
                OnPropertyChanged(nameof(FrameCountText));
                OnPropertyChanged(nameof(FrameRateText));
                OnPropertyChanged(nameof(BusCurrentMaximum));
                OnPropertyChanged(nameof(MotorSpeedMaximum));
                OnPropertyChanged(nameof(PhaseCurrentMaximum));
                OnPropertyChanged(nameof(BusVoltageMaximum));
            }

            Dispatcher? dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.HasShutdownStarted && !dispatcher.CheckAccess())
            {
                dispatcher.InvokeAsync(applyCount, DispatcherPriority.Background);
            }
            else
            {
                applyCount();
            }
        }

        /// <summary>
        /// 数据新鲜度检查（500ms 一次）：监控中超过时限没有新帧才置为无效（显示 FF）；
        /// 已主动停止上报时保留最后一次数据，不做超时清理。
        /// </summary>
        private void CheckDataFreshness()
        {
            if (!IsMonitoring) return;
            if (!_dataValid) return;

            long now = HighResolutionTimer.Milliseconds;
            if (_lastFrameMs <= 0 || now - _lastFrameMs > DataStaleTimeoutMs)
            {
                Log.Debug("实时监控：已 {Silence}ms 未收到新帧，数据置为无效（显示 FF）", now - _lastFrameMs);
                InvalidateData("数据超时");
            }
        }

        /// <summary>
        /// 把实时数据标记为无效：界面四项显示 FF、仪表归零、帧率显示 FF。
        /// </summary>
        private void InvalidateData(string reason)
        {
            void apply()
            {
                _dataValid = false;
                _frameRate = 0;
                RaiseDataProperties();

                // 故障明细表同时清空，避免断连后仍挂着上一次的故障条目
                if (FaultItems.Count > 0)
                {
                    FaultItems.Clear();
                    OnPropertyChanged(nameof(FaultSummaryText));
                }

                if (HistoricalFaultItems.Count > 0)
                {
                    HistoricalFaultItems.Clear();
                }

                // 相电流曲线同步清空，断连后不残留上一次的走势
                if (PhaseCurrentHistory.Count > 0)
                {
                    PhaseCurrentHistory.Clear();
                }

                if (PhaseCurrentTimes.Count > 0)
                {
                    PhaseCurrentTimes.Clear();
                }

                // 母线电压曲线同理
                if (BusVoltageHistory.Count > 0)
                {
                    BusVoltageHistory.Clear();
                }

                if (BusVoltageTimes.Count > 0)
                {
                    BusVoltageTimes.Clear();
                }
            }

            Dispatcher? dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.HasShutdownStarted && !dispatcher.CheckAccess())
            {
                dispatcher.InvokeAsync(apply, DispatcherPriority.Background);
            }
            else
            {
                apply();
            }

            Log.Debug("实时监控：数据置为无效（{Reason}），界面显示 FF", reason);
        }

        /// <summary>推送与实时数据相关的全部显示属性。</summary>
        private void RaiseDataProperties()
        {
            OnPropertyChanged(nameof(BusCurrentText));
            OnPropertyChanged(nameof(MotorSpeedText));
            OnPropertyChanged(nameof(MotorTemperatureText));
            OnPropertyChanged(nameof(FaultCodeText));
            OnPropertyChanged(nameof(FaultText));
            OnPropertyChanged(nameof(HasFault));
            OnPropertyChanged(nameof(HistoricalFaultCodeText));
            OnPropertyChanged(nameof(HistoricalFaultText));
            OnPropertyChanged(nameof(HasHistoricalFault));
            OnPropertyChanged(nameof(BusCurrentValue));
            OnPropertyChanged(nameof(MotorSpeedValue));
            OnPropertyChanged(nameof(MotorTemperatureValue));
            OnPropertyChanged(nameof(PhaseCurrentText));
            OnPropertyChanged(nameof(IqCurrentText));
            OnPropertyChanged(nameof(IdCurrentText));
            OnPropertyChanged(nameof(McuTemperatureValue));
            OnPropertyChanged(nameof(BusVoltageValue));
            OnPropertyChanged(nameof(BusVoltageMaximum));
            OnPropertyChanged(nameof(PhaseCurrentValue));
            // 曲线左上角/右上角的 FF 与真实值切换靠这两个有效位，漏通知就会出现“有曲线但一直显示 FF”
            OnPropertyChanged(nameof(PhaseCurrentValid));
            OnPropertyChanged(nameof(BusVoltageValid));
            OnPropertyChanged(nameof(MotorStateText));
            OnPropertyChanged(nameof(MotorStateValid));
            OnPropertyChanged(nameof(MotorStateIsFault));
            OnPropertyChanged(nameof(GearText));
            OnPropertyChanged(nameof(GearValid));
            OnPropertyChanged(nameof(DataValid));
            OnPropertyChanged(nameof(FrameRateText));
        }

        /// <summary>
        /// 限频推送 UI 刷新（下位机上报频率远高于 UI 刷新需求）。
        /// </summary>
        private void NotifyUiIfDue()
        {
            long now = HighResolutionTimer.Milliseconds;
            if (now - _lastNotifyMs < UiNotifyMinIntervalMs) return;
            _lastNotifyMs = now;

            Dispatcher? dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted)
            {
                UpdateValues();
                return;
            }

            dispatcher.InvokeAsync(UpdateValues, DispatcherPriority.Background);
        }

        /// <summary>
        /// 把解析到的信号值搬到界面属性上（必须在 UI 线程执行）。
        /// </summary>
        private void UpdateValues()
        {
            // 已停止/断连时丢弃迟到的刷新，保持 FF 显示；否则说明刚解析到真实帧，数据恢复有效
            if (!IsMonitoring)
            {
                return;
            }

            // FF → 真实值这一次切换打一条日志：定位"到底帧有没有到、5 个通道解出来是什么"
            bool recoveringFromInvalid = !_dataValid;
            _dataValid = true;

            long now = HighResolutionTimer.Milliseconds;
            long frames = Interlocked.Exchange(ref _pendingFrames, 0);
            long elapsed = now - _lastRateMs;
            if (elapsed > 0)
            {
                _frameRate = (int)(frames * 1000L / elapsed);
                _lastRateMs = now;
            }

            _busCurrent = ToDouble(BusCurrentSignal);
            _motorSpeed = ToDouble(MotorSpeedSignal);
            _motorTemperature = ToDouble(MotorTemperatureSignal);

            // 量程只增不减：峰值一旦抬高，仪表上限就固定住，不会跟随回落
            bool busRangeChanged = false;
            if (_busCurrent > _busCurrentPeak)
            {
                _busCurrentPeak = _busCurrent;
                busRangeChanged = true;
            }

            bool speedRangeChanged = false;
            if (_motorSpeed > _motorSpeedPeak)
            {
                _motorSpeedPeak = _motorSpeed;
                speedRangeChanged = true;
            }

            uint fault = (uint)Math.Max(0, (long)ToDouble(FaultCodeSignal));
            bool faultChanged = fault != _faultCode;
            _faultCode = fault;

            uint historicalFault = (uint)Math.Max(0, (long)ToDouble(HistoricalFaultCodeSignal));
            bool historicalFaultChanged = historicalFault != _historicalFaultCode;
            _historicalFaultCode = historicalFault;

            // 相电流 = √(Iq² + Id²)；两路都是 S16 经 A 标定后的安培值
            _iqCurrent = ToDouble(IqCurrentSignal);
            _idCurrent = ToDouble(IdCurrentSignal);
            if (double.IsNaN(_iqCurrent) || double.IsInfinity(_iqCurrent)) _iqCurrent = 0;
            if (double.IsNaN(_idCurrent) || double.IsInfinity(_idCurrent)) _idCurrent = 0;
            _phaseCurrent = Math.Sqrt(_iqCurrent * _iqCurrent + _idCurrent * _idCurrent);

            bool phaseRangeChanged = false;
            if (_phaseCurrent > _phaseCurrentPeak)
            {
                _phaseCurrentPeak = _phaseCurrent;
                phaseRangeChanged = true;
            }

            // MCU 温度 / 母线电压：后加通道，未启用时保持 0，界面由 Text 属性显示 N/A
            _mcuTemperature = ToDouble(McuTemperatureSignal);
            _busVoltage = ToDouble(BusVoltageSignal);

            bool busVoltageRangeChanged = false;
            if (_busVoltage > _busVoltagePeak)
            {
                _busVoltagePeak = _busVoltage;
                busVoltageRangeChanged = true;
            }

            // 电机状态（0x0701，U8）：只做文字显示，不进曲线
            _motorState = (int)Math.Round(ToDouble(MotorStateSignal), MidpointRounding.AwayFromZero);
            // 档位（0x0D102，U8）：只做文字显示，不进曲线
            _gearPosition = (int)Math.Round(ToDouble(GearPositionSignal), MidpointRounding.AwayFromZero);

            // 通道没在本次 2C 定义里（固件不认该源 DID）时不要入曲线：
            // 否则会画出贴底的一条 0 值直线，看起来像“有数据但图形没了”。
            if (_phaseCurrentChannelEnabled)
            {
                AppendPhaseCurrentSample(_phaseCurrent);
            }

            if (_busVoltageChannelEnabled)
            {
                AppendBusVoltageSample(_busVoltage);
            }

            OnPropertyChanged(nameof(BusCurrentText));
            OnPropertyChanged(nameof(MotorSpeedText));
            OnPropertyChanged(nameof(MotorTemperatureText));
            OnPropertyChanged(nameof(BusCurrentValue));
            OnPropertyChanged(nameof(MotorSpeedValue));
            OnPropertyChanged(nameof(MotorTemperatureValue));
            OnPropertyChanged(nameof(FaultCodeText));
            OnPropertyChanged(nameof(FaultText));
            OnPropertyChanged(nameof(HasFault));
            OnPropertyChanged(nameof(HistoricalFaultCodeText));
            OnPropertyChanged(nameof(HistoricalFaultText));
            OnPropertyChanged(nameof(HasHistoricalFault));
            OnPropertyChanged(nameof(PhaseCurrentText));
            OnPropertyChanged(nameof(IqCurrentText));
            OnPropertyChanged(nameof(IdCurrentText));
            OnPropertyChanged(nameof(PhaseCurrentValid));
            OnPropertyChanged(nameof(BusVoltageValid));
            OnPropertyChanged(nameof(McuTemperatureValue));
            OnPropertyChanged(nameof(BusVoltageValue));
            OnPropertyChanged(nameof(BusVoltageMaximum));
            OnPropertyChanged(nameof(PhaseCurrentValue));
            OnPropertyChanged(nameof(DataValid));
            OnPropertyChanged(nameof(FrameRateText));
            OnPropertyChanged(nameof(FrameCountText));
            OnPropertyChanged(nameof(MotorStateText));
            OnPropertyChanged(nameof(MotorStateValue));
            OnPropertyChanged(nameof(MotorStateValid));
            OnPropertyChanged(nameof(MotorStateIsFault));
            OnPropertyChanged(nameof(GearText));
            OnPropertyChanged(nameof(GearValue));
            OnPropertyChanged(nameof(GearValid));

            if (busRangeChanged) OnPropertyChanged(nameof(BusCurrentMaximum));
            if (speedRangeChanged) OnPropertyChanged(nameof(MotorSpeedMaximum));
            if (phaseRangeChanged) OnPropertyChanged(nameof(PhaseCurrentMaximum));
            if (busVoltageRangeChanged) OnPropertyChanged(nameof(BusVoltageMaximum));
            if (faultChanged) RefreshFaultItems();
            if (historicalFaultChanged) RefreshHistoricalFaultItems();

            if (recoveringFromInvalid)
            {
                Log.Information(
                    "实时监控：收到有效帧，FF 取消 → 母线 {Bus:F1}A / 转速 {Speed:F0}RPM / 温度 {Temp:F1}℃ / 故障 0x{Fault:X4} / 历史故障 0x{Historical:X4} / Iq {Iq:F2}A / Id {Id:F2}A / 相电流 {Phase:F2}A / MCU温度 {McuTemp:F1}℃ / 母线电压 {BusVolt:F1}V",
                    _busCurrent, _motorSpeed, _motorTemperature, _faultCode, _historicalFaultCode, _iqCurrent, _idCurrent, _phaseCurrent, _mcuTemperature, _busVoltage);
            }
        }

        /// <summary>
        /// 按当前位掩码刷新故障明细列表（故障可能同时存在多项）。
        /// </summary>
        private void RefreshFaultItems()
        {
            FaultItems.Clear();
            foreach (string name in TestingSoftwareViewModel.GetFaultNames(_faultCode))
            {
                FaultItems.Add(name);
            }

            OnPropertyChanged(nameof(FaultSummaryText));
        }

        /// <summary>
        /// 按历史故障位掩码刷新历史故障明细列表。
        /// </summary>
        private void RefreshHistoricalFaultItems()
        {
            HistoricalFaultItems.Clear();
            foreach (string name in TestingSoftwareViewModel.GetFaultNames(_historicalFaultCode))
            {
                HistoricalFaultItems.Add(name);
            }
        }

        /// <summary>
        /// 把一帧相电流压入曲线缓冲，超出容量时丢最早的采样点。
        /// </summary>
        private void AppendPhaseCurrentSample(double value)
        {
            DateTime stamp = DateTime.Now;
            while (PhaseCurrentHistory.Count >= PhaseCurrentHistoryCapacity)
            {
                PhaseCurrentHistory.RemoveAt(0);
                if (PhaseCurrentTimes.Count > 0) PhaseCurrentTimes.RemoveAt(0);
            }

            PhaseCurrentHistory.Add(value);
            PhaseCurrentTimes.Add(stamp);
        }

        /// <summary>
        /// 把一帧母线电压压入曲线缓冲，超出容量时丢最早的采样点。
        /// </summary>
        private void AppendBusVoltageSample(double value)
        {
            DateTime stamp = DateTime.Now;
            while (BusVoltageHistory.Count >= PhaseCurrentHistoryCapacity)
            {
                BusVoltageHistory.RemoveAt(0);
                if (BusVoltageTimes.Count > 0) BusVoltageTimes.RemoveAt(0);
            }

            BusVoltageHistory.Add(value);
            BusVoltageTimes.Add(stamp);
        }

        /// <summary>
        /// 读取信号的数值；字符串类型或解析失败时返回 0。
        /// </summary>
        private static double ToDouble(SignalViewModel signal)
        {
            try
            {
                object? value = signal.Value;
                if (value == null) return 0;
                return Convert.ToDouble(value);
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static SignalViewModel CreateSignal(UInt16 id, string name, string unit, int type, byte offset = 1, bool keepFraction = false)
        {
            SignalModel model = new SignalModel
            {
                Id = id,
                Name = name,
                Unit = unit,
                Type = type,
                Offset = offset,
                KeepRawFraction = keepFraction
            };

            return new SignalViewModel(model);
        }

        /// <summary>
        /// 通知属性变更。
        /// </summary>
        protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
