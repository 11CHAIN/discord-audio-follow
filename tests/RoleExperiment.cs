// 實驗：分別只寫入單一角色的覆寫，觀察 (1) 其他角色讀回值是否連動 (2) 播放程式收到哪些通知、重開幾次。
// 只作用於 TestTone，不碰 Discord 與 Windows 預設。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using DiscordAudioFollow.Core;
using DiscordAudioFollow.Interop;

static class RoleExperiment
{
    static readonly List<string> Lines = new List<string>();

    [MTAThread]
    static int Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        var en = CoreAudioNative.CreateEnumerator();
        var devs = AudioInspector.GetRenderDevices(en, DeviceState.Active);
        string def = AudioInspector.GetDefaultId(en, ERole.eMultimedia), other = null;
        foreach (var d in devs) if (d.Name.Contains("喇叭") && !Verification.SameId(d.Id, def)) other = d.Id;
        if (other == null) foreach (var d in devs) if (!Verification.SameId(d.Id, def)) { other = d.Id; break; }
        string err;
        var cfg = AudioInspector.CreatePolicyConfig(en, out err);
        var psi = new ProcessStartInfo(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TestTone.exe"), "120 --trace")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        var p = Process.Start(psi);
        p.StandardOutput.ReadLine();
        var reader = new Thread(() => { string l; while ((l = p.StandardOutput.ReadLine()) != null) lock (Lines) Lines.Add(l); });
        reader.IsBackground = true; reader.Start();
        uint pid = (uint)p.Id;
        Thread.Sleep(500);

        string[][] cases = {
            new[] { "只寫 Console" , "0" },
            new[] { "只寫 Multimedia", "1" },
            new[] { "只寫 Communications", "2" },
            new[] { "Console→Multimedia→Communications（v1.0 順序）", "0,1,2" },
            new[] { "Multimedia→Communications→Console", "1,2,0" },
            new[] { "Communications→Multimedia→Console", "2,1,0" },
        };
        foreach (var c in cases)
        {
            foreach (var target in new[] { other, def })
            {
                // 先全部清除並等待安定
                foreach (ERole r in new[] { ERole.eConsole, ERole.eMultimedia, ERole.eCommunications }) cfg.SetRenderOverride(pid, r, "");
                Thread.Sleep(600);
                lock (Lines) Lines.Clear();
                var sw = Stopwatch.StartNew();
                var times = new List<string>();
                foreach (var s in c[1].Split(','))
                {
                    var role = (ERole)int.Parse(s);
                    var t = Stopwatch.StartNew();
                    cfg.SetRenderOverride(pid, role, target);
                    times.Add(role.ToString().Substring(1, 3) + "=" + t.Elapsed.TotalMilliseconds.ToString("0.0") + "ms");
                }
                Thread.Sleep(600);
                string rb = "讀回 C=" + Tag(cfg.GetRenderOverride(pid, ERole.eConsole), def, other)
                          + " M=" + Tag(cfg.GetRenderOverride(pid, ERole.eMultimedia), def, other)
                          + " X=" + Tag(cfg.GetRenderOverride(pid, ERole.eCommunications), def, other);
                int notif = 0, reopen = 0; var roles = new List<string>();
                lock (Lines) foreach (var l in Lines)
                {
                    if (l.StartsWith("N ")) { notif++; var sp = l.Split(' '); roles.Add(sp[2].Substring(1, 3) + ":" + Tag(sp.Length > 3 ? sp[3] : "", def, other)); }
                    if (l.StartsWith("O ")) reopen++;
                }
                Console.WriteLine(c[0] + " → " + (target == other ? "非預設" : "預設") + "：" + rb + " | 通知 " + notif + " [" + string.Join(",", roles.ToArray()) +
                    "] 重開 " + reopen + " | Set 耗時 " + string.Join(" ", times.ToArray()));
            }
        }
        foreach (ERole r in new[] { ERole.eConsole, ERole.eMultimedia, ERole.eCommunications }) cfg.SetRenderOverride(pid, r, "");
        p.Kill();
        return 0;
    }

    static string Tag(string v, string def, string other)
    {
        if (v == null) return "ERR";
        if (v == "") return "預設";
        if (Verification.SameId(v, def)) return "A";
        if (Verification.SameId(v, other)) return "B";
        return "?";
    }
}
