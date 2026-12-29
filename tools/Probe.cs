// 診斷工具（主控台）。
//   Probe.exe status     唯讀：列出裝置、預設裝置、Discord 程序、Discord 輸出覆寫、Discord 工作階段
//   Probe.exe selftest   只改「本診斷程式自己」的輸出覆寫並讀回，最後還原；不影響 Discord 或其他程式
//   Probe.exe watch N    每秒列出 Discord 工作階段（唯讀），共 N 秒
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using DiscordAudioFollow.Core;
using DiscordAudioFollow.Interop;

namespace DiscordAudioFollow.Tools
{
    static class Probe
    {
        [MTAThread]
        static int Main(string[] args)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            string cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "status";
            var en = CoreAudioNative.CreateEnumerator();
            if (cmd == "status") return Status(en);
            if (cmd == "selftest") return SelfTest(en);
            if (cmd == "watch") return Watch(en, args.Length > 1 ? int.Parse(args[1]) : 10);
            if (cmd == "latency") return Latency(args.Length > 1 ? int.Parse(args[1]) : 120);
            // 實驗用，只能作用在 Discord 程序；需加 --i-know 明確確認
            if (cmd == "route" && args.Length > 2 && args[2] == "--i-know") return Route(en, args[1], DiscordLocator.DefaultNames);
            Console.WriteLine("用法: Probe.exe status | selftest | watch <秒數> | latency <秒數>");
            return 2;
        }

        static string Name(Dictionary<string, string> names, string id)
        {
            if (id == null) return "(無)";
            if (id == "") return "(跟隨系統預設)";
            string n;
            return names.TryGetValue(id, out n) ? n : id;
        }

        static Dictionary<string, string> NameMap(IMMDeviceEnumerator en)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in AudioInspector.GetRenderDevices(en, DeviceState.All)) map[d.Id] = d.Name;
            return map;
        }

        static int Status(IMMDeviceEnumerator en)
        {
            var names = NameMap(en);
            Console.WriteLine("== 播放裝置 ==");
            foreach (var d in AudioInspector.GetRenderDevices(en, DeviceState.All))
                Console.WriteLine("  " + (d.IsActive ? "[啟用] " : "[state=" + d.State + "] ") + d.Name + "  " + d.Id);
            var def = AudioInspector.GetDefaults(en);
            Console.WriteLine("== Windows 預設播放裝置 ==");
            Console.WriteLine("  Console        : " + Name(names, def.Console));
            Console.WriteLine("  Multimedia     : " + Name(names, def.Multimedia));
            Console.WriteLine("  Communications : " + Name(names, def.Communications));

            var discord = DiscordLocator.Find();
            Console.WriteLine("== Discord 程序 (" + discord.Count + ") ==");
            string err;
            var cfg = AudioInspector.CreatePolicyConfig(en, out err);
            if (cfg == null) Console.WriteLine("  AudioPolicyConfig 無法使用: " + err);
            foreach (var p in discord)
            {
                string line = "  pid=" + p.Pid + " " + p.Path;
                if (cfg != null)
                {
                    line += "\n      覆寫 Console=" + Name(names, cfg.GetRenderOverride(p.Pid, ERole.eConsole))
                          + " | Multimedia=" + Name(names, cfg.GetRenderOverride(p.Pid, ERole.eMultimedia))
                          + " | Communications=" + Name(names, cfg.GetRenderOverride(p.Pid, ERole.eCommunications));
                }
                Console.WriteLine(line);
            }
            Console.WriteLine("== Discord 音訊工作階段 ==");
            var sessions = AudioInspector.GetSessions(en, DiscordLocator.PidSet(discord));
            if (sessions.Count == 0) Console.WriteLine("  (沒有)");
            foreach (var s in sessions) Console.WriteLine("  " + s);
            if (cfg != null) cfg.Dispose();
            return 0;
        }

        // ---------------- 實機延遲量測（唯讀） ----------------
        // 使用者手動切換 Windows 預設輸出時，記錄：
        //   (a) 本工具收到 Windows 預設裝置變更通知的時刻（與 Discord Audio Follow 收到的時刻幾乎相同）
        //   (b) 真實 Discord 的播放中串流全部出現在新裝置上的時刻
        // 只在收到通知後的 3 秒內列舉工作階段（約每 3ms），平時完全不輪詢；不寫入任何設定。
        static readonly object LatGate = new object();
        static string _latTarget;
        static long _latNotify;

        [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern void GetSystemTimePreciseAsFileTime(out long ft);
        static long PreciseNow() { long ft; GetSystemTimePreciseAsFileTime(out ft); return ft; }

        [System.Runtime.InteropServices.ComVisible(true)]
        sealed class LatNotifier : IMMNotificationClient
        {
            public int OnDeviceStateChanged(string id, uint s) { return 0; }
            public int OnDeviceAdded(string id) { return 0; }
            public int OnDeviceRemoved(string id) { return 0; }
            public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string id)
            {
                if (flow != EDataFlow.eRender || role != ERole.eMultimedia || string.IsNullOrEmpty(id)) return 0;
                lock (LatGate) { _latTarget = id; _latNotify = PreciseNow(); Monitor.PulseAll(LatGate); }
                return 0;
            }
            public int OnPropertyValueChanged(string id, PROPERTYKEY k) { return 0; }
        }

        static int Latency(int seconds)
        {
            var en = CoreAudioNative.CreateEnumerator();
            var names = NameMap(en);
            var n = new LatNotifier();
            en.RegisterEndpointNotificationCallback(n);
            Console.WriteLine("請在 " + seconds + " 秒內用 Windows 切換預設輸出（耳機⇄喇叭），每次間隔 3 秒以上。Discord 需正在播放聲音（例如通話中有人說話）。");
            Console.WriteLine("欄位：通知→Discord 串流全部在新裝置（ms）。只讀取，不寫入任何設定。");
            var results = new List<double>();
            int fails = 0;
            var end = DateTime.Now.AddSeconds(seconds);
            var en2 = CoreAudioNative.CreateEnumerator();
            while (DateTime.Now < end)
            {
                string tgt; long t0;
                lock (LatGate)
                {
                    if (_latTarget == null) Monitor.Wait(LatGate, 500);
                    tgt = _latTarget; t0 = _latNotify; _latTarget = null;
                }
                if (tgt == null) continue;
                var pids = DiscordLocator.PidSet(DiscordLocator.Find());
                long tMoved = 0;
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 3000)
                {
                    lock (LatGate) if (_latTarget != null) break; // 又切換了：以新的那次為準
                    var o = Verification.Classify(tgt, AudioInspector.GetSessions(en2, pids));
                    if (o.State == SyncState.Verified) { if (tMoved == 0) tMoved = PreciseNow(); }
                    else tMoved = 0;
                    if (tMoved != 0 && (PreciseNow() - tMoved) > 300 * 10000L) break; // 持續 300ms 才算完成
                    var y = Stopwatch.StartNew();
                    while (y.Elapsed.TotalMilliseconds < 3) Thread.Yield();
                }
                string nm = Name(names, tgt);
                if (tMoved == 0)
                {
                    fails++;
                    Console.WriteLine(DateTime.Now.ToString("HH:mm:ss") + " → " + nm + "：3 秒內未確認（Discord 沒有播放中的聲音，或未跟上）");
                }
                else
                {
                    double ms = (tMoved - t0) / 10000.0;
                    results.Add(ms);
                    Console.WriteLine(DateTime.Now.ToString("HH:mm:ss") + " → " + nm + "：" + ms.ToString("0.0") + " ms");
                }
            }
            en.UnregisterEndpointNotificationCallback(n);
            results.Sort();
            if (results.Count > 0)
            {
                double med = results[results.Count / 2];
                double p95 = results[(int)Math.Min(results.Count - 1, Math.Ceiling(results.Count * 0.95) - 1)];
                Console.WriteLine("== 次數 " + results.Count + "，未確認 " + fails + "，中位數 " + med.ToString("0.0") + " ms，P95 " + p95.ToString("0.0") +
                                  " ms，最大 " + results[results.Count - 1].ToString("0.0") + " ms ==");
            }
            else Console.WriteLine("== 沒有成功量測的切換（未確認 " + fails + "）==");
            return 0;
        }

        static int Watch(IMMDeviceEnumerator en, int seconds)
        {
            for (int i = 0; i < seconds; i++)
            {
                var discord = DiscordLocator.Find();
                var sessions = AudioInspector.GetSessions(en, DiscordLocator.PidSet(discord));
                Console.WriteLine(DateTime.Now.ToString("HH:mm:ss") + " 預設=" + Name(NameMap(en), AudioInspector.GetDefaultId(en, ERole.eMultimedia)));
                foreach (var s in sessions) if (s.State == AudioSessionState.Active) Console.WriteLine("   " + s);
                Thread.Sleep(1000);
            }
            return 0;
        }

        // 實驗用：把所有 Discord 程序的「輸出」覆寫設為指定裝置（default＝清除覆寫）。不碰 eCapture。
        static int Route(IMMDeviceEnumerator en, string target, string[] names)
        {
            AudioInspector.GetDefaults(en);
            string err;
            var cfg = AudioInspector.CreatePolicyConfig(en, out err);
            if (cfg == null) { Console.WriteLine("FAIL " + err); return 1; }
            string id = target == "default" ? "" : target;
            foreach (var p in DiscordLocator.Find(names))
                foreach (ERole role in new[] { ERole.eConsole, ERole.eMultimedia, ERole.eCommunications })
                {
                    int hr = cfg.SetRenderOverride(p.Pid, role, id);
                    if (hr != 0) Console.WriteLine("pid=" + p.Pid + " " + role + " hr=0x" + hr.ToString("X8"));
                }
            Console.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + " route -> " + (id == "" ? "default" : id));
            cfg.Dispose();
            return 0;
        }

        // 只操作本程序 (Probe.exe) 的覆寫，驗證 vtable 與 Set/Get 是否正確對應。
        static int SelfTest(IMMDeviceEnumerator en)
        {
            // 先使用 MMDevice API，讓本程序連上 Windows 音訊服務（否則 Get 會回 E_INVALIDARG）
            var devices = AudioInspector.GetRenderDevices(en, DeviceState.Active);
            string def = AudioInspector.GetDefaultId(en, ERole.eMultimedia);
            string err;
            var cfg = AudioInspector.CreatePolicyConfig(en, out err);
            if (cfg == null) { Console.WriteLine("FAIL 初始化: " + err); return 1; }
            uint me = (uint)Process.GetCurrentProcess().Id;
            string other = null;
            foreach (var d in devices) if (!string.Equals(d.Id, def, StringComparison.OrdinalIgnoreCase)) { other = d.Id; break; }
            if (other == null) other = def;
            string before = cfg.GetRenderOverride(me, ERole.eMultimedia);
            Console.WriteLine("原始覆寫: '" + before + "'");
            int fails = 0;
            foreach (ERole role in new[] { ERole.eConsole, ERole.eMultimedia, ERole.eCommunications })
            {
                int hr = cfg.SetRenderOverride(me, role, other);
                string back = cfg.GetRenderOverride(me, role);
                bool ok = hr == 0 && string.Equals(back, other, StringComparison.OrdinalIgnoreCase);
                Console.WriteLine((ok ? "PASS" : "FAIL") + " Set/Get " + role + " hr=0x" + hr.ToString("X8") + " 讀回='" + back + "'");
                if (!ok) fails++;
                hr = cfg.SetRenderOverride(me, role, "");
                back = cfg.GetRenderOverride(me, role);
                ok = hr == 0 && back == "";
                Console.WriteLine((ok ? "PASS" : "FAIL") + " 清除 " + role + " hr=0x" + hr.ToString("X8") + " 讀回='" + back + "'");
                if (!ok) fails++;
            }
            // 轉換函式
            string path = AudioPolicyConfig.ToRenderInterfacePath(other);
            bool rt = AudioPolicyConfig.FromInterfacePath(path) == other;
            Console.WriteLine((rt ? "PASS" : "FAIL") + " ID 轉換往返: " + path);
            if (!rt) fails++;
            cfg.Dispose();
            Console.WriteLine(fails == 0 ? "SELFTEST OK" : "SELFTEST FAILED (" + fails + ")");
            return fails == 0 ? 0 : 1;
        }
    }
}
