using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using DiscordAudioFollow.Core;

namespace DiscordAudioFollow.App
{
    public sealed class TrayApp : ApplicationContext
    {
        readonly FollowEngine _engine;
        readonly NotifyIcon _icon;
        readonly Control _ui;
        readonly ToolStripMenuItem _lineDefault, _lineDiscord, _lineDetail, _autostart;
        readonly Dictionary<Color, Icon> _icons = new Dictionary<Color, Icon>();
        readonly string _exePath;
        string _lastBalloonKey;

        [DllImport("user32.dll")]
        static extern bool DestroyIcon(IntPtr handle);

        public TrayApp(FollowEngine engine)
        {
            _engine = engine;
            _exePath = Application.ExecutablePath;
            _ui = new Control();
            _ui.CreateControl();
            var h = _ui.Handle; // 確保建立視窗代碼，供 BeginInvoke 使用

            _lineDefault = new ToolStripMenuItem("Windows 預設：讀取中…") { Enabled = false };
            _lineDiscord = new ToolStripMenuItem("Discord：讀取中…") { Enabled = false };
            _lineDetail = new ToolStripMenuItem("") { Enabled = false };
            _autostart = new ToolStripMenuItem("開機時自動啟動");
            _autostart.Click += OnToggleAutostart;

            var menu = new ContextMenuStrip();
            menu.Items.Add(_lineDefault);
            menu.Items.Add(_lineDiscord);
            menu.Items.Add(_lineDetail);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("立即重新同步", null, delegate { _engine.Resync(); }));
            menu.Items.Add(new ToolStripMenuItem("開啟記錄檔", null, OnOpenLog));
            menu.Items.Add(_autostart);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("結束", null, OnExit));
            menu.Opening += delegate { RefreshAutostart(); };

            _icon = new NotifyIcon();
            _icon.ContextMenuStrip = menu;
            _icon.Icon = GetIcon(Color.Gray);
            _icon.Text = "Discord Audio Follow：啟動中";
            _icon.Visible = true;
            _icon.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowStatusBalloon(); };

            _engine.StatusChanged += st =>
            {
                try { _ui.BeginInvoke((Action)(() => Render(st))); } catch (Exception) { }
            };
            RefreshAutostart();
            // 登出 / 關機時走正常結束流程，讓 Program 的 finally 還原 Discord 設定
            Microsoft.Win32.SystemEvents.SessionEnding += OnSessionEnding;
            if (_engine.InitError != null)
                _icon.ShowBalloonTip(8000, "Discord Audio Follow", "無法啟用音訊路由：" + _engine.InitError, ToolTipIcon.Error);
            Render(_engine.Status);
        }

        void RefreshAutostart()
        {
            try { _autostart.Checked = Autostart.IsEnabled(_exePath); } catch (Exception) { _autostart.Checked = false; }
        }

        void OnToggleAutostart(object sender, EventArgs e)
        {
            try
            {
                if (Autostart.IsEnabled(_exePath)) { Autostart.Disable(); Logger.Info("使用者關閉開機自動啟動"); }
                else
                {
                    string unsafeReason = Autostart.CheckLocationSafety(_exePath);
                    if (unsafeReason != null)
                    {
                        Logger.Warn("拒絕開啟開機啟動：" + unsafeReason);
                        MessageBox.Show("為了安全，無法從目前位置設定開機啟動：\n" + unsafeReason +
                            "\n\n請先執行 install.ps1，把程式安裝到 %LOCALAPPDATA%\\Programs\\DiscordAudioFollow，再從該處執行並開啟此選項。",
                            "Discord Audio Follow", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                    else { Autostart.Enable(_exePath); Logger.Info("使用者開啟開機自動啟動"); }
                }
            }
            catch (Exception ex) { MessageBox.Show("無法變更開機啟動設定：" + ex.Message, "Discord Audio Follow"); }
            RefreshAutostart();
        }

        void OnOpenLog(object sender, EventArgs e)
        {
            try
            {
                if (System.IO.File.Exists(Logger.LogPath))
                    Process.Start(new ProcessStartInfo(System.IO.Path.Combine(Environment.SystemDirectory, "notepad.exe"),
                        "\"" + Logger.LogPath + "\"") { UseShellExecute = false });
            }
            catch (Exception) { }
        }

        void OnSessionEnding(object sender, Microsoft.Win32.SessionEndingEventArgs e)
        {
            Logger.Info("Windows 正在" + (e.Reason == Microsoft.Win32.SessionEndReasons.Logoff ? "登出" : "關機") + "，結束程式");
            // 回覆 WM_ENDSESSION 後程序可能隨時被終止，所以在這裡就同步還原，不等 UI 執行緒的 finally
            try { _engine.RestoreOriginals(); } catch (Exception ex) { Logger.Error("關機還原失敗：" + ex.Message); }
            try { _ui.BeginInvoke((Action)(() => { _icon.Visible = false; ExitThread(); })); } catch (Exception) { }
        }

        void OnExit(object sender, EventArgs e)
        {
            _icon.Visible = false;
            ExitThread();
        }

        void ShowStatusBalloon()
        {
            var st = _engine.Status;
            _icon.ShowBalloonTip(4000, "Discord Audio Follow", Describe(st) + "\n" + (st.Detail ?? ""), ToolTipIcon.None);
        }

        static string Describe(EngineStatus st)
        {
            switch (st.State)
            {
                case SyncState.Verified: return "Discord：已驗證輸出在 " + st.TargetName;
                case SyncState.AppliedNoStream: return "Discord：已設定 " + st.TargetName + "（無聲音可驗證）";
                case SyncState.Pending: return "Discord：切換到 " + st.TargetName + "，驗證中";
                case SyncState.Mismatch: return "Discord：輸出未跟上（" + st.TargetName + "）";
                case SyncState.TargetNotRunning: return "Discord：未執行";
                case SyncState.NoDevice: return "沒有可用的播放裝置";
                case SyncState.Error: return "錯誤";
                default: return "啟動中";
            }
        }

        static Color ColorOf(SyncState s)
        {
            switch (s)
            {
                case SyncState.Verified: return Color.FromArgb(46, 160, 67);
                case SyncState.AppliedNoStream: return Color.FromArgb(88, 101, 242);
                case SyncState.Pending: return Color.FromArgb(88, 101, 242);
                case SyncState.Mismatch: return Color.FromArgb(230, 140, 20);
                case SyncState.NoDevice: return Color.FromArgb(230, 140, 20);
                case SyncState.Error: return Color.FromArgb(210, 50, 50);
                default: return Color.Gray;
            }
        }

        void Render(EngineStatus st)
        {
            _lineDefault.Text = "Windows 預設：" + (st.TargetName ?? "（無）");
            _lineDiscord.Text = Describe(st);
            _lineDetail.Text = (st.Detail ?? "") + (st.ProcessCount > 0 ? "（Discord 程序 " + st.ProcessCount + "，含音訊 " + st.AudioProcessCount + "）" : "");
            _icon.Icon = GetIcon(ColorOf(st.State));
            string tip = "Discord Audio Follow\n" + Describe(st);
            _icon.Text = tip.Length > 63 ? tip.Substring(0, 62) + "…" : tip;

            if (st.State == SyncState.Mismatch || st.State == SyncState.Error)
            {
                string key = st.State + "|" + st.TargetId;
                if (key != _lastBalloonKey)
                {
                    _lastBalloonKey = key;
                    _icon.ShowBalloonTip(8000, "Discord Audio Follow", st.Detail, ToolTipIcon.Warning);
                }
            }
            else if (st.State == SyncState.Verified) _lastBalloonKey = null;
        }

        Icon GetIcon(Color c)
        {
            Icon ic;
            if (_icons.TryGetValue(c, out ic)) return ic;
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var b = new SolidBrush(c)) g.FillEllipse(b, 1, 1, 30, 30);
                using (var w = new SolidBrush(Color.White))
                {
                    // 喇叭圖形
                    g.FillRectangle(w, 7, 12, 5, 8);
                    g.FillPolygon(w, new[] { new Point(11, 12), new Point(17, 7), new Point(17, 25), new Point(11, 20) });
                }
                using (var p = new Pen(Color.White, 2.2f))
                {
                    g.DrawArc(p, 15, 10, 8, 12, -55, 110);
                    g.DrawArc(p, 15, 6, 13, 20, -55, 110);
                }
                IntPtr hIcon = bmp.GetHicon();
                using (var tmp = Icon.FromHandle(hIcon)) ic = (Icon)tmp.Clone();
                DestroyIcon(hIcon);
            }
            _icons[c] = ic;
            return ic;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Microsoft.Win32.SystemEvents.SessionEnding -= OnSessionEnding;
                _icon.Visible = false;
                _icon.Dispose();
                foreach (var i in _icons.Values) i.Dispose();
                _ui.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
