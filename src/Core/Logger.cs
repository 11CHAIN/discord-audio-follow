using System;
using System.IO;
using System.Text;

namespace DiscordAudioFollow.Core
{
    public static class Logger
    {
        static readonly object Gate = new object();
        static string _path;
        const long MaxBytes = 512 * 1024;

        public static string LogPath
        {
            get
            {
                if (_path == null)
                {
                    string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiscordAudioFollow");
                    _path = Path.Combine(dir, "DiscordAudioFollow.log");
                }
                return _path;
            }
            set { _path = value; _switched = false; LastError = null; }
        }

        public static bool EchoToConsole;

        public static void Info(string msg) { Write("INFO", msg); }
        public static void Warn(string msg) { Write("WARN", msg); }
        public static void Error(string msg) { Write("ERROR", msg); }

        static readonly string Profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        static void Write(string level, string msg)
        {
            // 記錄檔可能被貼給別人求助：把使用者資料夾路徑（含帳號名稱）換成 %USERPROFILE%
            if (msg != null && !string.IsNullOrEmpty(Profile))
                msg = System.Text.RegularExpressions.Regex.Replace(msg, System.Text.RegularExpressions.Regex.Escape(Profile),
                    "%USERPROFILE%", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " [" + level + "] " + msg;
            lock (Gate)
            {
                if (EchoToConsole) Console.WriteLine(line);
                try { Append(LogPath, line); }
                catch (Exception ex)
                {
                    // 實測：記錄檔若由其他權限環境建立，常駐程式可能無法追加而默默失去所有記錄。
                    // 改寫到同資料夾的備用檔，並記下主檔失敗原因；記錄失敗仍不可影響主功能。
                    if (!_switched)
                    {
                        _switched = true;
                        LastError = ex.GetType().Name + ": " + ex.Message;
                        string alt = Path.Combine(Path.GetDirectoryName(LogPath), "DiscordAudioFollow.alt.log");
                        _path = alt;
                        try
                        {
                            Append(alt, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " [WARN] 主記錄檔無法寫入，改用本檔：" + LastError);
                            Append(alt, line);
                        }
                        catch (Exception ex2) { LastError += " / 備用檔也失敗：" + ex2.Message; }
                    }
                }
            }
        }

        static bool _switched;
        /// <summary>主記錄檔寫入失敗的原因（null＝正常）。</summary>
        public static string LastError { get; private set; }

        static void Append(string p, string line)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(p));
            var fi = new FileInfo(p);
            if (fi.Exists && fi.Length > MaxBytes)
            {
                string old = p + ".old";
                if (File.Exists(old)) File.Delete(old);
                File.Move(p, old);
            }
            File.AppendAllText(p, line + Environment.NewLine, Encoding.UTF8);
        }
    }
}
