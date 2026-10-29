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
        private Thread? _clickThread;
        private Thread? _hookThread;

        private volatile bool _running = false;
        private volatile bool _isClicking = false;
        private volatile bool _toggleState = false;

        private volatile bool _physicalLmbDown = false;
        private volatile bool _physicalRmbDown = false;
        private volatile bool _physicalTriggerDown = false;
        private volatile bool _isButtonDown = false;

        // Debounce & Click Counter tracking
        private long _lastPhysicalLmbDownTick = 0;
        private long _lastPhysicalLmbUpTick = 0;
        private long _lastPhysicalRmbDownTick = 0;
        private long _lastPhysicalRmbUpTick = 0;
        private bool _lmbDownSuppressed = false;
        private bool _rmbDownSuppressed = false;
        private long _lastLmbSuppressedTick = 0;
        private long _lastRmbSuppressedTick = 0;
        private readonly ManualResetEventSlim _wakeEvent = new(false);

        private long _totalLmbClicks = 0;
        private long _totalRmbClicks = 0;
        private long _sessionLmbClicks = 0;
        private long _sessionRmbClicks = 0;

        private int _dirtyClicks = 0;
        private int _dispatchPending = 0;
        private readonly object _hookLock = new();

        private readonly WaitCallback _dispatchClicksCallback;
        private readonly WaitCallback _saveClicksCallback;

        private IntPtr _mouseHook = IntPtr.Zero;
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
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _totalLmbClicks = _settings.TotalLmbClicks;
            _totalRmbClicks = _settings.TotalRmbClicks;

            _dispatchClicksCallback = _ =>
            {
                try
                {
                    ClicksChanged?.Invoke(
                        Interlocked.Read(ref _totalLmbClicks),
                        Interlocked.Read(ref _totalRmbClicks),
                        Interlocked.Read(ref _sessionLmbClicks),
                        Interlocked.Read(ref _sessionRmbClicks));
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref _dispatchPending, 0);
                }
            };

            _saveClicksCallback = _ =>
            {
                try
                {
                    _settings.TotalLmbClicks = Interlocked.Read(ref _totalLmbClicks);
                    _settings.TotalRmbClicks = Interlocked.Read(ref _totalRmbClicks);
                    _settings.Save();
                }
                catch { }
            };
        }

        private void SetTimerPeriod(bool enable)
        {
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
            ClicksChanged?.Invoke(TotalLmbClicks, TotalRmbClicks, 0, 0);
        }

        public void FlushClicksToSettings()
        {
            try
            {
                _settings.TotalLmbClicks = Interlocked.Read(ref _totalLmbClicks);
                _settings.TotalRmbClicks = Interlocked.Read(ref _totalRmbClicks);
                _settings.Save();
            }
            catch { }
        }

        private const uint WM_UPDATE_HOOKS = WinApi.WM_APP + 101;

        public void UpdateHookState()
        {
            _physicalTriggerDown = false;
            _toggleState = false;
            if (_hookThreadNativeId != 0)
            {
                WinApi.PostThreadMessage(_hookThreadNativeId, WM_UPDATE_HOOKS, UIntPtr.Zero, IntPtr.Zero);
            }
        }

        public void Start()
        {
            lock (_disposeLock)
            {
                if (_running || _disposed) return;

                _running = true;

                _hookThread = new Thread(HookThreadWorker)
                {
                    IsBackground = true,
                    Priority = ThreadPriority.Highest,
                    Name = "AutoClicker_HookThread"
                };
                _hookThread.Start();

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
            }
        }

        private void UpdateHooksInternal()
        {
            lock (_hookLock)
            {
                if (!_running)
                {
                    UnhookHandles();
                    return;
                }

                // Mouse hook is needed for AutoClicker OR Debounce
                bool needMouse = _settings.ClickerEnabled || _settings.DebounceEnabled;
                // Keyboard hook is ONLY needed if Clicker is enabled and trigger is not a side or middle mouse button
                bool isMouseTrigger = _settings.ClickerTriggerVk == WinApi.VK_XBUTTON1 || _settings.ClickerTriggerVk == WinApi.VK_XBUTTON2 || _settings.ClickerTriggerVk == WinApi.VK_MBUTTON;
                bool needKbd = _settings.ClickerEnabled && !isMouseTrigger;

                IntPtr hMod = WinApi.GetModuleHandle(null);

                if (needMouse)
                {
                    if (_mouseHook == IntPtr.Zero && _mouseProc != null)
                    {
                        _mouseHook = WinApi.SetWindowsHookEx(WinApi.WH_MOUSE_LL, _mouseProc, hMod, 0);
                    }
                }
                else
                {
                    if (_mouseHook != IntPtr.Zero)
                    {
                        WinApi.UnhookWindowsHookEx(_mouseHook);
                        _mouseHook = IntPtr.Zero;
                    }
                    _physicalLmbDown = false;
                }

                if (needKbd)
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
                    _physicalTriggerDown = false;
                    _toggleState = false;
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
                    _mouseHook = IntPtr.Zero;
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

                if (isPhysical)
                {
                    long now = Environment.TickCount64;

                    if (msg == WinApi.WM_LBUTTONDOWN)
                    {
                        if (_settings.DebounceEnabled && !_physicalLmbDown)
                        {
                            int debounceThreshold = Math.Clamp(_settings.DebounceMs, 4, 30);
                            long diffUp = now - _lastPhysicalLmbUpTick;
                            long lastHoldDuration = _lastPhysicalLmbUpTick - _lastPhysicalLmbDownTick;

                            // Подавляем только быстрый после-отпускной дребезг (bounce), не трогая восстановление после долгого зажима (drag/spray > 80ms)
                            if (_lastPhysicalLmbUpTick > 0 && diffUp < debounceThreshold && lastHoldDuration >= 0 && lastHoldDuration < 80)
                            {
                                _lmbDownSuppressed = true;
                                _lastLmbSuppressedTick = now;
                                return (IntPtr)1;
                            }
                        }

                        _lmbDownSuppressed = false;
                        _lastPhysicalLmbDownTick = now;
                        _physicalLmbDown = true;
                        _wakeEvent.Set();

                        Interlocked.Increment(ref _totalLmbClicks);
                        Interlocked.Increment(ref _sessionLmbClicks);
                        ScheduleClicksDispatch();
                    }
                    else if (msg == WinApi.WM_LBUTTONUP)
                    {
                        if (_lmbDownSuppressed)
                        {
                            _lmbDownSuppressed = false;
                            long diffSuppressed = now - _lastLmbSuppressedTick;
                            int debounceThreshold = Math.Clamp(_settings.DebounceMs, 4, 30);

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
                            int debounceThreshold = Math.Clamp(_settings.DebounceMs, 4, 30);
                            long diffUp = now - _lastPhysicalRmbUpTick;
                            long lastHoldDuration = _lastPhysicalRmbUpTick - _lastPhysicalRmbDownTick;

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
                        ScheduleClicksDispatch();
                    }
                    else if (msg == WinApi.WM_RBUTTONUP)
                    {
                        if (_rmbDownSuppressed)
                        {
                            _rmbDownSuppressed = false;
                            long diffSuppressed = now - _lastRmbSuppressedTick;
                            int debounceThreshold = Math.Clamp(_settings.DebounceMs, 4, 30);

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
                            if (msg == WinApi.WM_MBUTTONDOWN)
                            {
                                if (!_physicalTriggerDown)
                                {
                                    _physicalTriggerDown = true;
                                    if (_settings.ClickerMode == "Toggle")
                                    {
                                        _toggleState = !_toggleState;
                                    }
                                    _wakeEvent.Set();
                                }
                            }
                            else
                            {
                                _physicalTriggerDown = false;
                                _wakeEvent.Set();
                            }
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
                                if (msg == WinApi.WM_XBUTTONDOWN)
                                {
                                    if (!_physicalTriggerDown)
                                    {
                                        _physicalTriggerDown = true;
                                        if (_settings.ClickerMode == "Toggle")
                                        {
                                            _toggleState = !_toggleState;
                                        }
                                        _wakeEvent.Set();
                                    }
                                }
                                else
                                {
                                    _physicalTriggerDown = false;
                                    _wakeEvent.Set();
                                }
                            }
                        }
                    }
                }
            }

            return WinApi.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        private void ScheduleClicksDispatch()
        {
            if (Interlocked.Exchange(ref _dispatchPending, 1) == 0)
            {
                ThreadPool.QueueUserWorkItem(_dispatchClicksCallback);
            }

            int dirty = Interlocked.Increment(ref _dirtyClicks);
            if (dirty >= 50)
            {
                Interlocked.Exchange(ref _dirtyClicks, 0);
                ThreadPool.QueueUserWorkItem(_saveClicksCallback);
            }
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

                // Emergency stop: Escape immediately cancels active toggle mode
                if (vkCode == (uint)WinApi.VK_ESCAPE && _toggleState)
                {
                    _toggleState = false;
                    _physicalTriggerDown = false;
                    _wakeEvent.Set();
                    return WinApi.CallNextHookEx(_kbdHook, nCode, wParam, lParam);
                }

                if (IsTriggerKeyMatch(vkCode))
                {
                    uint flags = (uint)Marshal.ReadInt32(lParam, 8); // flags is at offset 8 (vkCode 4, scanCode 4)
                    if ((flags & WinApi.LLKHF_INJECTED) == 0)
                    {
                        if (msg == WinApi.WM_KEYDOWN || msg == WinApi.WM_SYSKEYDOWN)
                        {
                            if (!_physicalTriggerDown)
                            {
                                _physicalTriggerDown = true;
                                if (_settings.ClickerMode == "Toggle")
                                {
                                    _toggleState = !_toggleState;
                                }
                                _wakeEvent.Set();
                            }
                        }
                        else
                        {
                            _physicalTriggerDown = false;
                            _wakeEvent.Set();
                        }
                    }
                }
            }
            return WinApi.CallNextHookEx(_kbdHook, nCode, wParam, lParam);
        }

        private void ClickerLoop()
        {
            var sw = new Stopwatch();

            try
            {
                while (_running)
                {
                    if (!_settings.ClickerEnabled)
                    {
                        EnsureMouseReleased();
                        IsClicking = false;
                        _toggleState = false;
                        SetTimerPeriod(false);
                        Thread.Sleep(50);
                        continue;
                    }

                    // Клавишу-триггер кликер никогда не эмулирует, поэтому GetAsyncKeyState для неё всегда точен:
                    bool asyncTrigger = (WinApi.GetAsyncKeyState(_settings.ClickerTriggerVk) & 0x8000) != 0;
                    if (!asyncTrigger && _settings.ClickerTriggerVk != WinApi.VK_XBUTTON1 && _settings.ClickerTriggerVk != WinApi.VK_XBUTTON2 && _settings.ClickerTriggerVk != WinApi.VK_MBUTTON)
                    {
                        _physicalTriggerDown = false;
                    }

                    bool isTriggerActive = asyncTrigger || _physicalTriggerDown;

                    if (!IsClicking && !_isButtonDown)
                    {
                        bool asyncLmb = (WinApi.GetAsyncKeyState(WinApi.VK_LBUTTON) & 0x8000) != 0;
                        if (asyncLmb)
                        {
                            // Если физическая ЛКМ уже зажата (например, нажата до триггера), фиксируем это:
                            _physicalLmbDown = true;
                        }
                        else if (Environment.TickCount64 - _lastPhysicalLmbDownTick > 80)
                        {
                            // Сбрасываем залипший флаг только если с момента WM_LBUTTONDOWN прошло > 80 мс,
                            // чтобы не затереть _physicalLmbDown до завершения CallNextHookEx:
                            _physicalLmbDown = false;
                        }
                    }

                    // Кликаем ТОЛЬКО при одновременном зажатии триггера И физической ЛКМ:
                    bool shouldClick;
                    if (_settings.ClickerMode == "Toggle")
                    {
                        shouldClick = _toggleState && _physicalLmbDown;
                    }
                    else // Hold mode
                    {
                        shouldClick = isTriggerActive && _physicalLmbDown;
                    }

                    if (shouldClick)
                    {
                        SetTimerPeriod(true);
                        IsClicking = true;

                        // Calculate timing based on CPS (1 to 60 CPS)
                        int cps = Math.Clamp(_settings.ClickerCps, 1, 60);
                        double totalIntervalMs = 1000.0 / cps;

                        if (_settings.ClickerHumanizer && cps > 3)
                        {
                            // Add jitter +/- 2 to 4 ms
                            int jitter = Random.Shared.Next(-3, 4);
                            totalIntervalMs = Math.Max(12.0, totalIntervalMs + jitter);
                        }

                        int downDurationMs;
                        double upDurationMs;

                        if (cps <= 4)
                        {
                            // For slow rates (1-4 CPS), hold button down for clean 25ms, wait the rest
                            downDurationMs = 25;
                            upDurationMs = Math.Max(20.0, totalIntervalMs - downDurationMs);
                        }
                        else
                        {
                            downDurationMs = Math.Clamp((int)(totalIntervalMs * 0.4), 8, 18);
                            upDurationMs = Math.Max(6.0, totalIntervalMs - downDurationMs);
                        }

                        WinApi.mouse_event(WinApi.MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
                        _isButtonDown = true;

                        sw.Restart();
                        while (sw.Elapsed.TotalMilliseconds < downDurationMs && _running)
                        {
                            Thread.Sleep(1);
                        }

                        WinApi.mouse_event(WinApi.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                        _isButtonDown = false;

                        Interlocked.Increment(ref _totalLmbClicks);
                        Interlocked.Increment(ref _sessionLmbClicks);
                        ScheduleClicksDispatch();

                        try
                        {
                            ClickPerformed?.Invoke();
                        }
                        catch { }

                        sw.Restart();
                        while (sw.Elapsed.TotalMilliseconds < upDurationMs && _running)
                        {
                            if (upDurationMs - sw.Elapsed.TotalMilliseconds > 2)
                                Thread.Sleep(1);
                            else
                                Thread.SpinWait(40);
                        }
                    }
                    else
                    {
                        if (IsClicking || _isButtonDown)
                        {
                            EnsureMouseReleased();
                            IsClicking = false;
                            SetTimerPeriod(false);
                        }
                        _wakeEvent.Wait(20);
                        _wakeEvent.Reset();
                    }
                }
            }
            catch { }
            finally
            {
                EnsureMouseReleased();
                IsClicking = false;
                SetTimerPeriod(false);
            }
        }

        private void EnsureMouseReleased()
        {
            if (_isButtonDown)
            {
                _isButtonDown = false;
                WinApi.mouse_event(WinApi.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
            }
        }

        public void Dispose()
        {
            lock (_disposeLock)
            {
                if (_disposed) return;
                _disposed = true;
                _running = false;
            }

            _wakeEvent.Set();
            EnsureMouseReleased();
            IsClicking = false;
            _toggleState = false;

            if (_hookThreadNativeId != 0)
            {
                WinApi.PostThreadMessage(_hookThreadNativeId, WinApi.WM_QUIT, UIntPtr.Zero, IntPtr.Zero);
            }

            try { _hookThread?.Join(300); } catch { }
            try { _clickThread?.Join(300); } catch { }

            UnhookHandles();
            EnsureMouseReleased();
            FlushClicksToSettings();
            SetTimerPeriod(false);
            _wakeEvent.Dispose();
        }
    }
}
