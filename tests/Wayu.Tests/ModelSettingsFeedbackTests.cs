using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Wayu.Tests;

public partial class WindowsTests
{
    static void ClickUi(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    static int VisibleRecommendations(DependencyObject visual)
    {
        if (visual is UIElement { Visibility: not Visibility.Visible }) return 0;
        int count = visual is TextBlock { Text: "推荐" } ? 1 : 0;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
            count += VisibleRecommendations(VisualTreeHelper.GetChild(visual, i));
        return count;
    }

    [Fact]
    public Task ModelSettingsFeedbackSeparatesPopupAndClosedFieldOnFullPage() => ui.RunAsync(_ =>
    {
        // Run the same page interactions against local candidate DLLs in separately staged test runners.
        string variant = Environment.GetEnvironmentVariable("WAYU_UI_FEEDBACK_VARIANT") ?? "current";
        bool legacyCandidate = variant == "old", publicBuild = variant == "public";
        var window = new MainWindow(new Options { Services = ModelAccounts.Defaults() }, _ => { },
            new MemoryVault(), () => [], supportFiles: new SupportFiles("no-support-assets", _ => { }));
        var root = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
        window.Content = null;
        using var host = new HwndSource(new HwndSourceParameters("WayuModelFeedbackTest", 1040, 695)
        {
            WindowStyle = unchecked((int)0x80000000), // hidden, never activates
            ExtendedWindowStyle = 0x08000080
        });
        try
        {
            host.RootVisual = root;
            ClickUi(window.NavModels);
            RenderPanel(root, 1040, 695, $"Feedback-{variant}-ModelPage", 1.25);
            var card = window.TranslationCard;
            var speech = window.SpeechCard;
            Assert.Equal(Visibility.Visible, window.ModelsPanel.Visibility);
            Assert.Contains("DeepSeek", card.Vendor.Items.Cast<string>());
            Assert.Equal(!publicBuild, card.Vendor.Items.Cast<string>().Contains("硅基流动"));
            void Pump() { root.Dispatcher.Invoke(DispatcherPriority.ContextIdle, () => { }); root.UpdateLayout(); }
            Popup Open(ModelCard on)
            {
                on.Model.ApplyTemplate();
                var popup = Assert.IsType<Popup>(on.Model.Template.FindName("PART_Popup", on.Model));
                popup.Child.Opacity = 0;
                popup.Child.IsHitTestVisible = false;
                on.Model.IsDropDownOpen = true;
                Pump();
                popup.Child.UpdateLayout();
                Assert.True(popup.IsOpen);
                return popup;
            }
            void AssertOutside(ModelCard on, int count)
            {
                Pump();
                Assert.Equal(count, VisibleRecommendations((DependencyObject)on.Model.Parent));
            }
            void KeyPress(ModelCard on, Key key) => on.Model.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, host, Environment.TickCount, key)
                { RoutedEvent = Keyboard.KeyDownEvent });
            void MousePick(ModelCard on, int index)
            {
                var item = Assert.IsType<ComboBoxItem>(on.Model.ItemContainerGenerator.ContainerFromIndex(index));
                item.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    { RoutedEvent = Mouse.MouseDownEvent });
                item.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    { RoutedEvent = Mouse.MouseUpEvent });
                Pump();
                Assert.False(on.Model.IsDropDownOpen);
                Assert.Equal(index, on.Model.SelectedIndex);
            }

            Assert.True(card.Model.IsEditable);
            var editPopup = Open(card);
            Assert.Equal(publicBuild ? 0 : 2, VisibleRecommendations(editPopup.Child));
            MousePick(card, 1);
            Assert.Equal("deepseek-v4-pro", card.Model.Text);
            AssertOutside(card, publicBuild ? 0 : 1);
            RenderPanel(root, 1040, 695, $"Feedback-{variant}-MouseEditableClosed", 1.25);

            Open(card);
            KeyPress(card, Key.Up);
            KeyPress(card, Key.Enter);
            Pump();
            Assert.False(card.Model.IsDropDownOpen);
            Assert.Equal("deepseek-flash", card.Model.Text);
            AssertOutside(card, publicBuild ? 0 : 1);

            if (publicBuild) return;
            card.Vendor.SelectedItem = "硅基流动";
            Pump();
            Assert.False(card.Model.IsEditable);
            var siliconPopup = Open(card);
            Assert.Equal(legacyCandidate ? 2 : 1, VisibleRecommendations(siliconPopup.Child));
            AssertOutside(card, 1);
            MousePick(card, 1);
            Assert.Equal("tencent/Hunyuan-MT-7B", card.Model.Text);
            AssertOutside(card, legacyCandidate ? 1 : 0);
            RenderPanel(root, 1040, 695, $"Feedback-{variant}-MouseSiliconClosed", 1.25);

            Open(card);
            KeyPress(card, Key.Home);
            KeyPress(card, Key.Enter);
            Pump();
            Assert.False(card.Model.IsDropDownOpen);
            Assert.Equal("deepseek-ai/DeepSeek-V4.1-Flash", card.Model.Text);
            AssertOutside(card, 1);
            FocusManager.SetIsFocusScope(root, true);
            FocusManager.SetFocusedElement(root, card.Model);
            Assert.True(card.Model.IsFocused);
            FocusManager.SetFocusedElement(root, speech.Vendor);
            Assert.False(card.Model.IsFocused);
            Assert.True(speech.Vendor.IsFocused);
            speech.Vendor.SelectedItem = "硅基流动";
            Pump();
            AssertOutside(card, 1);
            Assert.Equal(0, VisibleRecommendations(Open(speech).Child));
            MousePick(speech, 1);
            Assert.Equal("FunAudioLLM/SenseVoiceSmall", speech.Model.Text);
            AssertOutside(speech, 0);
            card.Vendor.SelectedItem = "DeepSeek";
            AssertOutside(card, 1);
        }
        finally { host.RootVisual = null; window.Close(); }
    }, 20);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task BailianFirstVisitRecallsOnlyTheSavedServiceWithoutChangingActiveSettings(bool voice) => ui.RunAsync(_ =>
    {
        var options = new Options { Services = ModelAccounts.Defaults() };
        var vault = new MemoryVault();
        var store = new ModelStore(options, vault, _ => { });
        var blank = Providers.Bailian.Preset(voice);
        var saved = blank with { Workspace = "ws-test", Address = Providers.BailianBase("ws-test") };
        store.Save(ModelEndpoint.Resolve(saved, voice), "test-bailian-key", false);
        options.Services = options.Services!.Change(voice, blank);
        var window = new MainWindow(options, _ => { }, vault, () => [], supportFiles: new SupportFiles("no-support-assets", _ => { }));
        try
        {
            ClickUi(window.NavModels);
            var card = voice ? window.SpeechCard : window.TranslationCard;
            Assert.Equal("ws-test", card.Workspace.Text);
            Assert.Equal(Visibility.Visible, card.Stored.Visibility);
            Assert.Equal(Visibility.Collapsed, card.KeyInput.Visibility);
            Assert.Equal(blank, options.Services!.For(voice));
            Assert.Equal(Visibility.Collapsed, (voice ? window.TranslationCard : window.SpeechCard).Stored.Visibility);
            ClickUi(card.Undo);
            Assert.False(card.Changed);
            card.Vendor.SelectedItem = Providers.DeepSeek.Name;
            card.Vendor.SelectedItem = Providers.Bailian.Name;
            Assert.Equal(Visibility.Visible, card.Stored.Visibility);
            card.Workspace.Text = "ws-other";
            Assert.Equal(Visibility.Collapsed, card.Stored.Visibility);
        }
        finally { window.Close(); }
    }, 20);

    [Fact]
    public Task ModelSettingsFeedbackSaveOnlyAppliesChangedRememberedChoiceInBothCards() => ui.RunAsync(_ =>
    {
        string variant = Environment.GetEnvironmentVariable("WAYU_UI_FEEDBACK_VARIANT") ?? "current";
        bool publicBuild = variant == "public";
        const string priorMt = "deepseek", priorSpeech = "bailian";
        string nextVendor = publicBuild ? "tencent" : "silicon";
        var options = new Options { Services = ModelAccounts.Defaults() };
        var vault = new MemoryVault();
        var seed = new ModelStore(options, vault, _ => { });
        foreach (bool voice in new[] { false, true })
        {
            var next = Providers.Find(nextVendor, voice)!.Preset(voice);
            seed.Save(ModelEndpoint.Resolve(next, voice), "test-remembered-credential", false);
            string selectedVendor = voice ? priorSpeech : priorMt;
            var prior = Providers.Find(selectedVendor, voice)!.Preset(voice);
            if (voice) prior = prior with { Workspace = "ws-model-feedback", Address = Providers.BailianBase("ws-model-feedback") };
            seed.Save(ModelEndpoint.Resolve(prior, voice), "test-active-credential", false);
        }
        var remembered = options.SavedModels!.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        var originalVault = vault.Values.OrderBy(x => x.Key).ToArray();
        string? savedJson = null;
        var window = new MainWindow(options, o => savedJson = JsonSerializer.Serialize(o), vault, () => [],
            supportFiles: new SupportFiles("no-support-assets", _ => { }));
        var root = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
        void AssertButton(ModelCard card, bool enabled)
        {
            Assert.Equal("已保存", card.KeyStatus.Text);
            Assert.Equal(Visibility.Visible, card.Stored.Visibility);
            Assert.Equal(Visibility.Visible, card.Save.Visibility);
            Assert.Equal(enabled, card.Save.IsEnabled);
            Assert.Equal(enabled, card.Changed);
            Assert.Empty(card.KeyInput.Password);
        }
        try
        {
            ClickUi(window.NavModels);
            foreach (bool voice in new[] { false, true })
            {
                var card = voice ? window.SpeechCard : window.TranslationCard;
                var active = options.Services!.For(voice);
                var historical = remembered[(voice ? "asr:" : "mt:") + nextVendor];
                AssertButton(card, false);
                string originalName = Providers.Find(active.Provider, voice)!.Name;
                string otherName = Providers.Find(nextVendor, voice)!.Name;
                card.Vendor.SelectedItem = otherName;
                AssertButton(card, true);
                Assert.Equal(active, options.Services.For(voice));
                RenderPanel(root, 1040, 695, $"Feedback-{variant}-RememberedDraft-{voice}", 1.25);
                card.Vendor.SelectedItem = originalName;
                AssertButton(card, false);
                card.Vendor.SelectedItem = otherName;
                AssertButton(card, true);
                ClickUi(card.Undo);
                Assert.Equal(originalName, card.Vendor.SelectedItem);
                AssertButton(card, false);
                card.Vendor.SelectedItem = otherName;
                ClickUi(card.Save);
                Assert.Equal(historical, options.Services.For(voice));
                AssertButton(card, false);
                ClickUi(window.NavHome);
                ClickUi(window.NavModels);
                AssertButton(card, false);
                RenderPanel(root, 1040, 695, $"Feedback-{variant}-RememberedApplied-{voice}", 1.25);
                Assert.Equal(!publicBuild && !voice ? 1 : 0, VisibleRecommendations((DependencyObject)card.Model.Parent));
            }
            var restored = JsonSerializer.Deserialize<Options>(savedJson!)!;
            var reopened = new MainWindow(restored, _ => { }, vault, () => [], supportFiles: new SupportFiles("no-support-assets", _ => { }));
            try
            {
                ClickUi(reopened.NavModels);
                RenderPanel((FrameworkElement)reopened.Content, 1040, 695, $"Feedback-{variant}-Reopened", 1.25);
                foreach (bool voice in new[] { false, true })
                {
                    var active = restored.Services!.For(voice);
                    var card = voice ? reopened.SpeechCard : reopened.TranslationCard;
                    Assert.Equal(nextVendor, active.Provider);
                    Assert.Equal(active.Model, card.Model.Text);
                    AssertButton(card, false);
                    Assert.Equal(!publicBuild && !voice ? 1 : 0, VisibleRecommendations((DependencyObject)card.Model.Parent));
                }
            }
            finally { reopened.Close(); }
            Assert.Equal(originalVault, vault.Values.OrderBy(x => x.Key));
            Assert.DoesNotContain("test-remembered-credential", savedJson);
        }
        finally { window.Close(); }
    }, 20);
}
