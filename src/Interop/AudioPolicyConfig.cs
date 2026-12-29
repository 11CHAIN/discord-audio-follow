// 未公開 API：Windows.Media.Internal.AudioPolicyConfig 的 activation factory。
// 這就是 Windows「設定 > 音效 > 音量混音程式」裡「每個應用程式的輸出裝置」所用的機制，
// EarTrumpet / SoundSwitch 也使用同一組方法。
//
// 隔離原則：
//   * 所有未公開呼叫只存在本檔案；其他程式碼透過 AudioPolicyConfig 類別使用。
//   * 只使用 vtable 第 25 / 26 號方法 (Set/GetPersistedDefaultAudioEndpoint)。
//     ClearAllPersistedApplicationDefaultEndpoints 會清掉「所有」程式的設定，故意不提供。
//   * flow 參數在本類別內固定為 EDataFlow.eRender，且只接受播放裝置格式的 ID；
//     對外沒有任何可傳入 eCapture 的方法，麥克風設定不可能被改動。
//   * 啟動時對「本程序自己」做 Set/Get/清除往返自我檢查；檢查失敗就停用，不碰任何其他程式。
using System;
using System.Runtime.InteropServices;

namespace DiscordAudioFollow.Interop
{
    public sealed class AudioPolicyConfig : IDisposable
    {
        // Windows 10 21H2 (build 21390) 之後的 IID；Windows 11 全版本適用。
        static readonly Guid IID_Factory_21H2 = new Guid("ab3d4648-e242-459f-b02f-541c70306324");

        const string ClassName = "Windows.Media.Internal.AudioPolicyConfig";
        const string RenderInterfaceSuffix = "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";
        const string MmDevApiPrefix = @"\\?\SWD#MMDEVAPI#";

        // IUnknown(3) + IInspectable(3) + 19 個未使用方法 = 25
        const int SlotSetPersisted = 25;
        const int SlotGetPersisted = 26;

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate int SetPersistedFn(IntPtr self, uint processId, EDataFlow flow, ERole role, IntPtr hstringDeviceId);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate int GetPersistedFn(IntPtr self, uint processId, EDataFlow flow, ERole role, out IntPtr hstringDeviceId);

        [DllImport("combase.dll", PreserveSig = true)]
        static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);
        [DllImport("combase.dll", PreserveSig = true, CharSet = CharSet.Unicode)]
        static extern int WindowsCreateString(string sourceString, int length, out IntPtr hstring);
        [DllImport("combase.dll", PreserveSig = true)]
        static extern int WindowsDeleteString(IntPtr hstring);
        [DllImport("combase.dll", PreserveSig = true)]
        static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct OSVERSIONINFOEXW
        {
            public int dwOSVersionInfoSize, dwMajorVersion, dwMinorVersion, dwBuildNumber, dwPlatformId;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szCSDVersion;
            public ushort wServicePackMajor, wServicePackMinor, wSuiteMask;
            public byte wProductType, wReserved;
        }
        [DllImport("ntdll.dll")]
        static extern int RtlGetVersion(ref OSVERSIONINFOEXW info);

        /// <summary>實際的 Windows build（Environment.OSVersion 會受相容性 manifest 影響而回報 9200）。</summary>
        public static int GetRealBuild()
        {
            var v = new OSVERSIONINFOEXW();
            v.dwOSVersionInfoSize = Marshal.SizeOf(typeof(OSVERSIONINFOEXW));
            return RtlGetVersion(ref v) == 0 ? v.dwBuildNumber : Environment.OSVersion.Version.Build;
        }

        IntPtr _factory;
        SetPersistedFn _set;
        GetPersistedFn _get;

        public string LastError { get; private set; }
        public bool IsAvailable { get { return _factory != IntPtr.Zero; } }

        AudioPolicyConfig() { }

        static readonly System.Text.RegularExpressions.Regex RenderIdPattern = new System.Text.RegularExpressions.Regex(
            @"^\{0\.0\.0\.00000000\}\.\{[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\}$");

        /// <summary>只接受「播放裝置」格式的 MMDevice ID（{0.0.0.00000000}.{guid}）。錄音裝置是 {0.0.1...}，一律拒絕。</summary>
        public static bool IsRenderDeviceId(string id)
        {
            return id != null && RenderIdPattern.IsMatch(id);
        }

        /// <summary>
        /// 建立並自我檢查。probeDeviceId 為任一啟用中的播放裝置 ID，用於本程序自己的往返檢查。
        /// 呼叫前本程序須已使用過 MMDevice API（已連上音訊服務）。失敗時回傳 null。
        /// </summary>
        public static AudioPolicyConfig TryCreate(string probeDeviceId, out string error)
        {
            error = null;
            int build = GetRealBuild();
            var cfg = new AudioPolicyConfig();
            IntPtr hClass = IntPtr.Zero;
            try
            {
                int hr = WindowsCreateString(ClassName, ClassName.Length, out hClass);
                if (hr != 0) { error = "WindowsCreateString 失敗 0x" + hr.ToString("X8"); return null; }

                Guid iid = IID_Factory_21H2;
                if (build < 21390)
                {
                    error = "此 Windows 版本 (build " + build + ") 低於 21390，vtable 版面未驗證，停用以避免錯誤呼叫。";
                    return null;
                }
                IntPtr factory;
                hr = RoGetActivationFactory(hClass, ref iid, out factory);
                if (hr != 0 || factory == IntPtr.Zero)
                {
                    error = "RoGetActivationFactory 失敗 0x" + hr.ToString("X8") + "（介面可能已被 Windows 更新變更）";
                    return null;
                }
                cfg._factory = factory;
                IntPtr vtbl = Marshal.ReadIntPtr(factory);
                cfg._set = (SetPersistedFn)Marshal.GetDelegateForFunctionPointer(
                    Marshal.ReadIntPtr(vtbl, SlotSetPersisted * IntPtr.Size), typeof(SetPersistedFn));
                cfg._get = (GetPersistedFn)Marshal.GetDelegateForFunctionPointer(
                    Marshal.ReadIntPtr(vtbl, SlotGetPersisted * IntPtr.Size), typeof(GetPersistedFn));

                // 結構檢查：Set / Get / ClearAll 三個函式指標必須互不相同且非空。
                IntPtr p25 = Marshal.ReadIntPtr(vtbl, SlotSetPersisted * IntPtr.Size);
                IntPtr p26 = Marshal.ReadIntPtr(vtbl, SlotGetPersisted * IntPtr.Size);
                IntPtr p27 = Marshal.ReadIntPtr(vtbl, (SlotGetPersisted + 1) * IntPtr.Size);
                if (p25 == IntPtr.Zero || p26 == IntPtr.Zero || p25 == p26 || p25 == p27 || p26 == p27)
                {
                    error = "自我檢查失敗：vtable 函式指標異常";
                    cfg.Dispose();
                    return null;
                }

                // 往返檢查（只作用在本程序自己，不影響其他程式）：
                //   讀取 → 設為 probeDeviceId → 讀回必須是同一個非空 ID → 清除 → 讀回必須為空。
                // 若 vtable 錯位（例如第 26 號其實是別的方法），讀回值不可能剛好等於寫入值，就會停用。
                if (string.IsNullOrEmpty(probeDeviceId) || !IsRenderDeviceId(probeDeviceId))
                {
                    error = "自我檢查失敗：沒有可用的播放裝置可供檢查";
                    cfg.Dispose();
                    return null;
                }
                uint me = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
                string probe;
                hr = cfg.GetRaw(me, ERole.eMultimedia, out probe);
                if (hr != 0 || (!string.IsNullOrEmpty(probe) && !probe.StartsWith(MmDevApiPrefix, StringComparison.OrdinalIgnoreCase)))
                {
                    error = "自我檢查失敗：Get 回傳 0x" + hr.ToString("X8") + " '" + probe + "'";
                    cfg.Dispose();
                    return null;
                }
                int hrSet = cfg.SetRaw(me, ERole.eMultimedia, ToRenderInterfacePath(probeDeviceId));
                string back;
                int hrGet = cfg.GetRaw(me, ERole.eMultimedia, out back);
                int hrClr = cfg.SetRaw(me, ERole.eMultimedia, "");
                string cleared;
                int hrGet2 = cfg.GetRaw(me, ERole.eMultimedia, out cleared);
                if (hrSet != 0 || hrGet != 0 || hrClr != 0 || hrGet2 != 0
                    || !string.Equals(FromInterfacePath(back), probeDeviceId, StringComparison.OrdinalIgnoreCase)
                    || !string.IsNullOrEmpty(cleared))
                {
                    error = "自我檢查失敗：Set/Get 往返不一致（hr=" + hrSet.ToString("X8") + "/" + hrGet.ToString("X8") +
                            "/" + hrClr.ToString("X8") + "/" + hrGet2.ToString("X8") + "）";
                    cfg.Dispose();
                    return null;
                }
                return cfg;
            }
            catch (Exception ex)
            {
                error = "AudioPolicyConfig 初始化例外：" + ex.Message;
                cfg.Dispose();
                return null;
            }
            finally
            {
                if (hClass != IntPtr.Zero) WindowsDeleteString(hClass);
            }
        }

        /// <summary>MMDevice ID ({0.0.0.00000000}.{guid}) 轉成 AudioPolicyConfig 使用的裝置介面路徑。</summary>
        public static string ToRenderInterfacePath(string mmDeviceId)
        {
            if (string.IsNullOrEmpty(mmDeviceId)) return "";
            return MmDevApiPrefix + mmDeviceId + RenderInterfaceSuffix;
        }

        /// <summary>裝置介面路徑轉回 MMDevice ID；空字串代表「跟隨系統預設」。</summary>
        public static string FromInterfacePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            string s = path;
            if (s.StartsWith(MmDevApiPrefix, StringComparison.OrdinalIgnoreCase)) s = s.Substring(MmDevApiPrefix.Length);
            int hash = s.IndexOf('#');
            if (hash >= 0) s = s.Substring(0, hash);
            return s;
        }

        int GetRaw(uint pid, ERole role, out string path)
        {
            path = "";
            IntPtr h;
            int hr = _get(_factory, pid, EDataFlow.eRender, role, out h);
            if (hr == 0 && h != IntPtr.Zero)
            {
                uint len;
                IntPtr buf = WindowsGetStringRawBuffer(h, out len);
                path = buf == IntPtr.Zero ? "" : Marshal.PtrToStringUni(buf, (int)len);
                WindowsDeleteString(h);
            }
            return hr;
        }

        /// <summary>讀取某程序的「輸出」裝置覆寫。回傳 MMDevice ID；空字串＝跟隨系統預設；null＝讀取失敗。</summary>
        public string GetRenderOverride(uint pid, ERole role)
        {
            if (_factory == IntPtr.Zero) return null;
            string path;
            int hr = GetRaw(pid, role, out path);
            if (hr != 0) { LastError = "Get 0x" + hr.ToString("X8"); return null; }
            return FromInterfacePath(path);
        }

        /// <summary>
        /// 設定某程序的「輸出」裝置覆寫。mmDeviceId 為空字串代表恢復為跟隨系統預設。
        /// 只能設定 eRender（播放），沒有任何途徑可以改動 eCapture（麥克風）。
        /// </summary>
        public int SetRenderOverride(uint pid, ERole role, string mmDeviceId)
        {
            if (_factory == IntPtr.Zero) return unchecked((int)0x80004005);
            if (!string.IsNullOrEmpty(mmDeviceId) && !IsRenderDeviceId(mmDeviceId))
            {
                LastError = "拒絕非播放裝置 ID：" + mmDeviceId;
                return unchecked((int)0x80070057);
            }
            return SetRaw(pid, role, ToRenderInterfacePath(mmDeviceId));
        }

        int SetRaw(uint pid, ERole role, string path)
        {
            IntPtr h = IntPtr.Zero;
            try
            {
                if (path.Length > 0)
                {
                    int hrc = WindowsCreateString(path, path.Length, out h);
                    if (hrc != 0) return hrc;
                }
                int hr = _set(_factory, pid, EDataFlow.eRender, role, h);
                if (hr != 0) LastError = "Set 0x" + hr.ToString("X8");
                return hr;
            }
            finally
            {
                if (h != IntPtr.Zero) WindowsDeleteString(h);
            }
        }

        public void Dispose()
        {
            if (_factory != IntPtr.Zero)
            {
                Marshal.Release(_factory);
                _factory = IntPtr.Zero;
            }
            _set = null; _get = null;
        }
    }
}
