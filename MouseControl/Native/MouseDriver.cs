using System.Reflection;
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using MouseControl.Models;

namespace MouseControl.Native
{
    /// <summary>
    /// Manages interaction with the mouse hardware driver DLL (hiddriver_1.dll) and HID SetupAPI.
    /// Thread-safe, leak-free handle management for unmanaged window classes, DLL modules, and device info lists.
    /// </summary>
    public class MouseDriver : IDisposable
    {
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int Set_VIDPID_Delegate(int vid, int pid);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int Open_DevMonitor_Delegate(IntPtr hWnd, uint devMsg, uint btnMsg);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int Close_DevMonitor_Delegate();

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int Open_FeatureDevice_Delegate();

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int Close_FeatureDevice_Delegate();

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SetFeature_Delegate(IntPtr buffer, int length);

        private const uint WM_APP_DEVICE = 0x4000;
        private const uint WM_APP_REOPEN_MONITOR = 0x4002;
        private const uint WM_APP_CHECK_BATTERY = 0x4003;
        private const uint WM_DEVICECHANGE = 0x0219;
        private const uint HardwareRefreshTimerId = 1;
        private const int HardwareRefreshIntervalMs = 30_000;
        private const int FirstMonitorRetryMs = 1_000;
        private uint _monitorMessage = WM_APP_DEVICE;

        private readonly object _stateLock = new();
        private IntPtr _hDll = IntPtr.Zero;
        private Set_VIDPID_Delegate? _setVidPid;
        private Open_DevMonitor_Delegate? _openMonitor;
        private Close_DevMonitor_Delegate? _closeMonitor;
        private Open_FeatureDevice_Delegate? _openFeature;
        private Close_FeatureDevice_Delegate? _closeFeature;
        private SetFeature_Delegate? _setFeature;
        private readonly object _featureLock = new();
        private readonly object _disposeLock = new();
        private volatile bool _disposed;

        private Thread? _pumpThread;
        private volatile bool _running = false;
        private IntPtr _hWnd = IntPtr.Zero;
        private WinApi.WndProcDelegate? _wndProc;
        private bool _monitorHealthy;
        private bool _monitorOpenAttempted;
        private Timer? _monitorRetryTimer;
        private int _monitorRetryMs = FirstMonitorRetryMs;

        private int _currentBattery = -1;
        private bool _isCharging = false;
        private bool _isConnected = false;
        private bool _isWired = false;
        private bool _isSystemSuspended;
        private long _lastResumeTick = long.MinValue;
        private const long ResumeDebounceMs = 5_000;
        private bool _hasConfirmedActivity;
        private int _lastConfirmedBattery = -1;
        private bool _pendingLowBattery;
        internal const int StaleBattery = -2;
        private const long BatteryFreshnessMs = 30 * 60 * 1000;
        private readonly Func<long> _batteryClock;
        private readonly Func<(bool hasWired, bool hasWireless)?> _detectDevices;
        private long _lastBatteryTick;
        private readonly Queue<(int percentage, bool charging, bool connected, bool wired)> _batteryUpdates = new();
        private bool _publishingBatteryUpdates;

        public MouseDriver() : this(GetAwakeMilliseconds) { }

        internal MouseDriver(Func<long> batteryClock, Func<(bool hasWired, bool hasWireless)?>? detectDevices = null)
        {
            _batteryClock = batteryClock ?? throw new ArgumentNullException(nameof(batteryClock));
            _detectDevices = detectDevices ?? DetectPnpDevices;
        }

        internal static long GetAwakeMilliseconds()
        {
            try
            {
                if (WinApi.QueryUnbiasedInterruptTime(out ulong ticks))
                    return (long)(ticks / TimeSpan.TicksPerMillisecond);
            }
            catch (EntryPointNotFoundException) { }
            catch (DllNotFoundException) { }
            return Environment.TickCount64;
        }

        private int _lastWiredState = -1;
        private int _lastReportedBattery = -999;
        private bool _lastReportedCharging = false;
        private bool _lastReportedConnected = true;
        private bool _lastReportedWired = false;

        public event Action<int, bool, bool, bool>? BatteryUpdated; // percentage, isCharging, isConnected, isWired
        public event Action<int>? DpiStageChanged; // active DPI stage (1-6)

        public int CurrentBattery
        {
            get { lock (_stateLock) return _currentBattery; }
            private set { lock (_stateLock) _currentBattery = value; }
        }

        public bool IsCharging
        {
            get { lock (_stateLock) return _isCharging; }
            private set { lock (_stateLock) _isCharging = value; }
        }

        public bool IsConnected
        {
            get { lock (_stateLock) return _isConnected; }
            private set { lock (_stateLock) _isConnected = value; }
        }

        public bool IsWired
        {
            get { lock (_stateLock) return _isWired; }
            private set { lock (_stateLock) _isWired = value; }
        }

        private static string EnsureDriverDllExists()
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("MouseControl.hiddriver_1.dll");
            if (stream == null) return string.Empty;
            using var contents = new MemoryStream();
            stream.CopyTo(contents);
            byte[] trustedBytes = contents.ToArray();

            string[] paths =
            {
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "hiddriver_1.dll"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Programs", "MouseControl", "hiddriver_1.dll")
            };
            foreach (string path in paths)
            {
                string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    if (IsTrustedDriver(path, trustedBytes)) return path;
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllBytes(temporary, trustedBytes);
                    File.Move(temporary, path, overwrite: true);
                    if (IsTrustedDriver(path, trustedBytes)) return path;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                finally
                {
                    try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
                }
            }
            return string.Empty;
        }

        internal static bool IsTrustedDriver(string path, byte[] trustedBytes)
        {
            if (!File.Exists(path)) return false;
            using var file = File.OpenRead(path);
            if (file.Length != trustedBytes.Length) return false;
            using var sha = SHA256.Create();
            return CryptographicOperations.FixedTimeEquals(sha.ComputeHash(file), SHA256.HashData(trustedBytes));
        }

        public bool Initialize()
        {
            lock (_featureLock)
            {
                if (_disposed) return false;
                if (_running) return true;
                return InitializeCore();
            }
        }

        private bool InitializeCore()
        {
            string dllPath = EnsureDriverDllExists();
            if (!File.Exists(dllPath))
                return false;

            _hDll = WinApi.LoadLibraryEx(dllPath, IntPtr.Zero, 0x00000100 | 0x00000800);
            if (_hDll == IntPtr.Zero)
                return false;

            var pSetVidPid = WinApi.GetProcAddress(_hDll, "Set_VIDPID");
            var pOpenMonitor = WinApi.GetProcAddress(_hDll, "Open_DevMonitor");
            var pCloseMonitor = WinApi.GetProcAddress(_hDll, "Close_DevMonitor");

            if (pSetVidPid == IntPtr.Zero || pOpenMonitor == IntPtr.Zero || pCloseMonitor == IntPtr.Zero)
            {
                WinApi.FreeLibrary(_hDll);
                _hDll = IntPtr.Zero;
                return false;
            }

            _setVidPid = Marshal.GetDelegateForFunctionPointer<Set_VIDPID_Delegate>(pSetVidPid);
            _openMonitor = Marshal.GetDelegateForFunctionPointer<Open_DevMonitor_Delegate>(pOpenMonitor);
            _closeMonitor = Marshal.GetDelegateForFunctionPointer<Close_DevMonitor_Delegate>(pCloseMonitor);

            var pOpenFeature = WinApi.GetProcAddress(_hDll, "Open_FeatureDevice");
            var pCloseFeature = WinApi.GetProcAddress(_hDll, "Close_FeatureDevice");
            var pSetFeature = WinApi.GetProcAddress(_hDll, "SetFeature");

            if (pOpenFeature != IntPtr.Zero)
                _openFeature = Marshal.GetDelegateForFunctionPointer<Open_FeatureDevice_Delegate>(pOpenFeature);
            if (pCloseFeature != IntPtr.Zero)
                _closeFeature = Marshal.GetDelegateForFunctionPointer<Close_FeatureDevice_Delegate>(pCloseFeature);
            if (pSetFeature != IntPtr.Zero)
                _setFeature = Marshal.GetDelegateForFunctionPointer<SetFeature_Delegate>(pSetFeature);

            // Initial hardware scan
            RefreshHardwareState();
            if (_disposed) return false;

            _running = true;
            _pumpThread = new Thread(MessagePumpWorker)
            {
                IsBackground = true,
                Name = "MouseDriver_PumpThread"
            };
            _pumpThread.Start();

            return true;
        }

        public void RefreshHardwareState() => RefreshHardwareState(checkBatteryFreshness: false);

        private void RefreshHardwareState(bool checkBatteryFreshness)
        {
            lock (_featureLock)
            {
                if (_disposed) return;
                RefreshHardwareStateCore(checkBatteryFreshness);
            }
        }

        private void RefreshHardwareStateCore(bool checkBatteryFreshness)
        {
            uint monitorMessage;
            lock (_stateLock)
            {
                if (_isSystemSuspended) return;
                monitorMessage = _monitorMessage;
            }

            (bool hasWired, bool hasWireless)? devices;
            try { devices = _detectDevices(); }
            catch { devices = null; }

            bool transportChanged = false;
            bool needsReopen;
            lock (_stateLock)
            {
                if (_isSystemSuspended || _disposed || monitorMessage != _monitorMessage) return;

                if (devices is { } detected)
                {
                    int wireState = detected.hasWired ? 1 : detected.hasWireless ? 0 : -1;
                    transportChanged = _lastWiredState != wireState || _lastReportedBattery == -999;
                    if (transportChanged)
                    {
                        // The old HID window can still deliver messages until the pump closes it.
                        InvalidateMonitorLocked();
                        _lastWiredState = wireState;
                        ResetBatterySessionLocked();
                        _isWired = detected.hasWired;
                        _isCharging = _isWired;
                        _isConnected = detected.hasWired || detected.hasWireless;
                        QueueBatteryUpdateLocked();
                    }
                }
                needsReopen = !_monitorHealthy;
            }

            if (transportChanged) _monitorRetryMs = FirstMonitorRetryMs;
            PublishBatteryUpdates();
            if (_hWnd != IntPtr.Zero)
            {
                if (checkBatteryFreshness || needsReopen)
                {
                    uint message = checkBatteryFreshness ? WM_APP_CHECK_BATTERY : WM_APP_REOPEN_MONITOR;
                    if (!WinApi.PostMessage(_hWnd, message, IntPtr.Zero, IntPtr.Zero))
                        ScheduleMonitorRetry();
                }
            }
            else
            {
                if (transportChanged && _lastWiredState >= 0)
                {
                    try { _setVidPid?.Invoke(0x1D57, _lastWiredState == 1 ? 0x2015 : 0xFA60); }
                    catch { }
                }
                if (checkBatteryFreshness) CheckBatteryFreshness();
            }
        }

        private void InvalidateMonitorLocked()
        {
            _monitorHealthy = false;
            _monitorMessage = _monitorMessage >= 0x7FFC ? WM_APP_DEVICE : _monitorMessage + 4;
        }

        private void ResetBatterySessionLocked()
        {
            _hasConfirmedActivity = false;
            _lastConfirmedBattery = -1;
            _pendingLowBattery = false;
            _currentBattery = -1;
        }

        private void UpdateDeviceMonitor(bool forceReopen = false)
        {
            lock (_featureLock)
            {
                if (_disposed || _hWnd == IntPtr.Zero) return;

                int wireState;
                uint monitorMessage;
                lock (_stateLock)
                {
                    if (_isSystemSuspended || (_monitorHealthy && !forceReopen)) return;
                    InvalidateMonitorLocked();
                    wireState = _lastWiredState;
                    monitorMessage = _monitorMessage;
                }

                bool healthy = false;
                try
                {
                    if (_monitorOpenAttempted)
                    {
                        if (!CloseMonitor())
                        {
                            ScheduleMonitorRetry();
                            return;
                        }
                        _monitorOpenAttempted = false;
                    }

                    if (wireState < 0)
                    {
                        healthy = true;
                    }
                    else
                    {
                        _setVidPid?.Invoke(0x1D57, wireState == 1 ? 0x2015 : 0xFA60);
                        _monitorOpenAttempted = true;
                        // The button message stays disabled so the monitor never hooks mouse input.
                        healthy = (_openMonitor?.Invoke(_hWnd, monitorMessage, 0) ?? 0) != 0;
                    }
                }
                catch { }

                lock (_stateLock)
                {
                    if (monitorMessage != _monitorMessage || _isSystemSuspended) return;
                    _monitorHealthy = healthy;
                }

                if (healthy)
                {
                    _monitorRetryTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                    _monitorRetryMs = FirstMonitorRetryMs;
                }
                else
                {
                    ScheduleMonitorRetry();
                }
            }
        }

        private void ScheduleMonitorRetry()
        {
            if (!_running || _disposed) return;

            _monitorRetryTimer ??= new Timer(_ =>
            {
                if (_running && !_disposed) TriggerAsyncHardwareRefresh();
            });
            _monitorRetryTimer.Change(_monitorRetryMs, Timeout.Infinite);
            _monitorRetryMs = Math.Min(_monitorRetryMs * 2, HardwareRefreshIntervalMs);
        }

        private void HandlePowerBroadcast(int powerEvent)
        {
            if (powerEvent == WinApi.PBT_APMSUSPEND)
            {
                lock (_stateLock)
                {
                    _isSystemSuspended = true;
                    _pendingLowBattery = false;
                }
                return;
            }

            lock (_stateLock)
            {
                long now = _batteryClock();
                bool wasSuspended = _isSystemSuspended;
                _isSystemSuspended = false;
                if (!wasSuspended && _lastResumeTick != long.MinValue &&
                    now >= _lastResumeTick && now - _lastResumeTick < ResumeDebounceMs)
                {
                    return;
                }

                _lastResumeTick = now;
                _lastBatteryTick = now;
                InvalidateMonitorLocked();
                if (_currentBattery == StaleBattery)
                {
                    _currentBattery = -1;
                    QueueBatteryUpdateLocked();
                }
            }

            PublishBatteryUpdates();
            if (_hWnd != IntPtr.Zero) TriggerAsyncHardwareRefresh();
            else RefreshHardwareState();
        }

        private void MessagePumpWorker()
        {
            string className = "MouseControl_DevMonitor_" + Guid.NewGuid().ToString("N");
            IntPtr hInstance = IntPtr.Zero;
            bool classRegistered = false;
            UIntPtr timerId = UIntPtr.Zero;
            Timer? refreshTimer = null;

            try
            {
                hInstance = WinApi.GetModuleHandle(null);
                _wndProc = WndProc;

                var wcx = new WinApi.WNDCLASSEX
                {
                    cbSize = (uint)Marshal.SizeOf<WinApi.WNDCLASSEX>(),
                    lpfnWndProc = _wndProc,
                    hInstance = hInstance,
                    lpszClassName = className
                };

                if (WinApi.RegisterClassEx(ref wcx) == 0) return;
                classRegistered = true;

                lock (_featureLock)
                {
                    if (_disposed) return;
                    _hWnd = WinApi.CreateWindowEx(0, className, "MouseMonitor", 0, 0, 0, 0, 0,
                        IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
                }
                if (_hWnd == IntPtr.Zero) return;

                timerId = WinApi.SetTimer(_hWnd, (UIntPtr)HardwareRefreshTimerId, HardwareRefreshIntervalMs, IntPtr.Zero);
                if (timerId == UIntPtr.Zero)
                {
                    refreshTimer = new Timer(_ =>
                    {
                        if (_running) TriggerAsyncHardwareRefresh(checkBatteryFreshness: true);
                    }, null, HardwareRefreshIntervalMs, HardwareRefreshIntervalMs);
                }
                UpdateDeviceMonitor();

                while (_running && WinApi.GetMessage(out WinApi.MSG msg, IntPtr.Zero, 0, 0) > 0)
                {
                    WinApi.TranslateMessage(ref msg);
                    WinApi.DispatchMessage(ref msg);
                }
            }
            catch { }
            finally
            {
                try
                {
                    refreshTimer?.Dispose();
                    lock (_featureLock)
                    {
                        _monitorRetryTimer?.Dispose();
                        _monitorRetryTimer = null;
                        lock (_stateLock) InvalidateMonitorLocked();
                        try
                        {
                            if (_monitorOpenAttempted && CloseMonitor()) _monitorOpenAttempted = false;
                        }
                        catch { }

                        if (_hWnd != IntPtr.Zero)
                        {
                            if (timerId != UIntPtr.Zero) WinApi.KillTimer(_hWnd, timerId);
                            WinApi.DestroyWindow(_hWnd);
                            _hWnd = IntPtr.Zero;
                        }
                    }
                    if (classRegistered) WinApi.UnregisterClass(className, hInstance);
                }
                finally
                {
                    _running = false;
                }
            }
        }

        private readonly object _refreshLock = new();
        private bool _refreshInProgress;
        private bool _refreshPending;
        private bool _refreshNeedsFreshnessCheck;

        private void TriggerAsyncHardwareRefresh(bool checkBatteryFreshness = false)
        {
            lock (_refreshLock)
            {
                if (_disposed) return;
                _refreshPending = true;
                _refreshNeedsFreshnessCheck |= checkBatteryFreshness;
                if (_refreshInProgress) return;
                _refreshInProgress = true;
            }

            ThreadPool.QueueUserWorkItem(_ =>
            {
                while (true)
                {
                    bool checkFreshness;
                    lock (_refreshLock)
                    {
                        if (!_refreshPending || _disposed)
                        {
                            _refreshInProgress = false;
                            return;
                        }
                        _refreshPending = false;
                        checkFreshness = _refreshNeedsFreshnessCheck;
                        _refreshNeedsFreshnessCheck = false;
                    }
                    RefreshHardwareState(checkFreshness);
                }
            });
        }

        private bool CloseMonitor()
        {
            var windows = new List<(IntPtr window, uint thread, IntPtr handle, string className)>();
            if (_hDll != IntPtr.Zero)
            {
                WinApi.EnumWindows((window, _) =>
                {
                    uint thread = WinApi.GetWindowThreadProcessId(window, out uint process);
                    if (process != Environment.ProcessId ||
                        WinApi.GetClassModule(window, -16) != unchecked((uint)_hDll.ToInt32())) return true;
                    var name = new StringBuilder(256);
                    WinApi.GetClassName(window, name, name.Capacity);
                    windows.Add((window, thread, WinApi.OpenThread(0x00100000, false, thread), name.ToString()));
                    return true;
                }, IntPtr.Zero);
            }
            try
            {
                foreach (var entry in windows)
                {
                    // Quit before the OEM closes the window: its GetMessage loop uses a window filter.
                    WinApi.PostMessage(entry.window, WinApi.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
                }

                var elapsed = Stopwatch.StartNew();
                foreach (var entry in windows)
                {
                    if (entry.handle == IntPtr.Zero) return false;
                    uint waitResult;
                    // HID notifications use SendMessage and must finish before the OEM thread can exit.
                    while ((waitResult = WinApi.WaitForSingleObject(entry.handle, 10)) == 0x00000102)
                    {
                        if (elapsed.ElapsedMilliseconds >= 1500) return false;
                        WinApi.PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
                    }
                    if (waitResult != 0) return false;
                }
                _closeMonitor?.Invoke();
                foreach (var entry in windows)
                {
                    // The OEM DLL leaves its window class registered after Close_DevMonitor.
                    WinApi.UnregisterClass(entry.className, _hDll);
                }
                return true;
            }
            finally
            {
                foreach (var entry in windows)
                    if (entry.handle != IntPtr.Zero) WinApi.CloseHandle(entry.handle);
            }
        }

        internal IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (_disposed) return WinApi.DefWindowProc(hWnd, msg, wParam, lParam);

            if (msg == WM_APP_REOPEN_MONITOR || msg == WM_APP_CHECK_BATTERY)
            {
                UpdateDeviceMonitor(forceReopen: msg == WM_APP_REOPEN_MONITOR && wParam != IntPtr.Zero);
                if (msg == WM_APP_CHECK_BATTERY) CheckBatteryFreshness();
                return IntPtr.Zero;
            }

            if (msg == WinApi.WM_POWERBROADCAST)
            {
                int powerEvent = wParam.ToInt32();
                if (powerEvent == WinApi.PBT_APMSUSPEND ||
                    powerEvent == WinApi.PBT_APMRESUMECRITICAL ||
                    powerEvent == WinApi.PBT_APMRESUMEAUTOMATIC ||
                    powerEvent == WinApi.PBT_APMRESUMESUSPEND)
                {
                    HandlePowerBroadcast(powerEvent);
                    return (IntPtr)1;
                }
            }
            else if (msg == WM_DEVICECHANGE)
            {
                TriggerAsyncHardwareRefresh();
            }
            else if (msg == WinApi.WM_TIMER && wParam == (IntPtr)HardwareRefreshTimerId)
            {
                TriggerAsyncHardwareRefresh(checkBatteryFreshness: true);
                return IntPtr.Zero;
            }
            else if (msg >= WM_APP_DEVICE && msg <= 0x7FFC && (msg - WM_APP_DEVICE) % 4 == 0)
            {
                ProcessMonitorMessage(msg, wParam.ToInt64(), lParam.ToInt64());
                return IntPtr.Zero;
            }

            return WinApi.DefWindowProc(hWnd, msg, wParam, lParam);
        }

        private void ProcessMonitorMessage(uint message, long wp, long lp)
        {
            int stage = 0;
            lock (_stateLock)
            {
                if (_disposed || _isSystemSuspended || message != _monitorMessage) return;

                // Report ID 3 starts with 0x47. A zero wParam signals wireless sleep or power-off.
                byte header = (byte)(wp & 0xFF);
                byte packetType = (byte)((wp >> 8) & 0xFF);
                byte dataLow = (byte)(lp & 0xFF);
                byte dataHigh = (byte)((lp >> 8) & 0xFF);

                if (wp == 0)
                {
                    if (_isWired) return;
                    _isConnected = false;
                    _isCharging = false;
                    ResetBatterySessionLocked();
                }
                else if (header == 0x47)
                {
                    if (packetType == 0x40 && dataHigh > 100)
                    {
                        _pendingLowBattery = false;
                        return;
                    }

                    _hasConfirmedActivity = true;
                    _isConnected = true;

                    if (packetType == 0x40)
                    {
                        int battery = dataHigh;
                        bool charging = _isWired || dataLow == 2 || dataLow == 3;
                        bool suddenDrop = !charging && _lastConfirmedBattery >= 40 &&
                            battery <= 25 && _lastConfirmedBattery - battery >= 25;

                        if (suddenDrop && !_pendingLowBattery)
                        {
                            _pendingLowBattery = true;
                            return;
                        }

                        _pendingLowBattery = false;
                        _lastBatteryTick = _batteryClock();
                        _lastConfirmedBattery = battery;
                        _currentBattery = battery;
                        _isCharging = charging;
                    }
                    else if (packetType == 0x10)
                    {
                        stage = dataLow;
                    }
                }
                else
                {
                    return;
                }

                if (wp == 0 || packetType == 0x40 || !_lastReportedConnected)
                    QueueBatteryUpdateLocked();
            }

            PublishBatteryUpdates();
            if (stage >= 1 && stage <= 6) RaiseDpiStageChanged(stage);
        }

        internal void CheckBatteryFreshness()
        {
            lock (_stateLock)
            {
                if (_disposed || _isSystemSuspended || !_isConnected || !_hasConfirmedActivity ||
                    _lastConfirmedBattery < 0 || _currentBattery == StaleBattery ||
                    _batteryClock() - _lastBatteryTick < BatteryFreshnessMs) return;

                _currentBattery = StaleBattery;
                if (!_isWired) _isCharging = false;
                QueueBatteryUpdateLocked();
            }
            PublishBatteryUpdates();
        }

        private void QueueBatteryUpdateLocked()
        {
            int percentage = _isConnected ? _currentBattery : -1;
            if (percentage == _lastReportedBattery && _isCharging == _lastReportedCharging &&
                _isConnected == _lastReportedConnected && _isWired == _lastReportedWired) return;

            _lastReportedBattery = percentage;
            _lastReportedCharging = _isCharging;
            _lastReportedConnected = _isConnected;
            _lastReportedWired = _isWired;
            _batteryUpdates.Enqueue((percentage, _isCharging, _isConnected, _isWired));
        }

        private void PublishBatteryUpdates()
        {
            lock (_stateLock)
            {
                if (_publishingBatteryUpdates) return;
                _publishingBatteryUpdates = true;
            }
            while (true)
            {
                (int percentage, bool charging, bool connected, bool wired) next;
                lock (_stateLock)
                {
                    if (_batteryUpdates.Count == 0)
                    {
                        _publishingBatteryUpdates = false;
                        return;
                    }
                    next = _batteryUpdates.Dequeue();
                }
                RaiseBatteryUpdated(next.percentage, next.charging, next.connected, next.wired);
            }
        }

        private void RaiseDpiStageChanged(int stage)
        {
            var handler = DpiStageChanged;
            if (handler == null) return;

            foreach (Action<int> subscriber in handler.GetInvocationList())
            {
                try
                {
                    subscriber(stage);
                }
                catch { }
            }
        }

        private void RaiseBatteryUpdated(int percentage, bool isCharging, bool isConnected, bool isWired)
        {
            var handler = BatteryUpdated;
            if (handler == null) return;

            foreach (Action<int, bool, bool, bool> subscriber in handler.GetInvocationList())
            {
                try
                {
                    subscriber(percentage, isCharging, isConnected, isWired);
                }
                catch { }
            }
        }

        #region SetupAPI Device Enumeration

        [DllImport("hid.dll")]
        private static extern void HidD_GetHidGuid(out Guid hidGuid);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData, IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVICE_INTERFACE_DATA
        {
            public uint cbSize;
            public Guid interfaceClassGuid;
            public uint flags;
            public IntPtr reserved;
        }

        private static (bool hasWired, bool hasWireless)? DetectPnpDevices()
        {
            const int ErrorInsufficientBuffer = 122;
            const int ErrorNoMoreItems = 259;
            bool wired = false;
            bool wireless = false;

            HidD_GetHidGuid(out Guid hidGuid);
            IntPtr hDevInfo = SetupDiGetClassDevsW(ref hidGuid, null, IntPtr.Zero, 0x12); // DIGCF_PRESENT | DIGCF_DEVICEINTERFACE
            if (hDevInfo == IntPtr.Zero || hDevInfo == WinApi.INVALID_HANDLE_VALUE)
                return null;

            try
            {
                var ifData = new SP_DEVICE_INTERFACE_DATA
                {
                    cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>()
                };

                for (uint index = 0; ; index++)
                {
                    if (!SetupDiEnumDeviceInterfaces(hDevInfo, IntPtr.Zero, ref hidGuid, index, ref ifData))
                        return Marshal.GetLastWin32Error() == ErrorNoMoreItems ? (wired, wireless) : null;

                    SetupDiGetDeviceInterfaceDetailW(hDevInfo, ref ifData, IntPtr.Zero, 0, out uint requiredSize, IntPtr.Zero);
                    if (requiredSize == 0 || Marshal.GetLastWin32Error() != ErrorInsufficientBuffer)
                        return null;

                    IntPtr pDetail = Marshal.AllocHGlobal(checked((int)requiredSize));
                    try
                    {
                        // SP_DEVICE_INTERFACE_DETAIL_DATA_W has different header sizes on x86 and x64.
                        Marshal.WriteInt32(pDetail, IntPtr.Size == 8 ? 8 : 6);
                        if (!SetupDiGetDeviceInterfaceDetailW(hDevInfo, ref ifData, pDetail, requiredSize, out _, IntPtr.Zero))
                            return null;

                        string path = Marshal.PtrToStringUni(IntPtr.Add(pDetail, 4)) ?? "";
                        if (!path.Contains("vid_1d57", StringComparison.OrdinalIgnoreCase)) continue;
                        wired |= path.Contains("pid_2015", StringComparison.OrdinalIgnoreCase);
                        wireless |= path.Contains("pid_fa60", StringComparison.OrdinalIgnoreCase);
                        if (wired && wireless) return (wired, wireless);
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(pDetail);
                    }
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(hDevInfo);
            }
        }

        #endregion

        #region Hardware Feature Commands (DPI & Sensor Settings)

        /// <summary>
        /// Sensor calibration register lookup table extracted directly from IO Nova SE original driver (Mouse.exe at 0x41C448).
        /// Contains 220 8-bit calibration registers corresponding to DPI steps from 50 DPI (step 1) up to 11 000 DPI (step 220).
        /// </summary>
        public static readonly byte[] DpiRegisterTable = new byte[220]
        {
            0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x08, 0x09, 0x0A, 0x0B, 0x0C, 0x0E, 0x0F, 0x10, 0x11, 0x12,
            0x13, 0x15, 0x16, 0x17, 0x18, 0x19, 0x1B, 0x1C, 0x1D, 0x1E, 0x1F, 0x20, 0x22, 0x23, 0x24, 0x25,
            0x26, 0x27, 0x29, 0x2A, 0x2B, 0x2C, 0x2D, 0x2F, 0x30, 0x31, 0x32, 0x33, 0x34, 0x36, 0x37, 0x38,
            0x39, 0x3A, 0x3B, 0x3D, 0x3E, 0x3F, 0x40, 0x41, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x4A, 0x4B,
            0x4C, 0x4D, 0x4E, 0x4F, 0x51, 0x52, 0x53, 0x54, 0x55, 0x57, 0x58, 0x59, 0x5A, 0x5B, 0x5C, 0x5E,
            0x5F, 0x60, 0x61, 0x62, 0x63, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6B, 0x6C, 0x6D, 0x6E, 0x6F, 0x70,
            0x72, 0x73, 0x74, 0x75, 0x76, 0x77, 0x79, 0x7A, 0x7B, 0x7C, 0x7D, 0x7F, 0x80, 0x81, 0x82, 0x83,
            0x84, 0x86, 0x87, 0x88, 0x89, 0x8A, 0x8B, 0x8D, 0x8E, 0x8F, 0x90, 0x91, 0x93, 0x94, 0x95, 0x96,
            0x97, 0x98, 0x9A, 0x9B, 0x9C, 0x9D, 0x9E, 0x9F, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0xA7, 0xA8, 0xA9,
            0xAA, 0xAB, 0xAC, 0xAE, 0xAF, 0xB0, 0xB1, 0xB2, 0xB3, 0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBB, 0xBC,
            0xBD, 0xBE, 0xBF, 0xC0, 0xC2, 0xC3, 0xC4, 0xC5, 0xC6, 0xC7, 0xC9, 0xCA, 0xCB, 0xCC, 0xCD, 0xCF,
            0xD0, 0xD1, 0xD2, 0xD3, 0xD4, 0xD6, 0xD7, 0xD8, 0xD9, 0xDA, 0xDB, 0xDD, 0xDE, 0xDF, 0xE0, 0xE1,
            0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xE8, 0xEA, 0xEB, 0x76, 0x77, 0x79, 0x7A, 0x7B, 0x7C, 0x7D, 0x7F,
            0x80, 0x81, 0x82, 0x83, 0x84, 0x86, 0x87, 0x88, 0x89, 0x8A, 0x8B, 0x8D
        };

        internal static (byte r, byte g, byte b) GetStageColorRgb(AppSettings? settings, int stageIndex)
        {
            if (settings?.SensorDpiColors != null && stageIndex < settings.SensorDpiColors.Length)
            {
                string hex = settings.SensorDpiColors[stageIndex]?.TrimStart('#') ?? "";
                if (hex.Length == 6 &&
                    byte.TryParse(hex.Substring(0, 2), System.Globalization.NumberStyles.HexNumber, null, out byte r) &&
                    byte.TryParse(hex.Substring(2, 2), System.Globalization.NumberStyles.HexNumber, null, out byte g) &&
                    byte.TryParse(hex.Substring(4, 2), System.Globalization.NumberStyles.HexNumber, null, out byte b))
                {
                    return (r, g, b);
                }
            }

            return stageIndex switch
            {
                0 => (0xFF, 0xFF, 0x00), // Stage 1: Yellow (#FFFF00)
                1 => (0xFF, 0x00, 0x00), // Stage 2: Red (#FF0000)
                2 => (0x00, 0xFF, 0x00), // Stage 3: Green (#00FF00)
                3 => (0x00, 0x00, 0xFF), // Stage 4: Blue (#0000FF)
                4 => (0x00, 0xFF, 0xFF), // Stage 5: Cyan (#00FFFF)
                5 => (0xFF, 0x00, 0xFF), // Stage 6: Magenta/Purple (#FF00FF)
                6 => (0xFF, 0x80, 0x00), // Stage 7: Orange
                7 => (0xFF, 0xFF, 0xFF), // Stage 8: White
                _ => (0xFF, 0xFF, 0xFF)
            };
        }

        internal static byte[] BuildSensorReport(AppSettings settings)
        {
            byte[] report = new byte[56];
            report[0] = 0x04; // Report ID 4
            report[1] = 0x38; // Length 56 (0x38 bytes)
            report[2] = 0x01;

            // Byte 3: Angle Snapping (0 = Off, 1 = On) per OEM driver Mouse.exe at 0x4141d5
            report[3] = (byte)(settings?.SensorAngleSnapping == true ? 1 : 0);
            // Byte 4: Ripple Control (0 = Off, 1 = On) per OEM driver Mouse.exe at 0x4141df
            report[4] = (byte)(settings?.SensorRippleControl == true ? 1 : 0);
            report[5] = 0x3F; // stages 1-6 enabled mask (0b00111111)
            report[6] = 0x00;
            report[7] = 0x00;

            // Stages 1-6 DPI values translated via PAW3311 register calibration table
            int[] dpiStages = settings?.SensorDpiStages ?? new int[] { 400, 800, 1600, 3200, 6400, 12000 };
            for (int i = 0; i < 8; i++)
            {
                if (i < 6 && i < dpiStages.Length)
                {
                    int dpi = Math.Clamp(dpiStages[i], 50, 12000);
                    int step = dpi <= 10000
                        ? Math.Clamp(dpi / 50, 1, 200)
                        : 200 + Math.Clamp((dpi - 10000 + 50) / 100, 1, 20);
                    byte regVal = DpiRegisterTable[step - 1];
                    report[8 + i] = regVal;
                    report[16 + i] = (byte)(step > 200 ? 1 : 0);
                }
                else
                {
                    report[8 + i] = 0x00;
                    report[16 + i] = 0x00;
                }
            }

            // Byte 24: Active DPI stage (1-based: 1..6) per OEM driver Mouse.exe at 0x4142c8:
            // movzx eax, byte ptr [ecx + 0x934] (0-based stage index)
            // inc al (1-based stage 1..6)
            // mov byte ptr [ebp - 0x58], al (Report byte 24)
            int activeStage = settings != null ? Math.Clamp(settings.SensorActiveDpiStage, 1, 6) : 1;
            report[24] = (byte)activeStage;

            // Bytes 25..48: 8 RGB color sets (3 bytes each * 8 stages = 24 bytes)
            for (int i = 0; i < 8; i++)
            {
                var (r, g, b) = GetStageColorRgb(settings, i);
                report[25 + i * 3] = r;
                report[26 + i * 3] = g;
                report[27 + i * 3] = b;
            }

            report[49] = 0x01;

            // 16-bit word sum checksum over bytes 3..49 (exact match to Mouse.exe 0x4143d0)
            ushort checksum = 0;
            for (int i = 3; i < 50; i++)
            {
                checksum += report[i];
            }
            report[50] = (byte)(checksum >> 8);
            report[51] = (byte)(checksum & 0xFF);

            return report;
        }

        internal static byte[] BuildPollingRateReport(int pollingRate)
        {
            byte interval = pollingRate switch
            {
                125 => 8,
                250 => 4,
                500 => 2,
                _ => 1
            };

            byte[] report = new byte[9];
            report[0] = 0x06; // Report ID 6
            report[1] = 0x09; // Length 9
            report[2] = 0x01;
            report[3] = interval;
            report[4] = (byte)(~interval);

            return report;
        }

        public bool SendFactoryReset(AppSettings? settings = null)
        {
            return SendFactoryResetDetailed(settings) == SensorApplyStatus.Succeeded;
        }

        public SensorApplyStatus SendFactoryResetDetailed(AppSettings? settings = null) =>
            SendConfiguration((settings ?? new AppSettings()).CreateSensorSnapshot(), factoryReset: true);

        public bool SendActiveDpiStage(int stage, AppSettings? settings = null)
        {
            if (stage < 1 || stage > 6) return false;
            var snapshot = (settings ?? new AppSettings()).CreateSensorSnapshot();
            snapshot.SensorActiveDpiStage = stage;
            return SendConfiguration(snapshot, factoryReset: false) == SensorApplyStatus.Succeeded;
        }

        public bool SendSensorConfiguration(AppSettings settings)
        {
            return SendSensorConfigurationDetailed(settings) == SensorApplyStatus.Succeeded;
        }

        public SensorApplyStatus SendSensorConfigurationDetailed(AppSettings settings) =>
            settings == null ? SensorApplyStatus.FailedBeforeWrite
                : SendConfiguration(settings.CreateSensorSnapshot(), factoryReset: false);

        private SensorApplyStatus SendConfiguration(AppSettings snapshot, bool factoryReset)
        {
            lock (_featureLock)
            {
                if (_disposed || _setFeature == null || _openFeature == null || _closeFeature == null)
                    return SensorApplyStatus.FailedBeforeWrite;
                bool opened = false;
                var failure = SensorApplyStatus.FailedBeforeWrite;
                bool wired;
                lock (_stateLock) { wired = _isWired; }
                int pid = wired ? 0x2015 : 0xFA60;
                try
                {
                    _setVidPid?.Invoke(0x1D57, pid);
                    opened = _openFeature() != 0;
                    if (!opened) return failure;

                    if (factoryReset)
                    {
                        byte[] resetReport = { 0x0C, 0x0A, 0x01, 0xFE, 0x01, 0xFE, 0, 0, 0, 0 };
                        if (!SendFeatureReport(resetReport)) return failure;
                        failure = SensorApplyStatus.PartialFailure;
                        Thread.Sleep(500);
                    }

                    if (!SendFeatureReport(BuildSensorReport(snapshot))) return failure;
                    failure = SensorApplyStatus.PartialFailure;
                    // The MCU needs time to commit each report before the next command.
                    Thread.Sleep(300);
                    if (!SendFeatureReport(BuildPollingRateReport(snapshot.SensorPollingRate))) return failure;
                    Thread.Sleep(factoryReset ? 200 : 150);
                    return SensorApplyStatus.Succeeded;
                }
                catch
                {
                    return failure;
                }
                finally
                {
                    if (opened)
                    {
                        try { _closeFeature(); } catch { }
                        if (!_disposed && _hWnd != IntPtr.Zero)
                            WinApi.PostMessage(_hWnd, WM_APP_REOPEN_MONITOR, (IntPtr)0x1D57, (IntPtr)pid);
                    }
                }
            }
        }

        private bool SendFeatureReport(byte[] report)
        {
            IntPtr buffer = Marshal.AllocHGlobal(report.Length);
            try
            {
                Marshal.Copy(report, 0, buffer, report.Length);
                return _setFeature!(buffer, report.Length) != 0;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        #endregion

        public void Dispose()
        {
            if (Thread.CurrentThread == _pumpThread)
            {
                ThreadPool.QueueUserWorkItem(_ => Dispose());
                return;
            }

            lock (_disposeLock)
            {
                if (_disposed) return;
                _disposed = true;

                _running = false;
                IntPtr window = Volatile.Read(ref _hWnd);
                if (window != IntPtr.Zero)
                    WinApi.PostMessage(window, WinApi.WM_QUIT, IntPtr.Zero, IntPtr.Zero);

                // A feature call may already be inside the DLL.
                if (!Monitor.TryEnter(_featureLock, 2000)) return;
                try
                {
                    if (_hWnd != IntPtr.Zero)
                        WinApi.PostMessage(_hWnd, WinApi.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
                    _running = false;
                }
                finally
                {
                    Monitor.Exit(_featureLock);
                }

                bool joined = _pumpThread?.Join(2000) ?? true;
                if (!joined || _monitorOpenAttempted) return;

                _setVidPid = null;
                _openMonitor = null;
                _closeMonitor = null;
                _openFeature = null;
                _closeFeature = null;
                _setFeature = null;
                if (_hDll != IntPtr.Zero)
                {
                    WinApi.FreeLibrary(_hDll);
                    _hDll = IntPtr.Zero;
                }
            }
        }
    }
}
