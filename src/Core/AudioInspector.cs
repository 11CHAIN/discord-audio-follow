// 唯讀的音訊狀態查詢：列出播放裝置、預設裝置（三種角色）、各裝置上的音訊工作階段。
// 用來「驗證」Discord 的聲音實際在哪個裝置上，而不是只看設定值。
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using DiscordAudioFollow.Interop;

namespace DiscordAudioFollow.Core
{
    public sealed class RenderDevice
    {
        public string Id;
        public string Name;
        public uint State;
        public bool IsActive { get { return (State & DeviceState.Active) != 0; } }
        public override string ToString() { return Name + " [" + Id + "]"; }
    }

    public sealed class SessionInfo
    {
        public string DeviceId;
        public string DeviceName;
        public uint ProcessId;
        public AudioSessionState State;
        public float Peak;
        public string SessionIdentifier;
        public override string ToString()
        {
            return "pid=" + ProcessId + " 裝置=" + DeviceName + " 狀態=" + State + " peak=" + Peak.ToString("0.000");
        }
    }

    public sealed class DefaultDevices
    {
        public string Console;
        public string Multimedia;
        public string Communications;
    }

    public static class AudioInspector
    {
        static readonly Guid IID_IAudioSessionManager2 = new Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

        public static List<RenderDevice> GetRenderDevices(IMMDeviceEnumerator en, uint stateMask)
        {
            var list = new List<RenderDevice>();
            IMMDeviceCollection col;
            if (en.EnumAudioEndpoints(EDataFlow.eRender, stateMask, out col) != 0 || col == null) return list;
            try
            {
                uint count;
                col.GetCount(out count);
                for (uint i = 0; i < count; i++)
                {
                    IMMDevice dev;
                    if (col.Item(i, out dev) != 0 || dev == null) continue;
                    try
                    {
                        var d = new RenderDevice();
                        dev.GetId(out d.Id);
                        dev.GetState(out d.State);
                        d.Name = CoreAudioNative.GetFriendlyName(dev) ?? d.Id;
                        list.Add(d);
                    }
                    finally { Marshal.ReleaseComObject(dev); }
                }
            }
            finally { Marshal.ReleaseComObject(col); }
            return list;
        }

        public static string GetDefaultId(IMMDeviceEnumerator en, ERole role)
        {
            IMMDevice dev;
            int hr = en.GetDefaultAudioEndpoint(EDataFlow.eRender, role, out dev);
            if (hr != 0 || dev == null) return null; // E_NOTFOUND：沒有任何可用播放裝置
            try
            {
                string id;
                dev.GetId(out id);
                return id;
            }
            finally { Marshal.ReleaseComObject(dev); }
        }

        public static DefaultDevices GetDefaults(IMMDeviceEnumerator en)
        {
            var d = new DefaultDevices();
            d.Console = GetDefaultId(en, ERole.eConsole);
            d.Multimedia = GetDefaultId(en, ERole.eMultimedia);
            d.Communications = GetDefaultId(en, ERole.eCommunications);
            return d;
        }

        /// <summary>連上音訊服務並以任一啟用中播放裝置做往返自我檢查後建立 AudioPolicyConfig。</summary>
        public static AudioPolicyConfig CreatePolicyConfig(IMMDeviceEnumerator en, out string error)
        {
            string probe = GetDefaultId(en, ERole.eMultimedia);
            if (probe == null)
            {
                var list = GetRenderDevices(en, DeviceState.Active);
                if (list.Count > 0) probe = list[0].Id;
            }
            return AudioPolicyConfig.TryCreate(probe, out error);
        }

        public static RenderDevice GetDevice(IMMDeviceEnumerator en, string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            IMMDevice dev;
            if (en.GetDevice(id, out dev) != 0 || dev == null) return null;
            try
            {
                var d = new RenderDevice();
                d.Id = id;
                dev.GetState(out d.State);
                d.Name = CoreAudioNative.GetFriendlyName(dev) ?? id;
                return d;
            }
            finally { Marshal.ReleaseComObject(dev); }
        }

        public static IAudioSessionManager2 ActivateSessionManager(IMMDeviceEnumerator en, string deviceId)
        {
            IMMDevice dev;
            if (en.GetDevice(deviceId, out dev) != 0 || dev == null) return null;
            try
            {
                Guid iid = IID_IAudioSessionManager2;
                object o;
                if (dev.Activate(ref iid, CoreAudioNative.CLSCTX_ALL, IntPtr.Zero, out o) != 0 || o == null) return null;
                return (IAudioSessionManager2)o;
            }
            finally { Marshal.ReleaseComObject(dev); }
        }

        /// <summary>列出所有「啟用中」播放裝置上的工作階段（可選擇只列出指定 PID）。</summary>
        public static List<SessionInfo> GetSessions(IMMDeviceEnumerator en, ICollection<uint> pidFilter)
        {
            var result = new List<SessionInfo>();
            foreach (var d in GetRenderDevices(en, DeviceState.Active))
            {
                IAudioSessionManager2 mgr = null;
                IAudioSessionEnumerator se = null;
                try
                {
                    mgr = ActivateSessionManager(en, d.Id);
                    if (mgr == null) continue;
                    if (mgr.GetSessionEnumerator(out se) != 0 || se == null) continue;
                    int n;
                    se.GetCount(out n);
                    for (int i = 0; i < n; i++)
                    {
                        object o;
                        if (se.GetSession(i, out o) != 0 || o == null) continue;
                        try
                        {
                            var c2 = o as IAudioSessionControl2;
                            if (c2 == null) continue;
                            uint pid;
                            if (c2.GetProcessId(out pid) != 0) continue; // 多程序工作階段會回傳 AUDCLNT_S_NO_SINGLE_PROCESS
                            if (pidFilter != null && !pidFilter.Contains(pid)) continue;
                            var s = new SessionInfo();
                            s.DeviceId = d.Id;
                            s.DeviceName = d.Name;
                            s.ProcessId = pid;
                            c2.GetState(out s.State);
                            c2.GetSessionIdentifier(out s.SessionIdentifier);
                            var meter = o as IAudioMeterInformation;
                            if (meter != null) meter.GetPeakValue(out s.Peak);
                            result.Add(s);
                        }
                        catch (Exception) { /* 工作階段可能在列舉途中消失，略過 */ }
                        finally { Marshal.ReleaseComObject(o); }
                    }
                }
                catch (Exception) { }
                finally
                {
                    if (se != null) Marshal.ReleaseComObject(se);
                    if (mgr != null) Marshal.ReleaseComObject(mgr);
                }
            }
            return result;
        }
    }
}
