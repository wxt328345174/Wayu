using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Wayu;

internal static class Motion
{
    internal static readonly TimeSpan Micro = TimeSpan.FromMilliseconds(110);
    internal static readonly TimeSpan Press = TimeSpan.FromMilliseconds(80);
    internal static readonly TimeSpan Release = TimeSpan.FromMilliseconds(140);
    internal static readonly TimeSpan Snap = TimeSpan.FromMilliseconds(165);
    internal static readonly TimeSpan Transition = TimeSpan.FromMilliseconds(200);
    internal static readonly TimeSpan Ambient = TimeSpan.FromMilliseconds(1300);

    static T Frozen<T>(T value) where T : Freezable { value.Freeze(); return value; }
    internal static readonly QuarticEase FluidOut = Frozen(new QuarticEase { EasingMode = EasingMode.EaseOut });
    internal static readonly CubicEase GentleOut = Frozen(new CubicEase { EasingMode = EasingMode.EaseOut });
    internal static readonly BackEase SwitchSpring = Frozen(new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = .08 });
    internal static readonly SineEase AmbientSine = Frozen(new SineEase { EasingMode = EasingMode.EaseInOut });

    [ThreadStatic] static bool? OverrideEnabled;
    [field: ThreadStatic] internal static bool? OverrideVisibleForTest { get; set; }
    internal static bool Enabled => OverrideEnabled ?? (SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast);

    static Motion()
    {
        SystemParameters.StaticPropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(SystemParameters.ClientAreaAnimation) or nameof(SystemParameters.HighContrast) or null or "")
                if (!Enabled) CancelAllActive();
        };
    }

    sealed class Scope(Action restore) : IDisposable
    {
        Action? undo = restore;
        public void Dispose() => Interlocked.Exchange(ref undo, null)?.Invoke();
    }

    internal static IDisposable SuppressForTest(bool? enabled)
    {
        var old = OverrideEnabled;
        OverrideEnabled = enabled;
        if (!Enabled) CancelAllActive();
        return new Scope(() => { OverrideEnabled = old; if (!Enabled) CancelAllActive(); });
    }

    [DllImport("user32.dll")]
    static extern bool IsWindowVisible(nint hwnd);

    internal static bool CanAnimate(DependencyObject? element)
    {
        if (!Enabled || element == null || element is UIElement { Visibility: not Visibility.Visible }) return false;
        if (OverrideVisibleForTest is bool visible) return visible;
        return element is Visual visual && element is not UIElement { IsVisible: false }
            && PresentationSource.FromVisual(visual) is HwndSource { Handle: not 0 } source
            && IsWindowVisible(source.Handle)
            && Window.GetWindow(element) is null or { IsVisible: true, WindowState: not WindowState.Minimized, Opacity: > 0 };
    }

    // 全局只持有弱引用。属性代次随对象回收，旧时钟无权清除后来的动画。
    static readonly ConditionalWeakTable<DependencyObject, Dictionary<DependencyProperty, long>> generations = new();
    static readonly List<WeakReference<Run>> active = [];
    static Run[] Snapshot()
    {
        lock (active)
        {
            active.RemoveAll(w => !w.TryGetTarget(out _));
            return active.Select(w => w.TryGetTarget(out var r) ? r : null).OfType<Run>().ToArray();
        }
    }

    internal static int ActiveCount => Snapshot().Length;

    sealed class Run(DependencyObject target, DependencyProperty property, long token, DependencyObject host, Action? done)
    {
        public DependencyObject Target => target;
        public DependencyProperty Property => property;
        Window? window;
        public void Start(AnimationTimeline animation)
        {
            lock (active) active.Add(new(this));
            if (host is UIElement ui) ui.IsVisibleChanged += VisibilityChanged;
            if (host is FrameworkElement fe) fe.Unloaded += Unloaded;
            window = Window.GetWindow(host);
            if (window != null)
            {
                window.StateChanged += WindowChanged;
                windowOpacity.AddValueChanged(window, WindowChanged);
            }
            animation.Completed += Completed;
            ((IAnimatable)target).BeginAnimation(property, animation, HandoffBehavior.SnapshotAndReplace);
        }

        void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) { if (!(bool)e.NewValue) Finish(true); }
        void Unloaded(object sender, RoutedEventArgs e) => Finish(true);
        void WindowChanged(object? sender, EventArgs e) { if (!CanAnimate(host)) Finish(true); }
        void Completed(object? sender, EventArgs e) => Finish(true);

        public void Finish(bool complete)
        {
            var map = generations.GetOrCreateValue(target);
            lock (active) active.RemoveAll(w => !w.TryGetTarget(out var r) || r == this);
            if (host is UIElement ui) ui.IsVisibleChanged -= VisibilityChanged;
            if (host is FrameworkElement fe) fe.Unloaded -= Unloaded;
            if (window != null)
            {
                window.StateChanged -= WindowChanged;
                windowOpacity.RemoveValueChanged(window, WindowChanged);
            }
            if (map[property] != token) return;
            map[property]++;
            ((IAnimatable)target).BeginAnimation(property, null);
            if (complete) done?.Invoke();
        }
    }

    static readonly DependencyPropertyDescriptor windowOpacity =
        DependencyPropertyDescriptor.FromProperty(UIElement.OpacityProperty, typeof(Window));

    internal static void CancelAllActive()
    {
        foreach (var r in Snapshot())
        {
            if (r.Target.CheckAccess()) r.Finish(true);
            else r.Target.Dispatcher.BeginInvoke(() => r.Finish(true));
        }
    }

    internal static void Stop(DependencyObject target, DependencyProperty dp)
    {
        if (!generations.TryGetValue(target, out var map) || !map.ContainsKey(dp)) return;
        Run? current = null;
        lock (active)
        {
            foreach (var weak in active)
                if (weak.TryGetTarget(out var run) && run.Target == target && run.Property == dp)
                {
                    current = run;
                    break;
                }
        }
        current?.Finish(false);
    }

    internal static void AnimateDouble(Animatable target, DependencyProperty dp, double to, TimeSpan duration,
        IEasingFunction? ease = null, double? from = null, DependencyObject? host = null, Action? onCompleted = null) =>
        Move(target, dp, to, duration, ease, from, host, onCompleted);

    // UIElement 和 Animatable 均实现 IAnimatable。先写终值，移除时钟即可收敛。
    static void Move(DependencyObject target, DependencyProperty dp, double to, TimeSpan duration,
        IEasingFunction? ease = null, double? from = null, DependencyObject? host = null, Action? done = null,
        AnimationTimeline? custom = null)
    {
        host ??= target;
        double sample = (double)target.GetValue(dp);
        Stop(target, dp);
        var map = generations.GetOrCreateValue(target);
        long token = map[dp] = map.GetValueOrDefault(dp) + 1;
        // SetCurrentValue 的临时强制值可能在挂接时钟时丢失。自有数值属性写入真实基础值。
        if (!target.GetValue(dp).Equals(to))
        {
            if (DependencyPropertyHelper.GetValueSource(target, dp).IsExpression) target.SetCurrentValue(dp, to);
            else target.SetValue(dp, to);
        }
        if (map[dp] != token) return;
        double start = from ?? sample;
        if (duration <= TimeSpan.Zero || (custom == null && (start == to || !double.IsFinite(start))) || !CanAnimate(host))
        {
            done?.Invoke();
            return;
        }
        new Run(target, dp, token, host, done).Start(custom ??
            new DoubleAnimation(start, to, duration) { EasingFunction = ease ?? GentleOut });
    }

    internal static TransformGroup EnsureTransformGroup(UIElement element)
    {
        if (element.RenderTransform is TransformGroup { IsFrozen: false } existing) return existing;
        var group = new TransformGroup();
        if (element.RenderTransform is TransformGroup old) group = old.CloneCurrentValue();
        else if (element.RenderTransform is { } t && t != Transform.Identity) group.Children.Add(t);
        element.SetCurrentValue(UIElement.RenderTransformProperty, group);
        return group;
    }

    internal static T EnsureTransform<T>(UIElement element) where T : Transform, new()
    {
        if (element.RenderTransform is T { IsFrozen: false } existing) return existing;
        var group = EnsureTransformGroup(element);
        if (group.Children.OfType<T>().FirstOrDefault(t => !t.IsFrozen) is { } child) return child;
        var transform = new T();
        if (transform is ScaleTransform) group.Children.Insert(0, transform);
        else group.Children.Add(transform);
        return transform;
    }

    static void Scale(UIElement e, double value, TimeSpan time, double? from = null, IEasingFunction? ease = null)
    {
        e.RenderTransformOrigin = new(.5, .5);
        var s = EnsureTransform<ScaleTransform>(e);
        Move(s, ScaleTransform.ScaleXProperty, value, time, ease, from, e);
        Move(s, ScaleTransform.ScaleYProperty, value, time, ease, from, e);
    }

    static readonly ConditionalWeakTable<DependencyObject, object> revealing = new();
    internal static void Reveal(FrameworkElement element, double slideY = -5, TimeSpan? duration = null)
    {
        for (var p = VisualTreeHelper.GetParent(element); p != null; p = VisualTreeHelper.GetParent(p))
            if (revealing.TryGetValue(p, out _) && Snapshot().Any(r => r.Target == p && r.Property == UIElement.OpacityProperty)) return;
        revealing.GetOrCreateValue(element);
        var time = duration ?? Transition;
        Move(EnsureTransform<TranslateTransform>(element), TranslateTransform.YProperty, 0, time, FluidOut, slideY, element);
        Move(element, UIElement.OpacityProperty, 1, time, from: 0, done: () => revealing.Remove(element));
    }

    internal static void RowHover(ListBoxItem row, bool hover, bool animate)
    {
        if (Part(row, "HoverFill") is { } fill)
            Move(fill, UIElement.OpacityProperty, hover ? 1 : 0, animate ? Press : TimeSpan.Zero);
    }

    internal static void SetVisible(FrameworkElement element, bool show, bool pop = false)
    {
        var next = show ? Visibility.Visible : Visibility.Collapsed;
        if (next == element.Visibility) return;
        bool enter = show && element.Visibility == Visibility.Collapsed;
        element.Visibility = next;
        if (!enter || !CanAnimate(element)) return;
        if (pop) PopIn(element);
        else Reveal(element);
    }

    internal static void Enter(UIElement element, double opacity, double y, int ms, double scale = 1, double x = 0)
    {
        if (!CanAnimate(element)) return;
        var time = TimeSpan.FromMilliseconds(ms);
        Move(element, UIElement.OpacityProperty, 1, time, FluidOut, opacity);
        if (scale != 1) Scale(element, 1, time, scale, FluidOut);
        if (x == 0 && y == 0) return;
        var offset = EnsureTransform<TranslateTransform>(element);
        Move(offset, TranslateTransform.XProperty, 0, time, FluidOut, x, element);
        Move(offset, TranslateTransform.YProperty, 0, time, FluidOut, y, element);
    }

    internal static void ShowDialog(FrameworkElement layer, FrameworkElement card)
    {
        layer.Visibility = Visibility.Visible;
        Enter(layer, 0, 0, 160);
        Enter(card, 0, 8, 200, .96);
    }

    internal static void Emphasize(UIElement element)
    {
        if (!CanAnimate(element)) return;
        element.RenderTransformOrigin = new(.5, .5);
        var scale = EnsureTransform<ScaleTransform>(element);
        var time = TimeSpan.FromMilliseconds(190);
        foreach (var dp in new[] { ScaleTransform.ScaleXProperty, ScaleTransform.ScaleYProperty })
        {
            var frames = new DoubleAnimationUsingKeyFrames { Duration = time };
            frames.KeyFrames.Add(new EasingDoubleKeyFrame(1.12, Press, GentleOut));
            frames.KeyFrames.Add(new EasingDoubleKeyFrame(1, time, GentleOut));
            Move(scale, dp, 1, time, host: element, custom: frames);
        }
    }

    internal static void RotateGlyph(Button button, bool expanded, bool animate = true, string name = "Glyph")
    {
        if (Part(button, name) is not { } glyph) return;
        glyph.RenderTransformOrigin = new(.5, .5);
        Move(EnsureTransform<RotateTransform>(glyph), RotateTransform.AngleProperty, expanded ? 180 : 0,
            animate ? Snap : TimeSpan.Zero, host: glyph);
    }

    internal static void PopIn(FrameworkElement element, double fromScale = .93, TimeSpan? duration = null)
    {
        Scale(element, 1, duration ?? Snap, fromScale);
        Move(element, UIElement.OpacityProperty, 1, duration ?? Snap, from: 0);
    }

    internal static void FadeOut(FrameworkElement element, TimeSpan? duration = null, Action? onCompleted = null) =>
        Move(element, UIElement.OpacityProperty, 0, duration ?? Release, done: onCompleted);

    internal static void CrossfadeText(UIElement element, double slideY = 3, TimeSpan? duration = null)
    {
        Move(element, UIElement.OpacityProperty, 1, duration ?? Snap, from: .45);
        Move(EnsureTransform<TranslateTransform>(element), TranslateTransform.YProperty, 0, duration ?? Snap, FluidOut, slideY, element);
    }

    sealed class Outline(FrameworkElement card) : Adorner(card)
    {
        protected override void OnRender(DrawingContext dc)
        {
            if (card.TryFindResource("Accent") is not Brush brush) return;
            var radius = card is Border b ? b.CornerRadius.TopLeft : 10;
            dc.DrawRoundedRectangle(null, new Pen(brush, 1.5), new Rect(card.RenderSize), radius, radius);
        }
    }

    internal static void HighlightCard(FrameworkElement card)
    {
        if (!CanAnimate(card) || AdornerLayer.GetAdornerLayer(card) is not { } layer) return;
        var outline = new Outline(card) { IsHitTestVisible = false, Opacity = 0 };
        layer.Add(outline);
        var time = TimeSpan.FromMilliseconds(550);
        var frames = new DoubleAnimationUsingKeyFrames { Duration = time };
        frames.KeyFrames.Add(new EasingDoubleKeyFrame(.85, Micro, GentleOut));
        frames.KeyFrames.Add(new EasingDoubleKeyFrame(0, time, GentleOut));
        Move(outline, UIElement.OpacityProperty, 0, time, host: card, custom: frames, done: () => layer.Remove(outline));
    }

    internal static void Shake(FrameworkElement element, double amplitude = 3)
    {
        if (!CanAnimate(element)) return;
        var frames = new DoubleAnimationUsingKeyFrames { Duration = Transition };
        foreach (double factor in new[] { 0, -1, .8, -.45, 0 })
            frames.KeyFrames.Add(new EasingDoubleKeyFrame(amplitude * factor, KeyTime.Uniform, GentleOut));
        Move(EnsureTransform<TranslateTransform>(element), TranslateTransform.XProperty, 0, Transition, host: element, custom: frames);
    }

    internal static void SpinOnce(UIElement element, TimeSpan? duration = null)
    {
        element.RenderTransformOrigin = new(.5, .5);
        Move(EnsureTransform<RotateTransform>(element), RotateTransform.AngleProperty, 0, duration ?? Transition, FluidOut, -360, element);
    }

    static void Loop(DependencyObject target, DependencyProperty dp, double rest, double from, double to,
        DependencyObject host, IEasingFunction? ease = null, bool reverse = false) =>
        Move(target, dp, rest, Ambient, host: host, custom: new DoubleAnimation(from, to, Ambient)
            { RepeatBehavior = RepeatBehavior.Forever, AutoReverse = reverse, EasingFunction = ease });

    internal static void SetContinuousSpin(UIElement element, bool active, DependencyObject? host = null)
    {
        element.RenderTransformOrigin = new(.5, .5);
        var rotation = EnsureTransform<RotateTransform>(element);
        if (active) Loop(rotation, RotateTransform.AngleProperty, 0, 0, 360, host ?? element);
        else Move(rotation, RotateTransform.AngleProperty, 0, Release, from: Math.IEEERemainder(rotation.Angle, 360), host: host ?? element);
    }

    internal static void SetPulse(UIElement element, bool active, double maxScale = 1.9, double peakOpacity = .42, DependencyObject? host = null)
    {
        element.RenderTransformOrigin = new(.5, .5);
        var scale = EnsureTransform<ScaleTransform>(element);
        if (!active)
        {
            Scale(element, 1, TimeSpan.Zero);
            Move(element, UIElement.OpacityProperty, 0, TimeSpan.Zero);
            return;
        }
        Loop(scale, ScaleTransform.ScaleXProperty, 1, 1, maxScale, host ?? element, GentleOut);
        Loop(scale, ScaleTransform.ScaleYProperty, 1, 1, maxScale, host ?? element, GentleOut);
        Loop(element, UIElement.OpacityProperty, 0, peakOpacity, 0, host ?? element, AmbientSine);
    }

    internal static void SetOpacityPulse(UIElement element, bool active, double minOpacity = .62, DependencyObject? host = null)
    {
        if (active) Loop(element, UIElement.OpacityProperty, 1, 1, minOpacity, host ?? element, AmbientSine, true);
        else Move(element, UIElement.OpacityProperty, 1, TimeSpan.Zero);
    }

    // 只动画代理偏移。手动接管时先解绑，清除时钟不会把视图拉回旧目标。
    static readonly ConditionalWeakTable<ScrollViewer, object> scrolling = new();
    static readonly DependencyProperty OffsetProperty = DependencyProperty.RegisterAttached("Offset", typeof(double),
        typeof(Motion), new PropertyMetadata(0d, (d, e) =>
        {
            if (scrolling.TryGetValue((ScrollViewer)d, out _)) ((ScrollViewer)d).ScrollToVerticalOffset((double)e.NewValue);
        }));

    static void EndScroll(ScrollViewer viewer)
    {
        scrolling.Remove(viewer);
        viewer.PreviewMouseWheel -= Interrupt;
        viewer.PreviewMouseDown -= Interrupt;
        viewer.PreviewKeyDown -= Interrupt;
        viewer.RemoveHandler(ScrollBar.ScrollEvent, new ScrollEventHandler(ScrollInput));
        Stop(viewer, OffsetProperty);
    }
    static void Interrupt(object sender, InputEventArgs e) => EndScroll((ScrollViewer)sender);
    static void ScrollInput(object sender, ScrollEventArgs e) => EndScroll((ScrollViewer)sender);

    internal static void SmoothScrollTo(ScrollViewer scroller, double targetOffset, bool animate)
    {
        EndScroll(scroller);
        if (scroller.VerticalOffset == targetOffset) return;
        if (!animate || !CanAnimate(scroller)) { scroller.ScrollToVerticalOffset(targetOffset); return; }
        var from = scroller.VerticalOffset;
        scroller.SetValue(OffsetProperty, targetOffset);
        scrolling.GetOrCreateValue(scroller);
        scroller.PreviewMouseWheel += Interrupt;
        scroller.PreviewMouseDown += Interrupt;
        scroller.PreviewKeyDown += Interrupt;
        scroller.AddHandler(ScrollBar.ScrollEvent, new ScrollEventHandler(ScrollInput), true);
        Move(scroller, OffsetProperty, targetOffset, TimeSpan.FromMilliseconds(220), FluidOut, from, scroller,
            () => { EndScroll(scroller); scroller.ScrollToVerticalOffset(targetOffset); });
    }

    internal static void SyncPill(Border pill, FrameworkElement target, FrameworkElement container, bool horizontal, bool animate)
    {
        if (target.ActualWidth <= 0 || target.ActualHeight <= 0 || !container.IsAncestorOf(target)) return;
        var p = target.TranslatePoint(default, container);
        var t = EnsureTransform<TranslateTransform>(pill);
        var time = animate ? Transition : TimeSpan.Zero;
        Move(t, TranslateTransform.XProperty, p.X, horizontal ? time : TimeSpan.Zero, FluidOut, host: pill);
        Move(t, TranslateTransform.YProperty, p.Y, horizontal ? TimeSpan.Zero : time, FluidOut, host: pill);
        Move(pill, FrameworkElement.WidthProperty, target.ActualWidth, time, FluidOut);
        Move(pill, FrameworkElement.HeightProperty, target.ActualHeight, time, FluidOut);
    }

    public static readonly DependencyProperty PressScaleProperty =
        DependencyProperty.RegisterAttached("PressScale", typeof(double), typeof(Motion), new PropertyMetadata(.985));
    public static double GetPressScale(DependencyObject d) => (double)d.GetValue(PressScaleProperty);
    public static void SetPressScale(DependencyObject d, double value) => d.SetValue(PressScaleProperty, value);

    public static readonly DependencyProperty InteractiveProperty = Behavior("Interactive");
    public static bool GetInteractive(DependencyObject d) => (bool)d.GetValue(InteractiveProperty);
    public static void SetInteractive(DependencyObject d, bool value) => d.SetValue(InteractiveProperty, value);

    public static readonly DependencyProperty ToggleSwitchProperty = Behavior("ToggleSwitch");
    public static bool GetToggleSwitch(DependencyObject d) => (bool)d.GetValue(ToggleSwitchProperty);
    public static void SetToggleSwitch(DependencyObject d, bool value) => d.SetValue(ToggleSwitchProperty, value);

    public static readonly DependencyProperty CheckmarkProperty = Behavior("Checkmark");
    public static bool GetCheckmark(DependencyObject d) => (bool)d.GetValue(CheckmarkProperty);
    public static void SetCheckmark(DependencyObject d, bool value) => d.SetValue(CheckmarkProperty, value);

    public static readonly DependencyProperty ComboMotionProperty = Behavior("ComboMotion");
    public static bool GetComboMotion(DependencyObject d) => (bool)d.GetValue(ComboMotionProperty);
    public static void SetComboMotion(DependencyObject d, bool value) => d.SetValue(ComboMotionProperty, value);

    public static readonly DependencyProperty ComboItemMotionProperty = Behavior("ComboItemMotion");
    public static bool GetComboItemMotion(DependencyObject d) => (bool)d.GetValue(ComboItemMotionProperty);
    public static void SetComboItemMotion(DependencyObject d, bool value) => d.SetValue(ComboItemMotionProperty, value);

    public static readonly DependencyProperty SliderMotionProperty = Behavior("SliderMotion");
    public static bool GetSliderMotion(DependencyObject d) => (bool)d.GetValue(SliderMotionProperty);
    public static void SetSliderMotion(DependencyObject d, bool value) => d.SetValue(SliderMotionProperty, value);

    public static readonly DependencyProperty FocusMotionProperty = Behavior("FocusMotion");
    public static bool GetFocusMotion(DependencyObject d) => (bool)d.GetValue(FocusMotionProperty);
    public static void SetFocusMotion(DependencyObject d, bool value) => d.SetValue(FocusMotionProperty, value);

    public static readonly DependencyProperty SwatchMotionProperty = Behavior("SwatchMotion");
    public static bool GetSwatchMotion(DependencyObject d) => (bool)d.GetValue(SwatchMotionProperty);
    public static void SetSwatchMotion(DependencyObject d, bool value) => d.SetValue(SwatchMotionProperty, value);

    public static readonly DependencyProperty ScrollThumbMotionProperty = Behavior("ScrollThumbMotion");
    public static bool GetScrollThumbMotion(DependencyObject d) => (bool)d.GetValue(ScrollThumbMotionProperty);
    public static void SetScrollThumbMotion(DependencyObject d, bool value) => d.SetValue(ScrollThumbMotionProperty, value);

    public static readonly DependencyProperty ProgressMotionProperty = Behavior("ProgressMotion");
    public static bool GetProgressMotion(DependencyObject d) => (bool)d.GetValue(ProgressMotionProperty);
    public static void SetProgressMotion(DependencyObject d, bool value) => d.SetValue(ProgressMotionProperty, value);

    public static readonly DependencyProperty ExpanderMotionProperty = Behavior("ExpanderMotion");
    public static bool GetExpanderMotion(DependencyObject d) => (bool)d.GetValue(ExpanderMotionProperty);
    public static void SetExpanderMotion(DependencyObject d, bool value) => d.SetValue(ExpanderMotionProperty, value);

    static DependencyProperty Behavior(string name) => DependencyProperty.RegisterAttached(name, typeof(bool),
        typeof(Motion), new PropertyMetadata(false, (d, e) =>
        {
            if (d is not Control control) return;
            OfflineEvents(control, false);
            control.Loaded -= Loaded;
            control.Unloaded -= Unloaded;
            Detach(control);
            if (!(bool)e.NewValue) return;
            OfflineEvents(control, true);
            control.Loaded += Loaded;
            control.Unloaded += Unloaded;
            if (control.IsLoaded) Attach(control);
        }));

    // 离屏布局没有 Loaded，使用控件自己的事件，避免描述符长期持有未加载控件。
    static void OfflineEvents(Control c, bool add)
    {
        if (add) { c.SizeChanged += Offline; c.IsEnabledChanged += EnabledChanged; }
        else { c.SizeChanged -= Offline; c.IsEnabledChanged -= EnabledChanged; }
        if (c is ToggleButton toggle)
        {
            if (add) { toggle.Checked += Offline; toggle.Unchecked += Offline; }
            else { toggle.Checked -= Offline; toggle.Unchecked -= Offline; }
        }
        if (c is RangeBase range)
        {
            if (add) range.ValueChanged += Offline;
            else range.ValueChanged -= Offline;
        }
        if (c is Expander expander)
        {
            if (add) { expander.Expanded += Offline; expander.Collapsed += Offline; }
            else { expander.Expanded -= Offline; expander.Collapsed -= Offline; }
        }
    }

    static void EnabledChanged(object sender, DependencyPropertyChangedEventArgs e) => Offline(sender, null);
    static void Offline(object sender, RoutedEventArgs? e)
    {
        if (sender is Control c && !subscriptions.TryGetValue(c, out _) && VisualTreeHelper.GetChildrenCount(c) != 0)
            Update(c, false);
    }

    static readonly ConditionalWeakTable<Control, Scope> subscriptions = new();
    static void Loaded(object sender, RoutedEventArgs e) => Attach((Control)sender);
    static void Unloaded(object sender, RoutedEventArgs e) => Detach((Control)sender);
    static void Detach(Control c)
    {
        if (subscriptions.TryGetValue(c, out var scope)) scope.Dispose();
        subscriptions.Remove(c);
    }

    // 仅在 Loaded 期间订阅只读依赖属性，容器复用或模板卸载时成对解除。
    static void Attach(Control c)
    {
        if (subscriptions.TryGetValue(c, out _)) return;
        var watches = new List<DependencyPropertyDescriptor>();
        void Watch(DependencyProperty dp)
        {
            var descriptor = DependencyPropertyDescriptor.FromProperty(dp, c.GetType());
            descriptor.AddValueChanged(c, Changed);
            watches.Add(descriptor);
        }
        void Changed(object? sender, EventArgs e) => Update(c, true);
        void Sized(object sender, SizeChangedEventArgs e) => Update(c, false);
        void Visible(object sender, DependencyPropertyChangedEventArgs e) => Update(c, false);
        void GlyphChanged(object? sender, EventArgs e)
        {
            if (Part(c, "Glyph") is not { } glyph) return;
            Scale(glyph, 1, Release, .8);
            Move(glyph, UIElement.OpacityProperty, 1, Release, from: .3);
        }
        var previous = c.Background;
        void BackgroundChanged(object? sender, EventArgs e)
        {
            if (Part(c, "PreviousFill") is Border layer && CanAnimate(layer))
            {
                layer.Background = previous;
                Move(layer, UIElement.OpacityProperty, 0, Snap, from: 1, done: () => layer.Background = null);
            }
            previous = c.Background;
        }
        var background = DependencyPropertyDescriptor.FromProperty(Control.BackgroundProperty, c.GetType());
        if (c is Button && Part(c, "PreviousFill") != null) background.AddValueChanged(c, BackgroundChanged);
        var tag = DependencyPropertyDescriptor.FromProperty(FrameworkElement.TagProperty, c.GetType());
        if (c is Button) tag.AddValueChanged(c, GlyphChanged);
        if (c is ButtonBase or Thumb or ComboBoxItem) Watch(UIElement.IsMouseOverProperty);
        if (c is ButtonBase) { Watch(ButtonBase.IsPressedProperty); Watch(UIElement.IsEnabledProperty); }
        if (c is ToggleButton) Watch(ToggleButton.IsCheckedProperty);
        if (c is Thumb) Watch(Thumb.IsDraggingProperty);
        if (c is ComboBox combo) { combo.DropDownOpened += Opened; combo.DropDownClosed += Changed; }
        if (c is ComboBoxItem) { Watch(ComboBoxItem.IsHighlightedProperty); Watch(ComboBoxItem.IsSelectedProperty); }
        if (GetSwatchMotion(c)) Watch(UIElement.IsKeyboardFocusedProperty);
        if (GetFocusMotion(c)) Watch(UIElement.IsKeyboardFocusWithinProperty);
        if (c is Expander) Watch(Expander.IsExpandedProperty);
        if (c is ProgressBar)
        {
            Watch(RangeBase.ValueProperty);
            Watch(RangeBase.MinimumProperty);
            Watch(RangeBase.MaximumProperty);
            Watch(ProgressBar.IsIndeterminateProperty);
        }
        if (c is ProgressBar or CheckBox) c.SizeChanged += Sized;
        c.IsVisibleChanged += Visible;
        subscriptions.Add(c, new Scope(() =>
        {
            foreach (var descriptor in watches) descriptor.RemoveValueChanged(c, Changed);
            if (c is Button) tag.RemoveValueChanged(c, GlyphChanged);
            if (c is Button) background.RemoveValueChanged(c, BackgroundChanged);
            if (c is ComboBox box) { box.DropDownOpened -= Opened; box.DropDownClosed -= Changed; }
            c.SizeChanged -= Sized;
            c.IsVisibleChanged -= Visible;
        }));
        Update(c, false);
    }

    internal static FrameworkElement? Part(Control c, string name) =>
        VisualTreeHelper.GetChildrenCount(c) == 0 ? null : c.Template?.FindName(name, c) as FrameworkElement;

    static void Opened(object? sender, EventArgs e)
    {
        var combo = (ComboBox)sender!;
        Update(combo, true);
        if (Part(combo, "PopupBody") is { } body && CanAnimate(combo) && CanAnimate(body))
        {
            bool above = PresentationSource.FromVisual(body) != null && PresentationSource.FromVisual(combo) != null &&
                body.PointToScreen(default).Y < combo.PointToScreen(default).Y;
            body.RenderTransformOrigin = new(.5, above ? 1 : 0);
            var time = TimeSpan.FromMilliseconds(150);
            Reveal(body, above ? 5 : -5, time);
            Move(EnsureTransform<ScaleTransform>(body), ScaleTransform.ScaleYProperty, 1, time, FluidOut, .96, body);
        }
    }

    static void Update(Control c, bool animate)
    {
        var micro = animate ? Micro : TimeSpan.Zero;
        var snap = animate ? Snap : TimeSpan.Zero;
        bool pressed = c is ButtonBase { IsPressed: true } && c.IsEnabled;
        bool hover = c.IsMouseOver && c.IsEnabled;
        bool selected = c is ToggleButton { IsChecked: true };
        void Fade(string name, bool show)
        {
            if (Part(c, name) is { } layer) Move(layer, UIElement.OpacityProperty, show ? 1 : 0, micro);
        }
        void Arrow(Control button, bool open)
        {
            if (Part(button, "Arrow") is not { } arrow) return;
            arrow.RenderTransformOrigin = new(.5, .5);
            Move(EnsureTransform<RotateTransform>(arrow), RotateTransform.AngleProperty, open ? 180 : 0, snap, host: arrow);
        }

        if (GetInteractive(c) || GetCheckmark(c))
        {
            Fade("HoverFill", hover && c is not RadioButton { IsChecked: true });
            Fade("PressFill", pressed);
            if ((Part(c, "Body") ?? Part(c, "Plate") ?? Part(c, "Tile") ?? Part(c, "Box")) is { } body)
            {
                bool support = Part(c, "Empty") != null;
                Scale(body, pressed ? GetPressScale(c) : support && hover ? 1.018 : 1,
                    !animate ? TimeSpan.Zero : pressed ? Press : support ? TimeSpan.FromMilliseconds(130) : Release);
                Move(body, UIElement.OpacityProperty, c.IsEnabled ? 1 : c is RadioButton ? .72 : c is Button ? .56 : .58, micro);
            }
        }
        if (GetCheckmark(c))
        {
            Fade("ActiveBox", selected);
            Fade("Check", selected);
            if (Part(c, "Check") is { } check) Scale(check, selected ? 1 : .7, snap);
        }
        if (GetToggleSwitch(c) && Part(c, "Knob") is { } knob && Part(c, "Toggle") is { } track)
        {
            Fade("ActiveTrack", selected);
            Move(track, UIElement.OpacityProperty, c.IsEnabled ? 1 : .58, micro);
            if (Part(c, "Caption") is { } caption) Move(caption, UIElement.OpacityProperty, c.IsEnabled ? 1 : .58, micro);
            var border = (track as Border)?.BorderThickness ?? default;
            double travel = track.ActualWidth > 0 && knob.ActualWidth > 0
                ? Math.Max(0, track.ActualWidth - knob.ActualWidth - border.Left - border.Right - knob.Margin.Left - knob.Margin.Right) : 16;
            knob.RenderTransformOrigin = new(selected ? 1 : 0, .5);
            Move(EnsureTransform<ScaleTransform>(knob), ScaleTransform.ScaleXProperty, pressed ? 1.15 : 1, micro, host: knob);
            Move(EnsureTransform<TranslateTransform>(knob), TranslateTransform.XProperty, selected ? travel : 0, snap, SwitchSpring, host: knob);
        }
        if (GetSwatchMotion(c) && Part(c, "Ring") is { } ring)
        {
            Move(ring, UIElement.OpacityProperty, c.IsKeyboardFocused || selected || hover ? 1 : 0,
                c.IsKeyboardFocused ? TimeSpan.Zero : micro);
            Scale(ring, pressed ? .92 : selected || hover || c.IsKeyboardFocused ? 1 : .86, c.IsKeyboardFocused ? TimeSpan.Zero : micro);
        }
        if (GetFocusMotion(c)) Fade("FocusRing", c.IsKeyboardFocusWithin);
        if (c is ComboBox combo && Part(c, "DropButton") is Control button) Arrow(button, combo.IsDropDownOpen);
        if (c is ComboBoxItem item)
        {
            Fade("HoverFill", item.IsHighlighted || hover);
            Fade("SelectedFill", item.IsSelected);
            Fade("Indicator", item.IsSelected);
        }
        if (c is Thumb thumb)
        {
            if (Part(c, "Bar") is { } bar) Move(bar, UIElement.OpacityProperty, thumb.IsDragging ? .9 : hover ? .72 : .55, micro);
            if (Part(c, "Core") is { } core)
            {
                Fade("OuterHover", hover);
                Scale(core, thumb.IsDragging ? .82 : hover ? 1.22 : 1, micro);
            }
        }
        if (c is Expander expander)
        {
            Arrow(c, expander.IsExpanded);
            if (animate && expander.IsExpanded && Part(c, "ExpandSite") is { } content) Reveal(content);
        }
        if (c is ProgressBar progress && Part(c, "VisualFill") is { } fill && Part(c, "PART_Track") is { } rail)
        {
            double width = rail.ActualWidth;
            double ratio = progress.Maximum > progress.Minimum ? (progress.Value - progress.Minimum) / (progress.Maximum - progress.Minimum) : 0;
            var x = EnsureTransform<TranslateTransform>(fill);
            if (progress.IsIndeterminate)
            {
                Move(fill, FrameworkElement.WidthProperty, width * .32, TimeSpan.Zero);
                if (progress.IsVisible && width > 0)
                    Loop(x, TranslateTransform.XProperty, width * .34, -width * .32, width, progress, AmbientSine);
                else Move(x, TranslateTransform.XProperty, width * .34, TimeSpan.Zero);
            }
            else
            {
                Move(x, TranslateTransform.XProperty, 0, TimeSpan.Zero);
                Move(fill, FrameworkElement.WidthProperty, width * ratio, animate && ratio > 0 ? Release : TimeSpan.Zero);
            }
        }
    }
}
