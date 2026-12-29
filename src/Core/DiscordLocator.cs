// 找出所有 Discord 程序（含 PTB / Canary），不只是第一個 Discord.exe。
// 安全過濾：
//   * 只接受「目前登入工作階段」的程序（不碰其他使用者）。
//   * 必須能取得執行檔路徑；取不到就略過，不寫入。
//   * 使用預設 Discord 名稱時，執行檔必須位於 %LOCALAPPDATA% 或 Program Files 底下，
//     避免任意位置的同名程式被當成 Discord。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace DiscordAudioFollow.Core
{
    public sealed class DiscordProcess
    {
        public uint Pid;
        public string Name;
        public string Path;
    }

    public static class DiscordLocator
    {
        public static readonly string[] DefaultNames = { "Discord", "DiscordPTB", "DiscordCanary", "DiscordDevelopment" };

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool QueryFullProcessImageName(IntPtr hProcess, int flags, StringBuilder exeName, ref int size);
        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr h);
        const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        static readonly int CurrentSession = Process.GetCurrentProcess().SessionId;

        public static List<DiscordProcess> Find()
        {
            return Find(DefaultNames);
        }

        /// <summary>names 可替換，讓自動化測試用無聲測試程式取代 Discord，不必動到真正的 Discord。</summary>
        public static List<DiscordProcess> Find(string[] names)
        {
            bool enforceLocation = ReferenceEquals(names, DefaultNames);
            var list = new List<DiscordProcess>();
            foreach (var name in names)
            {
                Process[] procs;
                try { procs = Process.GetProcessesByName(name); }
                catch (Exception) { continue; }
                foreach (var p in procs)
                {
                    try
                    {
                        if (p.SessionId != CurrentSession) continue;
                        string path = GetPath((uint)p.Id);
                        if (string.IsNullOrEmpty(path)) continue;
                        if (enforceLocation && !IsTrustedLocation(path)) continue;
                        var d = new DiscordProcess();
                        d.Pid = (uint)p.Id;
                        d.Name = name;
                        d.Path = path;
                        list.Add(d);
                    }
                    catch (Exception) { }
                    finally { p.Dispose(); }
                }
            }
            return list;
        }

        public static bool IsTarget(uint pid, string[] names)
        {
            try
            {
                using (var p = Process.GetProcessById((int)pid))
                {
                    if (p.SessionId != CurrentSession) return false;
                    foreach (var n in names)
                        if (string.Equals(p.ProcessName, n, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch (Exception) { }
            return false;
        }

        public static string GetPath(uint pid)
        {
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString(0, size) : null;
            }
            finally { CloseHandle(h); }
        }

        static bool IsTrustedLocation(string path)
        {
            string full;
            try { full = System.IO.Path.GetFullPath(path); } catch (Exception) { return false; }
            foreach (var root in new[] {
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
            {
                if (string.IsNullOrEmpty(root)) continue;
                string r = root.TrimEnd('\\') + "\\";
                if (full.StartsWith(r, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        public static HashSet<uint> PidSet(List<DiscordProcess> list)
        {
            var set = new HashSet<uint>();
            foreach (var d in list) set.Add(d.Pid);
            return set;
        }
    }
}
