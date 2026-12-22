using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Runtime.InteropServices; // ★★★ 新增：引用用于内存修剪的库
using System.Reflection; // ★★★ 新增：用于反射关闭历史记录
using System.Net.NetworkInformation;
using Microsoft.Win32;
using LibreHardwareMonitor.Hardware;
using LiteMonitor.src.Core;
using System.Linq;
using System.Threading;

namespace LiteMonitor.src.SystemServices
{
    public sealed class HardwareMonitor : IDisposable
    {
        #region Singleton & Events
        public static HardwareMonitor? Instance { get; private set; }
        public event Action? OnValuesUpdated;
        /// <summary>首屏硬件类别已完成 Open + 预热时触发（用于立即刷新一次 UI）。</summary>
        public event Action? OnInitialized;
        public bool IsInitialHardwareReady => _initialHardwareReady;
        #endregion

        private volatile bool _initialHardwareReady = false;

        #region Private Fields
        private readonly Settings _cfg;
        private readonly Computer _computer;
        private readonly object _lock = new object();

        // 拆分出的子服务
        private readonly SensorMap _sensorMap;
        private readonly NetworkManager _networkManager;
        private readonly DiskManager _diskManager;
        private readonly FpsCounter _fpsCounter;
        private readonly DriverInstaller _driverInstaller;
        private readonly HardwareValueProvider _valueProvider;

        // 性能计数器管理器
        private readonly PerformanceCounterManager _perfCounterManager;

        private readonly Dictionary<string, float> _lastValidMap = new();
        
        // 状态标记 (防止并发重载)
        private volatile bool _isReloading = false;
        private volatile bool _isOpening = false;
        private bool _gpuMapRepairAttempted = false;
        // [Fix] 自动重载节流（电源恢复 / 网络恢复 / 网速传感器失效）
        private long _lastAutoReloadTick = 0;

        // 计时器相关
        private long _tickCounter = 0;
        private double _secondAccumulator = 0;
        private long _secondsCounter = 0;
        private DateTime _lastTrafficTime = DateTime.Now;
        #endregion

        #region Public Properties
        // [新增] 允许 UI 层访问原始硬件树（用于硬件信息面板）
        public IComputer ComputerInstance => _computer;
        public object SyncLock => _lock;
        #endregion

        #region Constructor
        public HardwareMonitor(Settings cfg)
        {
            _cfg = cfg;
            Instance = this;

            // 1. 初始化 Computer
            // [Optimization] 首屏只启用「settings.json 里的显示项」用到的硬件类别，
            // 其余类别等首屏数据出来后由后台补扫（不再写死）。
            var initialNeeds = GetInitialHardwareNeeds(cfg);
            bool needController = ShouldEnableController();

            _computer = new Computer()
            {
                IsCpuEnabled = initialNeeds.Cpu,
                IsGpuEnabled = initialNeeds.Gpu,
                IsMemoryEnabled = initialNeeds.Memory,
                IsNetworkEnabled = initialNeeds.Network,
                IsStorageEnabled = initialNeeds.Storage,
                IsMotherboardEnabled = initialNeeds.Motherboard,

                // ★★★ 优化 T0：动态开启控制器扫描 ★★★
                // 默认关闭以避免 USB 冲突，仅当需要风扇/水泵时开启
                IsControllerEnabled = needController, 

                IsBatteryEnabled = initialNeeds.Battery,

                // 顺便确保 PSU 也关闭（通常不需要监控电源模块，除非是高端 Corsair 电源）
                IsPsuEnabled = false
            };

            // ★★★ [新增] 1. 初始化计数器管理器 (必须在 ValueProvider 之前) ★★★
            _perfCounterManager = new PerformanceCounterManager();

            // 2. 初始化服务
            _sensorMap = new SensorMap();
            _networkManager = new NetworkManager(_perfCounterManager);
            _diskManager = new DiskManager();
            _driverInstaller = new DriverInstaller(cfg, ReloadComputerSafe, ReleaseComputerForDriverInstall);
            _fpsCounter = new FpsCounter(_driverInstaller); // <--- 新增

            // ★★★ [修改] 2. 将 Manager 注入给 ValueProvider ★★★
            _valueProvider = new HardwareValueProvider(
                _computer, 
                cfg, 
                _sensorMap, 
                _networkManager, 
                _diskManager, 
                _fpsCounter, 
                _perfCounterManager, 
                _lock,
                _lastValidMap
            );

            // ★★★ [Fix] 监听系统唤醒 / 网络恢复：休眠后 LHM 缓存的网卡对象会失效（网速恒 0），
            // 必须在恢复时重开 LHM，而不是只重置原生适配器。
            try
            {
                SystemEvents.PowerModeChanged += OnPowerModeChanged;
                NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
            }
            catch { }

            // 3. 异步启动 (唯一优化：不卡UI)
            InitializeAsync();
        }
        #endregion

        #region Public Methods

        public float? Get(string key)
        {
            return _isOpening ? _valueProvider.GetStartupValue(key) : _valueProvider.GetValue(key);
        }

        public string GetNetworkIP() => _networkManager.GetCurrentIP();

        // ★★★ 新增：允许主程序手动触发驱动检查 (用于解决启动弹窗冲突) ★★★
        public Task SmartCheckDriver() => _driverInstaller.SmartCheckDriver();

        // ★★★ [新增] 动态刷新硬件配置 (热切换) ★★★
        public void RefreshHardwareConfig()
        {
            // 1. 计算期望状态
            bool targetState = ShouldEnableController();

            // 2. 检查当前状态 (无需加锁，bool读写原子且 IsControllerEnabled 只是个属性)
            bool currentState = _computer.IsControllerEnabled;

            // 3. 如果状态一致，无需操作
            if (targetState == currentState) return;

            // ★★★ [需求变更] 关闭风扇/水泵不需要重载，仅首次开启时重载 ★★★
            // 避免关闭监控项时触发重载导致软件短暂卡顿或设备重连
            // 如果当前已开启 (true) 且目标是关闭 (false)，则保持开启状态，不执行重载
            if (currentState && !targetState)
            {
                System.Diagnostics.Debug.WriteLine($"[HotSwap] Controller disable requested but ignored to avoid reload (Latch Mode).");
                return;
            }

            // 4. 状态变更 (False -> True)，触发异步重载
            System.Diagnostics.Debug.WriteLine($"[HotSwap] Controller State Change: {currentState} -> {targetState}");

            // Fire-and-forget 异步任务，避免阻塞 UI
            Task.Run(() =>
            {
                // 更新配置属性
                _computer.IsControllerEnabled = targetState;

                // 触发安全重载
                // 由于 ReloadComputerSafe 全程持有 _lock，
                // 而 UpdateAll 和 GetValue 都改用了 TryEnter，
                // 所以这里会独占 _lock 几秒钟，期间 UI 不会卡死（只会显示空数据）。
                ReloadComputerSafe();
            });
        }

        public void UpdateAll()
        {
            if (_isOpening) return;

            // [Fix #290] 标记是否需要触发重载（因硬件变更或故障）
            bool needsReload = false;

            try
            {
                // 1. 更新计时器
                double timeDelta = UpdateTiming();

                // 2. 计算更新需求
                var requirements = CheckUpdateRequirements();

                _valueProvider.OnUpdateTickStarted();

                lock (_lock)
                {
                    // 每十分钟兜底重建后，同步取值缓存，避免继续使用旧传感器对象。
                    if (_sensorMap.EnsureFresh(_computer, _cfg))
                        _valueProvider.PreCacheAllSensors(_sensorMap);

                    // 3秒一次 (慢速扫描)
                    bool isSlowScanTick = (_secondsCounter % 3 == 0); 
                    // 10秒一次 (磁盘后台扫描)
                    bool needDiskBgScan = (_secondsCounter % 10 == 0);
                    bool repairGpuMapAfterLoop = false;

                    // [新增] 「全部网卡」聚合模式：本轮统一更新所有网络硬件并汇总累计（SMB 只扣一次）
                    bool aggregateNetwork = requirements.NeedNet && NetworkManager.IsAllNetworksPreferred(_cfg);
                    if (aggregateNetwork)
                    {
                        var netHws = _computer.Hardware.Where(h => h.HardwareType == HardwareType.Network).ToList();
                        _networkManager.ProcessUpdateAll(netHws, _cfg, timeDelta, isSlowScanTick);
                    }

                    foreach (var hw in _computer.Hardware)
                    {
                        if (hw.HardwareType == HardwareType.Cpu && requirements.NeedCpu) { hw.Update(); continue; }
                        
                        // [Fix #290] 显卡防闪退保护：双显卡切换时 Update 可能抛出异常
                        if (IsGpu(hw) && requirements.NeedGpu) 
                        { 
                            if (!requirements.ForceAll && !ShouldUpdateGpuHardware(hw)) continue;

                            try
                            {
                                hw.Update();
                                if (ShouldRepairGpuSensorMap()) repairGpuMapAfterLoop = true;
                            }
                            catch (Exception ex)
                            {
                                System.Diagnostics.Debug.WriteLine($"[GPU Error] Update failed: {ex.Message}");
                                needsReload = true;
                            }
                            continue; 
                        }

                        if (hw.HardwareType == HardwareType.Memory && requirements.NeedMem) { hw.Update(); continue; }
                        if (hw.HardwareType == HardwareType.Battery && requirements.NeedBat) { hw.Update(); continue; }

                        if (hw.HardwareType == HardwareType.Network && requirements.NeedNet)
                        {
                            // ★★★ 修复：使用正确的 timeDelta，而不是 requirements.TimeDelta (它是0) ★★★
                            // [新增] 「全部网卡」聚合模式已在上方统一处理，这里只处理单卡模式
                            if (!aggregateNetwork)
                                _networkManager.ProcessUpdate(hw, _cfg, timeDelta, isSlowScanTick);
                            continue;
                        }
                        if (hw.HardwareType == HardwareType.Storage && requirements.NeedDisk)
                        {
                            _diskManager.ProcessUpdate(hw, _cfg, isSlowScanTick, needDiskBgScan);
                            continue;
                        }
                        
                        // 递归更新主板 (Motherboard / SuperIO)
                        if (IsMoboOrCooler(hw) && requirements.NeedMobo)
                        {
                             // ★★★ [优化] 降低更新频率：主板传感器每 3 秒更新一次，减少 I/O 阻塞 ★★★
                             // [Fix] 无论是否 ForceAll (WebServer)，只要是 SuperIO 这种慢速设备，
                             // 都必须强制跟随慢速扫描周期 (isSlowScanTick)，禁止高频更新。
                             if (isSlowScanTick)
                             {
                                 UpdateWithSubHardware(hw);
                             }
                             continue;
                        }
                    }

                    if (repairGpuMapAfterLoop)
                    {
                        RepairGpuSensorMap();
                    }
                }
                
                // 任务错峰执行 (调用 SystemOptimizer)
                SystemOptimizer.RunMaintenanceTasks(_secondsCounter);
                
                OnValuesUpdated?.Invoke();
            }
            catch { }

            // [Fix] 网速传感器失效（原生 IPv4 有流量但 LHM 吞吐恒 0）→ 自动重载网卡对象
            if (_networkManager.TakeStaleSensorFlag() && !_isReloading)
            {
                RequestAutoReload("NetworkSensorStale", 500);
            }

            // [Fix #290] 硬件故障自动恢复
            // 如果检测到 GPU 丢失或驱动崩溃，触发安全重载以刷新硬件列表
            if (needsReload && !_isReloading)
            {
                _isReloading = true;
                System.Diagnostics.Debug.WriteLine("[HardwareMonitor] Hardware change detected, triggering reload...");
                
                // 异步延迟重载，给硬件切换留出缓冲时间
                Task.Run(async () => 
                {
                    try
                    {
                        await Task.Delay(2000); // 等待 2秒让系统硬件列表稳定
                        ReloadComputerSafe();
                    }
                    finally
                    {
                        _isReloading = false;
                    }
                });
            }
        }

        public void CleanMemory(Action<int>? onProgress = null) => SystemOptimizer.CleanMemory(onProgress);

        public void Dispose()
        {
            try
            {
                SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            }
            catch { }

            // ★★★ 核心修复：加锁！防止与正在运行的 UpdateAll() 冲突 ★★★
            lock (_lock)
            {
                try 
                {
                    // 将 Close 操作放入锁内，确保此时 UpdateAll 不在运行
                    _computer.Close(); 
                }
                catch (Exception ex)
                {
                    // 吞掉关闭时的异常，防止弹窗报错困扰用户
                    System.Diagnostics.Debug.WriteLine($"Dispose Error: {ex.Message}");
                }
            }

            _valueProvider.Dispose();
            _perfCounterManager.Dispose(); // ★★★ [新增] 释放计数器资源 ★★★
            _fpsCounter.Dispose(); // <--- 新增
            _networkManager.ClearCache();
            _diskManager.ClearCache(); // 漏掉的，补上
        }
        #endregion

        #region Private Helpers (Logic)

        private void InitializeAsync()
        {
            Task.Run(async () =>
            {
                _isOpening = true;
                try
                {
                    // ★★★ [新增] 启动计数器预热 (不阻塞主 UI) ★★★
                    _perfCounterManager.InitializeAsync();

                    lock (_lock)
                    {
                        // LHM 打开双 Nvidia 显卡时可能很慢。启动阶段 Get() 已改走性能计数器兜底，
                        // 这里继续加锁只会让设置页等硬件树稳定，不会拖住 CPU/MEM/DISK 首屏数据。
                        _computer.Open();

                        // [Optimization] 对首屏已打开的硬件先做一次 Update 预热，
                        // 这样首屏第一帧就能拿到数值，而不用再等一个刷新周期。
                        WarmUpOpenedHardware();

                        // 仅在启用 GPU 监控或网页服务时预热显卡，确保延迟出现的传感器能进入映射。
                        _sensorMap.Rebuild(_computer, _cfg);
                        
                        // ★★★ [新增] 静态化预热：将所有传感器对象存入 Provider 缓存 ★★★
                        _valueProvider.PreCacheAllSensors(_sensorMap);
                    }

                    _isOpening = false;
                    _initialHardwareReady = true;
                    try { OnInitialized?.Invoke(); } catch { }

                    // [Optimization] 首屏用到的硬件类别已就绪 → 其余类别放到后台异步补扫
                    StartDeferredHardwareLoad();

                    // 首轮缓存就绪后再做历史记录禁用和内存整理，避免延后第一屏数据。
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(3000);

                        lock (_lock)
                        {
                            DisableSensorHistory();
                        }

                        // 优化 T1：启动后大扫除
                        GC.Collect(2, GCCollectionMode.Forced, true, true);
                        SystemOptimizer.TrimWorkingSet();
                    });
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Init Error: {ex.Message}");
                }
                finally
                {
                    _isOpening = false;
                }
            });
        }

        // [Optimization] 首屏就绪后后台补扫其余硬件类别
        private volatile bool _deferredHardwareLoadStarted = false;

        private void StartDeferredHardwareLoad()
        {
            if (_deferredHardwareLoadStarted) return;
            _deferredHardwareLoadStarted = true;

            _ = Task.Run(async () =>
            {
                try
                {
                    // 让首屏先渲染/稳定一下
                    await Task.Delay(250).ConfigureAwait(false);

                    // CPU 放在最前：GPU（Intel 核显组）依赖 CPU 节点
                    if (!_computer.IsCpuEnabled)
                        EnableDeferredCategory("CPU", () => _computer.IsCpuEnabled = true);

                    if (!_computer.IsNetworkEnabled)
                        EnableDeferredCategory("Network", () => _computer.IsNetworkEnabled = true);

                    if (!_computer.IsBatteryEnabled)
                        EnableDeferredCategory("Battery", () =>
                        {
                            _computer.IsBatteryEnabled = true;
                            WarmUpBatterySensors();
                        });

                    if (!_computer.IsMotherboardEnabled)
                        EnableDeferredCategory("Motherboard", () =>
                        {
                            _computer.IsMotherboardEnabled = true;
                            WarmUpMotherboardSensors();
                        });

                    if (!_computer.IsStorageEnabled)
                        EnableDeferredCategory("Storage", () => _computer.IsStorageEnabled = true);

                    if (!_computer.IsGpuEnabled)
                        EnableDeferredCategory("GPU", () => _computer.IsGpuEnabled = true);

                    // 内存硬件（SPD 读取）在部分机器上非常慢（可达数秒），放到最后补扫，避免阻塞其他类别
                    if (!_computer.IsMemoryEnabled)
                        EnableDeferredCategory("Memory", () => _computer.IsMemoryEnabled = true);
                }
                catch { }
            });
        }

        private void EnableDeferredCategory(string name, Action enableAction)
        {
            try
            {
                enableAction();

                // 新加入的传感器也要禁用历史记录，避免它们保留 24h 数据导致内存增长
                DisableSensorHistory();

                lock (_lock)
                {
                    _sensorMap.Rebuild(_computer, _cfg);
                    _valueProvider.PreCacheAllSensors(_sensorMap);
                }

                System.Diagnostics.Debug.WriteLine($"[HardwareMonitor] Deferred hardware loaded: {name}");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[HardwareMonitor] Deferred hardware '{name}' failed: {ex.Message}");
            }
        }

        private readonly struct InitialHardwareNeeds
        {
            public bool Cpu { get; init; }
            public bool Gpu { get; init; }
            public bool Memory { get; init; }
            public bool Network { get; init; }
            public bool Storage { get; init; }
            public bool Battery { get; init; }
            public bool Motherboard { get; init; }
        }

        /// <summary>
        /// [Optimization] 从设置文件加载后的显示项（MonitorItems 中 VisibleInPanel/VisibleInTaskbar）
        /// 推导首屏需要扫描的硬件类别，而不是写死固定列表。
        /// </summary>
        private static InitialHardwareNeeds GetInitialHardwareNeeds(Settings cfg)
        {
            bool cpu = false, gpu = false, mem = false, net = false, storage = false, battery = false, mobo = false;

            var items = cfg.MonitorItems;
            if (items != null)
            {
                foreach (var item in items)
                {
                    if (item == null || !(item.VisibleInPanel || item.VisibleInTaskbar)) continue;
                    string key = item.Key ?? "";

                    // 主板/风扇/水泵类（位于 SuperIO / Controller / 主板硬件树）
                    if (key.StartsWith("MOBO", StringComparison.OrdinalIgnoreCase) ||
                        key.StartsWith("CASE.Fan", StringComparison.OrdinalIgnoreCase) ||
                        key.StartsWith("CPU.Fan", StringComparison.OrdinalIgnoreCase) ||
                        key.StartsWith("CPU.Pump", StringComparison.OrdinalIgnoreCase))
                    {
                        mobo = true;
                    }
                    else if (key.StartsWith("CPU", StringComparison.OrdinalIgnoreCase)) cpu = true;
                    else if (key.StartsWith("GPU", StringComparison.OrdinalIgnoreCase)) gpu = true;
                    // 首屏只需要 MEM.Load 时无需打开 LHM 的内存硬件：
                    // 该值由 Windows 性能计数器 / GlobalMemoryStatusEx 提供，而 LHM 内存硬件
                    // 在部分机器上会读取 SPD（耗时 4 秒以上），会明显拖慢首屏。
                    // 其余 MEM.* 键（未来扩展）仍按需启用内存硬件。
                    else if (key.StartsWith("MEM", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!key.Equals("MEM.Load", StringComparison.OrdinalIgnoreCase)) mem = true;
                    }
                    else if (key.StartsWith("NET", StringComparison.OrdinalIgnoreCase) ||
                             key.StartsWith("DATA", StringComparison.OrdinalIgnoreCase)) net = true;
                    else if (key.StartsWith("DISK", StringComparison.OrdinalIgnoreCase)) storage = true;
                    else if (key.StartsWith("BAT", StringComparison.OrdinalIgnoreCase)) battery = true;
                    // FPS / DASH.* / 插件项 不依赖 LHM 硬件类别
                }
            }

            // LHM 的 Intel 核显组依赖 CPU 节点：显示 GPU 时同时启用 CPU
            if (gpu) cpu = true;

            return new InitialHardwareNeeds
            {
                Cpu = cpu,
                Gpu = gpu,
                Memory = mem,
                Network = net,
                Storage = storage,
                Battery = battery,
                Motherboard = mobo
            };
        }

        // ★★★ [新增] 动态判断是否需要开启控制器 ★★★
        private bool ShouldEnableController()
        {
            // 检查是否开启了任何需要读取外部控制器的监控项。
            // 主板温度走 Motherboard/SuperIO 硬件树，不应该因此打开 Controller 扫描。
            if (_cfg.IsAnyEnabled("CPU.Fan")) return true;
            if (_cfg.IsAnyEnabled("CPU.Pump")) return true;
            if (_cfg.IsAnyEnabled("CASE.Fan")) return true;
            return false;
        }

        /// <summary>
        /// [Optimization] 对各已打开的硬件做一次预热 Update（含子硬件），
        /// 让首屏第一帧即可拿到传感器数值。
        /// </summary>
        private void WarmUpOpenedHardware()
        {
            foreach (var hw in _computer.Hardware)
            {
                try
                {
                    if (hw.SubHardware.Length > 0) UpdateWithSubHardware(hw);
                    else hw.Update();
                }
                catch { }
            }
        }

        private void WarmUpMotherboardSensors()
        {
            // 主板硬件树本来就是常开。启动时预热一次，保证主板温度即使暂未显示，
            // 也能在 SensorMap.Rebuild 阶段完成有效映射，后续打开显示项可直接读缓存。
            foreach (var hw in _computer.Hardware)
            {
                if (IsMotherboardSensorHardware(hw))
                {
                    try { UpdateWithSubHardware(hw); }
                    catch { }
                }
            }
        }

        private void WarmUpBatterySensors()
        {
            // 电池传感器在新版硬件库中可能需要先 Update 才会稳定暴露数值。
            // 只预热 Battery，避免恢复启动时全硬件 Update 带来的多显卡/磁盘卡顿。
            foreach (var hw in _computer.Hardware)
            {
                if (hw.HardwareType == HardwareType.Battery)
                {
                    try { hw.Update(); }
                    catch { }
                }
            }
        }

        private double UpdateTiming()
        {
            // 1. 统一心跳计数 (假设 UpdateAll 约 1秒调用一次)
            _tickCounter++;
            
            // 2. 计算精确时间差 (仅用于网速计算)
            DateTime now = DateTime.Now;
            double timeDelta = (now - _lastTrafficTime).TotalSeconds;
            _lastTrafficTime = now;
            if (timeDelta > 5.0) timeDelta = 0; // 防止休眠唤醒后的数据突刺

            // ★★★ [智能处理] 刷新率自适应逻辑 ★★★
            // 无论 UpdateAll 是 300ms 调一次还是 2s 调一次，
            // 我们都将时间累加，直到凑满 1秒，才增加 _secondsCounter。
            // 这样后续的 % 60, % 600 逻辑就是基于"真实时间"，而非"调用次数"。
            _secondAccumulator += timeDelta;
            while (_secondAccumulator >= 1.0)
            {
                _secondAccumulator -= 1.0;
                _secondsCounter++;
            }

            return timeDelta;
        }

        private (bool ForceAll, bool NeedCpu, bool NeedGpu, bool NeedMem, bool NeedNet, bool NeedDisk, bool NeedBat, bool NeedMobo, double TimeDelta) CheckUpdateRequirements()
        {
            // === [优化开始] 精细化判断更新需求 ===
        
            // 1. 获取计数器状态
            bool useCounter = _cfg.UseWinPerCounters && _perfCounterManager.IsInitialized;
            
            // ★★★ [优化] 全量更新判断 ★★★
            // 如果开启了 WebServer，则需要强制更新所有硬件，因为网页端可能会查看主界面未开启的项目
            bool forceAll = _cfg.WebServerEnabled;

            // 2. CPU: 总是需要 (因为 LHM 要读温度)
            bool needCpu = forceAll || _cfg.IsAnyEnabled("CPU");
            
            // 3. 显卡: 总是需要
            bool needGpu = forceAll || _cfg.IsAnyEnabled("GPU");
            
            // 4. ★★★ [优化 1] 内存: 如果走了计数器，就不需要 LHM 轮询了 ★★★
            bool needMem = forceAll || (_cfg.IsAnyEnabled("MEM") && !useCounter);
            
            // 5. 网络: 保持不变
            bool needNet = forceAll || _cfg.IsAnyEnabled("NET") || _cfg.IsAnyEnabled("DATA");
            
            // 7. 电池: 只有在开启时才更新
            bool needBat = forceAll || _cfg.IsAnyEnabled("BAT");

            // 6. ★★★ [优化 2] 磁盘: 智能判断 ★★★
            // 只有当 (没开计数器 OR 指定了特定盘 OR 需要看温度) 时，才需要 LHM 介入
            bool needDiskTemp = _cfg.IsAnyEnabled("DISK.Temp");
            bool hasSpecificDisk = !string.IsNullOrEmpty(_cfg.PreferredDisk);
            bool needDiskSpeed = _cfg.IsAnyEnabled("DISK") && (!useCounter || hasSpecificDisk);
            bool needDisk = forceAll || needDiskSpeed || needDiskTemp;

            // 判断主板更新需求
            bool needMobo = forceAll ||
                _cfg.IsAnyEnabled("MOBO") ||
                _cfg.IsAnyEnabled("CPU.Fan") ||
                _cfg.IsAnyEnabled("CPU.Pump") ||
                _cfg.IsAnyEnabled("CASE.Fan");
            
            return (forceAll, needCpu, needGpu, needMem, needNet, needDisk, needBat, needMobo, 0);
        }

        // =========================================================
        // [Fix] 系统唤醒 / 网络恢复 / 网速传感器失效 → 自动重载 LHM
        // =========================================================
        private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume)
            {
                RequestAutoReload("PowerResume", 2000);
            }
        }

        private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
        {
            if (e.IsAvailable)
            {
                RequestAutoReload("NetworkAvailable", 1200);
            }
        }

        private void RequestAutoReload(string reason, int delayMs)
        {
            long now = Environment.TickCount64;
            long last = Interlocked.Read(ref _lastAutoReloadTick);
            if (now - last < 10000) return;              // 10 秒节流，避免频繁重载
            if (_isReloading) return;
            if (Interlocked.CompareExchange(ref _lastAutoReloadTick, now, last) != last) return;

            _isReloading = true;
            System.Diagnostics.Debug.WriteLine($"[HardwareMonitor] Auto reload requested: {reason}");

            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delayMs);
                    ReloadComputerSafe();
                }
                catch { }
                finally
                {
                    _isReloading = false;
                }
            });
        }

        private void ReloadComputerSafe()
        {
            try
            {
                lock (_lock)
                {
                    // 1. 清理业务缓存
                    _networkManager.ClearCache();
                    _diskManager.ClearCache();
                    _sensorMap.Clear();
                    _gpuMapRepairAttempted = false;
                    
                    _valueProvider.ClearCache();
                    
                    // 清理扫描器缓存
                    HardwareScanner.ClearCache();

                    // 2. 清理字符串池
                    UIUtils.ClearStringPool();

                    // 3. 关闭旧硬件服务
                    if (_computer != null)
                    {
                        _computer.Accept(new HardwareVisitor(h => { }));
                        _computer.Close();
                        // ★★★ 核心修复：手动清空硬件列表 ★★★
                        // LHM 的 Close() 不会清空列表，必须手动 Clear，否则再次 Open 会追加重复硬件
                        _computer.Hardware.Clear();
                    }
                    
                    _computer.Open();
                    WarmUpMotherboardSensors();
                    WarmUpBatterySensors();

                    DisableSensorHistory();

                    // 建图包含显卡更新，必须与正常采集、硬件关闭保持在同一把锁内。
                    _sensorMap.Rebuild(_computer, _cfg);
                    _valueProvider.PreCacheAllSensors(_sensorMap);
                }

                // 4. 优化 T1：重置后再次修剪内存
                GC.Collect();
                SystemOptimizer.TrimWorkingSet();
            }
            catch { }
        }

        private void ReleaseComputerForDriverInstall()
        {
            try
            {
                lock (_lock)
                {
                    _networkManager.ClearCache();
                    _diskManager.ClearCache();
                    _sensorMap.Clear();
                    _gpuMapRepairAttempted = false;
                    _valueProvider.ClearCache();
                    HardwareScanner.ClearCache();

                    try
                    {
                        _computer.Accept(new HardwareVisitor(h => { }));
                        _computer.Close();
                        _computer.Hardware.Clear();
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[DriverInstaller] 释放硬件监控失败: {ex.Message}");
                    }
                }
            }
            catch { }
        }

        // =========================================================
        // ★★★ 核心修复：禁用所有传感器的历史记录 ★★★
        // 这将阻止 LibreHardwareMonitor 在内存中保留 24 小时的数据缓存
        // =========================================================
        private void DisableSensorHistory()
        {
            try { _computer.Accept(new DisableHistoryVisitor()); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[MemoryFix] Failed: {ex.Message}"); }
        }

        // 递归更新子硬件，确保 SuperIO 刷新
        private void UpdateWithSubHardware(IHardware hw)
        {
            hw.Update();
            foreach (var sub in hw.SubHardware) UpdateWithSubHardware(sub);
        }

        private static bool IsGpu(IHardware hw)
        {
            return hw.HardwareType == HardwareType.GpuNvidia || 
                   hw.HardwareType == HardwareType.GpuAmd || 
                   hw.HardwareType == HardwareType.GpuIntel;
        }

        private bool ShouldUpdateGpuHardware(IHardware hw)
        {
            var activeGpu = _sensorMap.CachedGpu;
            if (activeGpu == null) return true;

            // 用户手动选择首选显卡时，严格只刷新该显卡，避免改变既有行为。
            if (_sensorMap.HasExplicitGpuSelection)
            {
                return ReferenceEquals(hw, activeGpu);
            }

            // 自动模式下，除默认显卡外，也刷新实际承载 GPU.* 指标的硬件。
            return ReferenceEquals(hw, activeGpu) || _sensorMap.IsMappedGpuSensorHardware(hw);
        }

        private bool ShouldRepairGpuSensorMap()
        {
            if (_gpuMapRepairAttempted || !_cfg.IsAnyEnabled("GPU")) return false;

            if (IsEnabledGpuSensorMissing("GPU.Load")) return true;
            if (IsEnabledGpuSensorMissing("GPU.Temp")) return true;
            if (IsEnabledGpuSensorMissing("GPU.Fan")) return true;

            if (_cfg.IsAnyEnabled("GPU.VRAM") &&
                !HasMappedSensor("GPU.VRAM.Used") &&
                !HasMappedSensor("GPU.VRAM.Total") &&
                !HasMappedSensor("GPU.VRAM.Load"))
            {
                return true;
            }

            return false;
        }

        private bool IsEnabledGpuSensorMissing(string key)
        {
            return _cfg.IsAnyEnabled(key) && !HasMappedSensor(key);
        }

        private bool HasMappedSensor(string key)
        {
            return _sensorMap.TryGetSensor(key, out var sensor) && sensor != null;
        }

        private void RepairGpuSensorMap()
        {
            if (_gpuMapRepairAttempted) return;

            _gpuMapRepairAttempted = true;
            _sensorMap.Rebuild(_computer, _cfg);
            _valueProvider.PreCacheAllSensors(_sensorMap);
        }

        private static bool IsMoboOrCooler(IHardware hw)
        {
            return hw.HardwareType == HardwareType.Motherboard || 
                   hw.HardwareType == HardwareType.SuperIO || 
                   hw.HardwareType == HardwareType.Cooler;
        }

        private static bool IsMotherboardSensorHardware(IHardware hw)
        {
            return hw.HardwareType == HardwareType.Motherboard ||
                   hw.HardwareType == HardwareType.SuperIO;
        }
        #endregion

        #region Static UI Helpers (Delegated to HardwareScanner)
        public static string GenerateSmartName(ISensor sensor, IHardware hardware) => 
            HardwareScanner.GenerateSmartName(sensor, hardware, Instance!._computer);

        public static List<string> ListAllNetworks() => HardwareScanner.ListAllNetworks(Instance!._computer);

        public static List<string> ListAllDisks() => HardwareScanner.ListAllDisks(Instance!._computer);

        public static List<string> ListAllGpus()
        {
            lock (Instance!._lock)
                return HardwareScanner.ListAllGpus(Instance!._computer);
        }

        public static List<HardwareScanner.GpuOption> ListAllGpuOptions()
        {
            lock (Instance!._lock)
                return HardwareScanner.ListAllGpuOptions(Instance!._computer);
        }

        public static List<string> ListAllFans() => HardwareScanner.ListAllFans(Instance!._computer, Instance!._lock);

        public static List<string> ListAllMoboTemps() => HardwareScanner.ListAllMoboTemps(Instance!._computer, Instance!._lock);
        #endregion

        #region Inner Visitors
        // ★★★ 核心修复：禁用所有传感器的历史记录 ★★★
        /// <summary>
        /// 专用访问器：将所有 Sensor 的 ValuesTimeWindow 设为 0
        /// </summary>
        private class DisableHistoryVisitor : IVisitor
        {
            public void VisitComputer(IComputer computer) => computer.Traverse(this);
            public void VisitHardware(IHardware hardware)
            {
                foreach (var sub in hardware.SubHardware) sub.Accept(this);
                foreach (var sensor in hardware.Sensors) VisitSensor(sensor);
            }
            public void VisitSensor(ISensor sensor)
            {
                // ★ 关键：通过反射设置 ValuesTimeWindow = TimeSpan.Zero
                // 因为 ISensor 接口通常不暴露这个属性，它属于具体的 Sensor 类
                try
                {
                    var prop = sensor.GetType().GetProperty("ValuesTimeWindow");
                    if (prop != null && prop.CanWrite) prop.SetValue(sensor, TimeSpan.Zero);
                }
                catch { }
            }
            public void VisitParameter(IParameter parameter) { }
        }

        // 内部 Visitor 类，用于触发 LHM 清理逻辑
        private class HardwareVisitor : IVisitor
        {
            private readonly Action<IHardware> _action;
            public HardwareVisitor(Action<IHardware> action) { _action = action; }
            public void VisitComputer(IComputer computer) => computer.Traverse(this);
            public void VisitHardware(IHardware hardware)
            {
                _action(hardware);
                foreach (var sub in hardware.SubHardware) sub.Accept(this);
            }
            public void VisitSensor(ISensor sensor) { }
            public void VisitParameter(IParameter parameter) { }
        }
        #endregion
    }
}
