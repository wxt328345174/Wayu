using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Rectangle = System.Drawing.Rectangle;
using Screen = System.Windows.Forms.Screen;

namespace Wayu;

public sealed class CaptionBoard : Border
{
    const double WaitingHeight = 128;
    internal static SolidColorBrush Color(string hex, int opacity = 100)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)) { Opacity = opacity / 100d };
        b.Freeze();
        return b;
    }
    static readonly SolidColorBrush Speech = Color("#B6EEFF");
    static readonly SolidColorBrush Self = Color("#EAEEB2"), Team = Color("#9AC6DA"), All = Color("#F05C57");
    static readonly SolidColorBrush Warning = Color("#FFD4A6");
    static readonly SolidColorBrush Neutral = Color("#F2F3F5");
    static readonly SolidColorBrush Divider = Color("#FFFFFF", 14);
    internal static readonly SolidColorBrush DefaultBorder = Color("#FFFFFF", 22);
    readonly DockPanel layout = new();
    internal bool Recording { get; set; }

    public CaptionBoard()
    {
        Background = Color(Options.DefaultBackground, Options.DefaultBackgroundOpacity);
        MinHeight = WaitingHeight;
        BorderBrush = DefaultBorder;
        BorderThickness = new(1);
        CornerRadius = new(0);
        Padding = new(16, 8, 16, 4);
        layout.Effect = new DropShadowEffect { BlurRadius = 3, ShadowDepth = 1, Direction = 270, Opacity = 1 };
        Child = layout;
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
    }
    static readonly FontFamily CaptionFont = new("Segoe UI, Microsoft YaHei UI");
    static TextBlock Text(string value, double font, Brush color) => new()
    {
        Text = value,
        FontSize = font,
        Foreground = color,
        VerticalAlignment = VerticalAlignment.Top,
        TextTrimming = TextTrimming.CharacterEllipsis,
        FontFamily = CaptionFont
    };
    public static Caption[] Sample(bool japan = false)
    {
        Message[] sample = japan ? [
            new(1, 1, Source.Voice, "队友", "Aメインに二人", "A大两个"),
            new(2, 2, Source.Voice, "队友", "ジェット one HP", "捷风一滴血"),
            new(3, 3, Source.Voice, "队友", "裏取り注意", "小心绕后")] : [
            new(1, 1, Source.Chat, "聖祈", "Wait for me", "等我一下") { Channel = "队伍" },
            new(2, 2, Source.Voice, "蘇法", "Two mid, one B", "中路两个，B 点一个"),
            new(3, 3, Source.Chat, "我", "Watch flank", "小心绕后") { Channel = "队伍" }];
        return sample.Select((m, i) => new Caption(m, i == sample.Length - 1)).ToArray();
    }
    public void Render(Caption[] rows, double fontSize, double heightLimit = double.PositiveInfinity)
    {
        MinHeight = WaitingHeight;
        layout.LayoutTransform = Transform.Identity;
        layout.Children.Clear();
        InvalidateMeasure();
        if (rows.Length == 0 && !Recording) return;

        // Keep the brand and the optional status outside the subtitle rows.
        var brand = Text("瓦语", 14, Neutral);
        brand.FontWeight = FontWeights.Bold;
        brand.HorizontalAlignment = HorizontalAlignment.Left;
        brand.VerticalAlignment = VerticalAlignment.Bottom;
        TextBlock? status = null;
        if (Recording)
            status = Text("录音中", 13, Speech);
        else if (rows[^1] is { Latest: true, Message.Copy: { } copy })
        {
            string note = copy switch
            {
                CopyResult.Copied => rows[^1].Message.JapaneseOutput ? "日文已复制" : "英文已复制",
                CopyResult.Changed => "未复制 · 已保留新的剪贴板内容",
                CopyResult.Busy => "未复制 · 剪贴板被占用",
                _ => "未复制 · 剪贴板不可用"
            };
            status = Text(note, 13, copy == CopyResult.Copied ? Speech : Warning);
        }
        FrameworkElement footer = brand;
        if (status != null)
        {
            status.FontWeight = FontWeights.SemiBold;
            status.VerticalAlignment = VerticalAlignment.Bottom;
            status.TextAlignment = TextAlignment.Right;
            status.TextWrapping = TextWrapping.Wrap;
            status.TextTrimming = TextTrimming.None;
            status.Margin = new(8, 0, 0, 0);
            var band = new Grid();
            band.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            band.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            Grid.SetColumn(status, 1);
            band.Children.Add(brand);
            band.Children.Add(status);
            footer = band;
        }
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        var lines = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        layout.Children.Add(lines);

        double labelSize = Math.Clamp(fontSize - 4, 13, 16);
        foreach (var row in rows)
        {
            if (lines.Children.Count > 0)
                lines.Children.Add(new Border { Height = 1, Background = Divider, Margin = new(0, 6, 0, 6) });

            var m = row.Message;
            bool dictation = m.Source == Source.Dictation;
            bool all = m.Source == Source.Chat && m.Channel != null && ChatLine.NormalizeChannel(m.Channel) == "全体";
            var line = new Grid();
            line.ColumnDefinitions.Add(new() { Width = new(4 * labelSize + 12) });
            line.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            string label = dictation ? "转译" : m.FromSelf ? "我" : all ? "全体玩家" : "队伍";
            var brush = dictation ? Speech : m.FromSelf ? Self : all && !m.TeamColor ? All : Team;
            var who = Text(label, labelSize, brush);
            who.FontWeight = FontWeights.SemiBold;
            who.Margin = new(0, (fontSize - labelSize) * 0.75, 0, 0);
            AutomationProperties.SetHelpText(who, m.Source switch
            {
                Source.Voice => "语音", Source.Dictation => m.JapaneseOutput ? "中译日" : "中译英", _ => "文字"
            });
            line.Children.Add(who);

            var pair = new StackPanel();
            var primary = Text(row.Primary, fontSize, Brushes.White);
            primary.TextWrapping = TextWrapping.Wrap;
            if (m.Source != Source.Dictation || !row.Latest) primary.MaxHeight = fontSize * 3.15;
            primary.FontWeight = FontWeights.SemiBold;
            pair.Children.Add(primary);
            if (row.Secondary is { } secondary)
            {
                var original = Text(secondary, Math.Max(13, fontSize - 4), Brushes.White);
                original.TextWrapping = TextWrapping.Wrap;
                if (m.Source != Source.Dictation) original.MaxHeight = fontSize * 2.5;
                original.Margin = new(0, 2, 0, 0);
                pair.Children.Add(original);
            }
            Grid.SetColumn(pair, 1); line.Children.Add(pair);
            lines.Children.Add(line);
        }
        if (double.IsFinite(heightLimit) && ActualWidth > 0) FitHeight(lines, heightLimit);
    }

    void FitHeight(StackPanel lines, double heightLimit)
    {
        // Near the monitor's top edge, reclaim separator space before shrinking the text.
        heightLimit = Math.Max(WaitingHeight, heightLimit);
        var room = new Size(ActualWidth, double.PositiveInfinity);
        Measure(room);
        if (DesiredSize.Height <= heightLimit) return;
        MinHeight = Math.Max(WaitingHeight, heightLimit - 1);
        foreach (var divider in lines.Children.OfType<Border>()) divider.Margin = new(0, 1, 0, 1);
        // The normal layout pass would propagate the changed margins after this measurement.
        lines.InvalidateMeasure();
        layout.InvalidateMeasure();
        InvalidateMeasure();
        Measure(room);
        if (DesiredSize.Height <= heightLimit) return;

        // Scaling changes where long sentences wrap. Find the largest scale that fits after reflow.
        double low = 0, high = 1;
        for (int i = 0; i < 6; i++)
        {
            double scale = (low + high) / 2;
            layout.LayoutTransform = new ScaleTransform(scale, scale);
            InvalidateMeasure();
            Measure(room);
            if (DesiredSize.Height <= heightLimit) low = scale;
            else high = scale;
        }
        layout.LayoutTransform = new ScaleTransform(low, low);
    }
}

internal static class CaptionPlacement
{
    internal const int Gap = 4; // WPF units, 5 physical pixels at 125%.
    internal static double DefaultTop(double screenHeight) => screenHeight * 893 / 1440;

    // Monitor bounds and native window positions are both in desktop pixels.
    internal static Rectangle Area(Rectangle screen, double scale)
    {
        int gap = (int)Math.Round(Gap * scale);
        return Rectangle.Inflate(screen, -gap, -gap);
    }

    internal static Rectangle Fit(Rectangle window, Rectangle area)
    {
        int width = Math.Min(window.Width, area.Width), height = Math.Min(window.Height, area.Height);
        return new(Math.Clamp(window.Left, area.Left, area.Right - width),
            Math.Clamp(window.Top, area.Top, area.Bottom - height), width, height);
    }
}

public sealed class Overlay : Window
{
    const uint ExcludeFromCapture = 0x11; // WDA_EXCLUDEFROMCAPTURE, Windows 10 2004+
    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(nint handle, uint affinity);
    [DllImport("user32.dll")] static extern bool GetWindowDisplayAffinity(nint handle, out uint affinity);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern nint ReadStyle(nint handle, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern nint WriteStyle(nint handle, int index, nint value);
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint handle, out WindowRect rect);
    [StructLayout(LayoutKind.Sequential)]
    struct WindowRect
    {
        public int Left, Top, Right, Bottom;
        public readonly Rectangle Bounds => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }
    [StructLayout(LayoutKind.Sequential)]
    struct WindowPos
    {
        public nint Window, InsertAfter;
        public int X, Y, Width, Height;
        public uint Flags;
    }
    public readonly CaptionBoard Board = new();
    nint Handle => new WindowInteropHelper(this).Handle;
    bool dragging;
    double? normalHeight;
    internal double NormalTop => normalHeight is double height ? Top + ActualHeight - height : Top;
    public bool Locked { get; private set; }
    public Overlay(Options options)
    {
        Title = "瓦语字幕";
        AllowsTransparency = true; WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
        Background = Brushes.Transparent; Topmost = true; ShowActivated = false; ShowInTaskbar = false;
        // EnsureHandle creates the native window before the first SizeToContent measurement.
        Width = 405; Height = Board.MinHeight; SizeToContent = SizeToContent.Height; Content = Board;
        Left = options.Left ?? CaptionPlacement.Gap;
        Top = options.Top ?? CaptionPlacement.DefaultTop(SystemParameters.PrimaryScreenHeight);
        SourceInitialized += (_, _) =>
        {
            Lock(options.Locked);
            HwndSource.FromHwnd(Handle)!.AddHook(ConstrainWindow);
            FitToDisplay();
        };
        MouseLeftButtonDown += (_, e) =>
        {
            if (Locked || e.ButtonState != MouseButtonState.Pressed) return;
            dragging = true;
            try { DragMove(); }
            finally { dragging = false; FitToDisplay(); }
        };
    }

    void FitToDisplay(bool useDefault = false)
    {
        var handle = Handle;
        if (handle == 0 || !GetWindowRect(handle, out var rect)) return;
        var window = rect.Bounds;
        var screen = Screen.FromHandle(handle).Bounds;
        useDefault |= !screen.IntersectsWith(window);
        if (useDefault) screen = Screen.PrimaryScreen!.Bounds;
        var dpi = VisualTreeHelper.GetDpi(this);
        var area = CaptionPlacement.Area(screen, dpi.DpiScaleX);
        MaxWidth = area.Width / dpi.DpiScaleX;
        MaxHeight = area.Height / dpi.DpiScaleY;
        if (useDefault) window.Location = new(area.Left, (int)Math.Round(CaptionPlacement.DefaultTop(screen.Height)));
        var fit = CaptionPlacement.Fit(window, area);
        // Moving one axis can also clamp the other in the window hook.
        if (rect.Left != fit.Left) Left = fit.Left / dpi.DpiScaleX;
        if (rect.Top != fit.Top) Top = fit.Top / dpi.DpiScaleY;
    }

    // Clamp before Windows applies each drag step or SizeToContent resize, including while locked.
    nint ConstrainWindow(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int PositionChanging = 0x0046, DisplayChanged = 0x007E, DpiChangedMessage = 0x02E0;
        const uint NoSize = 1, NoMove = 2;
        if (message is DisplayChanged or DpiChangedMessage) Dispatcher.BeginInvoke(() => FitToDisplay());
        if (message != PositionChanging) return 0;
        var pos = Marshal.PtrToStructure<WindowPos>(lParam);
        bool moving = (pos.Flags & NoMove) == 0, sizing = (pos.Flags & NoSize) == 0;
        if ((!moving && !sizing) || !GetWindowRect(hwnd, out var rect)) return 0;
        var next = rect.Bounds;
        if (moving) next.Location = new(pos.X, pos.Y);
        if (sizing) next.Size = new(pos.Width, pos.Height);
        var screen = !moving ? Screen.FromHandle(hwnd) : dragging
            ? Screen.FromPoint(System.Windows.Forms.Cursor.Position) : Screen.FromRectangle(next);
        var fit = CaptionPlacement.Fit(next, CaptionPlacement.Area(screen.Bounds, VisualTreeHelper.GetDpi(this).DpiScaleX));
        if (fit == next) return 0;
        if (fit.Location != next.Location) pos.Flags &= ~NoMove;
        if (fit.Size != next.Size) pos.Flags &= ~NoSize;
        (pos.X, pos.Y, pos.Width, pos.Height) = (fit.X, fit.Y, fit.Width, fit.Height);
        Marshal.StructureToPtr(pos, lParam, false);
        return 0;
    }

    internal void Render(Caption[] rows, double fontSize, bool history, bool resetPosition = false)
    {
        if (resetPosition || (!history && normalHeight == null))
        {
            // Anchor the collapsed layout first, even if the history key is held during reset.
            Board.Render(history ? rows.TakeLast(Timeline.DefaultCapacity).ToArray() : rows, fontSize, MaxHeight);
            if (!resetPosition) return;
            normalHeight = null;
            UpdateLayout();
            FitToDisplay(useDefault: true);
            if (!history) return;
        }

        // Even the three rows on release can be taller if long messages arrived during the hold.
        normalHeight ??= ActualHeight;
        double bottom = Top + ActualHeight;
        var dpi = VisualTreeHelper.GetDpi(this);
        var area = CaptionPlacement.Area(Screen.FromHandle(Handle).Bounds, dpi.DpiScaleX);
        double limit = (PointToScreen(new Point(0, ActualHeight)).Y - area.Top) / dpi.DpiScaleY;
        Board.Render(rows, fontSize, limit);
        UpdateLayout();
        Top = bottom - ActualHeight;
        if (!history) normalHeight = null;
    }
    // Exclude this HWND before the first sample. Hiding it on each frame would flicker
    // and could leave stale pixels in either OCR or speaker detection.
    internal bool TryExcludeFromCapture()
    {
        var handle = new WindowInteropHelper(this).EnsureHandle();
        return OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)
            && SetWindowDisplayAffinity(handle, ExcludeFromCapture) && IsExcludedFromCapture;
    }
    internal bool IsExcludedFromCapture => GetWindowDisplayAffinity(Handle, out uint value) && value == ExcludeFromCapture;
    public void Lock(bool value)
    {
        Locked = value;
        Board.BorderBrush = value ? CaptionBoard.DefaultBorder : Brushes.White;
        IsHitTestVisible = !value; Cursor = value ? Cursors.Arrow : Cursors.SizeAll;
        if (Handle == 0) return;
        ApplyWindowStyle(Handle, value);
    }
    internal static void ApplyWindowStyle(nint handle, bool locked)
    {
        var style = ReadStyle(handle, -20) | 0x08000000 | 0x80; // WS_EX_NOACTIVATE and WS_EX_TOOLWINDOW
        WriteStyle(handle, -20, locked ? style | 0x20 : style & ~0x20);
    }
}
