// 開機自動啟動：只在使用者從系統匣選單勾選時才寫入 HKCU Run（目前使用者，不需系統管理員）。
// 安全檢查：執行檔所在資料夾若可被其他帳號寫入（例如 C:\ 底下自建資料夾預設給 Authenticated Users 修改權），
// 就拒絕開啟，避免他人替換執行檔後在你登入時以你的身分執行。
using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;

namespace DiscordAudioFollow.App
{
    public static class Autostart
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ValueName = "DiscordAudioFollow";

        static string Command(string exePath) { return "\"" + exePath + "\" --autostart"; }

        public static bool IsEnabled(string exePath)
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey, false))
            {
                if (k == null) return false;
                var v = k.GetValue(ValueName) as string;
                return v != null && string.Equals(v, Command(exePath), StringComparison.OrdinalIgnoreCase);
            }
        }

        /// <summary>回傳 null 表示安全；否則回傳不安全的原因。</summary>
        public static string CheckLocationSafety(string exePath)
        {
            try
            {
                var me = WindowsIdentity.GetCurrent().User;
                var trusted = new[]
                {
                    me,
                    new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                    new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                    new SecurityIdentifier("S-1-3-0"), // CREATOR OWNER（只影響建立者自己建立的子項）
                    new SecurityIdentifier("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"), // TrustedInstaller
                };
                const FileSystemRights writeMask = FileSystemRights.WriteData | FileSystemRights.AppendData |
                    FileSystemRights.WriteExtendedAttributes | FileSystemRights.WriteAttributes | FileSystemRights.Delete |
                    FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | FileSystemRights.DeleteSubdirectoriesAndFiles;

                // 上層資料夾：只要能「刪除子項目 / 改權限 / 取得擁有權」，就能整個替換下層資料夾
                const FileSystemRights ancestorMask = FileSystemRights.DeleteSubdirectoriesAndFiles |
                    FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

                var targets = new System.Collections.Generic.List<string> { exePath };
                string dir = Path.GetDirectoryName(exePath);
                while (!string.IsNullOrEmpty(dir)) { targets.Add(dir); dir = Path.GetDirectoryName(dir); }

                for (int i = 0; i < targets.Count; i++)
                {
                    string target = targets[i];
                    FileSystemRights mask = i <= 1 ? writeMask : ancestorMask; // 執行檔本身與所在資料夾用完整寫入檢查
                    AuthorizationRuleCollection rules = i == 0
                        ? File.GetAccessControl(target).GetAccessRules(true, true, typeof(SecurityIdentifier))
                        : Directory.GetAccessControl(target).GetAccessRules(true, true, typeof(SecurityIdentifier));
                    foreach (FileSystemAccessRule r in rules)
                    {
                        if (r.AccessControlType != AccessControlType.Allow) continue;
                        if ((r.PropagationFlags & PropagationFlags.InheritOnly) != 0) continue; // 只繼承給子項，不作用於本身
                        if ((r.FileSystemRights & mask) == 0) continue;
                        // S-1-15-*：AppContainer / 能力 SID，只代表「同一使用者」的沙箱程式，不是其他帳號
                        bool ok = r.IdentityReference.Value.StartsWith("S-1-15-", StringComparison.Ordinal);
                        foreach (var t in trusted) if (r.IdentityReference.Equals(t)) { ok = true; break; }
                        if (!ok)
                        {
                            string who;
                            try { who = r.IdentityReference.Translate(typeof(NTAccount)).Value; } catch (Exception) { who = r.IdentityReference.Value; }
                            return "「" + target + "」允許 " + who + " 寫入";
                        }
                    }
                }
                return null;
            }
            catch (Exception ex) { return "無法檢查權限：" + ex.Message; }
        }

        public static void Enable(string exePath)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                k.SetValue(ValueName, Command(exePath), RegistryValueKind.String);
        }

        public static void Disable()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                if (k != null && k.GetValue(ValueName) != null) k.DeleteValue(ValueName, false);
        }
    }
}
