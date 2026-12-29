// 純邏輯（無 COM）：依據實際工作階段判斷 Discord 的聲音是否已在目標裝置上。可單元測試。
using System;
using System.Collections.Generic;
using DiscordAudioFollow.Interop;

namespace DiscordAudioFollow.Core
{
    public enum SyncState
    {
        Starting,
        Verified,           // Discord 有播放中的串流，且全部在目標裝置上（實際驗證）
        AppliedNoStream,    // 覆寫已寫入並讀回，但 Discord 目前沒有播放中的串流，尚無法實測
        Mismatch,           // Discord 仍有播放中串流在非目標裝置上（重試後仍失敗）
        Pending,            // 已寫入，等待驗證
        TargetNotRunning,   // Discord 未執行
        NoDevice,           // 沒有可用的預設播放裝置
        Error               // API 不可用等
    }

    public sealed class VerifyOutcome
    {
        public SyncState State;
        public List<SessionInfo> OnTarget = new List<SessionInfo>();
        public List<SessionInfo> OffTarget = new List<SessionInfo>();
    }

    public static class Verification
    {
        public static bool SameId(string a, string b)
        {
            return string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>只看「Active」的工作階段；Inactive/Expired 只是殘留紀錄，不代表聲音在那裡輸出。</summary>
        public static VerifyOutcome Classify(string targetId, IEnumerable<SessionInfo> sessions)
        {
            var r = new VerifyOutcome();
            foreach (var s in sessions)
            {
                if (s.State != AudioSessionState.Active) continue;
                if (SameId(s.DeviceId, targetId)) r.OnTarget.Add(s); else r.OffTarget.Add(s);
            }
            if (r.OffTarget.Count > 0) r.State = SyncState.Mismatch;
            else if (r.OnTarget.Count > 0) r.State = SyncState.Verified;
            else r.State = SyncState.AppliedNoStream;
            return r;
        }

        public static float MaxPeak(List<SessionInfo> list)
        {
            float m = 0;
            foreach (var s in list) if (s.Peak > m) m = s.Peak;
            return m;
        }
    }
}
