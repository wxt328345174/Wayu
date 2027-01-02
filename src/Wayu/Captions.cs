using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Rectangle = System.Drawing.Rectangle;
using Screen = System.Windows.Forms.Screen;

namespace Wayu;

public sealed class CaptionBoard : Border
{
    internal const double WaitingHeight = 128;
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
    internal Message? Reply { get; set; }
    readonly ReplyPanel replyPanel = new();
    internal bool ReserveReply { get; set; }
    internal ScrollViewer? ReplyViewport => Above == replyPanel.Container ? replyPanel.View : null;
    internal Border? ReplyLine => ReplyViewport != null && HasReplyLine ? replyPanel.Frame : null;
    internal IEnumerable<ScrollViewer> Viewports
    {
        get
        {
            if (ReplyViewport != null) yield return ReplyViewport;
            foreach (var view in layout.Children.OfType<ScrollViewer>()) yield return view;
        }
    }
    internal bool HasReplyLine => Phase != ReplyPhase.Idle || Reply != null;
    internal void SetReplyOpacity(double opacity)
    {
        if (replyPanel.Frame.Opacity == opacity) return;
        replyPanel.Frame.Opacity = opacity;
        InvalidateVisual();
    }
    internal ReplyPhase Phase { get; set; }

    public CaptionBoard()
    {
        // A reflow can change the visible frame without resizing the board.
        replyPanel.View.SizeChanged += (_, _) => InvalidateVisual();
        Background = Color(Options.DefaultBackground, Options.DefaultBackgroundOpacity);
        MinHeight = WaitingHeight;
        BorderBrush = DefaultBorder;
        BorderThickness = new(1);
        CornerRadius = new(10);
        Padding = new(16, 8, 16, 4);
        layout.Effect = new DropShadowEffect { BlurRadius = 3, ShadowDepth = 1, Direction = 270, Opacity = 1 };
        Child = layout;
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (ReplyViewport == null)
        {
            base.OnRender(dc);
            return;
        }

        // Both frames keep their own rounded edges. Only the upper one fades.
        double split = replyPanel.Container.ActualHeight;
        double stroke = BorderThickness.Top;
        double radius = CornerRadius.TopLeft - stroke / 2;
        var pen = new Pen(BorderBrush, stroke);
        void DrawSection(double top, double bottom)
        {
            if (RenderSize.Width <= stroke || bottom - top <= stroke) return;
            var rect = new Rect(stroke / 2, top + stroke / 2, RenderSize.Width - stroke, bottom - top - stroke);
            dc.DrawRoundedRectangle(Background, pen, rect, radius, radius);
        }
        DrawSection(split, RenderSize.Height);
        if (!HasReplyLine) return;
        dc.PushOpacity(replyPanel.Frame.Opacity);
        DrawSection(ReplyTop, split - ReplyGap);
        dc.Pop();
    }
    const double ReplyGap = 4;
    internal double ReplyTop => replyPanel.View.TranslatePoint(new Point(), replyPanel.Container).Y;
    static readonly FontFamily CaptionFont = new("Segoe UI, Microsoft YaHei UI");
    static readonly FontFamily ChineseFont = new("Microsoft YaHei UI, Segoe UI"), JapaneseFont = new("Yu Gothic UI, Meiryo UI, Segoe UI");
    static readonly XmlLanguage ChineseText = XmlLanguage.GetLanguage("zh-CN"), JapaneseText = XmlLanguage.GetLanguage("ja-JP"),
        NeutralText = XmlLanguage.GetLanguage("en-US");

    static void ApplyLanguage(TextBlock block, CaptionLanguage language) => (block.FontFamily, block.Language) = language switch
    {
        CaptionLanguage.Chinese => (ChineseFont, ChineseText),
        CaptionLanguage.Japanese => (JapaneseFont, JapaneseText),
        _ => (CaptionFont, NeutralText)
    };

    static TextBlock Text(string value, double font, Brush color, CaptionLanguage language = CaptionLanguage.Neutral)
    {
        var text = new TextBlock
        {
            Text = value, FontSize = font, Foreground = color, VerticalAlignment = VerticalAlignment.Top,
            TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.None
        };
        ApplyLanguage(text, language);
        return text;
    }
    public static Caption[] Sample(bool japan = false)
    {
        Message[] sample = japan ? [
            new(1, 1, Source.Voice, "队友", "Aメインに二人", "A大两个"),
            new(2, 2, Source.Voice, "队友", "ジェット one HP", "捷风一滴血"),
            new(3, 3, Source.Voice, "队友", "裏取り注意", "小心绕后")] : [
            new(1, 1, Source.Chat, "聖祈", "Wait for me", "等我一下") { Channel = "队伍" },
            new(2, 2, Source.Voice, "蘇法", "Two mid one B", "中路两个 B 点一个"),
            new(3, 3, Source.Chat, "我", "Watch flank", "小心绕后") { Channel = "队伍" }];
        return sample.Select((m, i) => new Caption(m with
        {
            OriginalLanguage = japan ? CaptionLanguage.Japanese : CaptionLanguage.Neutral,
            TranslationLanguage = CaptionLanguage.Chinese
        }, i == sample.Length - 1)).ToArray();
    }

    // Keep these elements attached throughout a recording. Only the text and opacity change.
    sealed class ReplyPanel
    {
        readonly TextBlock label = Text("转译", 14, Speech);
        readonly TextBlock translated = Text("", 18, Brushes.White);
        readonly TextBlock original = Text("", 14, Brushes.White);
        readonly TextBlock status = Text("", 13, Speech);
        readonly ColumnDefinition statusColumn = new() { Width = new(1, GridUnitType.Star) };
        public readonly Border Frame;
        public readonly ScrollViewer View;
        public readonly Border Container;
        Message? displayed;

        public ReplyPanel()
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new() { Width = new(2, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(statusColumn);
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            label.FontWeight = translated.FontWeight = status.FontWeight = FontWeights.SemiBold;
            label.Margin = new(0, 2, 10, 0);
            status.TextAlignment = TextAlignment.Right;
            status.Margin = new(8, 2, 0, 0);
            original.Margin = new(0, 2, 0, 0);
            Grid.SetColumn(translated, 1);
            Grid.SetColumn(status, 2);
            Grid.SetColumn(original, 1);
            Grid.SetColumnSpan(original, 2);
            Grid.SetRow(original, 1);
            grid.Children.Add(label);
            grid.Children.Add(translated);
            grid.Children.Add(original);
            grid.Children.Add(status);
            Frame = new Border { Child = grid, VerticalAlignment = VerticalAlignment.Top };
            View = new ScrollViewer
            {
                Content = Frame, VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, Focusable = false
            };
            Container = new Border
            {
                Child = View, Padding = new(0, 0, 0, 14 + ReplyGap)
            };
        }

        public void Configure(double fontSize, double labelSize, bool reserved, double limit)
        {
            label.FontSize = labelSize;
            translated.FontSize = fontSize;
            original.FontSize = Math.Max(13, fontSize - 4);
            // Keep one line in each language during recording and translation.
            translated.MinHeight = translated.FontSize * 1.4;
            original.MinHeight = original.FontSize * 1.4;
            Container.MaxHeight = limit;
            // Only the overlay needs a stable native surface. The visible panel is
            // bottom-aligned and grows to fit the actual wrapped text.
            Container.Height = reserved && double.IsFinite(limit) ? limit : double.NaN;
        }

        public void Update(ReplyPhase phase, Message? reply)
        {
            bool pendingReply = phase == ReplyPhase.Translating && reply?.PendingTranslation == true ||
                phase == ReplyPhase.Speaking && reply != null;
            if (phase != ReplyPhase.Idle && !pendingReply) reply = null;
            if (displayed != reply) View.ScrollToTop();
            displayed = reply;
            Container.Visibility = phase == ReplyPhase.Idle && reply == null ? Visibility.Hidden : Visibility.Visible;
            bool originalOnly = reply?.OriginalOnly == true;
            label.Text = originalOnly ? "原文" : "转译";
            AutomationProperties.SetHelpText(label, reply == null || originalOnly ? "" : reply.JapaneseOutput ? "中译日" : "中译英");
            translated.Text = reply?.Translation ?? "";
            original.Text = originalOnly ? "" : reply?.Original ?? "";
            original.Visibility = originalOnly ? Visibility.Collapsed : Visibility.Visible;
            ApplyLanguage(translated, reply?.TranslationLanguage ?? CaptionLanguage.Neutral);
            ApplyLanguage(original, reply?.OriginalLanguage ?? CaptionLanguage.Neutral);
            var previousStatus = status.Text;
            status.Text = phase == ReplyPhase.Preparing ? "准备中" :
                phase == ReplyPhase.Recording ? "录音中" :
                phase == ReplyPhase.Translating ? "翻译中" :
                phase == ReplyPhase.Speaking ? "播报中" :
                reply?.VoiceOutput == VoiceOutputResult.Played ? (reply.JapaneseOutput ? "日文已播报" : "英文已播报") :
                reply?.VoiceOutput == VoiceOutputResult.BothPlayed ? "已播报 · 已写入虚拟麦克风" :
                reply?.VoiceOutput == VoiceOutputResult.GamePlayed ? "已写入虚拟麦克风" :
                reply?.VoiceOutput == VoiceOutputResult.LocalPlayedGameUnavailable ? "已播报 · 游戏未接入" :
                reply?.VoiceOutput == VoiceOutputResult.GamePlayedLocalUnavailable ? "已写入虚拟麦克风 · 本机未播报" :
                reply?.VoiceOutput == VoiceOutputResult.GameUnavailable ? "游戏麦克风待配置" :
                reply?.VoiceOutput == VoiceOutputResult.GameWaiting ? "等待游戏采集" :
                reply?.VoiceOutput == VoiceOutputResult.GameNotForeground ? "请切回游戏" :
                reply?.VoiceOutput == VoiceOutputResult.LocalUnavailable ? "本机设备不可用" :
                reply?.VoiceOutput == VoiceOutputResult.OutputUnavailable ? "播报设备未接入" :
                reply?.VoiceOutput == VoiceOutputResult.UnsupportedBackend ? "当前语音模型不支持" :
                reply?.VoiceOutput == VoiceOutputResult.Failed ? "语音播报失败" :
                reply?.VoiceOutput == VoiceOutputResult.Canceled ? "已取消播报" : reply?.Copy switch
            {
                CopyResult.Copied when originalOnly => "原文已复制",
                CopyResult.Copied => reply.JapaneseOutput ? "日文已复制" : "英文已复制",
                CopyResult.Command => "未复制 · 含斜杠指令",
                CopyResult.Changed => "未复制 · 已保留新的剪贴板内容",
                CopyResult.Busy => "未复制 · 剪贴板被占用",
                CopyResult.Failed => "未复制 · 剪贴板不可用",
                _ => ""
            };
            if (status.Text != previousStatus && status.Text.Length != 0) Motion.Enter(status, .45, 0, 110);
            status.Foreground = phase == ReplyPhase.Speaking || reply?.VoiceOutput is VoiceOutputResult.Played or VoiceOutputResult.BothPlayed or VoiceOutputResult.GamePlayed ? Speech :
                reply?.VoiceOutput is VoiceOutputResult.Failed or VoiceOutputResult.Canceled or VoiceOutputResult.LocalPlayedGameUnavailable or VoiceOutputResult.GamePlayedLocalUnavailable or VoiceOutputResult.GameUnavailable or VoiceOutputResult.GameWaiting or VoiceOutputResult.GameNotForeground or VoiceOutputResult.LocalUnavailable or VoiceOutputResult.OutputUnavailable or VoiceOutputResult.UnsupportedBackend ? Warning :
                reply?.Copy is null or CopyResult.Copied ? Speech : Warning;
            status.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            statusColumn.MaxWidth = status.Text.Length == 0 ? 0 : Math.Min(112, status.DesiredSize.Width + 1);
            Frame.Child.InvalidateMeasure();
            Frame.InvalidateMeasure();
            View.InvalidateMeasure();
            Container.InvalidateMeasure();
        }
    }

    internal void UpdateReply()
    {
        replyPanel.Update(Phase, Reply);
        InvalidateVisual();
    }

    internal FrameworkElement? Above { get; private set; }

    static Border Separator() => new() { Height = 1, Background = Divider, Margin = new(0, 6, 0, 6) };

    // Only the overlay has separate bounds above and below the saved position.
    readonly (long Id, bool Pending)[] previousRows = new (long, bool)[Timeline.HistoryCapacity];
    int previousCount;
    bool wasHistory;
    long lastArrivalTick = -90;
    readonly RowSlot[] slots = Enumerable.Range(0, Timeline.HistoryCapacity).Select(_ => new RowSlot()).ToArray();
    readonly StackPanel older = new(), recent = new() { VerticalAlignment = VerticalAlignment.Top };
    readonly ScrollViewer olderScroll = CreateScroll(), recentScroll = CreateScroll();
    readonly TextBlock brand = Text("瓦语", 14, Neutral);

    static ScrollViewer CreateScroll() => new()
    {
        VerticalAlignment = VerticalAlignment.Top,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, Focusable = false
    };

    static FrameworkElement Viewport(ScrollViewer view, StackPanel body, double limit)
    {
        if (!double.IsFinite(limit)) return body;
        view.MaxHeight = limit;
        view.Content = body;
        return view;
    }

    sealed class RowSlot
    {
        public readonly Grid Line = new();
        public readonly Border Rule = Separator();
        public readonly TextBlock Who = Text("", 14, Team);
        public readonly TextBlock Primary = Text("", 18, Brushes.White);
        public readonly TextBlock Original = Text("", 14, Brushes.White);
        public readonly StackPanel Pair = new();

        public RowSlot()
        {
            Line.ColumnDefinitions.Add(new());
            Line.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            Who.FontWeight = Primary.FontWeight = FontWeights.SemiBold;
            Grid.SetColumn(Pair, 1);
            Line.Children.Add(Who);
            Line.Children.Add(Pair);
            Pair.Children.Add(Primary);
        }

        static void ResetMotion(UIElement element)
        {
            if (element.HasAnimatedProperties) Motion.Stop(element, OpacityProperty);
            if (element.Opacity != 1) element.Opacity = 1;
            if (element.RenderTransform is TransformGroup group)
                foreach (Transform child in group.Children)
                    if (child is TranslateTransform t)
                    {
                        Motion.Stop(t, TranslateTransform.YProperty);
                        if (t.Y != 0) t.Y = 0;
                    }
        }

        public void Reset()
        {
            ResetMotion(Line);
            ResetMotion(Primary);
            if (Pair.Children.Count > 1) Pair.Children.RemoveAt(1);
            Clear(Who, 14, Team);
            Clear(Primary, 18, Brushes.White);
            Clear(Original, 14, Brushes.White);
        }

        static void Clear(TextBlock block, double size, Brush brush)
        {
            block.Text = "";
            ApplyLanguage(block, CaptionLanguage.Neutral);
            block.FontSize = size;
            block.Foreground = brush;
            block.Margin = default;
            block.MinHeight = 0;
            block.Visibility = Visibility.Visible;
            AutomationProperties.SetHelpText(block, "");
        }
    }

    public void Render(Caption[] rows, double fontSize, bool hideReply = false,
        double above = double.PositiveInfinity, double below = double.PositiveInfinity)
    {
        MinHeight = WaitingHeight;
        bool showPanel = !hideReply && (ReserveReply || HasReplyLine);
        bool reuse = showPanel && Above == replyPanel.Container;
        if (reuse) layout.Children.RemoveRange(1, layout.Children.Count - 1);
        else layout.Children.Clear();
        olderScroll.Content = recentScroll.Content = null;
        olderScroll.ScrollToTop();
        recentScroll.ScrollToTop();
        older.Children.Clear();
        recent.Children.Clear();
        foreach (var slot in slots) slot.Reset();
        layout.InvalidateMeasure();
        InvalidateMeasure();
        Above = null;
        double labelSize = Math.Clamp(fontSize - 4, 13, 16);
        if (showPanel) replyPanel.Configure(fontSize, labelSize, ReserveReply, above);
        UpdateReply();
        if (rows.Length == 0 && !showPanel)
        {
            previousCount = 0;
            wasHistory = hideReply;
            return;
        }
        int split = double.IsFinite(above) && hideReply ? Math.Max(0, rows.Length - Timeline.DefaultCapacity) : 0;
        for (int i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            var lines = i < split ? older : recent;
            var slot = i < slots.Length ? slots[i] : new RowSlot();

            var m = row.Message;
            bool all = m.Source == Source.Chat && m.Channel != null && ChatLine.NormalizeChannel(m.Channel) == "全体";
            slot.Line.ColumnDefinitions[0].Width = new(4 * labelSize + 12);
            var (label, brush) = (m.FromSelf, all) switch
            {
                (true, true) => ("我·全体", Self),
                (true, false) => ("我", Self),
                (false, true) => ("全体玩家", m.TeamColor ? Team : All),
                _ => ("队伍", Team)
            };
            var who = slot.Who;
            who.Text = label;
            who.FontSize = labelSize;
            who.Foreground = brush;
            who.Margin = new(0, (fontSize - labelSize) * 0.75, 0, 0);
            AutomationProperties.SetHelpText(who, m.Source switch
            {
                Source.Voice => "语音", _ => "文字"
            });

            var primary = slot.Primary;
            primary.Text = row.Primary;
            primary.FontSize = fontSize;
            ApplyLanguage(primary, row.PrimaryLanguage);
            if (m.PendingTranslation && row.Latest) primary.MinHeight = fontSize * 1.4;
            if (row.Secondary is { } secondary)
            {
                var original = slot.Original;
                original.Text = secondary;
                original.FontSize = Math.Max(13, fontSize - 4);
                ApplyLanguage(original, m.OriginalLanguage);
                original.Margin = new(0, 2, 0, 0);
                slot.Pair.Children.Add(original);
            }
            lines.Children.Add(slot.Line);
            if (i + 1 < rows.Length) lines.Children.Add(slot.Rule);
        }
        Above = split > 0 ? Viewport(olderScroll, older, above) : showPanel ? replyPanel.Container : null;
        if (Above != null)
        {
            DockPanel.SetDock(Above, Dock.Top);
            if (!reuse) layout.Children.Add(Above);
            double inset = Padding.Left + Padding.Right + BorderThickness.Left + BorderThickness.Right;
            double width = ActualWidth > inset ? ActualWidth - inset : double.PositiveInfinity;
            Above.Measure(new Size(width, double.PositiveInfinity));
            MinHeight += Above.DesiredSize.Height;
        }
        brand.FontWeight = FontWeights.Bold;
        brand.HorizontalAlignment = HorizontalAlignment.Left;
        brand.VerticalAlignment = VerticalAlignment.Bottom;
        DockPanel.SetDock(brand, Dock.Bottom);
        layout.Children.Add(brand);
        brand.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double chrome = Padding.Top + Padding.Bottom + BorderThickness.Top + BorderThickness.Bottom;
        layout.Children.Add(Viewport(recentScroll, recent, Math.Max(1, below - chrome - brand.DesiredSize.Height)));
        AnimateRows(rows, hideReply, split);
    }

    // 仅比较两个小快照。视觉行会复用，不能用行号判断新消息或补译。
    void AnimateRows(Caption[] rows, bool history, int split)
    {
        int count = Math.Min(rows.Length, previousRows.Length);
        if (Motion.CanAnimate(this))
        {
            if (!wasHistory && history && split > 0) Motion.Enter(older, .35, 0, 140);
            else if (wasHistory == history)
            {
                long now = Environment.TickCount64;
                for (int i = count - 1; i >= 0; --i)
                {
                    var message = rows[i].Message;
                    int j = 0;
                    while (j < previousCount && previousRows[j].Id != message.Id) j++;
                    if (j < previousCount)
                    {
                        if (previousRows[j].Pending && !message.PendingTranslation)
                            Motion.Enter(slots[i].Primary, .45, 2, 120);
                    }
                    else if (now - lastArrivalTick >= 90)
                    {
                        Motion.Enter(slots[i].Line, .72, 3, 115);
                        lastArrivalTick = now;
                    }
                }
            }
        }
        for (int i = 0; i < count; ++i)
            previousRows[i] = (rows[i].Message.Id, rows[i].Message.PendingTranslation);
        previousCount = count;
        wasHistory = history;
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
    // WCA_EXCLUDED_FROM_DDA targets Desktop Duplication. Display affinity can
    // make ShadowPlay stop recording the entire desktop as protected content.
    const int ExcludedFromDda = 24;
    [StructLayout(LayoutKind.Sequential)]
    struct CompositionAttribute
    {
        public int Attribute;
        public nint Data;
        public uint Size;
    }
    [DllImport("user32.dll", ExactSpelling = true)]
    static extern bool SetWindowCompositionAttribute(nint handle, ref CompositionAttribute attribute);
    [DllImport("user32.dll", ExactSpelling = true)]
    static extern bool GetWindowCompositionAttribute(nint handle, ref CompositionAttribute attribute);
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
    readonly System.Windows.Threading.DispatcherTimer badgeTimer = new() { Interval = TimeSpan.FromMilliseconds(1060) };
    internal readonly TextBlock LockBadge = new()
    {
        Background = new SolidColorBrush(Color.FromArgb(190, 20, 24, 32)), Foreground = Brushes.White,
        FontSize = 12, Padding = new Thickness(6, 2, 6, 2), Visibility = Visibility.Collapsed
    };
    nint Handle => new WindowInteropHelper(this).Handle;
    Func<Screen>? dragScreen;
    bool positioning, displayChanging;
    double? layoutAnchor;
    // The HWND also covers the space above the captions. Its current coordinates
    // may be transient (display changes, history, reply layout) and are not preferences.
    internal Point CaptionPosition { get; private set; }
    internal event Action? DisplayChanged;
    internal event Action? DragCompleted;
    readonly System.Windows.Threading.DispatcherTimer scrollTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    long scrollStarted, replyStarted;
    (long Id, bool Pending)? scrollingReply;
    internal void ScrollOverflow(long now)
    {
        // A locked overlay is click-through. Expose all lines without capturing the wheel.
        bool pending = false;
        foreach (var view in Board.Viewports)
        {
            if (view.ScrollableHeight <= 0) continue;
            double offset;
            if (view == Board.ReplyViewport && scrollingReply != null)
            {
                // Reach the end before the five-second reply starts fading.
                double fraction = Math.Clamp((now - replyStarted - 600) / 3600d, 0, 1);
                offset = view.ScrollableHeight * fraction;
            }
            else
            {
                // Read through the overflow once, then keep the latest line in view.
                double elapsed = (now - scrollStarted) / 1000d;
                offset = Math.Clamp((elapsed - 1) * 36, 0, view.ScrollableHeight);
            }
            view.ScrollToVerticalOffset(offset);
            pending |= offset < view.ScrollableHeight;
        }
        if (!pending) scrollTimer.Stop();
    }
    public bool Locked { get; private set; }
    public Overlay(Options options)
    {
        scrollTimer.Tick += (_, _) => ScrollOverflow(Environment.TickCount64);
        badgeTimer.Tick += (_, _) =>
        {
            badgeTimer.Stop();
            Motion.FadeOut(LockBadge, onCompleted: () => LockBadge.Visibility = Visibility.Collapsed);
        };
        Closed += (_, _) => { scrollTimer.Stop(); badgeTimer.Stop(); };
        Title = "瓦语字幕";
        AllowsTransparency = true; WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
        Background = Brushes.Transparent; Topmost = true; ShowActivated = false; ShowInTaskbar = false;
        // EnsureHandle creates the native window before the first SizeToContent measurement.
        Width = 405; Height = Board.MinHeight; SizeToContent = SizeToContent.Height; Content = new Grid
        {
            Children = { Board, new Canvas { IsHitTestVisible = false, Children = { LockBadge } } }
        };
        Canvas.SetRight(LockBadge, 6);
        Canvas.SetBottom(LockBadge, 4);
        Left = options.Left ?? CaptionPlacement.Gap;
        Top = options.Top ?? CaptionPlacement.DefaultTop(SystemParameters.PrimaryScreenHeight);
        SourceInitialized += (_, _) =>
        {
            Lock(options.Locked);
            HwndSource.FromHwnd(Handle)!.AddHook(ConstrainWindow);
            FitToDisplay();
            CaptionPosition = new(Left, Top);
        };
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed)
                Drag(DragMove, () => Screen.FromPoint(System.Windows.Forms.Cursor.Position));
        };
    }

    internal void Drag(Action move, Func<Screen> screen)
    {
        if (Locked || dragScreen != null) return;
        var before = RestoreBounds.TopLeft;
        dragScreen = screen;
        try { move(); }
        finally { dragScreen = null; }
        if (Handle == 0) return;
        FitToDisplay();
        var after = RestoreBounds.TopLeft;
        if (after == before) return;
        CaptionPosition = new(after.X, after.Y + (Board.Above?.ActualHeight ?? 0));
        DragCompleted?.Invoke();
    }

    internal void RestorePosition(Point anchor)
    {
        Place(anchor.X, anchor.Y, VisualTreeHelper.GetDpi(this));
        FitToDisplay();
        CaptionPosition = anchor;
    }

    void Place(double left, double top, DpiScale dpi)
    {
        positioning = true;
        try
        {
            if (Math.Abs(Left - left) * dpi.DpiScaleX > 0.5) Left = left;
            if (Math.Abs(Top - top) * dpi.DpiScaleY > 0.5) Top = top;
        }
        finally { positioning = false; }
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
        Place(fit.Left / dpi.DpiScaleX, fit.Top / dpi.DpiScaleY, dpi);
    }

    // Clamp before Windows applies each drag step or SizeToContent resize, including while locked.
    nint ConstrainWindow(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int PositionChanging = 0x0046, DisplayChangedMessage = 0x007E, DpiChangedMessage = 0x02E0;
        const uint NoSize = 1, NoMove = 2;
        if (!displayChanging && message is (DisplayChangedMessage or DpiChangedMessage))
        {
            displayChanging = true;
            Dispatcher.BeginInvoke(() =>
            {
                displayChanging = false;
                if (Handle == 0 || dragScreen != null) return;
                FitToDisplay();
                DisplayChanged?.Invoke();
            });
        }
        if (message != PositionChanging) return 0;
        var pos = Marshal.PtrToStructure<WindowPos>(lParam);
        bool moving = (pos.Flags & NoMove) == 0, sizing = (pos.Flags & NoSize) == 0;
        if ((!moving && !sizing) || !GetWindowRect(hwnd, out var rect)) return 0;
        var next = rect.Bounds;
        if (moving) next.Location = new(pos.X, pos.Y);
        if (sizing) next.Size = new(pos.Width, pos.Height);
        var dpi = VisualTreeHelper.GetDpi(this);
        var target = next;
        // Only a drag, a display change or our own layout may reposition the HWND.
        if (moving && dragScreen == null && !positioning && !displayChanging)
            target.Location = rect.Bounds.Location;
        var screen = moving ? dragScreen?.Invoke() ?? Screen.FromRectangle(target) : Screen.FromHandle(hwnd);
        // Move and resize together so the old top is never shown with the new height.
        if (sizing && dragScreen == null && layoutAnchor is double anchor)
            target.Y = (int)Math.Round((anchor - (Board.Above?.DesiredSize.Height ?? 0)) * dpi.DpiScaleY);
        var fit = CaptionPlacement.Fit(target, CaptionPlacement.Area(screen.Bounds, dpi.DpiScaleX));
        if (fit == next) return 0;
        if (fit.Location != next.Location) pos.Flags &= ~NoMove;
        if (fit.Size != next.Size) pos.Flags &= ~NoSize;
        (pos.X, pos.Y, pos.Width, pos.Height) = (fit.X, fit.Y, fit.Width, fit.Height);
        Marshal.StructureToPtr(pos, lParam, false);
        return 0;
    }

    internal void Render(Caption[] rows, double fontSize, bool history, bool resetPosition = false)
    {
        if (resetPosition)
        {
            Board.Render([], fontSize, hideReply: true);
            UpdateLayout();
            FitToDisplay(useDefault: true);
            CaptionPosition = new(Left, Top);
        }
        var dpi = VisualTreeHelper.GetDpi(this);
        var screen = Screen.FromHandle(Handle).Bounds;
        var area = CaptionPlacement.Area(screen, dpi.DpiScaleX);
        // DragMove pumps messages. Follow the cursor when a caption arrives mid-drag.
        Point anchor = dragScreen == null ? CaptionPosition :
            new(Left, Top + (Board.Above?.ActualHeight ?? 0));
        double leftEdge = area.Left / dpi.DpiScaleX;
        double rightEdge = area.Right / dpi.DpiScaleX;
        double topEdge = area.Top / dpi.DpiScaleY;
        double bottomEdge = area.Bottom / dpi.DpiScaleY;
        if (anchor.X >= rightEdge || anchor.X + Width <= leftEdge ||
            anchor.Y >= bottomEdge || anchor.Y + CaptionBoard.WaitingHeight <= topEdge)
            anchor = new(leftEdge, (screen.Top + CaptionPlacement.DefaultTop(screen.Height)) / dpi.DpiScaleY);
        double left = Math.Clamp(anchor.X, leftEdge, Math.Max(leftEdge, rightEdge - Width));
        // Reserve a readable viewport only when the saved line is flush with an edge.
        bool hasUpper = history ? rows.Length > Timeline.DefaultCapacity : Board.ReserveReply || Board.HasReplyLine;
        double upperLimit = Math.Max(topEdge, bottomEdge - CaptionBoard.WaitingHeight);
        double position = Math.Clamp(anchor.Y, Math.Min(topEdge + (hasUpper ? 48 : 0), upperLimit), upperLimit);
        double above = position - topEdge;
        // Leave room to drag the unlocked window upwards. When locked, make all
        // available space usable without moving the HWND as a reply arrives.
        if (!Locked && !history) above = Math.Min(above, 6 * fontSize);
        Board.Render(rows, fontSize, hideReply: history, above: above, below: bottomEdge - position);
        layoutAnchor = position;
        try { UpdateLayout(); }
        finally { layoutAnchor = null; }
        // Equal-height replacements may not generate a native resize.
        // Before Show, ActualHeight is still 0; use the measured height and pre-size the HWND.
        double aboveHeight = Board.Above == null ? 0 :
            Board.Above.ActualHeight > 0 ? Board.Above.ActualHeight : Board.Above.DesiredSize.Height;
        double targetTop = Math.Clamp(position - aboveHeight, topEdge,
            Math.Max(topEdge, bottomEdge - (ActualHeight > 0 ? ActualHeight : Board.MinHeight)));
        Place(left, targetTop, dpi);
        if (!IsVisible)
        {
            Height = Board.MinHeight;
            SizeToContent = SizeToContent.Height;
        }
        scrollStarted = Environment.TickCount64;
        RefreshScrolling();
    }

    internal void UpdateReply()
    {
        Board.UpdateReply();
        Board.UpdateLayout();
        RefreshScrolling();
    }

    void RefreshScrolling()
    {
        (long Id, bool Pending)? currentReply = Board.Reply is { } reply ? (reply.Id, reply.PendingTranslation) : null;
        if (scrollingReply != currentReply)
        {
            scrollingReply = currentReply;
            replyStarted = Environment.TickCount64;
        }
        scrollTimer.IsEnabled = Board.Viewports.Any(v => v.ScrollableHeight > 0);
    }
    // Configure and verify once, before Show. Never hide or move the window per frame.
    internal bool PrepareForCapture(bool readsChat)
    {
        var handle = new WindowInteropHelper(this).EnsureHandle();
        return !readsChat || CheckDdaExclusion(handle, enable: true);
    }
    internal bool IsExcludedFromDuplication => CheckDdaExclusion(Handle, enable: false);
    static unsafe bool CheckDdaExclusion(nint handle, bool enable)
    {
        int excluded = 1; // Win32 BOOL
        var attribute = new CompositionAttribute
        {
            Attribute = ExcludedFromDda, Data = (nint)(&excluded), Size = sizeof(int)
        };
        try
        {
            if (enable && !SetWindowCompositionAttribute(handle, ref attribute)) return false;
            excluded = 0;
            return GetWindowCompositionAttribute(handle, ref attribute) && excluded != 0;
        }
        catch (EntryPointNotFoundException) { return false; }
    }
    public void Lock(bool value)
    {
        if (Locked != value && IsVisible)
        {
            LockBadge.Text = value ? "位置已锁定" : "已解锁 · 可拖动";
            Motion.Stop(LockBadge, OpacityProperty);
            LockBadge.Opacity = 1;
            LockBadge.Visibility = Visibility.Visible;
            Motion.Enter(LockBadge, 0, 3, 130);
            badgeTimer.Stop();
            badgeTimer.Start();
        }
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
