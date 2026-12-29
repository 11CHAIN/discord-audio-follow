using System;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using DiscordAudioFollow.Core;

namespace DiscordAudioFollow.App
{
    static class Program
    {
        static FollowEngine _engine;

        // 參數：
        //   (無) / --autostart   常駐系統匣
        //   --reset              把 Discord 的「輸出」覆寫全部清除為「跟隨系統預設」後結束（解除安裝或異常結束後使用）
        [STAThread]
        static int Main(string[] args)
        {
            bool reset = HasArg(args, "--reset");
            bool created;
            // 名稱加上使用者 SID，避免同機其他使用者的同名 Mutex 互相干擾
            string sid = System.Security.Principal.WindowsIdentity.GetCurrent().User.Value;
            using (var mutex = new Mutex(true, @"Local\DiscordAudioFollow." + sid, out created))
            {
                if (reset)
                {
                    if (!created)
                    {
                        MessageBox.Show("請先從系統匣結束 Discord Audio Follow 再執行 --reset。", "Discord Audio Follow");
                        return 1;
                    }
                    using (var e = new FollowEngine())
                    {
                        e.StateFile = StateFilePath();
                        e.Start(false); // 不做初始同步，避免先寫入再清除
                        int n = e.ResetAll();
                        if (DiscordLocator.Find().Count == 0)
                            MessageBox.Show("Discord 未執行，沒有清除任何設定。\n請開啟 Discord 後再執行，或到「設定 > 系統 > 音效 > 音量混音程式」按「重設」。",
                                "Discord Audio Follow");
                        else Logger.Info("--reset 完成，清除 " + n + " 項");
                    }
                    return 0;
                }
                if (!created)
                {
                    Logger.Info("已有執行中的 Discord Audio Follow，本次啟動結束");
                    return 0;
                }

                Logger.Info("==== Discord Audio Follow 啟動 " + string.Join(" ", args) + " ====");
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += (s, e) => Logger.Error("UI 例外：" + e.Exception);
                AppDomain.CurrentDomain.UnhandledException += (s, e) =>
                {
                    Logger.Error("未處理例外（程式即將結束）：" + e.ExceptionObject);
                    try { if (_engine != null) _engine.RestoreOriginals(); } catch (Exception) { }
                };

                var engine = new FollowEngine();
                _engine = engine;
                engine.StateFile = StateFilePath();
                engine.Start();
                try
                {
                    using (var app = new TrayApp(engine))
                    {
                        // 測試用：--smoke <秒數> 到時自動走正常結束流程（含還原）
                        int idx = Array.FindIndex(args, a => string.Equals(a, "--smoke", StringComparison.OrdinalIgnoreCase));
                        int secs;
                        if (idx >= 0 && idx + 1 < args.Length && int.TryParse(args[idx + 1], out secs) && secs > 0 && secs <= 3600)
                        {
                            var t = new System.Windows.Forms.Timer { Interval = secs * 1000 };
                            t.Tick += delegate { t.Stop(); app.ExitThread(); };
                            t.Start();
                        }
                        Application.Run(app);
                    }
                }
                finally
                {
                    // 正常結束：把 Discord 輸出覆寫還原為本程式介入前的值（通常是「跟隨系統預設」）。
                    try { engine.RestoreOriginals(); } catch (Exception ex) { Logger.Error("還原失敗：" + ex.Message); }
                    engine.Dispose();
                    _engine = null;
                    Logger.Info("==== 結束 ====");
                }
                return 0;
            }
        }

        static bool HasArg(string[] args, string name)
        {
            return Array.Exists(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
        }

        static string StateFilePath()
        {
            return Path.Combine(Path.GetDirectoryName(Logger.LogPath), "originals.tsv");
        }
    }
}
