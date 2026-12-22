using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using LibreHardwareMonitor.Hardware;
using LiteMonitor.src.Core;
using Debug = System.Diagnostics.Debug;

namespace LiteMonitor.src.SystemServices
{
    public class NetworkManager
    {
        // ★★★ [修复] 状态隔离：每个硬件拥有独立的网络状态，不再全局共享 ★★★
        private class NetworkState
        {
            public NetworkInterface? NativeAdapter;
            public long LastNativeUpload;
            public long LastNativeDownload;
            public DateTime LastMatchAttempt = DateTime.MinValue;

            // 原生 IPv4 计数（仅用于检测 LHM 网卡对象是否已失效）
            public long LastV4Upload;
            public long LastV4Download;
            
            // 缓存 LHM 传感器
            public ISensor? CachedUpSensor;
            public ISensor? CachedDownSensor;
        }
        private readonly Dictionary<IHardware, NetworkState> _netStates = new();
        
        // 网络智能缓存
        private IHardware? _cachedNetHw;
        private DateTime _lastNetScan = DateTime.MinValue;
        private readonly DateTime _startTime = DateTime.Now; // 启动时间
        private static string _staticIPCache = "";// [修改] 增加IP静态缓存，切换主题/重启服务时不丢失，解决闪烁问题
        private static DateTime _lastIPCheckTime = DateTime.MinValue; // 上次检查IP的时间
        private volatile bool _shouldResetAdapters = false; // [Fix #287] 网络变更标记

        // [Fix] LHM 网卡对象失效检测（休眠唤醒后原生计数在走但 LHM 吞吐恒 0）
        private int _staleSensorFlag = 0;
        private int _staleStrikes = 0;
        private DateTime _lastWatchdogReload = DateTime.MinValue;

        // [Fix] 网卡真实身份缓存：通过 LHM 硬件 Identifier 里的网卡 GUID 映射到系统 NetworkInterface，
        // 用来识别隐藏的虚拟网卡（如 «本地连接* N» = Microsoft Wi-Fi Direct Virtual Adapter）
        private readonly Dictionary<string, NetworkInterface> _nicById = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _nicCacheLock = new();
        private DateTime _nicCacheTime = DateTime.MinValue;

        // 启动阶段（LHM 尚未 Open 完成时）的轻量网速兜底：直接读原生网卡累计字节数并算差值
        private readonly Dictionary<string, (long Up, long Down, DateTime Time)> _startupNetStats = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _startupNetLock = new();

        // ★★★ 依赖注入：性能计数器 (用于获取 SMB 流量) ★★★
        private readonly PerformanceCounterManager _perfManager;

        /// <summary>「全部网卡」聚合选项（保存在 Settings.PreferredNetwork 中的哨兵值）。</summary>
        public const string AllNetworksMarker = "__ALL__";

        public static bool IsAllNetworksPreferred(Settings cfg) => cfg.PreferredNetwork == AllNetworksMarker;

        /// <summary>
        /// 供右键菜单枚举网卡名称（不访问 LHM/硬件锁，避免启动时被硬件扫描阻塞）。
        /// 名称与 LHM 的 Network 硬件名一致（NetworkInterface.Name），且与设置页列表一致：
        /// 不按连接状态过滤，包含未连接的虚拟网卡（如「本地连接* 1/2」）。
        /// </summary>
        public static List<string> ListSelectableNetworkNames()
        {
            var names = new List<string>();
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    if (!names.Contains(nic.Name)) names.Add(nic.Name);
                }
            }
            catch { }
            return names;
        }

        /// <summary>
        /// 启动阶段（硬件监控尚未就绪时）用原生网卡计数估算 NET.Up / NET.Down（字节/秒）。
        /// 只读展示，不写入流量历史，也不影响 NetworkManager 正常状态的采样基线。
        /// 首次调用建立基线返回 null，后续调用按时间差返回速率。
        /// </summary>
        public float? GetStartupValue(string key, Settings cfg)
        {
            if (key != "NET.Up" && key != "NET.Down") return null;

            lock (_startupNetLock)
            {
                try
                {
                    var nics = NetworkInterface.GetAllNetworkInterfaces();
                    string pref = cfg.PreferredNetwork ?? "";
                    bool all = IsAllNetworksPreferred(cfg);
                    bool auto = string.IsNullOrWhiteSpace(pref) ||
                                pref.Equals("自动", StringComparison.OrdinalIgnoreCase) ||
                                pref.Equals("自动模式", StringComparison.OrdinalIgnoreCase) ||
                                pref.Equals("Auto", StringComparison.OrdinalIgnoreCase);

                    var candidates = new List<NetworkInterface>();
                    if (all || auto)
                    {
                        foreach (var nic in nics)
                        {
                            if (IsUsableStartupNic(nic)) candidates.Add(nic);
                        }
                        if (candidates.Count == 0)
                        {
                            // 没有判定为可用的网卡时退回任意已连接的物理/非虚拟通道
                            foreach (var nic in nics)
                            {
                                if (IsUsableStartupNic(nic, allowVirtual: true)) candidates.Add(nic);
                            }
                        }
                    }
                    else
                    {
                        foreach (var nic in nics)
                        {
                            if (string.Equals(nic.Name, pref, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(nic.Description, pref, StringComparison.OrdinalIgnoreCase))
                            {
                                candidates.Add(nic);
                                break;
                            }
                        }
                    }

                    if (candidates.Count == 0) return null;

                    DateTime now = DateTime.UtcNow;
                    double sumUp = 0, sumDown = 0;
                    double bestUp = 0, bestDown = 0, bestScore = -1;
                    bool anyRate = false;

                    foreach (var nic in candidates)
                    {
                        long currUp, currDown;
                        try
                        {
                            var stats = nic.GetIPStatistics();
                            currUp = stats.BytesSent;
                            currDown = stats.BytesReceived;
                        }
                        catch { continue; }

                        string id = nic.Id ?? nic.Name;
                        double upRate = 0, downRate = 0;
                        if (_startupNetStats.TryGetValue(id, out var prev))
                        {
                            double dt = (now - prev.Time).TotalSeconds;
                            if (dt > 0.0005)
                            {
                                long dUp = currUp >= prev.Up ? currUp - prev.Up : 0;
                                long dDown = currDown >= prev.Down ? currDown - prev.Down : 0;
                                upRate = dUp / dt;
                                downRate = dDown / dt;
                                anyRate = true;
                            }
                        }
                        _startupNetStats[id] = (currUp, currDown, now);

                        sumUp += upRate;
                        sumDown += downRate;

                        double score = upRate + downRate;
                        if (score > bestScore)
                        {
                            bestScore = score;
                            bestUp = upRate;
                            bestDown = downRate;
                        }
                    }

                    if (!anyRate) return null;

                    if (all)
                        return key == "NET.Up" ? (float)sumUp : (float)sumDown;
                    return key == "NET.Up" ? (float)bestUp : (float)bestDown;
                }
                catch
                {
                    return null;
                }
            }
        }

        private bool IsUsableStartupNic(NetworkInterface nic, bool allowVirtual = false)
        {
            try
            {
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) return false;
                if (nic.OperationalStatus != OperationalStatus.Up) return false;
                if (allowVirtual) return true;

                // PPPoE 拨号（WAN Miniport PPPOE 等）是真实上网通道，不能被虚拟网卡关键字误杀
                bool isPpp = nic.NetworkInterfaceType == NetworkInterfaceType.Ppp;
                if (!isPpp && (IsVirtualNetwork(nic.Description ?? "") || IsVirtualNetwork(nic.Name ?? ""))) return false;
                return true;
            }
            catch { return false; }
        }

        public NetworkManager(PerformanceCounterManager perfManager = null)
        {
            // 允许为空 (为了兼容性)，如果为空则内部功能自动禁用
            _perfManager = perfManager ?? new PerformanceCounterManager(); 
            
            // [Fix #287] 监听网络地址变更事件，强制刷新 IP 和 网卡缓存
            // 当用户切换 WIFI 或插拔网线时，IP地址和网卡实例都会失效，必须重置
            NetworkChange.NetworkAddressChanged += (s, e) => {
                _staticIPCache = null; 
                _shouldResetAdapters = true;
            };
        }

        public void ClearCache()
        {
            _netStates.Clear();
            _cachedNetHw = null;
            _nicCacheTime = DateTime.MinValue;
            _staleStrikes = 0;
            _lastWatchdogReload = DateTime.MinValue;
            Interlocked.Exchange(ref _staleSensorFlag, 0);
        }

        /// <summary>
        /// 供硬件监控层轮询：LHM 网速传感器是否被判定为失效（需要重载 LHM 网卡对象）。
        /// </summary>
        public bool TakeStaleSensorFlag() => Interlocked.Exchange(ref _staleSensorFlag, 0) != 0;

        /// <summary>
        /// 处理网络变更标记：清掉所有已缓存的原生网卡匹配，让它们立即重新枚举/匹配。
        /// 旧代码只在 GetCurrentIP 里处理，IP 监控项未启用时这个重置永远不会发生。
        /// </summary>
        private void ApplyPendingAdapterReset()
        {
            if (!_shouldResetAdapters) return;
            try
            {
                foreach (var state in _netStates.Values)
                {
                    state.NativeAdapter = null;
                    state.LastMatchAttempt = DateTime.MinValue;
                    state.LastV4Upload = 0;
                    state.LastV4Download = 0;
                }
                _staleStrikes = 0;
                _shouldResetAdapters = false;
            }
            catch { }
        }

        // ===========================================================
        // 更新逻辑 (原 UpdateAll 中的部分)
        // ===========================================================
        public void ProcessUpdate(IHardware hw, Settings cfg, double timeDelta, bool isSlowScanTick)
        {
            // [Fix] 网络变更后即使 GetCurrentIP 没被调用，也要让旧的原生网卡匹配失效并立即重建
            ApplyPendingAdapterReset();

            bool isTarget = (_cachedNetHw != null && hw == _cachedNetHw) ||
                            (hw.Name == cfg.LastAutoNetwork) ||
                            (hw.Name == cfg.PreferredNetwork);

            // [Fix] 虚拟/未连接的网卡（如隐藏的 Microsoft Wi-Fi Direct Virtual Adapter）不应作为采样目标。
            // 显式首选（PreferredNetwork）除外：那是用户明确指定的。
            if (isTarget && hw.Name != cfg.PreferredNetwork && IsUnusableNetworkHardware(hw))
            {
                if (ReferenceEquals(_cachedNetHw, hw)) _cachedNetHw = null;
                isTarget = false;
            }

            bool isStartupPhase = (DateTime.Now - _startTime).TotalSeconds < 3;

            if (isTarget)
            {
                hw.Update();
                AccumulateTraffic(hw, cfg, timeDelta);
            }
            else if (isStartupPhase)
            {
                return;
            }
            else if (isSlowScanTick)
            {
                // 低优先级网卡（含虚拟/未连接/特殊共享网卡）也低频刷新读数，
                // 供 GetBestValue 在「没有任何常规可用网卡」时做兜底选优（如 PPPoE 拨号、蓝牙共享网络）。
                hw.Update();
            }
        }

        // [新增] 获取当前 IP (带 10秒 缓存)
        public string GetCurrentIP()
        {
            // [Fix #287] 如果网络发生了变更，强制重置所有网卡状态
            // 这会迫使 MatchNativeNetworkAdapter 重新寻找最新的 NetworkInterface 实例 (获取正确的新IP)
            ApplyPendingAdapterReset();

            // 1. 缓存保护：只有当缓存了【有效IP】且距离上次检查不到 30 秒时，才直接返回
            // 关键修改：如果 _staticIPCache 是空的，忽略时间限制，强制重试
            if (!string.IsNullOrEmpty(_staticIPCache) && (DateTime.Now - _lastIPCheckTime).TotalSeconds < 30)
            {
                return _staticIPCache;
            }

            string foundIP = null;

            // 2. 策略A：直接从当前锁定的硬件中获取 (这是最直接的方式)
            try 
            {
                // ★★★ 核心修复：即使 _cachedNetHw 为空（还没锁定网卡），也要尝试从 _netStates 中寻找已匹配 NativeAdapter 的网卡 ★★★
                // 之前的 bug 是：网速跳动说明 MatchNativeNetworkAdapter 成功了，_netStates 里有 NativeAdapter，
                // 但 _cachedNetHw 还没来得及更新，导致这里直接跳过。
                
                // 如果已锁定，优先用锁定的
                if (_cachedNetHw != null && _netStates.TryGetValue(_cachedNetHw, out var state) && state.NativeAdapter != null)
                {
                     foundIP = GetIPv4FromAdapter(state.NativeAdapter);
                }
                
                // 如果没锁定（或锁定的没取到），遍历所有已知状态的网卡 (这些网卡都是有流量活动的)
                if (string.IsNullOrEmpty(foundIP))
                {
                    foreach (var kv in _netStates)
                    {
                        if (kv.Value.NativeAdapter != null)
                        {
                            string ip = GetIPv4FromAdapter(kv.Value.NativeAdapter);
                            if (!string.IsNullOrEmpty(ip))
                            {
                                foundIP = ip;
                                break;
                            }
                        }
                    }
                }
            }
            catch { }

            // 3. 策略B (兜底)：如果上面没拿到，才主动遍历系统网卡 (只跑一次)
            if (string.IsNullOrEmpty(foundIP))
            {
                try
                {
                    var nics = NetworkInterface.GetAllNetworkInterfaces();
                    foreach (var nic in nics)
                    {
                        if (nic.OperationalStatus != OperationalStatus.Up) continue;
                        if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                        if (IsVirtualNetwork(nic.Description) || IsVirtualNetwork(nic.Name)) continue; // 仅兜底物理网卡

                        foundIP = GetIPv4FromAdapter(nic);
                        if (!string.IsNullOrEmpty(foundIP)) break;
                    }
                }
                catch { }
            }

            if (!string.IsNullOrEmpty(foundIP))
            {
                _staticIPCache = foundIP;
                _lastIPCheckTime = DateTime.Now;
                return foundIP;
            }
            
            return _staticIPCache; 
        }

        private string GetIPv4FromAdapter(NetworkInterface nic)
        {
            try
            {
                var props = nic.GetIPProperties();
                string bestIP = null;

                foreach (var ip in props.UnicastAddresses)
                {
                    if (ip.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        string ipStr = ip.Address.ToString();
                        
                        // [Fix #287] 忽略 APIPA (169.254.x.x) 地址
                        // 这些地址通常是 DHCP 失败时的临时地址，会导致网页版服务绑定错误
                        if (ipStr.StartsWith("169.254.")) continue;

                        // [Fix #206] 优先返回 192.168.x.x 类型的内网 IP
                        if (ipStr.StartsWith("192.168."))
                        {
                            return ipStr;
                        }

                        // 如果还没找到最佳 IP，暂时存第一个找到的 IPv4 作为兜底
                        if (bestIP == null)
                        {
                            bestIP = ipStr;
                        }
                    }
                }
                return bestIP;
            }
            catch { }
            return null;
        }

        // ===========================================================
        // 获取最佳网络数值 (已简化：Preferred 逻辑已移至 ValueProvider 静态缓存)
        // ===========================================================
        public float? GetBestValue(string key, Computer computer, Settings cfg, Dictionary<string, float> lastValidMap, object syncLock)
        {
            // [新增] 「全部网卡」聚合模式：所有可用网卡的吞吐相加
            if (IsAllNetworksPreferred(cfg))
            {
                float? agg = GetAggregateValue(key, computer, lastValidMap, syncLock);
                if (agg.HasValue) return agg.Value;
                // 没有任何可用网卡时，继续走下面的单卡 / 兜底逻辑
            }

            // 2. 自动选优 (带缓存) - 原 GetBestNetworkValue
            // A. 尝试运行时缓存
            if (_cachedNetHw != null)
            {
                // ★★★ 【修复 1】存活检查：如果缓存的硬件对象已经不在当前的硬件列表中（已失效），强制丢弃 ★★★
                // [Fix] 同时丢弃已变成虚拟/未连接的网卡，避免继续展示恒 0 的虚拟网卡
                if (!computer.Hardware.Contains(_cachedNetHw) || IsUnusableNetworkHardware(_cachedNetHw))
                {
                    _cachedNetHw = null;
                }
                else
                {
                    float? cachedVal = ReadNetworkSensor(_cachedNetHw, key, lastValidMap, syncLock);
                    // 逻辑优化：如果有流量，直接用；如果没流量但距离上次全盘扫描 < 3秒，也直接用。
                    if ((cachedVal.HasValue && cachedVal.Value > 0.1f) ||
                        (DateTime.Now - _lastNetScan).TotalSeconds < 3)
                    {
                        return cachedVal;
                    }
                }
            }

            // ★★★ [漏掉的部分] B. 尝试启动时缓存 (Settings 中的记录) ★★★
            if (_cachedNetHw == null && !string.IsNullOrEmpty(cfg.LastAutoNetwork))
            {
                // 尝试直接找上次记住的网卡
                var savedHw = computer.Hardware.FirstOrDefault(h => h.Name == cfg.LastAutoNetwork);
                // [Fix] 记住的网卡若是虚拟/未连接（如旧版本误记成「本地连接* 1」），不能直接沿用，
                // 否则会把它当成唯一候选、永远显示 0.00。
                if (savedHw != null && !IsUnusableNetworkHardware(savedHw))
                {
                    // 找到了！直接设为缓存，跳过全盘扫描
                    _cachedNetHw = savedHw;
                    _lastNetScan = DateTime.Now;
                    return ReadNetworkSensor(savedHw, key, lastValidMap, syncLock);
                }
            }

            // C. 全盘扫描
            IHardware? bestHw = null;
            double bestScore = double.MinValue;
            ISensor? bestTarget = null;

            // [Fix] 兜底候选：如果整机没有任何「常规可用网卡」（例如只走蓝牙共享网络等被关键字判为虚拟的通道），
            // 只要它有真实流量就允许选用，避免网速恒 0。
            IHardware? fallbackHw = null;
            double fallbackScore = 0.1;
            ISensor? fallbackTarget = null;

            foreach (var hw in computer.Hardware.Where(h => h.HardwareType == HardwareType.Network))
            {
                // [Fix] 用真实网卡信息（Description / 连接状态）判定虚拟网卡，而非仅凭连接名
                bool unusable = IsUnusableNetworkHardware(hw);
                double penalty = unusable ? -1e9 : 0;
                ISensor? up = null, down = null;
                foreach (var s in hw.Sensors)
                {
                    if (s.SensorType != SensorType.Throughput) continue;
                    if (_upKW.Any(k => SensorMap.Has(s.Name, k))) up ??= s;
                    if (_downKW.Any(k => SensorMap.Has(s.Name, k))) down ??= s;
                }
                if (up == null && down == null) continue;
                double baseScore = (up?.Value ?? 0) + (down?.Value ?? 0);
                double score = baseScore + penalty;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestHw = hw;
                    bestTarget = (key == "NET.Up") ? up : down;
                }

                if (unusable && baseScore > fallbackScore)
                {
                    fallbackScore = baseScore;
                    fallbackHw = hw;
                    fallbackTarget = (key == "NET.Up") ? up : down;
                }
            }

            bool accepted = bestHw != null && bestScore > -1e8;
            if (!accepted && fallbackHw != null)
            {
                bestHw = fallbackHw;
                bestScore = fallbackScore;
                bestTarget = fallbackTarget;
                accepted = true;
            }

            // D. 更新缓存（优先可用的真实网卡；别把自动选优锁到无流量的虚拟/未连接网卡上）
            if (accepted && bestHw != null)
            {
                _cachedNetHw = bestHw;
                _lastNetScan = DateTime.Now;
                
                // ★★★ [漏掉的部分] 记住这次的选择 ★★★
                if (cfg.LastAutoNetwork != bestHw.Name)
                {
                    cfg.LastAutoNetwork = bestHw.Name;
                }

                // E. 返回
                if (bestTarget?.Value is float v && !float.IsNaN(v))
                {
                    lock (syncLock) lastValidMap[key] = v;
                    return v;
                }
            }

            lock (syncLock) { if (lastValidMap.TryGetValue(key, out var last)) return last; }
            return null;
        }

        private float? ReadNetworkSensor(IHardware hw, string key, Dictionary<string, float> lastValidMap, object syncLock)
        {
            ISensor? target = null;
            foreach (var s in hw.Sensors)
            {
                if (s.SensorType != SensorType.Throughput) continue;
                if (key == "NET.Up" && _upKW.Any(k => SensorMap.Has(s.Name, k))) { target = s; break; } 
                if (key == "NET.Down" && _downKW.Any(k => SensorMap.Has(s.Name, k))) { target = s; break; }
            }

            if (target?.Value is float v && !float.IsNaN(v))
            {
                lock (syncLock) lastValidMap[key] = v;
                return v;
            }
            lock (syncLock) { if (lastValidMap.TryGetValue(key, out var last)) return last; }
            return null;
        }

        /// <summary>
        /// 「全部网卡」聚合模式：把所有「可用」网卡（真实且已连接）的吞吐相加。
        /// 没有任何可用网卡时返回 null，由调用方回退到单卡/兜底逻辑。
        /// </summary>
        private float? GetAggregateValue(string key, Computer computer, Dictionary<string, float> lastValidMap, object syncLock)
        {
            double sum = 0;
            int count = 0;

            foreach (var hw in computer.Hardware.Where(h => h.HardwareType == HardwareType.Network))
            {
                if (IsUnusableNetworkHardware(hw)) continue;

                float? val = ReadThroughputValue(hw, key);
                if (val.HasValue && !float.IsNaN(val.Value))
                {
                    sum += val.Value;
                    count++;
                }
            }

            if (count == 0) return null;

            float total = (float)sum;
            lock (syncLock) lastValidMap[key] = total;
            return total;
        }

        private static float? ReadThroughputValue(IHardware hw, string key)
        {
            foreach (var s in hw.Sensors)
            {
                if (s.SensorType != SensorType.Throughput) continue;
                if (key == "NET.Up" && _upKW.Any(k => SensorMap.Has(s.Name, k))) return s.Value;
                if (key == "NET.Down" && _downKW.Any(k => SensorMap.Has(s.Name, k))) return s.Value;
            }
            return null;
        }

        // ===========================================================
        // 流量累积与匹配 (原 HardwareMonitor.cs 核心逻辑)
        // ===========================================================
        private void AccumulateTraffic(IHardware hw, Settings cfg, double seconds)
        {
            var (up, down) = ComputeTrafficDelta(hw, cfg, seconds);
            CommitTraffic(up, down, cfg, seconds);
        }

        /// <summary>
        /// 聚合模式（「全部网卡」）：逐块更新所有可用网卡并汇总，SMB 只扣一次、统一入库。
        /// </summary>
        public void ProcessUpdateAll(IReadOnlyList<IHardware> netHws, Settings cfg, double timeDelta, bool isSlowScanTick)
        {
            ApplyPendingAdapterReset();

            long totalUp = 0;
            long totalDown = 0;
            bool anyUsable = false;

            foreach (var hw in netHws)
            {
                if (!IsUnusableNetworkHardware(hw))
                {
                    anyUsable = true;
                    hw.Update();
                    var (up, down) = ComputeTrafficDelta(hw, cfg, timeDelta);
                    totalUp += up;
                    totalDown += down;
                }
                else if (isSlowScanTick)
                {
                    hw.Update();
                }
            }

            if (anyUsable)
            {
                CommitTraffic(totalUp, totalDown, cfg, timeDelta);
            }
            else
            {
                // 没有任何常规可用网卡 → 退回逐块单卡逻辑（保留特殊网卡兜底行为）
                foreach (var hw in netHws)
                {
                    ProcessUpdate(hw, cfg, timeDelta, isSlowScanTick);
                }
            }
        }

        /// <summary>计算单块网卡本拍的上/下行字节增量（不含 SMB 扣除与入库）。</summary>
        private (long Up, long Down) ComputeTrafficDelta(IHardware hw, Settings cfg, double seconds)
        {
            // 1. 获取或创建当前硬件的独立状态
            if (!_netStates.TryGetValue(hw, out var state))
            {
                state = new NetworkState();
                _netStates[hw] = state;
            }

            long finalUp = 0;
            long finalDown = 0;

            // A. LHM 估算值
            if (state.CachedUpSensor == null || state.CachedDownSensor == null)
            {
                foreach (var s in hw.Sensors)
                {
                    if (s.SensorType != SensorType.Throughput) continue;
                    if (_upKW.Any(k => SensorMap.Has(s.Name, k))) state.CachedUpSensor ??= s;
                    if (_downKW.Any(k => SensorMap.Has(s.Name, k))) state.CachedDownSensor ??= s;
                }
            }
            long lhmUpDelta = (long)((state.CachedUpSensor?.Value ?? 0) * seconds);
            long lhmDownDelta = (long)((state.CachedDownSensor?.Value ?? 0) * seconds);

            // B. 原生精准值
            MatchNativeNetworkAdapter(hw.Name, state);

            // [Fix] 健康检测：原生 IPv4 计数在走但 LHM 吞吐恒 0 → LHM 网卡对象已失效（休眠唤醒后常见）
            DetectStaleLhmSensor(state, lhmUpDelta, lhmDownDelta);
            
            bool nativeValid = false;
            long nativeUpDelta = 0;
            long nativeDownDelta = 0;

            if (state.NativeAdapter != null)
            {
                try
                {
                    var stats = state.NativeAdapter.GetIPStatistics();
                    long currUp = stats.BytesSent;
                    long currDown = stats.BytesReceived;

                    if (currUp >= state.LastNativeUpload) nativeUpDelta = currUp - state.LastNativeUpload;
                    if (currDown >= state.LastNativeDownload) nativeDownDelta = currDown - state.LastNativeDownload;

                    state.LastNativeUpload = currUp;
                    state.LastNativeDownload = currDown;
                    nativeValid = true;
                }
                catch { state.NativeAdapter = null; }
            }

            // C. 决策时刻
            if (nativeValid)
            {
                if ((nativeUpDelta + nativeDownDelta == 0) && (lhmUpDelta + lhmDownDelta > 51200))
                {
                    // 匹配错误
                    finalUp = lhmUpDelta;
                    finalDown = lhmDownDelta;
                    state.NativeAdapter = null; 
                }
                else
                {
                    finalUp = nativeUpDelta;
                    finalDown = nativeDownDelta;
                }
            }
            else
            {
                finalUp = lhmUpDelta;
                finalDown = lhmDownDelta;
            }

            return (finalUp, finalDown);
        }

        /// <summary>对单拍增量做 SMB 扣除、安全阀与入库（聚合模式下只调用一次，避免重复扣 SMB）。</summary>
        private void CommitTraffic(long finalUp, long finalDown, Settings cfg, double seconds)
        {
            // ★★★ [新增] 忽略内网流量 (SMB) ★★★
            // 如果用户开启了此选项，且计数器已就绪，则从总流量中扣除 SMB 流量
            if (cfg.IgnoreSmbTraffic)
            {
                if (_perfManager.IsInitialized)
                {
                    // 获取估算的 SMB 流量 (内部已包含 1.1 倍的协议开销补偿)
                    var smb = _perfManager.GetEstimatedSmbBytes(seconds);
                    
                    if (smb.UpBytes > 0 || smb.DownBytes > 0)
                    {
                        // 扣除 (由于采样时间误差，防止扣成负数)
                        if (smb.UpBytes > 0) finalUp = Math.Max(0, finalUp - smb.UpBytes);
                        if (smb.DownBytes > 0) finalDown = Math.Max(0, finalDown - smb.DownBytes);
                    }
                }
                else
                {
                    // Debug.WriteLine("[SMB_DEBUG] IgnoreSmbTraffic=True but PerfManager NOT Initialized!");
                }
            }

            // D. 存入数据
            // ★★★ [新增] 安全阀：单次增量超过 10GB 视为异常丢弃 ★★★
            if (finalUp > 10737418240L || finalDown > 10737418240L) return;

            if (finalUp > 0 || finalDown > 0)
            {
                cfg.SessionUploadBytes += finalUp;
                cfg.SessionDownloadBytes += finalDown;
                TrafficLogger.AddTraffic(finalUp, finalDown);
            }
        }

        private void MatchNativeNetworkAdapter(string lhmName, NetworkState state)
        {
            if (state.NativeAdapter != null) return;
            if ((DateTime.Now - state.LastMatchAttempt).TotalSeconds < 10) return;
            state.LastMatchAttempt = DateTime.Now;

            try
            {
                var nics = NetworkInterface.GetAllNetworkInterfaces();
                
                // 预先分配令牌列表容量
                var lhmTokens = new List<string>(capacity: 10);
                SplitTokens(lhmName, lhmTokens);

                foreach (var nic in nics)
                {
                    // 1. 匹配连接名称
                    if (nic.Name.Equals(lhmName, StringComparison.OrdinalIgnoreCase)) { SetNativeAdapter(nic, state); return; }
                    // 2. 匹配硬件描述
                    if (nic.Description.Equals(lhmName, StringComparison.OrdinalIgnoreCase)) { SetNativeAdapter(nic, state); return; }
                    // 3. 模糊匹配
                    if (lhmTokens.Count > 0 && lhmName.Length > 5) 
                    {
                        var nicTokens = new List<string>(capacity: 10);
                        SplitTokens(nic.Description, nicTokens);
                        
                        // 优化匹配算法，减少内存分配
                        int matchCount = 0;
                        foreach (var token in lhmTokens)
                        {
                            if (nicTokens.Contains(token, StringComparer.OrdinalIgnoreCase))
                            {
                                matchCount++;
                                if (matchCount > 2) break; // 提前退出，满足条件即可
                            }
                        }
                        
                        if (matchCount > 2 && (double)matchCount / lhmTokens.Count > 0.6)
                        {
                            SetNativeAdapter(nic, state); 
                            return;
                        }
                    }
                }
            }
            catch { state.NativeAdapter = null; }
        }
        private static readonly char[] _tokenSeparators = { ' ', '(', ')', '[', ']', '-', '_', '#' };
        // 优化的SplitTokens方法，使用预分配的列表减少内存分配
        private void SplitTokens(string input, List<string> result)
        {
            result.Clear();
            int startIndex = 0;
            int length = input.Length;
            //char[] _tokenSeparators = { ' ', '(', ')', '[', ']', '-', '_', '#' };
            
            for (int i = 0; i < length; i++)
            {
                if (Array.IndexOf(_tokenSeparators, input[i]) >= 0)
                {
                    if (i > startIndex)
                    {
                        result.Add(UIUtils.Intern(input.Substring(startIndex, i - startIndex)));
                    }
                    startIndex = i + 1;
                }
            }
            
            if (startIndex < length)
            {
                result.Add(UIUtils.Intern(input.Substring(startIndex)));
            }
        }
        
        // 保持向后兼容性
        private List<string> SplitTokens(string input)
        {
            var result = new List<string>(capacity: 10);
            SplitTokens(input, result);
            return result;
        }

        private void SetNativeAdapter(NetworkInterface nic, NetworkState state)
        {
            state.NativeAdapter = nic;
            try
            {
                var stats = nic.GetIPStatistics();
                state.LastNativeUpload = stats.BytesSent;
                state.LastNativeDownload = stats.BytesReceived;
                // [Fix] 初始化 IPv4 基线，避免首次采样被误判成"原生有流量但 LHM 为 0"
                var v4 = nic.GetIPv4Statistics();
                state.LastV4Upload = v4.BytesSent;
                state.LastV4Download = v4.BytesReceived;
            }
            catch { state.NativeAdapter = null; }
        }

        private bool IsVirtualNetwork(string name)
        {
            foreach (var k in _virtualNicKW)
            {
                if (name.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        // ===========================================================
        // [Fix] 网卡真实身份解析 & 虚拟/未连接网卡判定
        // ===========================================================
        private static string? TryGetNicId(IHardware hw)
        {
            try
            {
                string s = hw.Identifier.ToString();
                int slash = s.LastIndexOf('/');
                if (slash < 0 || slash >= s.Length - 1) return null;
                return Uri.UnescapeDataString(s.Substring(slash + 1));
            }
            catch { return null; }
        }

        private void EnsureNicCache()
        {
            lock (_nicCacheLock)
            {
                if ((DateTime.Now - _nicCacheTime).TotalSeconds < 30) return;
                _nicCacheTime = DateTime.Now;
                try
                {
                    var fresh = new Dictionary<string, NetworkInterface>(StringComparer.OrdinalIgnoreCase);
                    foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                    {
                        fresh[nic.Id] = nic;
                    }
                    _nicById.Clear();
                    foreach (var kv in fresh) _nicById[kv.Key] = kv.Value;
                }
                catch { }
            }
        }

        /// <summary>
        /// 判定一块 LHM 网络硬件是否「不可用」：虚拟适配器（如隐藏的 Microsoft Wi-Fi Direct
        /// Virtual Adapter，连接名通常是「本地连接* N」）或当前未连接（OperationalStatus != Up）。
        /// 它们读数恒为 0，不能作为自动选优候选，否则会把显示永久锁死在 0.00KB/s。
        /// </summary>
        private bool IsUnusableNetworkHardware(IHardware hw)
        {
            if (IsVirtualNetwork(hw.Name)) return true;

            EnsureNicCache();
            string? id = TryGetNicId(hw);
            if (id == null) return false;

            NetworkInterface? nic;
            lock (_nicCacheLock) _nicById.TryGetValue(id, out nic);
            if (nic == null) return false;

            // [Fix] PPPoE 宽带拨号（描述通常是 "WAN Miniport (PPPOE)"，类型为 Ppp）是真实上网通道，
            // 不能被 "wan miniport" 关键字误杀，仍按连接状态判断。
            bool isPpp = nic.NetworkInterfaceType == NetworkInterfaceType.Ppp;

            if (!isPpp && (IsVirtualNetwork(nic.Description ?? "") || IsVirtualNetwork(nic.Name ?? ""))) return true;
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) return true;
            if (nic.OperationalStatus != OperationalStatus.Up) return true;

            return false;
        }

        /// <summary>
        /// 健康检测：原生 IPv4 计数持续在增长，而 LHM 的吞吐传感器读数恒为 0，
        /// 说明 LHM 内部缓存的 NetworkInterface 已失效（典型场景：系统休眠/待机唤醒后）。
        /// 连续命中 3 次后置位标志，由硬件监控层自动重载 LHM（重建网卡对象）。
        /// </summary>
        private void DetectStaleLhmSensor(NetworkState state, long lhmUpDelta, long lhmDownDelta)
        {
            if (state.NativeAdapter == null) { _staleStrikes = 0; return; }
            // LHM 传感器本身不存在时不判定为"失效"（那是映射问题，不是网卡对象失效）
            if (state.CachedUpSensor == null && state.CachedDownSensor == null) { _staleStrikes = 0; return; }

            try
            {
                var v4 = state.NativeAdapter.GetIPv4Statistics();
                long cUp = v4.BytesSent;
                long cDown = v4.BytesReceived;
                long dUp = cUp >= state.LastV4Upload ? cUp - state.LastV4Upload : 0;
                long dDown = cDown >= state.LastV4Download ? cDown - state.LastV4Download : 0;
                state.LastV4Upload = cUp;
                state.LastV4Download = cDown;
                long v4Delta = dUp + dDown;

                if (v4Delta > 51200 && (lhmUpDelta + lhmDownDelta) == 0)
                {
                    _staleStrikes++;
                    if (_staleStrikes >= 3 && (DateTime.Now - _lastWatchdogReload).TotalMinutes >= 2)
                    {
                        _staleStrikes = 0;
                        _lastWatchdogReload = DateTime.Now;
                        Interlocked.Exchange(ref _staleSensorFlag, 1);
                    }
                }
                else
                {
                    _staleStrikes = 0;
                }
            }
            catch { _staleStrikes = 0; }
        }

        private static readonly string[] _upKW = { "upload", "up", "sent", "send", "tx", "transmit" };
        private static readonly string[] _downKW = { "download", "down", "received", "receive", "rx" };
        private static readonly string[] _virtualNicKW = {
            "virtual", "vmware", "hyper-v", "hyper v", "vbox", "virtualbox",
            "loopback", "tunnel", "tap", "tun", "bluetooth", "zerotier", "tailscale",
            "wan miniport", "wi-fi direct", "wifi direct", "wfd",
            "pseudo", "teredo", "isatap", "6to4", "ip-https", "kernel debug", "npcap"
        };
    }
}