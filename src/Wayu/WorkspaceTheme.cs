using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Wayu;

// Scope the palette to the workspace and its tools. The in-game overlay keeps its own brushes.
internal static class WorkspaceTheme
{
    const int TransitionsForceDisabled = 3;
    const int UseImmersiveDarkMode = 20;
    const int CaptionColor = 35;
    const int TextColor = 36;
    const uint Invalidate = 0x0001, NoChildren = 0x0040, UpdateNow = 0x0100, Frame = 0x0400;

    static readonly Uri LightPalette = new("/Wayu;component/Themes/Light.xaml", UriKind.Relative);

    internal static void Apply(Window window, bool light)
    {
        var dictionaries = window.Resources.MergedDictionaries;
        var current = dictionaries.FirstOrDefault(d => d.Source == LightPalette);
        if (light && current == null)
            dictionaries.Add(new ResourceDictionary { Source = LightPalette });
        else if (!light && current != null)
            dictionaries.Remove(current);

        UpdateTitleBar(window, light);
    }

    internal static void UpdateTitleBar(Window window, bool light)
    {
        if (window.WindowStyle == WindowStyle.None || SystemParameters.HighContrast) return;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == 0) return;

        // Keep the native frame. Suppress transitions only for this palette change.
        bool repaint = window.IsVisible && window.WindowState != WindowState.Minimized;
        bool resume = repaint && Set(TransitionsForceDisabled, 1);
        try
        {
            Set(UseImmersiveDarkMode, light ? 0 : 1);
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            {
                if (!Set(CaptionColor, ColorRef(window, "Paper")) || !Set(TextColor, ColorRef(window, "Ink")))
                {
                    // Fall back to the system pair if DWM rejected either override.
                    Set(CaptionColor, -1);
                    Set(TextColor, -1);
                }
            }
            if (repaint)
                _ = RedrawWindow(handle, 0, 0, Invalidate | Frame | UpdateNow | NoChildren);
        }
        finally
        {
            if (resume) Set(TransitionsForceDisabled, 0);
        }

        bool Set(int attribute, int value) => DwmSetWindowAttribute(handle, attribute, ref value, sizeof(int)) >= 0;
    }

    internal static int ColorRef(Window window, string key)
    {
        var color = ((SolidColorBrush)window.FindResource(key)).Color;
        return color.R | color.G << 8 | color.B << 16;
    }

    [DllImport("user32.dll")]
    static extern bool RedrawWindow(nint window, nint updateRect, nint updateRegion, uint flags);

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
}
