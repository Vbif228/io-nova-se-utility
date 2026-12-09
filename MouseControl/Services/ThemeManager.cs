using System;
using System.Windows;
using System.Windows.Media;

namespace MouseControl.Services
{
    /// <summary>
    /// Manages application-wide WPF themes (Obsidian Dark / Ceramic Light monochrome) with WCAG AA verified contrast.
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
                // Ceramic White & Obsidian Ink (monochrome precision hardware utility)
                SetBrush(app, "WindowBackgroundBrush", Color.FromRgb(0xF6, 0xF7, 0xF9));
                SetBrush(app, "RailBackgroundBrush", Color.FromRgb(0xEF, 0xEF, 0xF3));
                SetBrush(app, "CardBackgroundBrush", Color.FromRgb(0xFF, 0xFF, 0xFF));
                SetBrush(app, "HeaderBackgroundBrush", Color.FromRgb(0xF1, 0xF3, 0xF7));
                SetBrush(app, "CardBorderBrush", Color.FromRgb(0xE2, 0xE6, 0xEE));
                SetBrush(app, "ControlBorderBrush", Color.FromRgb(0x82, 0x8D, 0x9F));
                SetBrush(app, "CardHoverBrush", Color.FromRgb(0xE6, 0xE9, 0xF0));
                SetBrush(app, "TrackBrush", Color.FromRgb(0xDC, 0xE1, 0xEA));

                SetBrush(app, "TextPrimaryBrush", Color.FromRgb(0x12, 0x15, 0x1C));
                SetBrush(app, "TextSecondaryBrush", Color.FromRgb(0x4B, 0x55, 0x65));
                SetBrush(app, "TextMutedBrush", Color.FromRgb(0x52, 0x5B, 0x6C));

                SetBrush(app, "AccentColorBrush", Color.FromRgb(0x14, 0x18, 0x21));
                SetBrush(app, "AccentHoverBrush", Color.FromRgb(0x27, 0x2E, 0x3F));
                SetBrush(app, "AccentHighlightBrush", Color.FromRgb(0x14, 0x18, 0x21));
                SetBrush(app, "AccentTextBrush", Colors.White);

                SetBrush(app, "StatusOkBrush", Color.FromRgb(0x15, 0x80, 0x3D));
                SetBrush(app, "StatusWarnBrush", Color.FromRgb(0xB4, 0x53, 0x09));
                SetBrush(app, "StatusErrBrush", Color.FromRgb(0xDC, 0x26, 0x26));

                SetBrush(app, "TabSelectedBrush", Color.FromRgb(0xFF, 0xFF, 0xFF));
                SetBrush(app, "TabUnselectedBrush", Colors.Transparent);
            }
            else
            {
                // Obsidian & Porcelain Ink (monochrome precision hardware utility)
                SetBrush(app, "WindowBackgroundBrush", Color.FromRgb(0x0C, 0x0E, 0x12));
                SetBrush(app, "RailBackgroundBrush", Color.FromRgb(0x10, 0x13, 0x19));
                SetBrush(app, "CardBackgroundBrush", Color.FromRgb(0x15, 0x19, 0x21));
                SetBrush(app, "HeaderBackgroundBrush", Color.FromRgb(0x1C, 0x21, 0x2C));
                SetBrush(app, "CardBorderBrush", Color.FromRgb(0x23, 0x29, 0x36));
                SetBrush(app, "ControlBorderBrush", Color.FromRgb(0x5D, 0x68, 0x7D));
                SetBrush(app, "CardHoverBrush", Color.FromRgb(0x23, 0x29, 0x37));
                SetBrush(app, "TrackBrush", Color.FromRgb(0x26, 0x2D, 0x3B));

                SetBrush(app, "TextPrimaryBrush", Color.FromRgb(0xF2, 0xF4, 0xF8));
                SetBrush(app, "TextSecondaryBrush", Color.FromRgb(0xA3, 0xAE, 0xC2));
                SetBrush(app, "TextMutedBrush", Color.FromRgb(0x88, 0x93, 0xA8));

                SetBrush(app, "AccentColorBrush", Color.FromRgb(0xF2, 0xF4, 0xF8));
                SetBrush(app, "AccentHoverBrush", Color.FromRgb(0xDC, 0xE1, 0xEA));
                SetBrush(app, "AccentHighlightBrush", Color.FromRgb(0xF2, 0xF4, 0xF8));
                SetBrush(app, "AccentTextBrush", Color.FromRgb(0x0C, 0x0E, 0x12));

                SetBrush(app, "StatusOkBrush", Color.FromRgb(0x34, 0xD3, 0x99));
                SetBrush(app, "StatusWarnBrush", Color.FromRgb(0xFB, 0xBF, 0x24));
                SetBrush(app, "StatusErrBrush", Color.FromRgb(0xF8, 0x71, 0x71));

                SetBrush(app, "TabSelectedBrush", Color.FromRgb(0x1D, 0x22, 0x2E));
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
