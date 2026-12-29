// 同步引擎：在專屬 MTA 執行緒上做所有音訊相關工作。
//
// 流程：
//   1. IMMNotificationClient 收到「預設播放裝置變更 / 裝置狀態變更」→ 去抖動 (debounce) 後同步。
//   2. 同步 = 讀取 Windows 預設播放裝置 (eMultimedia，即「設定 > 音效 > 輸出」那個) →
//      對每個「有連上 Windows 音訊服務」的 Discord 程序，把 Console/Multimedia/Communications
//      三種角色的「輸出」覆寫設為該裝置（只寫播放，絕不寫麥克風）。
//   3. 驗證 = 列舉每個播放裝置上的音訊工作階段，確認 Discord「播放中」的串流真的在目標裝置上。
//      不符時最多重試 2 次（先清除再設定，強迫 Discord 重新開啟串流）；仍失敗則回報 Mismatch，不宣稱成功。
//   4. 低頻心跳（3 秒）只用來偵測 Discord 重新啟動 / 新增程序，以及音訊服務中斷後重新連線；
//      裝置切換完全由事件驅動。
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using DiscordAudioFollow.Interop;

namespace DiscordAudioFollow.Core
{
    public sealed class EngineStatus
    {
        public SyncState State;
        public string TargetId;
        public string TargetName;
        public int ProcessCount;
        public int AudioProcessCount;
        public string Detail;
        public DateTime Time;
        public float Peak;
    }

    public sealed class FollowEngine : IDisposable
    {
        static readonly ERole[] Roles = { ERole.eConsole, ERole.eMultimedia, ERole.eCommunications };

        public int DebounceMs = 400;
        public int VerifyDelayMs = 1000;
        public int RetryDelayMs = 2000;
        public int HeartbeatMs = 3000;
        public int MaxRetries = 2;
        /// <summary>已驗證狀態下，每幾次心跳才重新列舉工作階段一次（其餘心跳只比對程序清單）。</summary>
        public int VerifyEveryNHeartbeats = 3;
        /// <summary>原始覆寫值的保存檔；null 表示不保存（測試用）。</summary>
        public string StateFile;

        readonly string[] _processNames;
        readonly Func<IMMDeviceEnumerator, string> _targetProvider;
        readonly BlockingCollection<Action> _queue = new BlockingCollection<Action>();
        // 裝置切換專用的高優先佇列：worker 永遠先處理這裡，心跳等一般工作不會排在切換前面
        readonly BlockingCollection<Action> _urgent = new BlockingCollection<Action>();
        readonly Thread _thread;
        readonly ManualResetEvent _ready = new ManualResetEvent(false);

        // 以下欄位只在 worker 執行緒存取
        IMMDeviceEnumerator _en;
        AudioPolicyConfig _cfg;
        DeviceNotifier _notifier;
        readonly List<SessionWatch> _sessionWatches = new List<SessionWatch>();
        // Windows 以「執行檔路徑」保存覆寫（同一個 Discord.exe 的所有程序、甚至重新啟動後的新程序都共用），
        // 因此原始值以 "路徑|role" 為鍵記錄，並寫入 StateFile，程式被強制結束後下次啟動仍知道真正的原始值。
        readonly Dictionary<string, string> _originals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        HashSet<uint> _knownPids = new HashSet<uint>();
        string _verifyTarget;
        int _verifyAttempt;
        int _verifyGeneration;
        bool _verifyPending;
        int _heartbeatCount;
        int _unhealthyBeats;
        string _initError;

        volatile HashSet<uint> _pidSnapshot = new HashSet<uint>();
        readonly object _debounceGate = new object();
        Timer _debounce;
        string _debounceReason;
        bool _debounceForce;
        int _rebuildPending;
        readonly Timer _verifyTimer;
        readonly Timer _rebuildTimer;
        Timer _heartbeat;
        volatile bool _disposed;
        volatile bool _halted;
        volatile EngineStatus _status = new EngineStatus { State = SyncState.Starting, Time = DateTime.Now };

        public event Action<EngineStatus> StatusChanged;

        public FollowEngine() : this(DiscordLocator.DefaultNames, null) { }

        /// <param name="processNames">要跟隨的程序名稱（預設為 Discord 系列）</param>
        /// <param name="targetProvider">取得目標裝置；null＝Windows 預設播放裝置。僅供自動化測試替換。</param>
        public FollowEngine(string[] processNames, Func<IMMDeviceEnumerator, string> targetProvider)
        {
            _processNames = processNames;
            _targetProvider = targetProvider ?? (en => AudioInspector.GetDefaultId(en, ERole.eMultimedia));
            _thread = new Thread(WorkerLoop);
            _thread.IsBackground = true;
            _thread.Name = "AudioFollowWorker";
            _thread.SetApartmentState(ApartmentState.MTA);
            _debounce = new Timer(OnDebounce, null, Timeout.Infinite, Timeout.Infinite);
            _verifyTimer = new Timer(OnVerifyTimer, null, Timeout.Infinite, Timeout.Infinite);
            _rebuildTimer = new Timer(_ => Post(() =>
            {
                Interlocked.Exchange(ref _rebuildPending, 0);
                if (_en != null && !_halted) RebuildSessionWatches();
            }), null, Timeout.Infinite, Timeout.Infinite);
        }

        public EngineStatus Status { get { return _status; } }
        public string InitError { get { return _initError; } }

        public void Start() { Start(true); }

        /// <param name="autoSync">false＝只初始化，不啟動心跳也不做初始同步（--reset 用，避免先寫入再清除）。</param>
        public void Start(bool autoSync)
        {
            if (!autoSync) _halted = true;
            _thread.Start();
            _ready.WaitOne(10000);
            if (!autoSync) return;
            _heartbeat = new Timer(_ => Post(() => Sync("心跳", false)), null, HeartbeatMs, HeartbeatMs);
            Post(() => Sync("程式啟動", true));
        }

        /// <summary>手動重新同步（系統匣選單）。會重設重試次數。</summary>
        public void Resync() { Post(() => { _verifyTarget = null; Sync("手動重新同步", true); }); }

        /// <summary>同步執行一段 worker 工作並等待。</summary>
        public void Invoke(Action a)
        {
            using (var done = new ManualResetEvent(false))
            {
                Exception err = null;
                Post(() => { try { a(); } catch (Exception ex) { err = ex; } finally { done.Set(); } });
                done.WaitOne(15000);
                if (err != null) throw err;
            }
        }

        void Post(Action a)
        {
            if (_disposed) return;
            try { _queue.Add(a); } catch (InvalidOperationException) { }
        }

        void PostUrgent(Action a)
        {
            if (_disposed) return;
            try { _urgent.Add(a); } catch (InvalidOperationException) { }
        }

        // ---------------- 快速路徑：預設播放裝置變更 ----------------

        int _fastQueued;          // 0/1：已有快速同步在佇列中（尚未開始執行）就不重複排入
        long _burstNotifyTick;    // 這一波通知中第一個通知的時間（Stopwatch tick），0＝無

        /// <summary>
        /// Windows 預設播放裝置（Console/Multimedia）變更：不經 debounce，立即以高優先排入一次快速同步。
        /// 同步本身是冪等的（讀取比對後才寫入）；同一波的後續通知若到達時快速同步尚未開始就合併，
        /// 已開始則再排一次，確保讀到最後的預設值。另保留 debounce 後的完整同步作為收尾檢查。
        /// </summary>
        internal void OnDefaultRenderChanged(string what)
        {
            if (_disposed || _halted) return;
            Interlocked.CompareExchange(ref _burstNotifyTick, Stopwatch.GetTimestamp(), 0);
            if (Interlocked.Exchange(ref _fastQueued, 1) == 0)
                PostUrgent(() => { Interlocked.Exchange(ref _fastQueued, 0); Sync(what + "（快速）", true, true); });
            RequestSync(what, true);
        }

        /// <summary>去抖動：多個事件（例如一次切換送來的 3 個角色通知）合併成一次同步。可從任何執行緒呼叫。</summary>
        void RequestSync(string reason, bool force)
        {
            if (_disposed || _halted) return;
            lock (_debounceGate)
            {
                _debounceReason = reason;
                _debounceForce |= force;
                try { _debounce.Change(DebounceMs, Timeout.Infinite); } catch (ObjectDisposedException) { }
            }
        }

        void OnDebounce(object state)
        {
            string reason;
            bool force;
            lock (_debounceGate)
            {
                reason = _debounceReason;
                force = _debounceForce;
                _debounceForce = false;
            }
            Post(() => Sync(reason, force));
        }

        // ---------------- 初始化 / 重新連線 ----------------

        void WorkerLoop()
        {
            LoadState();
            InitAudio();
            _ready.Set();

            var queues = new[] { _urgent, _queue }; // 陣列順序＝優先順序
            while (true)
            {
                Action a;
                try { BlockingCollection<Action>.TakeFromAny(queues, out a); }
                catch (ArgumentException) { break; }          // 兩個佇列都已結束且清空
                catch (InvalidOperationException) { break; }
                try { a(); }
                catch (Exception ex) { Logger.Error("worker 例外：" + ex); }
            }
            TeardownAudio(); // 仍在 worker 執行緒
        }

        bool InitAudio()
        {
            try
            {
                _en = CoreAudioNative.CreateEnumerator();
                AudioInspector.GetDefaults(_en); // 先連上音訊服務，AudioPolicyConfig 自我檢查才可用
                string err;
                _cfg = AudioInspector.CreatePolicyConfig(_en, out err);
                if (_cfg == null)
                {
                    if (_initError != err) Logger.Error("AudioPolicyConfig 無法使用：" + err);
                    _initError = err;
                }
                else
                {
                    Logger.Info("AudioPolicyConfig 自我檢查通過 (Windows build " + AudioPolicyConfig.GetRealBuild() + ")");
                    _initError = null;
                }
                _notifier = new DeviceNotifier(this);
                int hr = _en.RegisterEndpointNotificationCallback(_notifier);
                if (hr != 0) Logger.Error("RegisterEndpointNotificationCallback 失敗 0x" + hr.ToString("X8"));
                RebuildSessionWatches();
                return _cfg != null;
            }
            catch (Exception ex)
            {
                _initError = "初始化失敗：" + ex.Message;
                Logger.Error(_initError);
                TeardownAudio();
                return false;
            }
        }

        void TeardownAudio()
        {
            try { ClearSessionWatches(); } catch (Exception) { }
            try { if (_en != null && _notifier != null) _en.UnregisterEndpointNotificationCallback(_notifier); } catch (Exception) { }
            if (_cfg != null) { try { _cfg.Dispose(); } catch (Exception) { } _cfg = null; }
            if (_en != null) { try { Marshal.ReleaseComObject(_en); } catch (Exception) { } _en = null; }
            _notifier = null;
        }

        void Reinit(string why)
        {
            Logger.Warn("重新連線 Windows 音訊服務（" + why + "）");
            TeardownAudio();
            _verifyPending = false;
            _verifyTarget = null;
            _audioProcCache = null;   // 舊連線下的快取作廢
            _stageIdx = -1;
            _verifyGeneration++;      // 讓已排程的舊驗證作廢
            InitAudio();
        }

        // ---------------- 同步 ----------------

        /// <summary>停止所有自動同步（心跳、事件、排程驗證）。還原前必須先呼叫，避免還原後又被寫回。</summary>
        public void Halt()
        {
            _halted = true;
            if (_heartbeat != null) { try { _heartbeat.Change(Timeout.Infinite, Timeout.Infinite); } catch (ObjectDisposedException) { } }
            try { _verifyTimer.Change(Timeout.Infinite, Timeout.Infinite); _rebuildTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch (ObjectDisposedException) { }
            lock (_debounceGate) { try { _debounce.Change(Timeout.Infinite, Timeout.Infinite); } catch (ObjectDisposedException) { } }
        }

        void Sync(string reason, bool forceVerify) { Sync(reason, forceVerify, false); }

        void Sync(string reason, bool forceVerify, bool fast)
        {
            if (_halted) return;
            bool heartbeat = reason == "心跳";
            if (heartbeat) _heartbeatCount++;

            if (_cfg == null || _en == null)
            {
                // 初始化失敗（例如開機時音訊服務尚未就緒）→ 每 3 次心跳重試一次
                if (!heartbeat || _heartbeatCount % 3 == 0) Reinit("先前初始化失敗");
                if (_cfg == null)
                {
                    Publish(SyncState.Error, null, null, 0, 0, _initError ?? "AudioPolicyConfig 不可用", 0);
                    return;
                }
            }

            try { SyncCore(reason, forceVerify, heartbeat, fast); }
            catch (Exception ex)
            {
                if (ex is COMException || ex is InvalidComObjectException)
                {
                    // 音訊服務重啟等情況會讓既有 COM 物件失效 → 重建
                    Publish(SyncState.Error, null, null, 0, 0, "音訊服務連線中斷，重新連線中", 0);
                    Reinit(ex.Message);
                }
                else throw;
            }
        }

        // 上次完整同步找到的「有音訊」程序。快速路徑直接使用，省去列舉全部程序；
        // 新程序由隨後的完整同步（debounce 收尾、心跳、工作階段事件）補上。只在 worker 存取。
        List<DiscordProcess> _audioProcCache;
        int _lastProcCount;

        void SyncCore(string reason, bool forceVerify, bool heartbeat, bool fast)
        {
            long tStart = Stopwatch.GetTimestamp();
            string target = _targetProvider(_en);
            RenderDevice dev = AudioInspector.GetDevice(_en, target);
            List<DiscordProcess> procs = null;
            bool useCache = false;
            if (fast && _audioProcCache != null && _audioProcCache.Count > 0)
            {
                // PID 可能已被其他程式重用：逐一確認執行檔路徑仍相同（每個約 0.1ms），任何一個不符就改走完整列舉
                useCache = true;
                foreach (var c in _audioProcCache)
                    if (!string.Equals(DiscordLocator.GetPath(c.Pid), c.Path, StringComparison.OrdinalIgnoreCase)) { useCache = false; break; }
                if (useCache) procs = new List<DiscordProcess>(_audioProcCache);
                else _audioProcCache = null;
            }
            if (procs == null) procs = DiscordLocator.Find(_processNames);
            var pids = DiscordLocator.PidSet(procs);
            bool pidsChanged = !useCache && !pids.SetEquals(_knownPids);
            if (!useCache) _pidSnapshot = pids;
            if (pidsChanged)
            {
                Logger.Info("目標程序變更（" + reason + "）：" + string.Join(",", ToStrings(pids)));
                _knownPids = pids;
                _verifyTarget = null; // 新程序 → 重新允許重試
            }

            if (target == null || dev == null || !dev.IsActive)
            {
                // 裝置暫時不可用：不寫入任何東西，保持現狀，等 Windows 選出新的預設裝置。
                Publish(SyncState.NoDevice, target, dev == null ? null : dev.Name, procs.Count, 0,
                    "沒有可用的預設播放裝置，暫停同步", 0);
                // 連續多次都沒有裝置，可能是音訊服務重啟造成連線失效 → 重新連線（只在預設 provider 下有意義）
                if (heartbeat && ++_unhealthyBeats % 5 == 0) Reinit("持續找不到預設播放裝置");
                return;
            }
            _unhealthyBeats = 0;

            if (procs.Count == 0)
            {
                Publish(SyncState.TargetNotRunning, target, dev.Name, 0, 0, "Discord 未執行", 0);
                return;
            }

            int audioProcs = 0, writes = 0, failures = 0;
            var audioList = new List<DiscordProcess>();
            foreach (var p in procs)
            {
                bool isAudio = false;
                foreach (var role in Roles)
                {
                    string cur = _cfg.GetRenderOverride(p.Pid, role);
                    if (cur == null) continue; // E_INVALIDARG：此程序尚未使用音訊，Windows 不接受覆寫
                    isAudio = true;
                    if (Verification.SameId(cur, target)) continue;
                    string key = KeyOf(p) + "|" + (int)role;
                    // 寫入前先把原始值存檔，避免「已寫入但尚未存檔」時被強制結束而遺失原始值
                    if (!_originals.ContainsKey(key)) { _originals[key] = cur; SaveState(); }
                    int hr = _cfg.SetRenderOverride(p.Pid, role, target);
                    string back = _cfg.GetRenderOverride(p.Pid, role);
                    if (hr == 0 && Verification.SameId(back, target)) writes++;
                    else
                    {
                        failures++;
                        Logger.Warn("寫入失敗 pid=" + p.Pid + " role=" + role + " hr=0x" + hr.ToString("X8") + " 讀回=" + back);
                    }
                }
                if (isAudio) { audioProcs++; audioList.Add(p); }
            }
            if (!useCache) { _audioProcCache = audioList; _lastProcCount = procs.Count; }
            int shownProcs = useCache ? _lastProcCount : procs.Count; // 快速路徑沿用完整列舉的程序數，避免狀態數字跳動
            if (writes > 0)
            {
                long tn = Interlocked.Exchange(ref _burstNotifyTick, 0);
                _traceHasNotify = tn != 0;
                _traceNotify = tn != 0 ? tn : tStart;
                _traceStart = tStart;
                _traceWrite = Stopwatch.GetTimestamp();
                _traceReason = reason;
            }
            else if (!fast) Interlocked.Exchange(ref _burstNotifyTick, 0); // 這波通知沒有造成寫入（目標未變）

            if (writes > 0 || failures > 0)
                Logger.Info("同步（" + reason + "）：目標=" + dev.Name + " 寫入=" + writes + " 失敗=" + failures + " 音訊程序=" + audioProcs + "/" + procs.Count);

            bool targetChanged = !Verification.SameId(_verifyTarget, target);
            if (targetChanged)
            {
                _verifyTarget = target;
                _verifyAttempt = 0;
            }

            if (failures > 0)
            {
                Publish(SyncState.Error, target, dev.Name, shownProcs, audioProcs, "寫入輸出覆寫失敗（詳見記錄檔）", 0);
                return;
            }

            if (writes > 0 || targetChanged)
            {
                Publish(SyncState.Pending, target, dev.Name, shownProcs, audioProcs, "已寫入，等待驗證實際輸出…", 0);
                if (writes > 0) ScheduleStagedVerify(target);
                else ScheduleVerify(target, 300);
            }
            else if (_verifyPending)
            {
                // 已有排程中的驗證（例如重試等待中）：不縮短它，避免重試過快耗盡
            }
            else if (forceVerify)
            {
                ScheduleVerify(target, 300);
            }
            else if (pidsChanged
                     || (_status.State != SyncState.Verified && _status.State != SyncState.AppliedNoStream)
                     || _heartbeatCount % VerifyEveryNHeartbeats == 0)
            {
                Verify(target, true, -1, procs);
            }
        }

        // 驗證排程使用常駐 Timer 欄位（一次性 Timer 若只被自身參考，可能在觸發前被 GC 回收）。
        // 新排程直接覆蓋舊排程；_scheduled* 只在 worker 讀寫（回呼只 Post）。
        string _scheduledTarget;
        int _scheduledGen;

        // 分段驗證：寫入後在 EarlyVerifyMs 各點先做輕量檢查（只用已知音訊程序），一旦確認就立即回報「已驗證」；
        // 尚未確認時不做任何處置，最後在 VerifyDelayMs 做完整驗證，重試／不符的判斷時間與原本相同。
        // 這不是高頻輪詢：每次切換最多額外 2 次工作階段列舉。
        public int[] EarlyVerifyMs = { 120, 350 };
        int _stageIdx;      // 目前排程的是第幾個早期檢查；-1＝最終驗證
        int _stageBaseTick;

        void ScheduleStagedVerify(string target)
        {
            _stageBaseTick = Environment.TickCount;
            _stageIdx = 0;
            if (EarlyVerifyMs == null || EarlyVerifyMs.Length == 0) { _stageIdx = -1; ScheduleVerify(target, VerifyDelayMs, true); return; }
            ScheduleVerify(target, EarlyVerifyMs[0], false);
        }

        void ScheduleNextStage(string target)
        {
            _stageIdx++;
            int elapsed = unchecked(Environment.TickCount - _stageBaseTick);
            if (_stageIdx < EarlyVerifyMs.Length)
                ScheduleVerify(target, Math.Max(1, EarlyVerifyMs[_stageIdx] - elapsed), false);
            else
            {
                _stageIdx = -1;
                ScheduleVerify(target, Math.Max(1, VerifyDelayMs - elapsed), true);
            }
        }

        // 切換計時（Stopwatch tick）
        long _traceNotify, _traceStart, _traceWrite;
        bool _traceHasNotify;
        string _traceReason;

        static double TickMs(long a, long b) { return (b - a) * 1000.0 / Stopwatch.Frequency; }

        void ScheduleVerify(string target, int delay) { _stageIdx = -1; ScheduleVerify(target, delay, true); }

        void ScheduleVerify(string target, int delay, bool final)
        {
            if (final) _stageIdx = -1;
            _scheduledGen = ++_verifyGeneration;
            _scheduledTarget = target;
            _verifyDueTick = Environment.TickCount + delay;
            _verifyPending = true;
            try { _verifyTimer.Change(delay, Timeout.Infinite); } catch (ObjectDisposedException) { }
        }

        int _verifyDueTick;

        void OnVerifyTimer(object state)
        {
            Post(() => Verify(_scheduledTarget, true, _scheduledGen, null));
        }

        /// <param name="generation">排程驗證的序號；-1 表示心跳即時檢查。</param>
        /// <param name="procs">已取得的程序清單（可為 null，自行查詢）。</param>
        void Verify(string target, bool allowRetry, int generation, List<DiscordProcess> procs)
        {
            if (generation >= 0)
            {
                if (generation != _verifyGeneration) return; // 已有更新的排程，這次驗證作廢
                // 舊 Timer 回呼在新排程之後才執行：尚未到期就略過，等新排程的 Timer 觸發
                if (unchecked(Environment.TickCount - _verifyDueTick) < -50) return;
                _verifyPending = false; // 先清除，避免下面提早 return 時永久卡在「待驗證」
            }
            if (_halted || _cfg == null || _en == null) return;
            bool early = generation >= 0 && _stageIdx >= 0;
            string current = _targetProvider(_en);
            if (!Verification.SameId(current, target)) return; // 目標已變，等待新的同步

            RenderDevice dev = AudioInspector.GetDevice(_en, target);
            string name = dev == null ? target : dev.Name;
            if (procs == null)
                procs = early && _audioProcCache != null && _audioProcCache.Count > 0
                    ? new List<DiscordProcess>(_audioProcCache)   // 早期檢查：只看已知音訊程序，省去列舉全部程序
                    : DiscordLocator.Find(_processNames);
            var pids = DiscordLocator.PidSet(procs);
            if (pids.Count == 0)
            {
                if (early) { ScheduleNextStage(target); return; }
                Publish(SyncState.TargetNotRunning, target, name, 0, 0, "Discord 未執行", 0);
                return;
            }
            var sessions = AudioInspector.GetSessions(_en, pids);
            var outcome = Verification.Classify(target, sessions);
            if (early && outcome.State != SyncState.Verified)
            {
                ScheduleNextStage(target); // 尚未確認：不下結論，等下一個檢查點
                return;
            }
            int audioProcs = CountAudioProcs(procs);

            if (outcome.State == SyncState.Verified)
            {
                float peak = Verification.MaxPeak(outcome.OnTarget);
                if (_traceWrite != 0)
                {
                    long now = Stopwatch.GetTimestamp();
                    Logger.Info("切換計時（" + _traceReason + "）：" +
                        (_traceHasNotify ? "通知→開始同步 " + TickMs(_traceNotify, _traceStart).ToString("0.0") + "ms、" : "") +
                        "開始→寫入完成 " + TickMs(_traceStart, _traceWrite).ToString("0.0") + "ms、" +
                        "寫入→驗證通過 " + TickMs(_traceWrite, now).ToString("0.0") + "ms（" + (early ? "早期檢查" : "最終驗證") + "）");
                    _traceWrite = 0;
                }
                if (_status.State != SyncState.Verified || !Verification.SameId(_status.TargetId, target))
                    Logger.Info("驗證通過：Discord 播放中串流 " + outcome.OnTarget.Count + " 個，全部在 " + name + "（peak=" + peak.ToString("0.000") + "）");
                _verifyAttempt = 0; // 之後若 Discord 又在錯誤裝置開串流，可再次重試
                Publish(SyncState.Verified, target, name, early ? _lastProcCount : procs.Count, audioProcs,
                    "已驗證：Discord 實際輸出在 " + name, peak);
                if (early)
                {
                    // 早期檢查只看已知音訊程序；仍在原本的時間點以「全部程序」做一次完整驗證（含重試／不符判斷），
                    // 確保不會因為不在快取內的新程序而漏報。
                    int elapsed = unchecked(Environment.TickCount - _stageBaseTick);
                    ScheduleVerify(target, Math.Max(300, VerifyDelayMs - elapsed), true);
                }
                return;
            }
            if (outcome.State == SyncState.AppliedNoStream)
            {
                Publish(SyncState.AppliedNoStream, target, name, procs.Count, audioProcs,
                    "已設定 " + name + "；Discord 目前沒有播放中的聲音，待有聲音時自動驗證", 0);
                return;
            }

            // Mismatch
            var wrong = new List<string>();
            foreach (var s in outcome.OffTarget) wrong.Add("pid=" + s.ProcessId + "@" + s.DeviceName);
            if (allowRetry && _verifyAttempt < MaxRetries)
            {
                _verifyAttempt++;
                Logger.Warn("驗證不符（第 " + _verifyAttempt + " 次重試）：" + string.Join("; ", wrong.ToArray()));
                // 先清除再設定，讓 Windows 再次通知 Discord 重新開啟串流
                var touched = new HashSet<uint>();
                foreach (var s in outcome.OffTarget)
                {
                    if (!touched.Add(s.ProcessId)) continue;
                    foreach (var role in Roles)
                    {
                        if (_cfg.GetRenderOverride(s.ProcessId, role) == null) continue;
                        _cfg.SetRenderOverride(s.ProcessId, role, "");
                        _cfg.SetRenderOverride(s.ProcessId, role, target);
                    }
                }
                Publish(SyncState.Pending, target, name, procs.Count, audioProcs, "驗證不符，重試中（" + _verifyAttempt + "/" + MaxRetries + "）", 0);
                ScheduleVerify(target, RetryDelayMs);
                return;
            }
            if (_status.State != SyncState.Mismatch)
                Logger.Warn("驗證失敗：Discord 仍在非目標裝置播放：" + string.Join("; ", wrong.ToArray()) +
                    "。可能原因：Discord「語音與視訊 > 輸出裝置」不是「Default」。");
            Publish(SyncState.Mismatch, target, name, procs.Count, audioProcs,
                "Discord 仍在 " + outcome.OffTarget[0].DeviceName + " 播放（請確認 Discord 輸出裝置設為 Default）", 0);
        }

        int CountAudioProcs(List<DiscordProcess> procs)
        {
            int n = 0;
            foreach (var p in procs) if (_cfg.GetRenderOverride(p.Pid, ERole.eMultimedia) != null) n++;
            return n;
        }

        static string KeyOf(DiscordProcess p)
        {
            return string.IsNullOrEmpty(p.Path) ? "pid:" + p.Pid : p.Path;
        }

        static IEnumerable<string> ToStrings(HashSet<uint> s)
        {
            foreach (var x in s) yield return x.ToString();
        }

        void Publish(SyncState state, string targetId, string targetName, int procs, int audioProcs, string detail, float peak)
        {
            var old = _status;
            bool changed = old.State != state || old.Detail != detail || old.TargetId != targetId
                           || old.ProcessCount != procs || old.AudioProcessCount != audioProcs;
            var st = new EngineStatus();
            st.State = state; st.TargetId = targetId; st.TargetName = targetName;
            st.ProcessCount = procs; st.AudioProcessCount = audioProcs; st.Detail = detail;
            st.Time = DateTime.Now; st.Peak = peak;
            _status = st;
            if (!changed) return; // 狀態沒變就不打擾 UI
            if (state != SyncState.Verified && state != SyncState.Pending && old.State != state)
                Logger.Info("狀態：" + state + " - " + detail);
            var h = StatusChanged;
            if (h != null) { try { h(st); } catch (Exception) { } }
        }

        // ---------------- 原始值保存 / 還原 ----------------

        void LoadState()
        {
            if (string.IsNullOrEmpty(StateFile)) return;
            try
            {
                if (!System.IO.File.Exists(StateFile)) return;
                foreach (var line in System.IO.File.ReadAllLines(StateFile, System.Text.Encoding.UTF8))
                {
                    var parts = line.Split('\t');
                    if (parts.Length != 3) continue;
                    string path = parts[0], role = parts[1], orig = parts[2];
                    int r;
                    if (!int.TryParse(role, out r) || r < 0 || r > 2) continue;
                    if (orig.Length > 0 && !AudioPolicyConfig.IsRenderDeviceId(orig)) continue;
                    if (!path.StartsWith("pid:") && !System.IO.File.Exists(path)) continue; // Discord 已更新到新路徑，舊紀錄作廢
                    if (path.StartsWith("pid:")) continue; // PID 紀錄跨啟動沒有意義
                    _originals[path + "|" + r] = orig;
                }
                if (_originals.Count > 0) Logger.Info("載入上次未還原的原始覆寫 " + _originals.Count + " 項");
            }
            catch (Exception ex) { Logger.Warn("讀取狀態檔失敗：" + ex.Message); }
        }

        void SaveState()
        {
            if (string.IsNullOrEmpty(StateFile)) return;
            try
            {
                var lines = new List<string>();
                foreach (var kv in _originals)
                {
                    int bar = kv.Key.LastIndexOf('|');
                    lines.Add(kv.Key.Substring(0, bar) + "\t" + kv.Key.Substring(bar + 1) + "\t" + kv.Value);
                }
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(StateFile));
                if (lines.Count == 0) { if (System.IO.File.Exists(StateFile)) System.IO.File.Delete(StateFile); }
                else System.IO.File.WriteAllLines(StateFile, lines.ToArray(), System.Text.Encoding.UTF8);
            }
            catch (Exception ex) { Logger.Warn("寫入狀態檔失敗：" + ex.Message); }
        }

        /// <summary>
        /// 把本程式改過的 Discord 輸出覆寫還原為原始值（通常是「跟隨系統預設」）。
        /// Discord 未執行而無法還原的項目會留在狀態檔，下次啟動時仍以正確的原始值為準。
        /// </summary>
        public int RestoreOriginals()
        {
            Halt();
            int restored = 0;
            Invoke(() =>
            {
                if (_cfg == null) return;
                var procs = DiscordLocator.Find(_processNames);
                var done = new List<string>();
                foreach (var kv in _originals)
                {
                    int bar = kv.Key.LastIndexOf('|');
                    string path = kv.Key.Substring(0, bar);
                    var role = (ERole)int.Parse(kv.Key.Substring(bar + 1));
                    foreach (var p in procs)
                    {
                        if (!string.Equals(KeyOf(p), path, StringComparison.OrdinalIgnoreCase)) continue;
                        if (_cfg.GetRenderOverride(p.Pid, role) == null) continue; // 非音訊程序，Windows 不接受
                        if (_cfg.SetRenderOverride(p.Pid, role, kv.Value) == 0) { restored++; done.Add(kv.Key); break; }
                    }
                }
                foreach (var k in done) _originals.Remove(k);
                SaveState();
                Logger.Info("已還原 Discord 輸出覆寫 " + restored + " 項" +
                    (_originals.Count > 0 ? "；" + _originals.Count + " 項因 Discord 未執行而無法還原（已記錄，下次啟動處理）" : ""));
            });
            return restored;
        }

        /// <summary>
        /// 把所有目標程序的「輸出」覆寫清除為「跟隨系統預設」（解除安裝 / 異常結束後清理用）。
        /// 注意：會清除 Discord 所有輸出覆寫，包括使用者在音量混音程式手動設定的值。
        /// </summary>
        public int ResetAll()
        {
            Halt();
            int n = 0;
            Invoke(() =>
            {
                if (_cfg == null) return;
                foreach (var p in DiscordLocator.Find(_processNames))
                    foreach (var role in Roles)
                    {
                        string cur = _cfg.GetRenderOverride(p.Pid, role);
                        if (string.IsNullOrEmpty(cur)) continue;
                        if (_cfg.SetRenderOverride(p.Pid, role, "") == 0) n++;
                    }
                _originals.Clear();
                SaveState();
                Logger.Info("已清除目標程序輸出覆寫 " + n + " 項");
            });
            return n;
        }

        // ---------------- 工作階段通知（偵測 Discord 開始播放 / 重新啟動） ----------------

        void RebuildSessionWatches()
        {
            ClearSessionWatches();
            if (_en == null) return;
            foreach (var d in AudioInspector.GetRenderDevices(_en, DeviceState.Active))
            {
                var mgr = AudioInspector.ActivateSessionManager(_en, d.Id);
                if (mgr == null) continue;
                var w = new SessionWatch(this, mgr);
                if (mgr.RegisterSessionNotification(w) == 0)
                {
                    // 文件要求：註冊後須取得一次列舉器，才會開始收到 OnSessionCreated
                    IAudioSessionEnumerator se;
                    if (mgr.GetSessionEnumerator(out se) == 0 && se != null) Marshal.ReleaseComObject(se);
                    _sessionWatches.Add(w);
                }
                else Marshal.ReleaseComObject(mgr);
            }
        }

        void ClearSessionWatches()
        {
            foreach (var w in _sessionWatches)
            {
                try { w.Manager.UnregisterSessionNotification(w); } catch (Exception) { }
                try { Marshal.ReleaseComObject(w.Manager); } catch (Exception) { }
            }
            _sessionWatches.Clear();
        }

        internal void OnSessionCreated(object session)
        {
            uint pid = 0;
            try
            {
                var c2 = session as IAudioSessionControl2;
                if (c2 != null) c2.GetProcessId(out pid);
            }
            catch (Exception) { }
            finally { try { Marshal.ReleaseComObject(session); } catch (Exception) { } }
            if (pid == 0) return;
            // 不強制縮短驗證時間：避免重試期間 Discord 重開串流造成重試過快耗盡
            if (_pidSnapshot.Contains(pid) || DiscordLocator.IsTarget(pid, _processNames))
                RequestSync("Discord 建立新的音訊工作階段 pid=" + pid, false);
        }

        internal void OnDeviceEvent(string what, bool rebuildWatches)
        {
            if (_disposed || _halted) return;
            if (rebuildWatches && Interlocked.Exchange(ref _rebuildPending, 1) == 0)
            {
                // 合併多個裝置事件，在 debounce 時間後只重建一次
                try { _rebuildTimer.Change(DebounceMs, Timeout.Infinite); } catch (ObjectDisposedException) { }
            }
            RequestSync(what, true);
        }

        public void Dispose()
        {
            if (_disposed) return;
            Halt();
            _disposed = true;
            if (_heartbeat != null) _heartbeat.Dispose();
            lock (_debounceGate) _debounce.Dispose();
            _verifyTimer.Dispose();
            _rebuildTimer.Dispose();
            _urgent.CompleteAdding();
            _queue.CompleteAdding();
            // worker 結束時會自行 TeardownAudio（含 _cfg / _en 釋放）；逾時就不再碰它，避免與 worker 競爭
            if (!_thread.Join(5000)) Logger.Warn("worker 執行緒未在 5 秒內結束");
        }

        // ---------------- COM 回呼物件 ----------------

        [ComVisible(true)]
        sealed class DeviceNotifier : IMMNotificationClient
        {
            readonly FollowEngine _e;
            public DeviceNotifier(FollowEngine e) { _e = e; }

            public int OnDeviceStateChanged(string deviceId, uint newState)
            {
                _e.OnDeviceEvent("裝置狀態變更 → " + newState, true);
                return 0;
            }
            public int OnDeviceAdded(string deviceId) { _e.OnDeviceEvent("新增裝置", true); return 0; }
            public int OnDeviceRemoved(string deviceId) { _e.OnDeviceEvent("移除裝置", true); return 0; }
            public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string defaultDeviceId)
            {
                // 只理會播放裝置；麥克風 (eCapture) 預設變更完全忽略。
                if (flow != EDataFlow.eRender) return 0;
                // 目標以 eMultimedia（Windows 設定中的「輸出」）為準；Console 通常同時變更。
                // 只有 Communications 變更時不改變目標，但仍觸發一次（debounce 後）同步檢查（無變化時不會寫入）。
                if (role == ERole.eMultimedia || role == ERole.eConsole)
                    _e.OnDefaultRenderChanged("預設播放裝置變更 role=" + role);
                else
                    _e.OnDeviceEvent("預設播放裝置變更 role=" + role, false);
                return 0;
            }
            public int OnPropertyValueChanged(string deviceId, PROPERTYKEY key) { return 0; }
        }

        [ComVisible(true)]
        sealed class SessionWatch : IAudioSessionNotification
        {
            readonly FollowEngine _e;
            public readonly IAudioSessionManager2 Manager;
            public SessionWatch(FollowEngine e, IAudioSessionManager2 m) { _e = e; Manager = m; }
            public int OnSessionCreated(object newSession) { _e.OnSessionCreated(newSession); return 0; }
        }
    }
}
