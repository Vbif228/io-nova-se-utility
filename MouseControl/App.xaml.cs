using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using MouseControl.Models;
using MouseControl.Native;
using MouseControl.Services;

namespace MouseControl
{
    /// <summary>
    /// Application entrypoint, single-instance mutex coordinator, and service orchestrator.
    /// Manages non-blocking UI dispatching, clean lifecycle termination, and error logging.
    /// </summary>
    public partial class App : Application
    {
        private static Mutex? _mutex;
        private static EventWaitHandle? _activateEvent;
        private Thread? _activateListenerThread;
        private readonly object _exitLock = new();
        private bool _isExiting = false;

        public bool IsExiting => _isExiting;

        public AppSettings Settings { get; private set; } = null!;
        public MouseDriver MouseDriver { get; private set; } = null!;
        public AutoClicker AutoClicker { get; private set; } = null!;
        public NotificationManager NotificationManager { get; private set; } = null!;
        public TrayIconManager TrayManager { get; private set; } = null!;
        public MainWindow MainWindowInstance { get; private set; } = null!;

        private void Application_Startup(object sender, StartupEventArgs e)
        {
            string logPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MouseControl", "app.log");

            void Log(string msg)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
                    File.AppendAllText(logPath, $"[{DateTime.Now:HH:mm:ss.fff}] {msg}\n");
                }
                catch { }
            }

            Log("Application_Startup started");
            SessionEnding += (s, ev) => ExitApplication();

            DispatcherUnhandledException += (s, ev) =>
            {
                Log($"Dispatcher unhandled: {ev.Exception}");
                ev.Handled = true;
            };
            AppDomain.CurrentDomain.UnhandledException += (s, ev) =>
            {
                Log($"Unhandled exception: {ev.ExceptionObject}");
            };
            TaskScheduler.UnobservedTaskException += (s, ev) =>
            {
                Log($"Unobserved task exception: {ev.Exception}");
                ev.SetObserved();
            };

            const string appGuid = @"Local\MouseControl_Unique_SingleInstance_Guid_2026";
            const string activateEventName = @"Local\MouseControl_ActivateWindow_Event_2026";

            _mutex = new Mutex(false, appGuid);
            bool hasHandle = false;
            try
            {
                hasHandle = _mutex.WaitOne(100, false);
            }
            catch (AbandonedMutexException)
            {
                Log("Acquired abandoned mutex from terminated previous instance.");
                hasHandle = true;
            }

            if (!hasHandle)
            {
                Log("Another instance already running. Signaling activation event and exiting.");
                try
                {
                    if (EventWaitHandle.TryOpenExisting(activateEventName, out var handle))
                    {
                        handle.Set();
                        handle.Dispose();
                    }
                }
                catch (Exception ex)
                {
                    Log($"Failed to signal activation event: {ex}");
                }
                Shutdown();
                return;
            }

            try
            {
                _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, activateEventName);
                _activateListenerThread = new Thread(() =>
                {
                    while (!_isExiting)
                    {
                        try
                        {
                            if (_activateEvent == null) break;
                            if (_activateEvent.WaitOne(1000))
                            {
                                if (_isExiting) break;
                                Dispatcher.BeginInvoke(() =>
                                {
                                    if (MainWindowInstance == null)
                                    {
                                        MainWindowInstance = new MainWindow();
                                    }
                                    MainWindowInstance.Show();
                                    if (MainWindowInstance.WindowState == WindowState.Minimized)
                                    {
                                        MainWindowInstance.WindowState = WindowState.Normal;
                                    }
                                    MainWindowInstance.Activate();
                                    MainWindowInstance.Topmost = true;
                                    MainWindowInstance.Topmost = false;
                                    MainWindowInstance.Focus();
                                });
                            }
                        }
                        catch (ObjectDisposedException) { break; }
                        catch { }
                    }
                })
                {
                    IsBackground = true,
                    Name = "ActivateListenerThread"
                };
                _activateListenerThread.Start();
            }
            catch (Exception ex)
            {
                Log($"Failed to initialize activation listener: {ex}");
            }

            Log("Mutex acquired. Initializing components...");
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Settings = AppSettings.Load();
            ThemeManager.ApplyTheme(Settings.Theme);

            MouseDriver = new MouseDriver();
            AutoClicker = new AutoClicker(Settings);
            NotificationManager = new NotificationManager(Settings);

            TrayManager = new TrayIconManager(
                Settings,
                onOpenRequested: () =>
                {
                    if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (MainWindowInstance == null)
                        {
                            MainWindowInstance = new MainWindow();
                        }
                        MainWindowInstance.Show();
                        MainWindowInstance.WindowState = WindowState.Normal;
                        MainWindowInstance.Activate();
                    });
                },
                onExitRequested: () =>
                {
                    if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
                    Dispatcher.BeginInvoke(ExitApplication);
                },
                onToggleClicker: () =>
                {
                    if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
                    Dispatcher.BeginInvoke(() =>
                    {
                        Settings.ClickerEnabled = !Settings.ClickerEnabled;
                        Settings.Save();
                        AutoClicker?.UpdateHookState();
                        MainWindowInstance?.SyncClickerState();
                    });
                }
            );

            NotificationManager.SetNotifyIcon(TrayManager.NotifyIcon);

            MouseDriver.BatteryUpdated += (percentage, isCharging, isConnected, isWired) =>
            {
                if (_isExiting || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;

                try
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (_isExiting || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;

                        TrayManager?.UpdateIcon(percentage, isCharging, isConnected, isWired);
                        Log($"Battery {DateTime.Now:yyyy-MM-dd}: level={percentage}, connected={isConnected}, charging={isCharging}, wired={isWired}");
                        NotificationManager?.ProcessBatteryUpdate(percentage, isCharging, isConnected);
                        MainWindowInstance?.UpdateBatteryDisplay(percentage, isCharging, isConnected, isWired);
                    });
                }
                catch { }
            };

            MouseDriver.DpiStageChanged += (stage) =>
            {
                if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;

                try
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;

                        Settings.SensorActiveDpiStage = stage;
                        Settings.Save();

                        int currentDpi = 800;
                        if (Settings.SensorDpiStages != null && stage >= 1 && stage <= Settings.SensorDpiStages.Length)
                        {
                            currentDpi = Settings.SensorDpiStages[stage - 1];
                        }

                        MainWindowInstance?.UpdateActiveDpiStage(stage);
                        TrayManager?.UpdateDpiDisplay(stage, currentDpi);
                        NotificationManager?.ProcessDpiUpdate(stage, currentDpi);
                    });
                }
                catch { }
            };

            AutoClicker.Start();
            MouseDriver.Initialize();

            Log("Components initialized. Creating MainWindow...");
            try
            {
                MainWindowInstance = new MainWindow();
                MainWindow = MainWindowInstance;
                Log("MainWindow created successfully.");

                bool startMinimized = e.Args.Contains("--minimized");
                Log($"startMinimized: {startMinimized}");
                if (!startMinimized)
                {
                    MainWindowInstance.Show();
                    Log("MainWindow.Show() called.");
                }
            }
            catch (Exception ex)
            {
                Log($"CRITICAL MainWindow creation failure: {ex}");
            }
            Log("Application_Startup finished.");
        }

        public void ExitApplication()
        {
            lock (_exitLock)
            {
                if (_isExiting) return;
                _isExiting = true;
            }

            try { _activateEvent?.Set(); } catch { }
            try { _activateEvent?.Dispose(); } catch { }
            _activateEvent = null;

            try { AutoClicker?.FlushClicksToSettings(); } catch { }
            try { Settings?.Save(); } catch { }
            try { AutoClicker?.Dispose(); } catch { }
            try { MouseDriver?.Dispose(); } catch { }
            try { TrayManager?.Dispose(); } catch { }

            if (_mutex != null)
            {
                try { _mutex.ReleaseMutex(); } catch { }
                try { _mutex.Dispose(); } catch { }
                _mutex = null;
            }

            Shutdown();
        }

        private void Application_Exit(object sender, ExitEventArgs e)
        {
            string logPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MouseControl", "app.log");
            try { File.AppendAllText(logPath, $"[{DateTime.Now:HH:mm:ss.fff}] Application_Exit called with code: {e.ApplicationExitCode}\n"); } catch { }
            try { AutoClicker?.FlushClicksToSettings(); } catch { }
            try { Settings?.Save(); } catch { }
        }
    }
}
