using System;
using System.Windows;
using System.Windows.Media;

namespace MouseControl.Services
{
    /// <summary>
    /// Manages application-wide WPF themes (Graphite Dark / Alabaster Light) with WCAG AA verified contrast.
    /// </summary>
    public static class ThemeManager
    {
        public static void ApplyTheme(string? themeName)
        {
            var app = Application.Current;
            if (app == null) return;

            if (app.Dispatcher != null && !app.Dispatcher.CheckAccess())
            {
                app.Dispatcher.Invoke(() => ApplyTheme(themeName));
                return;
            }

            bool isLight = string.Equals(themeName, "Light", StringComparison.OrdinalIgnoreCase);

            if (isLight)
            {
                // Cool Architectural Alabaster (crisp neutral surface, single Cobalt signal accent)
                SetBrush(app, "WindowBackgroundBrush", Color.FromRgb(0xF4, 0xF6, 0xF9));
                SetBrush(app, "CardBackgroundBrush", Color.FromRgb(0xFF, 0xFF, 0xFF));
                SetBrush(app, "HeaderBackgroundBrush", Color.FromRgb(0xEB, 0xEE, 0xF4));
                SetBrush(app, "CardBorderBrush", Color.FromRgb(0xDC, 0xE2, 0xEC));
                SetBrush(app, "ControlBorderBrush", Color.FromRgb(0x7F, 0x8C, 0xA3));
                SetBrush(app, "CardHoverBrush", Color.FromRgb(0xE6, 0xEB, 0xF3));
                SetBrush(app, "TrackBrush", Color.FromRgb(0xD5, 0xDC, 0xE8));

                SetBrush(app, "TextPrimaryBrush", Color.FromRgb(0x11, 0x16, 0x22));
                SetBrush(app, "TextSecondaryBrush", Color.FromRgb(0x47, 0x54, 0x67));
                SetBrush(app, "TextMutedBrush", Color.FromRgb(0x52, 0x5E, 0x72));

                SetBrush(app, "AccentColorBrush", Color.FromRgb(0x1D, 0x4E, 0xD8));
                SetBrush(app, "AccentHoverBrush", Color.FromRgb(0x1E, 0x40, 0xAF));
                SetBrush(app, "AccentHighlightBrush", Color.FromRgb(0x1D, 0x4E, 0xD8));
                SetBrush(app, "AccentTextBrush", Colors.White);

                SetBrush(app, "StatusOkBrush", Color.FromRgb(0x15, 0x80, 0x3D));
                SetBrush(app, "StatusWarnBrush", Color.FromRgb(0xB4, 0x53, 0x09));
                SetBrush(app, "StatusErrBrush", Color.FromRgb(0xDC, 0x26, 0x26));

                SetBrush(app, "TabSelectedBrush", Color.FromRgb(0xFF, 0xFF, 0xFF));
                SetBrush(app, "TabUnselectedBrush", Colors.Transparent);
            }
            else
            {
                // Matte Graphite Instrument (cool obsidian slate, single Signal Blue accent)
                SetBrush(app, "WindowBackgroundBrush", Color.FromRgb(0x0E, 0x10, 0x13));
                SetBrush(app, "CardBackgroundBrush", Color.FromRgb(0x15, 0x18, 0x1E));
                SetBrush(app, "HeaderBackgroundBrush", Color.FromRgb(0x1B, 0x1F, 0x27));
                SetBrush(app, "CardBorderBrush", Color.FromRgb(0x26, 0x2C, 0x38));
                SetBrush(app, "ControlBorderBrush", Color.FromRgb(0x5B, 0x66, 0x7A));
                SetBrush(app, "CardHoverBrush", Color.FromRgb(0x20, 0x25, 0x30));
                SetBrush(app, "TrackBrush", Color.FromRgb(0x28, 0x30, 0x3E));

                SetBrush(app, "TextPrimaryBrush", Color.FromRgb(0xF3, 0xF5, 0xF8));
                SetBrush(app, "TextSecondaryBrush", Color.FromRgb(0xA8, 0xB3, 0xC5));
                SetBrush(app, "TextMutedBrush", Color.FromRgb(0x8A, 0x96, 0xAA));

                SetBrush(app, "AccentColorBrush", Color.FromRgb(0x25, 0x63, 0xEB));
                SetBrush(app, "AccentHoverBrush", Color.FromRgb(0x1D, 0x4E, 0xD8));
                SetBrush(app, "AccentHighlightBrush", Color.FromRgb(0x60, 0xA5, 0xFA));
                SetBrush(app, "AccentTextBrush", Colors.White);

                SetBrush(app, "StatusOkBrush", Color.FromRgb(0x34, 0xD3, 0x99));
                SetBrush(app, "StatusWarnBrush", Color.FromRgb(0xFB, 0xBF, 0x24));
                SetBrush(app, "StatusErrBrush", Color.FromRgb(0xF8, 0x71, 0x71));

                SetBrush(app, "TabSelectedBrush", Color.FromRgb(0x1D, 0x22, 0x2C));
                SetBrush(app, "TabUnselectedBrush", Colors.Transparent);
            }
        }

        private static void SetBrush(Application app, string resourceKey, Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            app.Resources[resourceKey] = brush;
        }
    }
}
