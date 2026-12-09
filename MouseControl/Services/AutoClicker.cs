using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using MouseControl.Models;
using MouseControl.Native;

namespace MouseControl.Services
{
    /// <summary>
    /// High-performance low-latency auto clicker with hardware mouse and keyboard hooks.
    /// Thread-safe click worker with deterministic mouse button release guarantees.
    /// </summary>
    public class AutoClicker : IDisposable
    {
        private readonly AppSettings _settings;
        private readonly Action _saveSettings;
        private readonly Action<uint> _sendMouseEvent;
        private readonly bool _usesNativeMouseEvents;
        private readonly Func<int, bool> _isKeyDown;
        private readonly Func<long> _timestamp;
        private readonly object _saveLock = new();
        private Thread? _clickThread;
        private Thread? _hookThread;

        private volatile bool _running = false;
        private volatile bool _isClicking = false;
        private volatile bool _toggleState = false;

        private volatile bool _physicalLmbDown = false;
        private volatile bool _physicalRmbDown = false;
        private volatile bool _physicalTriggerDown = false;
        private volatile bool _isButtonDown = false;
        private long _lastPhysicalTriggerDownTick;
        private long _lastSyntheticLmbUpTick = long.MinValue;

        // Debounce & Click Counter tracking
        private long _lastPhysicalLmbDownTick = 0;
        private long _lastPhysicalLmbUpTick = 0;
        private long _lastPhysicalRmbDownTick = 0;
        private long _lastPhysicalRmbUpTick = 0;
        private bool _lmbDownSuppressed = false;
        private bool _rmbDownSuppressed = false;
        private long _lastLmbSuppressedTick = 0;
        private long _lastRmbSuppressedTick = 0;
        private readonly AutoResetEvent _wakeEvent = new(false);

        private long _totalLmbClicks = 0;
        private long _totalRmbClicks = 0;
        private long _sessionLmbClicks = 0;
        private long _sessionRmbClicks = 0;

        private int _dirtyClicks = 0;
        private int _dispatchPending = 0;
        private long _clicksVersion;
        private readonly object _hookLock = new();

        private readonly WaitCallback _dispatchClicksCallback;
        private readonly WaitCallback _saveClicksCallback;

        private IntPtr _mouseHook = IntPtr.Zero;
        private volatile bool _mouseHookNeedsReset;
        private long _injectedLmbEventsSeen;
        private long _lastInjectedLmbEventsSeen;
        private int _clicksWithoutHookEvents;
        private IntPtr _kbdHook = IntPtr.Zero;
        private volatile uint _hookThreadNativeId = 0;
        private WinApi.LowLevelProc? _mouseProc;
        private WinApi.LowLevelProc? _kbdProc;

        private bool _timerPeriodActive = false;
        private readonly object _disposeLock = new();
        private bool _disposed = false;

        public event Action<bool>? StateChanged;
        public event Action? ClickPerformed;
        public event Action<long, long, long, long>? ClicksChanged; // totalLmb, totalRmb, sessionLmb, sessionRmb

        public long TotalLmbClicks => Interlocked.Read(ref _totalLmbClicks);
        public long TotalRmbClicks => Interlocked.Read(ref _totalRmbClicks);
        public long SessionLmbClicks => Interlocked.Read(ref _sessionLmbClicks);
        public long SessionRmbClicks => Interlocked.Read(ref _sessionRmbClicks);
        public long TotalAllClicks => TotalLmbClicks + TotalRmbClicks;
        public long SessionAllClicks => SessionLmbClicks + SessionRmbClicks;

        public bool IsClicking
        {
            get => _isClicking;
            private set
            {
                if (_isClicking != value)
                {
                    _isClicking = value;
                    try
                    {
                        StateChanged?.Invoke(_isClicking);
                    }
                    catch { }
                }
            }
        }

        public AutoClicker(AppSettings settings)
            : this(settings, () => settings.Save())
        {
        }

        internal AutoClicker(AppSettings settings, Action saveSettings, Action<uint>? sendMouseEvent = null,
            Func<int, bool>? isKeyDown = null, Func<long>? timestamp = null)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _saveSettings = saveSettings ?? throw new ArgumentNullException(nameof(saveSettings));
            _usesNativeMouseEvents = sendMouseEvent == null;
            _sendMouseEvent = sendMouseEvent ??
                (flags => WinApi.mouse_event(flags, 0, 0, 0, UIntPtr.Zero));
            _isKeyDown = isKeyDown ?? (vk => (WinApi.GetAsyncKeyState(vk) & 0x8000) != 0);
            _timestamp = timestamp ?? Stopwatch.GetTimestamp;
            _totalLmbClicks = _settings.TotalLmbClicks;
            _totalRmbClicks = _settings.TotalRmbClicks;

            _dispatchClicksCallback = _ => PublishClicks();

            _saveClicksCallback = _ => FlushClicksToSettings();
        }

        private void SetTimerPeriod(bool enable)
        {
            if (!_usesNativeMouseEvents) return;
            if (enable && !_timerPeriodActive)
            {
                if (WinApi.TimeBeginPeriod(1) == 0)
                    _timerPeriodActive = true;
            }
            else if (!enable && _timerPeriodActive)
            {
                WinApi.TimeEndPeriod(1);
                _timerPeriodActive = false;
            }
        }

        public void ResetSessionClicks()
        {
            Interlocked.Exchange(ref _sessionLmbClicks, 0);
            Interlocked.Exchange(ref _sessionRmbClicks, 0);
            ScheduleClicksDispatch();
        }

        public void FlushClicksToSettings()
        {
            lock (_saveLock)
            {
                try
                {
                    _settings.TotalLmbClicks = Interlocked.Read(ref _totalLmbClicks);
                    _settings.TotalRmbClicks = Interlocked.Read(ref _totalRmbClicks);
                    _saveSettings();
                }
                catch { }
            }
        }

        private const uint WM_UPDATE_HOOKS = WinApi.WM_APP + 101;

        public void UpdateHookState()
        {
            lock (_disposeLock)
            {
                if (_disposed) return;
                _physicalTriggerDown = false;
                _toggleState = false;
                _wakeEvent.Set();
                PostHookMessage(WM_UPDATE_HOOKS);
            }
        }

        private bool PostHookMessage(uint message)
        {
            uint threadId = _hookThreadNativeId;
            return threadId != 0 && WinApi.PostThreadMessage(threadId, message, UIntPtr.Zero, IntPtr.Zero);
        }

        public void Start()
        {
            lock (_disposeLock)
            {
                if (_running || _disposed) return;

                _running = true;

                if (_usesNativeMouseEvents)
                {
                    _hookThread = new Thread(HookThreadWorker)
                    {
                        IsBackground = true,
                        Priority = ThreadPriority.Highest,
                        Name = "AutoClicker_HookThread"
                    };
                    _hookThread.Start();
                }

                _clickThread = new Thread(ClickerLoop)
                {
                    IsBackground = true,
                    Priority = ThreadPriority.AboveNormal,
                    Name = "AutoClicker_ClickThread"
                };
                _clickThread.Start();
            }
        }

        private void HookThreadWorker()
        {
            try
            {
                WinApi.PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
                _hookThreadNativeId = WinApi.GetCurrentThreadId();
                _mouseProc = MouseHookCallback;
                _kbdProc = KeyboardHookCallback;

                UpdateHooksInternal();

                while (_running && WinApi.GetMessage(out WinApi.MSG msg, IntPtr.Zero, 0, 0) > 0)
                {
                    if (msg.message == WM_UPDATE_HOOKS)
                    {
                        UpdateHooksInternal();
                        continue;
                    }

                    WinApi.TranslateMessage(ref msg);
                    WinApi.DispatchMessage(ref msg);
                }
            }
            catch { }
            finally
            {
                UnhookHandles();
                _hookThreadNativeId = 0;
                _wakeEvent.Set();
            }
        }

        internal bool NeedsKeyboardHook => _settings.ClickerEnabled &&
            (_settings.ClickerTriggerVk is not (WinApi.VK_MBUTTON or WinApi.VK_XBUTTON1 or WinApi.VK_XBUTTON2) ||
             _settings.ClickerMode == "Toggle");

        private void UpdateHooksInternal()
        {
            lock (_hookLock)
            {
                if (!_running)
                {
                    UnhookHandles();
                    return;
                }

                IntPtr hMod = WinApi.GetModuleHandle(null);

                if (_mouseHookNeedsReset)
                {
                    IntPtr oldHook = Interlocked.Exchange(ref _mouseHook, IntPtr.Zero);
                    _mouseHookNeedsReset = false;
                    if (oldHook != IntPtr.Zero)
                        WinApi.UnhookWindowsHookEx(oldHook);
                }
                if (_mouseHook == IntPtr.Zero && _mouseProc != null)
                {
                    Volatile.Write(ref _mouseHook, WinApi.SetWindowsHookEx(WinApi.WH_MOUSE_LL, _mouseProc, hMod, 0));
                }
                if (NeedsKeyboardHook)
                {
                    if (_kbdHook == IntPtr.Zero && _kbdProc != null)
                    {
                        _kbdHook = WinApi.SetWindowsHookEx(WinApi.WH_KEYBOARD_LL, _kbdProc, hMod, 0);
                    }
                }
                else
                {
                    if (_kbdHook != IntPtr.Zero)
                    {
                        WinApi.UnhookWindowsHookEx(_kbdHook);
                        _kbdHook = IntPtr.Zero;
                    }
                }
            }
        }

        private void UnhookHandles()
        {
            lock (_hookLock)
            {
                if (_mouseHook != IntPtr.Zero)
                {
                    WinApi.UnhookWindowsHookEx(_mouseHook);
                    Volatile.Write(ref _mouseHook, IntPtr.Zero);
                }
                if (_kbdHook != IntPtr.Zero)
                {
                    WinApi.UnhookWindowsHookEx(_kbdHook);
                    _kbdHook = IntPtr.Zero;
                }
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining | System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            // Fast-path: bypass non-button messages immediately to eliminate 1000Hz polling overhead.
            uint msg = (uint)wParam;
            if (msg != WinApi.WM_LBUTTONDOWN && msg != WinApi.WM_LBUTTONUP &&
                msg != WinApi.WM_RBUTTONDOWN && msg != WinApi.WM_RBUTTONUP &&
                msg != WinApi.WM_MBUTTONDOWN && msg != WinApi.WM_MBUTTONUP &&
                msg != WinApi.WM_XBUTTONDOWN && msg != WinApi.WM_XBUTTONUP)
            {
                return WinApi.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
            }

            if (nCode >= 0)
            {
                // MSLLHOOKSTRUCT: flags at offset 12
                uint flags = (uint)Marshal.ReadInt32(lParam, 12);
                bool isPhysical = (flags & WinApi.LLMHF_INJECTED) == 0;

                if (!isPhysical)
                {
                    if (msg is WinApi.WM_LBUTTONDOWN or WinApi.WM_LBUTTONUP)
                        Interlocked.Increment(ref _injectedLmbEventsSeen);
                }
                else
                {
                    long now = _timestamp();

                    if (msg == WinApi.WM_LBUTTONDOWN)
                    {
                        if (_settings.DebounceEnabled && !_physicalLmbDown)
                        {
                            int debounceThreshold = Math.Clamp(_settings.DebounceMs, 5, 40);
                            double diffUp = ElapsedMilliseconds(_lastPhysicalLmbUpTick, now);
                            double lastHoldDuration = ElapsedMilliseconds(_lastPhysicalLmbDownTick, _lastPhysicalLmbUpTick);

                            // Подавляем только быстрый после-отпускной дребезг (bounce), не трогая восстановление после долгого зажима (drag/spray > 80ms)
                            if (_lastPhysicalLmbUpTick > 0 && diffUp < debounceThreshold && lastHoldDuration >= 0 && lastHoldDuration < 80)
                            {
                                _lmbDownSuppressed = true;
                                _lastLmbSuppressedTick = now;
                                return (IntPtr)1;
                            }
                        }

                        _lmbDownSuppressed = false;
                        Volatile.Write(ref _lastPhysicalLmbDownTick, now);
                        _physicalLmbDown = true;
                        _wakeEvent.Set();

                        Interlocked.Increment(ref _totalLmbClicks);
                        Interlocked.Increment(ref _sessionLmbClicks);
                        RecordPhysicalClick();
                    }
                    else if (msg == WinApi.WM_LBUTTONUP)
                    {
                        if (_lmbDownSuppressed)
                        {
                            _lmbDownSuppressed = false;
                            double diffSuppressed = ElapsedMilliseconds(_lastLmbSuppressedTick, now);
                            int debounceThreshold = Math.Clamp(_settings.DebounceMs, 5, 40);

                            // Блокируем только парный UP от подавленного фантомного клика (дребезг в пределах threshold * 2).
                            // Финальный UP от реального зажатия кнопки пропускаем дальше в Windows.
                            if (diffSuppressed < debounceThreshold * 2)
                            {
                                return (IntPtr)1;
                            }
                        }
                        _lastPhysicalLmbUpTick = now;
                        _physicalLmbDown = false;
                        _wakeEvent.Set();
                    }
                    else if (msg == WinApi.WM_RBUTTONDOWN)
                    {
                        if (_settings.DebounceEnabled && !_physicalRmbDown)
                        {
                            int debounceThreshold = Math.Clamp(_settings.DebounceMs, 5, 40);
                            double diffUp = ElapsedMilliseconds(_lastPhysicalRmbUpTick, now);
                            double lastHoldDuration = ElapsedMilliseconds(_lastPhysicalRmbDownTick, _lastPhysicalRmbUpTick);

                            // Подавляем только быстрый после-отпускной дребезг (bounce), не трогая восстановление после долгого зажима (drag/spray > 80ms)
                            if (_lastPhysicalRmbUpTick > 0 && diffUp < debounceThreshold && lastHoldDuration >= 0 && lastHoldDuration < 80)
                            {
                                _rmbDownSuppressed = true;
                                _lastRmbSuppressedTick = now;
                                return (IntPtr)1;
                            }
                        }

                        _rmbDownSuppressed = false;
                        _lastPhysicalRmbDownTick = now;
                        _physicalRmbDown = true;

                        Interlocked.Increment(ref _totalRmbClicks);
                        Interlocked.Increment(ref _sessionRmbClicks);
                        RecordPhysicalClick();
                    }
                    else if (msg == WinApi.WM_RBUTTONUP)
                    {
                        if (_rmbDownSuppressed)
                        {
                            _rmbDownSuppressed = false;
                            double diffSuppressed = ElapsedMilliseconds(_lastRmbSuppressedTick, now);
                            int debounceThreshold = Math.Clamp(_settings.DebounceMs, 5, 40);

                            // Блокируем только парный UP от подавленного фантомного клика (дребезг в пределах threshold * 2).
                            // Финальный UP от реального зажатия кнопки пропускаем дальше в Windows.
                            if (diffSuppressed < debounceThreshold * 2)
                            {
                                return (IntPtr)1;
                            }
                        }
                        _lastPhysicalRmbUpTick = now;
                        _physicalRmbDown = false;
                    }
                    else if (msg == WinApi.WM_MBUTTONDOWN || msg == WinApi.WM_MBUTTONUP)
                    {
                        if (_settings.ClickerEnabled && _settings.ClickerTriggerVk == WinApi.VK_MBUTTON)
                        {
                            UpdatePhysicalTrigger(msg == WinApi.WM_MBUTTONDOWN, now);
                        }
                    }
                    else if (msg == WinApi.WM_XBUTTONDOWN || msg == WinApi.WM_XBUTTONUP)
                    {
                        if (_settings.ClickerEnabled)
                        {
                            uint mouseData = (uint)Marshal.ReadInt32(lParam, 8);
                            int xbutton = (int)((mouseData >> 16) & 0xFFFF);
                            int vk = xbutton == 1 ? WinApi.VK_XBUTTON1 : (xbutton == 2 ? WinApi.VK_XBUTTON2 : 0);
                            if (vk != 0 && vk == _settings.ClickerTriggerVk)
                            {
                                UpdatePhysicalTrigger(msg == WinApi.WM_XBUTTONDOWN, now);
                            }
                        }
                    }
                }
            }

            return WinApi.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        private void ScheduleClicksDispatch()
        {
            Interlocked.Increment(ref _clicksVersion);
            if (Interlocked.CompareExchange(ref _dispatchPending, 1, 0) == 0)
                ThreadPool.QueueUserWorkItem(_dispatchClicksCallback);
        }

        private void PublishClicks()
        {
            long publishedVersion;
            do
            {
                publishedVersion = Volatile.Read(ref _clicksVersion);
                try
                {
                    ClicksChanged?.Invoke(TotalLmbClicks, TotalRmbClicks, SessionLmbClicks, SessionRmbClicks);
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref _dispatchPending, 0);
                }
            }
            while (publishedVersion != Volatile.Read(ref _clicksVersion) &&
                   Interlocked.CompareExchange(ref _dispatchPending, 1, 0) == 0);
        }

        private void RecordPhysicalClick()
        {
            ScheduleClicksDispatch();
            int dirty = Interlocked.Increment(ref _dirtyClicks);
            if (dirty >= 50)
            {
                Interlocked.Exchange(ref _dirtyClicks, 0);
                ThreadPool.QueueUserWorkItem(_saveClicksCallback);
            }
        }

        private static double ElapsedMilliseconds(long start, long end) =>
            (end - start) * (1000.0 / Stopwatch.Frequency);

        private void UpdatePhysicalTrigger(bool isDown, long now)
        {
            if (isDown)
            {
                if (_physicalTriggerDown) return;
                Volatile.Write(ref _lastPhysicalTriggerDownTick, now);
                _physicalTriggerDown = true;
                if (_settings.ClickerMode == "Toggle")
                    _toggleState = !_toggleState;
            }
            else
            {
                _physicalTriggerDown = false;
            }
            _wakeEvent.Set();
        }

        internal bool IsTriggerKeyMatch(uint vkCode)
        {
            int targetVk = _settings.ClickerTriggerVk;
            if (targetVk == 0) return false;
            if (vkCode == (uint)targetVk) return true;

            // Map generic VK_SHIFT (0x10) <-> VK_LSHIFT (0xA0) / VK_RSHIFT (0xA1)
            if (targetVk == 0x10 || targetVk == 0xA0 || targetVk == 0xA1)
                return vkCode == 0x10 || vkCode == 0xA0 || vkCode == 0xA1;

            // Map generic VK_CONTROL (0x11) <-> VK_LCONTROL (0xA2) / VK_RCONTROL (0xA3)
            if (targetVk == 0x11 || targetVk == 0xA2 || targetVk == 0xA3)
                return vkCode == 0x11 || vkCode == 0xA2 || vkCode == 0xA3;

            // Map generic VK_MENU / Alt (0x12) <-> VK_LMENU (0xA4) / VK_RMENU (0xA5)
            if (targetVk == 0x12 || targetVk == 0xA4 || targetVk == 0xA5)
                return vkCode == 0x12 || vkCode == 0xA4 || vkCode == 0xA5;

            return false;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining | System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            uint msg = (uint)wParam;
            if (msg != WinApi.WM_KEYDOWN && msg != WinApi.WM_KEYUP && msg != WinApi.WM_SYSKEYDOWN && msg != WinApi.WM_SYSKEYUP)
            {
                return WinApi.CallNextHookEx(_kbdHook, nCode, wParam, lParam);
            }

            if (nCode >= 0 && _settings.ClickerEnabled)
            {
                uint vkCode = (uint)Marshal.ReadInt32(lParam, 0); // KBDLLHOOKSTRUCT.vkCode (offset 0)
                uint flags = (uint)Marshal.ReadInt32(lParam, 8);
                if ((flags & WinApi.LLKHF_INJECTED) == 0)
                {
                    bool isDown = msg is WinApi.WM_KEYDOWN or WinApi.WM_SYSKEYDOWN;
                    if (vkCode == WinApi.VK_ESCAPE && isDown && _settings.ClickerMode == "Toggle" && _toggleState)
                    {
                        _toggleState = false;
                        _wakeEvent.Set();
                    }
                    else if (IsTriggerKeyMatch(vkCode))
                    {
                        UpdatePhysicalTrigger(isDown, _timestamp());
                    }
                }
            }
            return WinApi.CallNextHookEx(_kbdHook, nCode, wParam, lParam);
        }

        internal bool ShouldClick()
        {
            if (!_running || !_settings.ClickerEnabled || _mouseHookNeedsReset ||
                (_usesNativeMouseEvents && Volatile.Read(ref _mouseHook) == IntPtr.Zero))
                return false;

            if (_physicalTriggerDown && !_isKeyDown(_settings.ClickerTriggerVk) &&
                ElapsedMilliseconds(Volatile.Read(ref _lastPhysicalTriggerDownTick), _timestamp()) > 80)
                _physicalTriggerDown = false;

            if (_physicalLmbDown)
            {
                // A new physical DOWN makes the async state usable again after an injected LEFTUP.
                long downTick = Volatile.Read(ref _lastPhysicalLmbDownTick);
                if (downTick > _lastSyntheticLmbUpTick && !_isKeyDown(WinApi.VK_LBUTTON) &&
                    ElapsedMilliseconds(downTick, _timestamp()) > 80 &&
                    downTick == Volatile.Read(ref _lastPhysicalLmbDownTick))
                    _physicalLmbDown = false;
            }

            return _physicalLmbDown && (_settings.ClickerMode == "Toggle" ? _toggleState : _physicalTriggerDown);
        }

        internal void CheckMouseHookDelivery()
        {
            long seen = Interlocked.Read(ref _injectedLmbEventsSeen);
            if (seen != _lastInjectedLmbEventsSeen)
            {
                _lastInjectedLmbEventsSeen = seen;
                _clicksWithoutHookEvents = 0;
                return;
            }

            if (++_clicksWithoutHookEvents < 5) return;

            _clicksWithoutHookEvents = 0;
            _mouseHookNeedsReset = true;
            _physicalLmbDown = false;
            _physicalTriggerDown = false;
            _toggleState = false;
            EnsureMouseReleased();
            PostHookMessage(WM_UPDATE_HOOKS);
            IsClicking = false;
        }

        private void ClickerLoop()
        {
            var sw = new Stopwatch();
            long nextHookRetry = 0;

            try
            {
                while (_running)
                {
                    if (!ShouldClick())
                    {
                        if (!_settings.ClickerEnabled) _toggleState = false;
                        IsClicking = false;
                        SetTimerPeriod(false);
                        if (_usesNativeMouseEvents &&
                            (_mouseHookNeedsReset || Volatile.Read(ref _mouseHook) == IntPtr.Zero))
                        {
                            long now = Environment.TickCount64;
                            if (now >= nextHookRetry)
                            {
                                PostHookMessage(WM_UPDATE_HOOKS);
                                nextHookRetry = now + 250;
                            }
                        }
                        _wakeEvent.WaitOne(20);
                        continue;
                    }

                    SetTimerPeriod(true);
                    IsClicking = true;

                    int cps = Math.Clamp(_settings.ClickerCps, 1, 60);
                    double intervalMs = 1000.0 / cps;
                    if (_settings.ClickerHumanizer && cps > 3)
                    {
                        double jitterLimit = Math.Min(3.0, intervalMs - 14.0);
                        intervalMs += (Random.Shared.NextDouble() * 2 - 1) * jitterLimit;
                    }

                    int downDurationMs = cps <= 4 ? 25 : Math.Clamp((int)(intervalMs * 0.4), 8, 18);
                    double upDurationMs = intervalMs - downDurationMs;

                    _isButtonDown = true;
                    _sendMouseEvent(WinApi.MOUSEEVENTF_LEFTDOWN);

                    sw.Restart();
                    while (sw.Elapsed.TotalMilliseconds < downDurationMs && _running)
                        Thread.Sleep(1);

                    EnsureMouseReleased();
                    if (_usesNativeMouseEvents && Volatile.Read(ref _mouseHook) != IntPtr.Zero)
                        CheckMouseHookDelivery();

                    try { ClickPerformed?.Invoke(); }
                    catch { }

                    sw.Restart();
                    while (ShouldClick())
                    {
                        double remaining = upDurationMs - sw.Elapsed.TotalMilliseconds;
                        if (remaining <= 0) break;
                        if (remaining > 2)
                            _wakeEvent.WaitOne(Math.Min(20, (int)remaining - 1));
                        else
                            Thread.SpinWait(40);
                    }
                }
            }
            catch { }
            finally
            {
                try { EnsureMouseReleased(); }
                finally
                {
                    IsClicking = false;
                    SetTimerPeriod(false);
                }
            }
        }

        private void EnsureMouseReleased()
        {
            if (_isButtonDown)
            {
                _isButtonDown = false;
                _sendMouseEvent(WinApi.MOUSEEVENTF_LEFTUP);
                _lastSyntheticLmbUpTick = _timestamp();
            }
        }

        public void Dispose()
        {
            if (Thread.CurrentThread == _hookThread || Thread.CurrentThread == _clickThread)
            {
                ThreadPool.QueueUserWorkItem(_ => Dispose());
                return;
            }
            lock (_disposeLock)
            {
                if (_disposed) return;
                _disposed = true;
                _running = false;

                _wakeEvent.Set();
                _toggleState = false;

                var hookDeadline = Stopwatch.StartNew();
                while (_hookThread?.IsAlive == true && !PostHookMessage(WinApi.WM_QUIT))
                {
                    if (hookDeadline.ElapsedMilliseconds >= 1500 || _hookThread.Join(10)) break;
                }

                bool hookJoined = _hookThread?.Join(Math.Max(0, 1500 - (int)hookDeadline.ElapsedMilliseconds)) ?? true;
                bool clickJoined = _clickThread?.Join(1500) ?? true;

                FlushClicksToSettings();
                if (hookJoined && clickJoined) _wakeEvent.Dispose();
            }
        }
    }
}
