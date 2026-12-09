using System;
using System.IO;
using Microsoft.Win32;

namespace MouseControl.Services
{
    /// <summary>
    /// Manages application startup with Windows via the CurrentUser Run registry key.
    /// Resilient against registry permission restrictions and process path resolution.
    /// </summary>
    public static class StartupManager
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string AppName = "MouseControl";
        private static string CurrentExePath => Environment.ProcessPath
            ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "MouseControl.exe");

        public static bool IsStartupEnabled()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey, false);
                if (key?.GetValue(AppName) is not string command) return false;
                return TargetsExecutable(command, CurrentExePath);
            }
            catch
            {
                return false;
            }
        }

        internal static bool TargetsExecutable(string command, string exePath)
        {
            var path = command.AsSpan().Trim();
            if (path.IsEmpty) return false;
            if (path[0] == '"')
            {
                int closingQuote = path[1..].IndexOf('"');
                if (closingQuote < 0 ||
                    (closingQuote + 2 < path.Length && !char.IsWhiteSpace(path[closingQuote + 2])))
                    return false;
                path = path.Slice(1, closingQuote);
            }
            else
            {
                int space = path.IndexOfAny(' ', '\t');
                if (space >= 0) path = path[..space];
            }
            return path.Equals(exePath.AsSpan(), StringComparison.OrdinalIgnoreCase);
        }

        public static bool SetStartup(bool enable)
        {
            try
            {
                if (enable)
                {
                    using var key = Registry.CurrentUser.CreateSubKey(RunKey);
                    if (key == null) return false;
                    key.SetValue(AppName, $"\"{CurrentExePath}\" --minimized", RegistryValueKind.String);
                }
                else
                {
                    using var key = Registry.CurrentUser.OpenSubKey(RunKey, true);
                    key?.DeleteValue(AppName, false);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
