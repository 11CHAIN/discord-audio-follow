// 測試用播放程式：WASAPI 共用模式持續播放極小音量 (-70 dBFS) 的 440Hz 正弦波，
// 讓音量表 (peak) 有非零數值可驗證「聲音實際流向哪個裝置」，但人耳幾乎聽不到。
//
// 行為模擬 Discord / Chromium：用 GetDefaultAudioEndpoint 開啟預設裝置；收到
// IMMNotificationClient.OnDefaultDeviceChanged(eRender, eConsole) 時關閉串流並重新查詢預設裝置開啟。
// 用法：TestTone.exe <秒數> [--static]   --static：不處理通知（模擬不會自行重開串流的程式）
using System;
using System.Runtime.InteropServices;
using System.Threading;
using DiscordAudioFollow.Interop;

static class TestTone
{
    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long def, out long min);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr h);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object svc);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint frames, out IntPtr data);
        [PreserveSig] int ReleaseBuffer(uint frames, uint flags);
    }

    static volatile bool _reopen;
    static int _slowMs;                              // --slow：收到通知後延遲才重開（模擬反應慢的程式，測試重試路徑）
    static DateTime _reopenAt = DateTime.MaxValue;
    static IMMDeviceEnumerator _en;
    static IAudioClient _client;
    static IAudioRenderClient _render;
    static int _channels, _rate, _bits;
    static uint _bufferFrames;
    static double _phase;
    static bool _trace;
    static readonly AutoResetEvent _wake = new AutoResetEvent(false);

    [DllImport("kernel32.dll")] static extern void GetSystemTimePreciseAsFileTime(out long ft);
    public static long PreciseNow() { long ft; GetSystemTimePreciseAsFileTime(out ft); return ft; }

    [ComVisible(true)]
    sealed class Notifier : IMMNotificationClient
    {
        public int OnDeviceStateChanged(string id, uint s) { return 0; }
        public int OnDeviceAdded(string id) { return 0; }
        public int OnDeviceRemoved(string id) { return 0; }
        public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string id)
        {
            if (_trace && flow == EDataFlow.eRender) { Console.WriteLine("N " + PreciseNow() + " " + role + " " + id); Console.Out.Flush(); }
            if (flow == EDataFlow.eRender && role == ERole.eConsole)
            {
                if (_slowMs > 0) { if (_reopenAt == DateTime.MaxValue) _reopenAt = DateTime.Now.AddMilliseconds(_slowMs); }
                else { _reopen = true; _wake.Set(); }
            }
            return 0;
        }
        public int OnPropertyValueChanged(string id, PROPERTYKEY k) { return 0; }
    }

    [MTAThread]
    static int Main(string[] args)
    {
        int seconds = args.Length > 0 ? int.Parse(args[0]) : 30;
        bool isStatic = args.Length > 1 && args[1] == "--static";
        if (args.Length > 1 && args[1] == "--slow") _slowMs = 2500;
        _trace = Array.IndexOf(args, "--trace") >= 0;
        _en = CoreAudioNative.CreateEnumerator();
        var n = new Notifier();
        if (!isStatic) _en.RegisterEndpointNotificationCallback(n);

        if (!Open()) return 1;
        Console.WriteLine("playing");
        Console.Out.Flush();
        var end = DateTime.Now.AddSeconds(seconds);
        while (DateTime.Now < end)
        {
            if (_reopenAt != DateTime.MaxValue && DateTime.Now >= _reopenAt) { _reopenAt = DateTime.MaxValue; _reopen = true; }
            if (_reopen) { _reopen = false; Close(); if (!Open()) return 1; }
            Fill();
            _wake.WaitOne(20); // 通知到達時立即醒來重開（模擬 Chromium 立即處理裝置變更）
        }
        Close();
        if (!isStatic) _en.UnregisterEndpointNotificationCallback(n);
        return 0;
    }

    static bool Open()
    {
        IMMDevice dev;
        if (_en.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eConsole, out dev) != 0) { Console.WriteLine("no device"); return false; }
        Guid iid = typeof(IAudioClient).GUID;
        object o;
        int hr = dev.Activate(ref iid, CoreAudioNative.CLSCTX_ALL, IntPtr.Zero, out o);
        Marshal.ReleaseComObject(dev);
        if (hr != 0) { Console.WriteLine("Activate 0x" + hr.ToString("X8")); return false; }
        _client = (IAudioClient)o;
        IntPtr fmt;
        _client.GetMixFormat(out fmt);
        _channels = Marshal.ReadInt16(fmt, 2);
        _rate = Marshal.ReadInt32(fmt, 4);
        _bits = Marshal.ReadInt16(fmt, 14);
        hr = _client.Initialize(0 /* SHARED */, 0, 2000000 /* 200ms */, 0, fmt, IntPtr.Zero);
        Marshal.FreeCoTaskMem(fmt);
        if (hr != 0) { Console.WriteLine("Initialize 0x" + hr.ToString("X8")); return false; }
        _client.GetBufferSize(out _bufferFrames);
        Guid rid = typeof(IAudioRenderClient).GUID;
        object r;
        _client.GetService(ref rid, out r);
        _render = (IAudioRenderClient)r;
        Fill();
        _client.Start();
        if (_trace)
        {
            IMMDevice d2; string id = "";
            if (_en.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eConsole, out d2) == 0) { d2.GetId(out id); Marshal.ReleaseComObject(d2); }
            Console.WriteLine("O " + PreciseNow() + " " + id); Console.Out.Flush();
        }
        return true;
    }

    static void Fill()
    {
        uint pad;
        if (_client.GetCurrentPadding(out pad) != 0) { _reopen = true; return; } // 裝置失效 → 重開
        uint frames = _bufferFrames - pad;
        if (frames == 0) return;
        IntPtr buf;
        if (_render.GetBuffer(frames, out buf) != 0) return;
        double amp = 0.0003, step = 2 * Math.PI * 440 / _rate;
        if (_bits == 32)
        {
            var f = new float[frames * _channels];
            for (int i = 0; i < frames; i++)
            {
                float v = (float)(Math.Sin(_phase) * amp); _phase += step;
                for (int c = 0; c < _channels; c++) f[i * _channels + c] = v;
            }
            Marshal.Copy(f, 0, buf, f.Length);
            _render.ReleaseBuffer(frames, 0);
        }
        else _render.ReleaseBuffer(frames, 2 /* SILENT */);
    }

    static void Close()
    {
        if (_client == null) return;
        try { _client.Stop(); } catch (Exception) { }
        if (_render != null) Marshal.ReleaseComObject(_render);
        Marshal.ReleaseComObject(_client);
        _render = null; _client = null;
    }
}
