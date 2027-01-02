using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Screen = System.Windows.Forms.Screen;

namespace Wayu;

// All drag arithmetic uses physical pixels relative to the chosen display, never desktop coordinates.
[Flags]
internal enum Grip { Draw = 0, Move = 1, Left = 2, Right = 4, Top = 8, Bottom = 16 }

internal readonly record struct AreaDrag(Region Initial, Grip Part, int X, int Y)
{
    internal static Grip Hit(Region box, int x, int y, int radius)
    {
        if (x < box.X - radius || x > box.Right + radius || y < box.Y - radius || y > box.Bottom + radius)
            return Grip.Draw;
        // Keep a draggable interior even for a single short line at high DPI.
        int dx = Math.Min(radius, box.Width / 3), dy = Math.Min(radius, box.Height / 3);
        var horizontal = x <= box.X + dx ? Grip.Left : x >= box.Right - dx ? Grip.Right : Grip.Draw;
        var vertical = y <= box.Y + dy ? Grip.Top : y >= box.Bottom - dy ? Grip.Bottom : Grip.Draw;
        var edge = horizontal | vertical;
        return edge == Grip.Draw ? Grip.Move : edge;
    }

    internal static Region Shift(Region b, int dx, int dy, int width, int height) =>
        b with { X = Math.Clamp(b.X + dx, 0, width - b.Width), Y = Math.Clamp(b.Y + dy, 0, height - b.Height) };

    internal Region At(int x, int y, int width, int height)
    {
        x = Math.Clamp(x, 0, width);
        y = Math.Clamp(y, 0, height);
        if (Part == Grip.Draw)
            return new(Math.Min(X, x), Math.Min(Y, y), Math.Abs(x - X), Math.Abs(y - Y));

        var b = Initial;
        int dx = x - X, dy = y - Y;
        if (Part == Grip.Move) return Shift(b, dx, dy, width, height);

        int left = Part.HasFlag(Grip.Left) ? Math.Clamp(b.X + dx, 0, b.Right - 1) : b.X;
        int right = Part.HasFlag(Grip.Right) ? Math.Clamp(b.Right + dx, b.X + 1, width) : b.Right;
        int top = Part.HasFlag(Grip.Top) ? Math.Clamp(b.Y + dy, 0, b.Bottom - 1) : b.Y;
        int bottom = Part.HasFlag(Grip.Bottom) ? Math.Clamp(b.Bottom + dy, b.Y + 1, height) : b.Bottom;
        return new(left, top, right - left, bottom - top);
    }
}

public partial class Calibration : Window
{
    [DllImport("user32", SetLastError = true)]
    static extern bool SetWindowPos(nint handle, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32")]
    static extern bool SetForegroundWindow(nint handle);

    readonly int width, height;
    internal Region Selection { get; private set; }
    AreaDrag? drag;
    bool activated;

    internal Calibration(int width, int height, Options options)
    {
        this.width = width;
        this.height = height;
        Selection = options.SizeMatches(width, height) && options.Chat is { } box && Valid(box)
            ? box : Options.ChatPreset(width, height);
        InitializeComponent();
        WorkspaceTheme.Apply(this, options.LightTheme);
        Activated += (_, _) => activated = true;
        Deactivated += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            if (activated && IsVisible && !IsActive) Close();
        });
    }

    bool switchScreen;
    void SwitchScreen(object sender, RoutedEventArgs e)
    {
        switchScreen = true;
        Close();
    }

    internal static int ScreenIndex(string[] devices, string saved, string fallback)
    {
        int index = Array.FindIndex(devices, d => string.Equals(d, saved, StringComparison.OrdinalIgnoreCase));
        return index >= 0 ? index : Math.Max(0, Array.IndexOf(devices, fallback));
    }

    internal static Screen ResolveScreen(Window owner, Options options, bool fromHotkey)
    {
        var ownerHandle = new WindowInteropHelper(owner).Handle;
        if (!fromHotkey)
        {
            var screens = Screen.AllScreens;
            return screens[ScreenIndex(screens.Select(s => s.DeviceName).ToArray(), options.ChatDisplay,
                Screen.FromHandle(ownerHandle).DeviceName)];
        }
        return Screen.FromPoint(System.Windows.Forms.Cursor.Position);
    }

    // Store physical coordinates relative to the display where the box was drawn.
    internal static (Region Box, int Width, int Height, string Device)? Pick(Window owner, Options options, bool fromHotkey = false)
    {
        var screen = ResolveScreen(owner, options, fromHotkey);
        bool owned = !fromHotkey || owner.IsVisible;
        while (true)
        {
            var screens = Screen.AllScreens;
            int index = Array.FindIndex(screens, s => s.DeviceName == screen.DeviceName);
            if (index < 0) throw new InvalidOperationException();
            var bounds = screen.Bounds;
            var editor = new Calibration(bounds.Width, bounds.Height, options);
            if (screens.Length > 1)
            {
                editor.SwitchScreenButton.Visibility = Visibility.Visible;
                editor.SwitchScreenButton.Content = $"切换屏幕 ({index + 1}/{screens.Length})";
            }
            if (owned) { editor.Owner = owner; owner.Hide(); }
            if (editor.ShowAt(bounds.X, bounds.Y))
            {
                if (!Screen.AllScreens.Any(s => s.DeviceName == screen.DeviceName && s.Bounds == bounds))
                    throw new InvalidOperationException();
                return (editor.Selection, bounds.Width, bounds.Height, screen.DeviceName);
            }
            if (!editor.switchScreen) return null;
            screen = screens[(index + 1) % screens.Length];
        }
    }

    internal bool ShowAt(int x, int y)
    {
        var handle = new WindowInteropHelper(this).EnsureHandle();
        uint flags = ShowActivated ? 0u : 0x10u;
        if (!SetWindowPos(handle, -1, x, y, width, height, flags))
        {
            int error = Marshal.GetLastWin32Error();
            Close();
            throw new Win32Exception(error);
        }
        if (ShowActivated)
            Loaded += (_, _) =>
            {
                if (!ShowActivated || !IsVisible) return;
                SetForegroundWindow(handle);
                Activate();
                Keyboard.Focus(Surface);
                if (Motion.CanAnimate(Surface))
                {
                    Motion.Enter(Scrim, 0, 0, 150);
                    Motion.Enter(Tools, 0, -8, 180);
                }
            };
        return ShowDialog() == true;
    }

    bool Valid(Region box) => box.Width is >= 90 and <= 1800 && box.Height is >= 16 and <= 850 && box.Within(width, height);

    double ScaleX => width / Surface.ActualWidth;
    double ScaleY => height / Surface.ActualHeight;
    internal (int X, int Y) Pixel(Point point) => (
        Math.Clamp((int)Math.Round(point.X * ScaleX), 0, width),
        Math.Clamp((int)Math.Round(point.Y * ScaleY), 0, height));

    void SurfaceResized(object sender, SizeChangedEventArgs e) => RefreshBox();

    void RefreshBox()
    {
        if (Surface.ActualWidth <= 0 || Surface.ActualHeight <= 0) return;
        Tools.MaxWidth = Math.Max(320, Surface.ActualWidth - 20);
        var b = Selection;
        var rect = new Rect(b.X / ScaleX, b.Y / ScaleY, b.Width / ScaleX, b.Height / ScaleY);
        ScreenMask.Rect = new Rect(Surface.RenderSize);
        Opening.Rect = rect;
        Canvas.SetLeft(Frame, rect.Left);
        Canvas.SetTop(Frame, rect.Top);
        Frame.Width = rect.Width;
        Frame.Height = rect.Height;
        Dimensions.Text = $"{b.Width} × {b.Height} 像素";
        bool valid = Valid(b);
        ApplyButton.IsEnabled = valid && drag == null;
        Hint.Text = valid ? "框内移动 · 边角缩放 · 框外重画 · 方向键微调 · Enter 保存 · Esc 取消" :
            "请将宽度调至 90～1800 像素，高度调至 16～850 像素。";
        double distance = (rect.Top + rect.Bottom - Surface.ActualHeight) / 2;
        var side = distance >= 0 ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        if (side != Tools.VerticalAlignment && (drag == null || Math.Abs(distance) >= 16))
        {
            Tools.VerticalAlignment = side;
            if (ShowActivated) Motion.Enter(Tools, .25, 0, 110);
        }
        PositionDiagram(rect);
    }

    void PositionDiagram(Rect rect)
    {
        double surfaceW = Surface.ActualWidth, surfaceH = Surface.ActualHeight;
        double toolsH = Tools.ActualHeight > 0 ? Tools.ActualHeight : Tools.DesiredSize.Height;
        bool toolsTop = Tools.VerticalAlignment == VerticalAlignment.Top;
        double safeTop = toolsTop ? toolsH + 26 : 12;
        double safeBottom = toolsTop ? surfaceH - 12 : surfaceH - toolsH - 26;

        // Collapsed elements return DesiredSize (0,0) in WPF; make Hidden while measuring.
        bool visible = DiagramCard.Visibility == Visibility.Visible;
        if (!visible) DiagramCard.Visibility = Visibility.Hidden;
        DiagramCard.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double dw = DiagramCard.DesiredSize.Width, dh = DiagramCard.DesiredSize.Height;
        if (dw <= 0 || dh <= 0 || safeBottom - safeTop < dh || surfaceW < dw + 24)
        {
            DiagramCard.Visibility = Visibility.Collapsed;
            return;
        }

        double maxLeft = surfaceW - dw - 12;
        double maxTop = safeBottom - dh;
        var avoid = Rect.Inflate(rect, 12, 12);

        double bottomAligned = Math.Clamp(rect.Bottom - dh, safeTop, maxTop);
        (double Left, double Top)[] candidates =
        [
            (Math.Clamp(rect.Right + 20, 12, maxLeft), bottomAligned),
            (Math.Clamp(surfaceW - dw - 16, 12, maxLeft), safeTop),
            (Math.Clamp(rect.Left - dw - 20, 12, maxLeft), bottomAligned),
            (16, safeTop)
        ];

        foreach (var (left, top) in candidates)
        {
            var box = new Rect(left, top, dw, dh);
            if (!box.IntersectsWith(avoid))
            {
                bool moved = !visible || Math.Abs(Canvas.GetLeft(DiagramCard) - left) > 40 ||
                    Math.Abs(Canvas.GetTop(DiagramCard) - top) > 40;
                Canvas.SetLeft(DiagramCard, left);
                Canvas.SetTop(DiagramCard, top);
                DiagramCard.Visibility = Visibility.Visible;
                if (moved && ShowActivated) Motion.Enter(DiagramCard, .25, 0, 110);
                return;
            }
        }
        DiagramCard.Visibility = Visibility.Collapsed;
    }

    Grip Hit(int x, int y) => AreaDrag.Hit(Selection, x, y, (int)Math.Ceiling(7 * ScaleX));

    static Cursor Pointer(Grip part) => part switch
    {
        Grip.Move => Cursors.SizeAll,
        Grip.Left or Grip.Right => Cursors.SizeWE,
        Grip.Top or Grip.Bottom => Cursors.SizeNS,
        (Grip.Left | Grip.Top) or (Grip.Right | Grip.Bottom) => Cursors.SizeNWSE,
        (Grip.Left | Grip.Bottom) or (Grip.Right | Grip.Top) => Cursors.SizeNESW,
        _ => Cursors.Cross
    };

    void Start(object sender, MouseButtonEventArgs e)
    {
        if (!Surface.CaptureMouse()) return;
        var (x, y) = Pixel(e.GetPosition(Surface));
        drag = new(Selection, Hit(x, y), x, y);
        Surface.Cursor = Pointer(drag.Value.Part);
        RefreshBox();
    }

    void Move(object sender, MouseEventArgs e)
    {
        var (x, y) = Pixel(e.GetPosition(Surface));
        if (drag is not { } active) { Surface.Cursor = Pointer(Hit(x, y)); return; }
        Selection = active.At(x, y, width, height);
        RefreshBox();
    }

    void End(object sender, MouseButtonEventArgs e)
    {
        if (drag is not { } active) return;
        var (x, y) = Pixel(e.GetPosition(Surface));
        Selection = active.At(x, y, width, height);
        if (Selection.Width == 0 || Selection.Height == 0) Selection = active.Initial;
        drag = null;
        Surface.ReleaseMouseCapture();
        Surface.Cursor = Pointer(Hit(x, y));
        RefreshBox();
    }

    void CaptureLost(object sender, MouseEventArgs e)
    {
        if (drag is not { } active) return;
        drag = null;
        Selection = active.Initial;
        RefreshBox();
    }

    void KeyPressed(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; Close(); return; }
        if (drag != null || e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down)) return;
        int x = e.Key == Key.Left ? -1 : e.Key == Key.Right ? 1 : 0;
        int y = e.Key == Key.Up ? -1 : e.Key == Key.Down ? 1 : 0;
        Selection = AreaDrag.Shift(Selection, x, y, width, height);
        RefreshBox();
        e.Handled = true;
    }

    void Apply(object sender, RoutedEventArgs e)
    {
        if (drag == null && Valid(Selection)) DialogResult = true;
    }
}
