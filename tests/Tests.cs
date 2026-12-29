// 自動化測試。
//   單元測試：純邏輯。
//   整合測試：以 TestTone.exe（-70 dBFS 測試音）代替 Discord，驗證引擎能把「實際播放中的串流」
//             在兩個播放裝置之間來回移動，並以音量表 (peak) 確認聲音真的在目標裝置上。
//             不改 Windows 預設裝置、不碰 Discord、不碰麥克風；結束時清除 TestTone 的覆寫。
// 用法：Tests.exe [unit|all]
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using DiscordAudioFollow.Core;
using DiscordAudioFollow.Interop;

static class Tests
{
    static int _pass, _fail;
    static void Check(bool ok, string name, string detail)
    {
        if (ok) _pass++; else _fail++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + name + (string.IsNullOrEmpty(detail) ? "" : "  -- " + detail));
    }

    static SessionInfo S(string dev, AudioSessionState st, float peak)
    {
        var s = new SessionInfo(); s.DeviceId = dev; s.DeviceName = dev; s.State = st; s.Peak = peak; s.ProcessId = 1; return s;
    }

    [MTAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Logger.LogPath = Path.Combine(Path.GetTempPath(), "DiscordAudioFollow-tests.log");
        string mode = args.Length > 0 ? args[0] : "all";
        Unit();
        if (mode == "all") Integration();
        Console.WriteLine("==== 結果：PASS " + _pass + " / FAIL " + _fail + " ====");
        return _fail == 0 ? 0 : 1;
    }

    static void Unit()
    {
        Console.WriteLine("== 單元測試 ==");
        string id = "{0.0.0.00000000}.{11111111-2222-3333-4444-555555555555}";
        string path = AudioPolicyConfig.ToRenderInterfacePath(id);
        Check(path == @"\\?\SWD#MMDEVAPI#" + id + "#{e6327cad-dcec-4949-ae8a-991e976a79d2}", "U1 轉換為介面路徑", path);
        Check(AudioPolicyConfig.FromInterfacePath(path) == id, "U2 介面路徑轉回 ID", null);
        Check(AudioPolicyConfig.ToRenderInterfacePath("") == "" && AudioPolicyConfig.FromInterfacePath("") == ""
              && AudioPolicyConfig.FromInterfacePath(null) == "", "U3 空字串＝跟隨預設", null);

        var none = Verification.Classify("A", new List<SessionInfo>());
        Check(none.State == SyncState.AppliedNoStream, "U4 沒有工作階段 → 無法實測", none.State.ToString());
        var onT = Verification.Classify("A", new[] { S("A", AudioSessionState.Active, 0.1f), S("B", AudioSessionState.Inactive, 0) });
        Check(onT.State == SyncState.Verified, "U5 播放中在目標、他處僅殘留 → 已驗證", onT.State.ToString());
        var off = Verification.Classify("A", new[] { S("A", AudioSessionState.Active, 0.1f), S("B", AudioSessionState.Active, 0.2f) });
        Check(off.State == SyncState.Mismatch && off.OffTarget.Count == 1, "U6 任一播放中在非目標 → 不符", off.State.ToString());
        var ci = Verification.Classify("{ABC}", new[] { S("{abc}", AudioSessionState.Active, 0) });
        Check(ci.State == SyncState.Verified, "U7 裝置 ID 不分大小寫", null);
        var exp = Verification.Classify("A", new[] { S("B", AudioSessionState.Expired, 0) });
        Check(exp.State == SyncState.AppliedNoStream, "U8 Expired 不算播放中", null);
        Check(Math.Abs(Verification.MaxPeak(off.OnTarget) - 0.1f) < 1e-6, "U9 MaxPeak", null);

        // U10 記錄檔無法寫入時改用備用檔（不再默默遺失記錄）
        string dir = Path.Combine(Path.GetTempPath(), "daf-logtest");
        Directory.CreateDirectory(dir);
        string ro = Path.Combine(dir, "DiscordAudioFollow.log"), alt = Path.Combine(dir, "DiscordAudioFollow.alt.log");
        if (File.Exists(ro)) { File.SetAttributes(ro, FileAttributes.Normal); File.Delete(ro); }
        if (File.Exists(alt)) File.Delete(alt);
        File.WriteAllText(ro, "");
        File.SetAttributes(ro, FileAttributes.ReadOnly);
        string saved = Logger.LogPath;
        Logger.LogPath = ro;
        Logger.Info("fallback-test-line");
        bool okAlt = File.Exists(alt) && File.ReadAllText(alt).Contains("fallback-test-line") && Logger.LastError != null;
        Check(okAlt, "U10 主記錄檔不可寫入時改寫備用檔", Logger.LastError);
        File.SetAttributes(ro, FileAttributes.Normal);
        Logger.LogPath = saved;
    }

    // ---------------- 整合測試 ----------------

    static volatile string _target;

    static void Integration()
    {
        Console.WriteLine("== 整合測試（TestTone 代替 Discord）==");
        string exeDir = AppDomain.CurrentDomain.BaseDirectory;
        string tone = Path.Combine(exeDir, "TestTone.exe");
        foreach (var p in Process.GetProcessesByName("TestTone")) { try { p.Kill(); } catch (Exception) { } }

        var en = CoreAudioNative.CreateEnumerator();
        var defaultsBefore = AudioInspector.GetDefaults(en);
        string capBefore = CaptureDefaults(en);
        string discordBefore = DiscordOverrides(en);

        var devices = AudioInspector.GetRenderDevices(en, DeviceState.Active);
        RenderDevice a = Pick(devices, "耳機"), b = Pick(devices, "喇叭");
        if (a == null || b == null || a.Id == b.Id)
        {
            if (devices.Count < 2) { Check(false, "I0 需要至少兩個啟用中的播放裝置", devices.Count.ToString()); return; }
            a = devices[0]; b = devices[1];
        }
        Console.WriteLine("裝置 A=" + a.Name + "  B=" + b.Name + "  Windows 預設=" + Name(devices, defaultsBefore.Multimedia));

        RenderDevice missing = null;
        foreach (var d in AudioInspector.GetRenderDevices(en, DeviceState.NotPresent | DeviceState.Unplugged)) { missing = d; break; }

        var tones = new List<Process>();
        tones.Add(StartTone(tone, 120));
        tones.Add(StartTone(tone, 120)); // 兩個程序 → 多個工作階段

        _target = a.Id;
        var engine = new FollowEngine(new[] { "TestTone" }, e => _target);
        engine.HeartbeatMs = 1000;
        engine.Start();
        Check(engine.InitError == null, "I0 引擎初始化（AudioPolicyConfig 自我檢查）", engine.InitError);
        try
        {
            Thread.Sleep(1500);
            // I1 雙向反覆切換。第一步一定是「非 Windows 預設」的裝置，確保每一步都需要實際移動串流。
            string first = Verification.SameId(defaultsBefore.Multimedia, a.Id) ? b.Id : a.Id;
            string second = Verification.SameId(first, a.Id) ? b.Id : a.Id;
            string[] seq = { first, second, first, second, first, second };
            for (int i = 0; i < seq.Length; i++)
            {
                _target = seq[i];
                var sw = Stopwatch.StartNew();
                var since = DateTime.Now;
                engine.Resync();
                bool ok = WaitVerifiedSince(engine, seq[i], since, 10000);
                long ms = sw.ElapsedMilliseconds;
                string ind = IndependentCheck(en, seq[i], "TestTone", 2);
                Check(ok && ind == null, "I1." + (i + 1) + " 切換到 " + Name(devices, seq[i]),
                      "引擎=" + engine.Status.State + " 耗時=" + ms + "ms" + (ind == null ? " 獨立檢查OK" : " 獨立檢查失敗：" + ind));
            }

            // I2 目標程序重新啟動（模擬 Discord 關閉後重開）
            foreach (var t in tones) { try { t.Kill(); t.WaitForExit(3000); } catch (Exception) { } }
            tones.Clear();
            Thread.Sleep(2500);
            Check(engine.Status.State == SyncState.TargetNotRunning, "I2a 程序全部結束 → 顯示未執行", engine.Status.State.ToString());
            // 新程序一定先開在 Windows 預設裝置上，所以目標選「非預設」的裝置，確保引擎必須實際移動它
            _target =Verification.SameId(defaultsBefore.Multimedia, a.Id) ? b.Id : a.Id;
            var since2 = DateTime.Now;
            tones.Add(StartTone(tone, 120));
            bool ok2 = WaitVerifiedSince(engine, _target, since2, 12000);
            string ind2 = IndependentCheck(en, _target, "TestTone", 1);
            Check(ok2 && ind2 == null, "I2b 重新啟動後自動同步到 " + Name(devices, _target), "引擎=" + engine.Status.State + (ind2 == null ? "" : " " + ind2));

            // I3 裝置暫時不可用：目標為不存在的裝置 → 不寫入、保持原狀
            string before = _target;
            if (missing != null)
            {
                _target = missing.Id;
                engine.Resync();
                Thread.Sleep(1500);
                Check(engine.Status.State == SyncState.NoDevice, "I3a 目標裝置不可用 → NoDevice", engine.Status.State.ToString());
                string ind3 = IndependentCheck(en, before, "TestTone");
                Check(ind3 == null, "I3b 不可用時串流維持在原裝置", ind3);
            }
            else Console.WriteLine("SKIP I3a/I3b：系統沒有 NotPresent/Unplugged 裝置");
            _target = null;
            engine.Resync();
            Thread.Sleep(1500);
            Check(engine.Status.State == SyncState.NoDevice, "I3c 完全沒有預設裝置 → NoDevice", engine.Status.State.ToString());
            Check(IndependentCheck(en, before, "TestTone") == null, "I3d 無裝置時不改動串流", null);

            // I4 還原
            _target = before;
            var since4 = DateTime.Now;
            engine.Resync();
            Check(WaitVerifiedSince(engine, before, since4, 8000), "I3e 裝置恢復後自動回到已驗證", engine.Status.State.ToString());
            int restored = engine.RestoreOriginals();
            Thread.Sleep(2000);
            string ov = ToneOverrides(en);
            Check(restored > 0 && ov == "", "I4a 結束時還原覆寫為跟隨預設", "還原=" + restored + " 剩餘覆寫='" + ov + "'");
            string ind4 = IndependentCheck(en, AudioInspector.GetDefaultId(en, ERole.eMultimedia), "TestTone");
            Check(ind4 == null, "I4b 還原後串流回到 Windows 預設裝置", ind4);
        }
        finally
        {
            engine.ResetAll();
            engine.Dispose();
            foreach (var t in tones) { try { t.Kill(); } catch (Exception) { } }
        }

        // I6 不會自行重開串流的程式：引擎必須回報 Mismatch，不可宣稱成功
        {
            var st = StartTone(tone, 60, "--static");
            string def = AudioInspector.GetDefaultId(en, ERole.eMultimedia);
            string other = Verification.SameId(def, a.Id) ? b.Id : a.Id;
            // 先讓新程序在 Windows 預設裝置上開啟（覆寫目前為空），再把目標改到另一個裝置
            _target = other;
            var e2 = new FollowEngine(new[] { "TestTone" }, x => _target);
            e2.RetryDelayMs = 800;
            e2.Start();
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 10000 && e2.Status.State != SyncState.Mismatch && e2.Status.State != SyncState.Verified) Thread.Sleep(100);
            Check(e2.Status.State == SyncState.Mismatch, "I6 程式未實際移動串流時回報 Mismatch（不誤判成功）", e2.Status.State + " " + e2.Status.Detail);
            e2.ResetAll();
            e2.Dispose();
            try { st.Kill(); } catch (Exception) { }
        }

        // I7 反應較慢的程式：第一次驗證不符 → 重試 → 最終實際驗證成功
        {
            var st = StartTone(tone, 60, "--slow");
            string def = AudioInspector.GetDefaultId(en, ERole.eMultimedia);
            _target = Verification.SameId(def, a.Id) ? b.Id : a.Id;
            var e3 = new FollowEngine(new[] { "TestTone" }, x => _target);
            e3.VerifyDelayMs = 1000;
            e3.RetryDelayMs = 2500;
            var since = DateTime.Now;
            e3.Start();
            bool sawRetry = false, ok = false;
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 15000)
            {
                var s = e3.Status;
                if (s.State == SyncState.Pending && s.Detail != null && s.Detail.Contains("重試")) sawRetry = true;
                if (s.State == SyncState.Verified && s.Time > since && Verification.SameId(s.TargetId, _target)) { ok = true; break; }
                Thread.Sleep(50);
            }
            string ind = IndependentCheck(en, _target, "TestTone", 1);
            Check(sawRetry && ok && ind == null, "I7 首次驗證不符 → 重試後實際驗證成功",
                  "看到重試=" + sawRetry + " 最終=" + e3.Status.State + (ind == null ? "" : " " + ind));
            e3.ResetAll();
            e3.Dispose();
            try { st.Kill(); } catch (Exception) { }
        }

        // I8 強制結束後的原始值保存：第一個引擎寫入後「未還原就消失」（模擬被強制結束），
        //    第二個引擎接手時仍以真正的原始值（跟隨預設）還原，而不是殘留的舊目標。
        {
            string state = Path.Combine(Path.GetTempPath(), "daf-test-originals.tsv");
            if (File.Exists(state)) File.Delete(state);
            var st = StartTone(tone, 60);
            string def = AudioInspector.GetDefaultId(en, ERole.eMultimedia);
            string other = Verification.SameId(def, a.Id) ? b.Id : a.Id;
            _target = other;
            var e4 = new FollowEngine(new[] { "TestTone" }, x => _target);
            e4.StateFile = state;
            var since = DateTime.Now;
            e4.Start();
            bool ok1 = WaitVerifiedSince(e4, other, since, 8000);
            e4.Halt();
            e4.Dispose(); // 不還原
            bool persisted = File.Exists(state);
            _target = def;
            var e5 = new FollowEngine(new[] { "TestTone" }, x => _target);
            e5.StateFile = state;
            since = DateTime.Now;
            e5.Start();
            bool ok2 = WaitVerifiedSince(e5, def, since, 8000);
            e5.RestoreOriginals();
            string ov = ToneOverrides(en);
            Check(ok1 && persisted && ok2 && ov == "" && !File.Exists(state),
                  "I8 強制結束後下次啟動仍還原到真正原始值", "ok1=" + ok1 + " 已保存=" + persisted + " ok2=" + ok2 + " 剩餘覆寫='" + ov + "' 狀態檔殘留=" + File.Exists(state));
            e5.ResetAll();
            e5.Dispose();
            try { st.Kill(); } catch (Exception) { }
        }

        // I9～I12 延遲與競態（以反射觸發引擎的 IMMNotificationClient，與 Windows 通知走同一路徑；不改 Windows 預設）
        LatencyAndRaceTests(en, tone, a, b);

        // I5 副作用檢查
        var defaultsAfter = AudioInspector.GetDefaults(en);
        Check(defaultsAfter.Console == defaultsBefore.Console && defaultsAfter.Multimedia == defaultsBefore.Multimedia
              && defaultsAfter.Communications == defaultsBefore.Communications, "I5a Windows 預設播放裝置未被更改", null);
        Check(CaptureDefaults(en) == capBefore, "I5b 麥克風（錄音）預設裝置未被更改", null);
        Check(DiscordOverrides(en) == discordBefore, "I5c 測試期間未改動 Discord 的覆寫", discordBefore);
    }

    // ---------------- 延遲與競態 ----------------

    static readonly List<string> TraceLines = new List<string>();

    static Process StartTracedTone(string path)
    {
        var psi = new ProcessStartInfo(path, "120 --trace") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        var p = Process.Start(psi);
        p.StandardOutput.ReadLine();
        var t = new Thread(() => { string l; try { while ((l = p.StandardOutput.ReadLine()) != null) lock (TraceLines) TraceLines.Add(l); } catch (Exception) { } });
        t.IsBackground = true; t.Start(); // 必須持續讀取，否則輸出管線塞滿會讓 TestTone 卡住
        return p;
    }

    static void Fire(object notifier, string id)
    {
        var m = notifier.GetType().GetMethod("OnDefaultDeviceChanged");
        foreach (var role in new[] { ERole.eConsole, ERole.eMultimedia, ERole.eCommunications })
            m.Invoke(notifier, new object[] { EDataFlow.eRender, role, id });
    }

    /// <summary>等到目標裝置上有播放中串流（全部在目標、每個 peak&gt;0）。回傳經過毫秒，逾時回傳 -1。</summary>
    static double WaitAudioOn(IMMDeviceEnumerator en, HashSet<uint> pids, string target, int expectMin, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var o = Verification.Classify(target, AudioInspector.GetSessions(en, pids));
            bool ok = o.State == SyncState.Verified && o.OnTarget.Count >= expectMin;
            if (ok) foreach (var s in o.OnTarget) if (s.Peak <= 0) ok = false;
            if (ok) return sw.Elapsed.TotalMilliseconds;
            Thread.Sleep(2);
        }
        return -1;
    }

    static void LatencyAndRaceTests(IMMDeviceEnumerator en, string tone, RenderDevice a, RenderDevice b)
    {
        foreach (var p in Process.GetProcessesByName("TestTone")) { try { p.Kill(); } catch (Exception) { } }
        var tones = new List<Process> { StartTracedTone(tone), StartTracedTone(tone) };
        string def = AudioInspector.GetDefaultId(en, ERole.eMultimedia);
        string other = Verification.SameId(def, a.Id) ? b.Id : a.Id;
        _target = def;
        var e = new FollowEngine(new[] { "TestTone" }, x => _target);
        e.HeartbeatMs = 50; // 刻意高頻心跳製造佇列競爭：裝置切換必須不受影響
        e.Start();
        try
        {
            Thread.Sleep(1500);
            object notifier = typeof(FollowEngine).GetField("_notifier", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(e);
            var pids = DiscordLocator.PidSet(DiscordLocator.Find(new[] { "TestTone" }));

            // I9 + I11：10 次切換，在 50ms 心跳干擾下，通知→實際聲音切換必須快速且每次成功
            var lat = new List<double>();
            int fails = 0;
            for (int i = 0; i < 10; i++)
            {
                string tgt = i % 2 == 0 ? other : def;
                _target = tgt;
                var since = DateTime.Now;
                Fire(notifier, tgt);
                double ms = WaitAudioOn(en, pids, tgt, 2, 2000);
                bool ver = WaitVerifiedSince(e, tgt, since, 3000);
                if (ms < 0 || !ver) fails++; else lat.Add(ms);
                Thread.Sleep(150);
            }
            lat.Sort();
            double med = lat.Count > 0 ? lat[lat.Count / 2] : -1, max = lat.Count > 0 ? lat[lat.Count - 1] : -1;
            Check(fails == 0 && med >= 0 && med < 150 && max < 400,
                  "I9 通知→實際聲音切換（50ms 心跳干擾下，10 次）", "中位數=" + med.ToString("0.0") + "ms 最大=" + max.ToString("0.0") + "ms 失敗=" + fails);

            // I10 競態：25ms 內 A→B→A，最終必須穩定在 A（聲音、覆寫、引擎狀態一致）
            int raceFails = 0;
            string cur = _target;
            for (int i = 0; i < 5; i++)
            {
                string mid = Verification.SameId(cur, a.Id) ? b.Id : a.Id;
                _target = mid; Fire(notifier, mid);
                Thread.Sleep(25);
                _target = cur;
                var since = DateTime.Now;
                Fire(notifier, cur);
                bool ok = WaitAudioOn(en, pids, cur, 2, 2000) >= 0 && WaitVerifiedSince(e, cur, since, 3000);
                Thread.Sleep(800); // 超過 debounce，確認收尾同步沒有把它改到別處
                ok = ok && IndependentCheck(en, cur, "TestTone", 2) == null && Verification.SameId(e.Status.TargetId, cur);
                if (!ok) raceFails++;
            }
            Check(raceFails == 0, "I10 快速連續切換 A→B→A 最終穩定在 A", "失敗=" + raceFails);

            // I12 一次切換只寫入一輪：切換完成後的收尾同步（debounce）不得再造成串流重開
            _target = Verification.SameId(_target, a.Id) ? b.Id : a.Id;
            var since12 = DateTime.Now;
            Fire(notifier, _target);
            WaitVerifiedSince(e, _target, since12, 3000);
            Thread.Sleep(150);
            int before; lock (TraceLines) before = CountOpens();
            Thread.Sleep(1000); // 涵蓋 debounce 收尾、多次心跳、最終驗證
            int after; lock (TraceLines) after = CountOpens();
            Check(after == before, "I12 收尾同步與心跳不會造成額外的串流重開", "切換完成後 1 秒內重開次數=" + (after - before));

            // I13 競態間隔掃描：A→B→A，間隔涵蓋 0～450ms（含 debounce 400ms 邊界），每次最終都必須回到起點
            int[] gaps = { 0, 1, 5, 10, 25, 50, 100, 200, 400, 450 };
            var sweepBad = new List<string>();
            foreach (int gap in gaps)
            {
                string start = _target;
                string mid = Verification.SameId(start, a.Id) ? b.Id : a.Id;
                _target = mid; Fire(notifier, mid);
                if (gap > 0) Thread.Sleep(gap);
                _target = start; Fire(notifier, start);
                Thread.Sleep(1800); // 超過 debounce＋最終驗證
                string bad = IndependentCheck(en, start, "TestTone", 2);
                if (bad != null || !Verification.SameId(e.Status.TargetId, start) || e.Status.State != SyncState.Verified)
                    sweepBad.Add(gap + "ms:" + (bad ?? e.Status.State.ToString()));
            }
            Check(sweepBad.Count == 0, "I13 競態間隔掃描 0～450ms 最終回到起點", string.Join(" | ", sweepBad.ToArray()));

            // I14 連續乒乓：20 次、間隔 10ms，最後一次為 X，最終必須穩定在 X
            string x = _target, y = Verification.SameId(x, a.Id) ? b.Id : a.Id;
            for (int i = 0; i < 20; i++) { string t = (i % 2 == 0) ? y : x; _target = t; Fire(notifier, t); Thread.Sleep(10); }
            Thread.Sleep(2000);
            Check(IndependentCheck(en, x, "TestTone", 2) == null && Verification.SameId(e.Status.TargetId, x) && e.Status.State == SyncState.Verified,
                  "I14 20 次 10ms 乒乓後穩定在最後目標", e.Status.State.ToString());

            // I15 Windows 角色通知非原子：Console 通知先到時預設值尚未更新，後續通知必須讓它收斂
            {
                string old = _target, nw = Verification.SameId(old, a.Id) ? b.Id : a.Id;
                var m = notifier.GetType().GetMethod("OnDefaultDeviceChanged");
                var since = DateTime.Now;
                m.Invoke(notifier, new object[] { EDataFlow.eRender, ERole.eConsole, nw }); // 此時 provider 仍回舊值
                Thread.Sleep(5);
                _target = nw;
                m.Invoke(notifier, new object[] { EDataFlow.eRender, ERole.eMultimedia, nw });
                double ms = WaitAudioOn(en, pids, nw, 2, 2000);
                bool ok = ms >= 0 && WaitVerifiedSince(e, nw, since, 3000);
                Check(ok, "I15 通知先於預設值更新時仍能收斂", "聲音切換=" + ms.ToString("0.0") + "ms");
            }

            // I16 快取過期：結束一個程序、啟動新程序後立刻切換，所有程序（含新的）最終都要在目標
            {
                try { tones[0].Kill(); tones[0].WaitForExit(2000); } catch (Exception) { }
                tones.Add(StartTracedTone(tone));
                Thread.Sleep(300);
                string nw = Verification.SameId(_target, a.Id) ? b.Id : a.Id;
                _target = nw; Fire(notifier, nw);
                Thread.Sleep(2500); // 涵蓋 debounce 完整同步＋最終驗證
                var pids2 = DiscordLocator.PidSet(DiscordLocator.Find(new[] { "TestTone" }));
                var o = Verification.Classify(nw, AudioInspector.GetSessions(en, pids2));
                Check(o.State == SyncState.Verified && o.OnTarget.Count >= 2 && IndependentCheck(en, nw, "TestTone", 2) == null
                      && e.Status.State == SyncState.Verified && Verification.SameId(e.Status.TargetId, nw),
                      "I16 程序更替（快取過期）後仍收斂到目標", o.State + " 在目標=" + o.OnTarget.Count + " 引擎=" + e.Status.State);
            }
        }
        finally
        {
            e.ResetAll();
            e.Dispose();
            foreach (var t in tones) { try { t.Kill(); } catch (Exception) { } }
        }
    }

    static int CountOpens()
    {
        int n = 0;
        foreach (var l in TraceLines) if (l.StartsWith("O ")) n++;
        return n;
    }

    static Process StartTone(string path, int seconds, string extra = "")
    {
        var psi = new ProcessStartInfo(path, seconds + " " + extra) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        var p = Process.Start(psi);
        p.StandardOutput.ReadLine(); // 等到 "playing"
        return p;
    }

    /// <summary>只接受 since 之後才發布的 Verified，避免讀到舊狀態造成假陽性。</summary>
    static bool WaitVerifiedSince(FollowEngine e, string target, DateTime since, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var s = e.Status;
            if (s.State == SyncState.Verified && s.Time > since && Verification.SameId(s.TargetId, target)) return true;
            Thread.Sleep(100);
        }
        return false;
    }

    /// <summary>不經過引擎，直接列舉工作階段：該程序所有播放中串流都在 target，且至少一個 peak&gt;0。回傳 null 表示通過。</summary>
    static string IndependentCheck(IMMDeviceEnumerator en, string target, string procName)
    {
        return IndependentCheck(en, target, procName, 1);
    }

    /// <summary>expectMin：目標裝置上至少要有幾個播放中串流，且「每一個」peak 都 &gt; 0。</summary>
    static string IndependentCheck(IMMDeviceEnumerator en, string target, string procName, int expectMin)
    {
        var pids = DiscordLocator.PidSet(DiscordLocator.Find(new[] { procName }));
        Thread.Sleep(300);
        var sessions = AudioInspector.GetSessions(en, pids);
        var outcome = Verification.Classify(target, sessions);
        if (outcome.State != SyncState.Verified)
        {
            var parts = new List<string>();
            foreach (var s in sessions) parts.Add(s.ToString());
            return outcome.State + " [" + string.Join("; ", parts.ToArray()) + "]";
        }
        if (outcome.OnTarget.Count < expectMin) return "目標上的播放中串流只有 " + outcome.OnTarget.Count + "，預期至少 " + expectMin;
        foreach (var s in outcome.OnTarget) if (s.Peak <= 0) return "有串流 peak=0（沒有實際聲音）：" + s;
        return null;
    }

    static RenderDevice Pick(List<RenderDevice> list, string key)
    {
        foreach (var d in list) if (d.Name != null && d.Name.Contains(key)) return d;
        return null;
    }

    static string Name(List<RenderDevice> list, string id)
    {
        foreach (var d in list) if (Verification.SameId(d.Id, id)) return d.Name;
        return id ?? "(null)";
    }

    static string CaptureDefaults(IMMDeviceEnumerator en)
    {
        string r = "";
        foreach (ERole role in new[] { ERole.eConsole, ERole.eMultimedia, ERole.eCommunications })
        {
            IMMDevice d;
            if (en.GetDefaultAudioEndpoint(EDataFlow.eCapture, role, out d) == 0 && d != null)
            {
                string id; d.GetId(out id); r += id + ";";
                System.Runtime.InteropServices.Marshal.ReleaseComObject(d);
            }
        }
        return r;
    }

    static string Overrides(IMMDeviceEnumerator en, string[] names)
    {
        AudioInspector.GetDefaults(en);
        string err;
        var cfg = AudioInspector.CreatePolicyConfig(en, out err);
        if (cfg == null) return "ERR:" + err;
        string r = "";
        foreach (var p in DiscordLocator.Find(names))
            foreach (ERole role in new[] { ERole.eConsole, ERole.eMultimedia, ERole.eCommunications })
            {
                string v = cfg.GetRenderOverride(p.Pid, role);
                if (!string.IsNullOrEmpty(v)) r += p.Pid + ":" + role + "=" + v + ";";
            }
        cfg.Dispose();
        return r;
    }

    static string DiscordOverrides(IMMDeviceEnumerator en) { return Overrides(en, DiscordLocator.DefaultNames); }
    static string ToneOverrides(IMMDeviceEnumerator en) { return Overrides(en, new[] { "TestTone" }); }
}
