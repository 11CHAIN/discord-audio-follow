// 切換延遲量測工具（開發用，不屬於交付物）。
// 同一份原始碼分別與「優化前 (v1.0)」及「目前」的核心程式編譯，比較兩者。
//
// 模擬方式：用反射取得引擎內部的 IMMNotificationClient 物件，依 Windows 實際順序呼叫
// OnDefaultDeviceChanged(eRender, eConsole/eMultimedia/eCommunications)，與 Windows 通知走完全相同的程式路徑；
// 目標裝置以 targetProvider 注入，因此「不會」更改 Windows 預設播放裝置。
//
// 分段（全部使用 GetSystemTimePreciseAsFileTime，跨程序可比）：
//   t0        模擬通知送達引擎的時刻
//   tWrite    覆寫實際寫入（另一執行緒每 1ms 讀取覆寫值偵測，僅量測用）
//   tAppNotif 播放程式收到 Windows 的裝置變更通知（TestTone 自行回報；Discord 無法取得）
//   tAppOpen  播放程式在新裝置重新開啟串流（TestTone 自行回報）
//   tAudio    工作階段列舉確認：所有播放中串流都在目標裝置（TestTone 另要求每個 peak>0）（每 5ms 列舉一次，僅量測用）
//   tVerify   引擎狀態變成「已驗證」
//
// 用法：Bench.exe tone <次數>            以 2 個 TestTone 代替 Discord
//       Bench.exe race <次數>            競態：50ms 內連續切換 A→B→A，最後必須穩定在 A
//       Bench.exe discord <次數> <裝置名稱關鍵字>   真實 Discord，在「耳機」與指定裝置間切換（會實際移動 Discord 的聲音）
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using DiscordAudioFollow.Core;
using DiscordAudioFollow.Interop;

static class Bench
{
    [DllImport("kernel32.dll")] static extern void GetSystemTimePreciseAsFileTime(out long ft);
    static long Now() { long ft; GetSystemTimePreciseAsFileTime(out ft); return ft; }
    static double Ms(long a, long b) { return (b - a) / 10000.0; }

    static volatile string _target;
    static readonly object Gate = new object();
    static readonly List<string[]> ToneEvents = new List<string[]>(); // {type, ft, data}

#if BASELINE
    const string Version = "優化前 v1.0";
#else
    const string Version = "優化後";
#endif

    [MTAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Logger.LogPath = Path.Combine(Path.GetTempPath(), "DiscordAudioFollow-bench.log");
        string mode = args.Length > 0 ? args[0] : "tone";
        int n = args.Length > 1 ? int.Parse(args[1]) : 30;
        string altKey = args.Length > 2 ? args[2] : "喇叭";

        var en = CoreAudioNative.CreateEnumerator();
        var devices = AudioInspector.GetRenderDevices(en, DeviceState.Active);
        RenderDevice a = Pick(devices, "耳機"), b = Pick(devices, altKey);
        if (a == null || b == null || a.Id == b.Id) { Console.WriteLine("找不到裝置"); return 2; }
        string winDefault = AudioInspector.GetDefaultId(en, ERole.eMultimedia);
        Console.WriteLine("== " + Version + " / 模式 " + mode + " / " + n + " 次 / A=" + a.Name + " B=" + b.Name + " ==");

        string[] names;
        var tones = new List<Process>();
        if (mode == "discord") names = DiscordLocator.DefaultNames;
        else
        {
            names = new[] { "TestTone" };
            foreach (var p in Process.GetProcessesByName("TestTone")) { try { p.Kill(); } catch (Exception) { } }
            string tone = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TestTone.exe");
            tones.Add(StartTone(tone));
            tones.Add(StartTone(tone));
        }

        // 從 Windows 預設裝置開始，第一次切換到另一個裝置
        _target = winDefault;
        var engine = new FollowEngine(names, x => _target);
        engine.Start();
        Thread.Sleep(2500);
        object notifier = typeof(FollowEngine).GetField("_notifier", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(engine);
        MethodInfo fire = notifier.GetType().GetMethod("OnDefaultDeviceChanged");

        var pids = DiscordLocator.PidSet(DiscordLocator.Find(names));
        AudioInspector.GetDefaults(en);
        string err;
        var cfg = AudioInspector.CreatePolicyConfig(en, out err);
        uint probePid = 0;
        foreach (var pid in pids) if (cfg.GetRenderOverride(pid, ERole.eMultimedia) != null) { probePid = pid; break; }
        if (probePid == 0) { Console.WriteLine("沒有可讀取覆寫的目標程序"); return 2; }

        var rows = new List<double[]>(); // S2 notify->write, S3 write->audio, S4 audio->verify, total, appNotif, appReopen, reopenCount
        int fails = 0, duplicates = 0;
        string other = Verification.SameId(winDefault, a.Id) ? b.Id : a.Id;
        string[] seq = { other, winDefault };
        string raceCur = winDefault;
        if (mode == "race") n = Math.Max(1, n);

        for (int i = 0; i < n; i++)
        {
            string tgt = seq[i % 2];
            string raceMid = null;
            if (mode == "race")
            {
                // 真正的 A→B→A：起點＝終點＝目前所在裝置；中途先切到另一個裝置，25ms 後再切回
                tgt = raceCur;
                raceMid = Verification.SameId(raceCur, a.Id) ? b.Id : a.Id;
            }
            long t0, tWrite = 0, tAudio = 0, tVerify = 0;
            lock (Gate) ToneEvents.Clear();
            var stop = new ManualResetEvent(false);

            // 偵測寫入（量測用輪詢，1ms）
            var writer = new Thread(() =>
            {
                while (!stop.WaitOne(0))
                {
                    if (tWrite == 0 && Verification.SameId(cfg.GetRenderOverride(probePid, ERole.eConsole), tgt)) tWrite = Now();
                    YieldFor(0.3); // Thread.Sleep(1) 受 15.6ms 計時器解析度影響，改用讓出式等待
                }
            });
            // 偵測實際串流（量測用，每 5ms 列舉一次）
            var audio = new Thread(() =>
            {
                var en2 = CoreAudioNative.CreateEnumerator();
                while (!stop.WaitOne(0))
                {
                    var o = Verification.Classify(tgt, AudioInspector.GetSessions(en2, pids));
                    bool ok = o.State == SyncState.Verified;
                    if (ok && mode != "discord") foreach (var s in o.OnTarget) if (s.Peak <= 0) ok = false;
                    if (ok) { if (tAudio == 0) tAudio = Now(); }
                    else tAudio = 0; // 必須「持續」成立，避免短暫假象
                    YieldFor(3);
                }
            });
            audio.SetApartmentState(ApartmentState.MTA);

            if (mode == "race")
            {
                _target = raceMid; FireAll(fire, notifier, raceMid);
                Thread.Sleep(25);
                _target = tgt;
            }
            writer.Start(); audio.Start();
            t0 = Now();
            var t0Dt = DateTime.Now;
            if (mode != "race") _target = tgt;
            FireAll(fire, notifier, tgt);

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 6000)
            {
                var st = engine.Status;
                if (tVerify == 0 && st.State == SyncState.Verified && st.Time > t0Dt && Verification.SameId(st.TargetId, tgt)) tVerify = Now();
                if (tVerify != 0 && tAudio != 0 && tWrite != 0) break;
                YieldFor(0.5);
            }
            Thread.Sleep(mode == "race" ? 1500 : 150); // 觀察是否有後續重複切換
            stop.Set(); writer.Join(); audio.Join();

            long tAppN = 0, tAppO = 0; int reopen = 0;
            lock (Gate)
                foreach (var e in ToneEvents)
                {
                    long ft = long.Parse(e[1]);
                    if (ft < t0) continue;
                    if (e[0] == "N" && tAppN == 0) tAppN = ft;
                    if (e[0] == "O") { reopen++; if (Verification.SameId(e[2], tgt) && tAppO == 0) tAppO = ft; }
                }
            bool fail = tWrite == 0 || tAudio == 0 || tVerify == 0;
            // race 的最終狀態必須在 tgt
            if (mode == "race")
            {
                var fin = Verification.Classify(tgt, AudioInspector.GetSessions(en, pids));
                if (fin.State != SyncState.Verified) fail = true;
            }
            if (fail) fails++;
            // 每個 App 重開超過 2 次才算「異常重複」：Windows 寫入 Console+Multimedia 兩角色本來就會各送通知（見 RoleExperiment），
            // 天真重開的 TestTone 每次切換重開 2 次是 Windows API 的固有行為，兩版相同。
            if (mode == "tone" && reopen > 2 * tones.Count) duplicates++;
            double s2 = tWrite == 0 ? -1 : Ms(t0, tWrite);
            double s3 = (tWrite == 0 || tAudio == 0) ? -1 : Ms(tWrite, tAudio);
            double s4 = (tAudio == 0 || tVerify == 0) ? -1 : Ms(tAudio, tVerify);
            double tot = tAudio == 0 ? -1 : Ms(t0, tAudio);
            double an = (tAppN == 0 || tWrite == 0) ? -1 : Ms(tWrite, tAppN);
            double ao = (tAppN == 0 || tAppO == 0) ? -1 : Ms(tAppN, tAppO);
            rows.Add(new[] { s2, s3, s4, tot, an, ao, reopen, tVerify == 0 ? -1 : Ms(t0, tVerify) });
            Console.WriteLine(string.Format("#{0,2} {1} 通知→寫入 {2,7:0.0}  寫入→聲音切換 {3,7:0.0}  切換→驗證 {4,7:0.0}  通知→聲音 {5,7:0.0}  | 寫入→App收到 {6,6:0.0} App重開 {7,6:0.0} 重開次數 {8}{9}",
                i + 1, Short(devices, tgt), s2, s3, s4, tot, an, ao, reopen, fail ? "  ← 失敗" : ""));
            Thread.Sleep(200 + (i * 37) % 200);
        }

        Console.WriteLine();
        var ro = new List<double>();
        foreach (var r in rows) ro.Add(r[6] / Math.Max(1, tones.Count));
        ro.Sort();
        Console.WriteLine("== 摘要（" + Version + "，" + mode + "，n=" + n + "，失敗 " + fails + "，異常重複重開(每App>2次) " + duplicates +
            "，每次切換每個 App 重開次數 中位數 " + (ro.Count > 0 ? Pct(ro, 50).ToString("0.0") : "-") + " 最大 " + (ro.Count > 0 ? ro[ro.Count - 1].ToString("0.0") : "-") + "）單位 ms ==");
        string[] label = { "通知→寫入路由", "寫入→實際聲音切換", "聲音切換→驗證完成", "通知→實際聲音切換(總)", "寫入→App 收到通知", "App 收到→重開完成", "", "通知→驗證完成" };
        foreach (int k in new[] { 0, 1, 2, 3, 4, 5, 7 })
        {
            var v = new List<double>();
            foreach (var r in rows) if (r[k] >= 0) v.Add(r[k]);
            if (v.Count == 0) { Console.WriteLine(string.Format("  {0,-22} (無資料)", label[k])); continue; }
            v.Sort();
            Console.WriteLine(string.Format("  {0,-22} 中位數 {1,7:0.0}  P95 {2,7:0.0}  最大 {3,7:0.0}  最小 {4,7:0.0}  (n={5})",
                label[k], Pct(v, 50), Pct(v, 95), v[v.Count - 1], v[0], v.Count));
        }

        // 收尾：還原
        _target = winDefault;
        engine.RestoreOriginals();
        engine.Dispose();
        cfg.Dispose();
        foreach (var t in tones) { try { t.Kill(); } catch (Exception) { } }
        return fails == 0 ? 0 : 1;
    }

    static void YieldFor(double ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalMilliseconds < ms) Thread.Yield();
    }

    static void FireAll(MethodInfo fire, object notifier, string id)
    {
        // Windows 的順序：Console → Multimedia → Communications
        foreach (var role in new[] { ERole.eConsole, ERole.eMultimedia, ERole.eCommunications })
            fire.Invoke(notifier, new object[] { EDataFlow.eRender, role, id });
    }

    static double Pct(List<double> sorted, int p)
    {
        double idx = (p / 100.0) * (sorted.Count - 1);
        int lo = (int)Math.Floor(idx), hi = (int)Math.Ceiling(idx);
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (idx - lo);
    }

    static Process StartTone(string path)
    {
        var psi = new ProcessStartInfo(path, "600 --trace") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        var p = Process.Start(psi);
        p.StandardOutput.ReadLine(); // "playing"
        var t = new Thread(() =>
        {
            string line;
            try
            {
                while ((line = p.StandardOutput.ReadLine()) != null)
                {
                    var parts = line.Split(new[] { ' ' }, 3);
                    if (parts.Length >= 2) lock (Gate) ToneEvents.Add(new[] { parts[0], parts[1], parts.Length > 2 ? parts[2] : "" });
                }
            }
            catch (Exception) { }
        });
        t.IsBackground = true;
        t.Start();
        return p;
    }

    static RenderDevice Pick(List<RenderDevice> list, string key)
    {
        foreach (var d in list) if (d.Name != null && d.Name.Contains(key)) return d;
        return null;
    }

    static string Short(List<RenderDevice> list, string id)
    {
        foreach (var d in list) if (Verification.SameId(d.Id, id)) return d.Name.Length > 2 ? d.Name.Substring(0, 2) : d.Name;
        return "?";
    }
}
