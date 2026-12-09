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
                // Matte Light Graphite (muted non-glaring industrial daylight, strictly R=G=B neutral)
                SetBrush(app, "WindowBackgroundBrush", Color.FromRgb(0xDF, 0xDF, 0xDF));
                SetBrush(app, "RailBackgroundBrush", Color.FromRgb(0xD4, 0xD4, 0xD4));
                SetBrush(app, "CardBackgroundBrush", Color.FromRgb(0xEC, 0xEC, 0xEC));
                SetBrush(app, "HeaderBackgroundBrush", Color.FromRgb(0xE0, 0xE0, 0xE0));
                SetBrush(app, "CardBorderBrush", Color.FromRgb(0xC7, 0xC7, 0xC7));
                SetBrush(app, "ControlBorderBrush", Color.FromRgb(0x73, 0x73, 0x73));
                SetBrush(app, "CardHoverBrush", Color.FromRgb(0xD6, 0xD6, 0xD6));
                SetBrush(app, "TrackBrush", Color.FromRgb(0xCE, 0xCE, 0xCE));

                SetBrush(app, "TextPrimaryBrush", Color.FromRgb(0x18, 0x18, 0x18));
                SetBrush(app, "TextSecondaryBrush", Color.FromRgb(0x45, 0x45, 0x45));
                SetBrush(app, "TextMutedBrush", Color.FromRgb(0x54, 0x54, 0x54));

                SetBrush(app, "AccentColorBrush", Color.FromRgb(0x1F, 0x1F, 0x1F));
                SetBrush(app, "AccentHoverBrush", Color.FromRgb(0x33, 0x33, 0x33));
                SetBrush(app, "AccentHighlightBrush", Color.FromRgb(0x1F, 0x1F, 0x1F));
                SetBrush(app, "AccentTextBrush", Color.FromRgb(0xF2, 0xF2, 0xF2));

                SetBrush(app, "StatusOkBrush", Color.FromRgb(0x11, 0x6B, 0x33));
                SetBrush(app, "StatusWarnBrush", Color.FromRgb(0x9A, 0x43, 0x06));
                SetBrush(app, "StatusErrBrush", Color.FromRgb(0xB9, 0x1C, 0x1C));

                SetBrush(app, "TabSelectedBrush", Color.FromRgb(0xEC, 0xEC, 0xEC));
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
