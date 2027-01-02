using System.Windows;
using System.Windows.Automation;

namespace Wayu;

public partial class MainWindow
{
    async void SwitchMode(object sender, RoutedEventArgs e)
    {
        ResetVoiceClear();
        bool japan = sender == JapanMode;
        if (!ready || settings.JapanMode == japan) return;
        SyncModeIndicator(true);
        if (running != null || pickingArea || VoiceBusy || routeChanging || applyingSar || driverInstalling)
        {
            Feedback.Text = VoiceBusy ? "请先结束试听或下载。" : "请先暂停翻译再切换模式";
        }
        else if (TrySave(settings with { JapanMode = japan }))
        {
            settings.JapanMode = japan;
            if (japan) localVoiceModel.Reset();
            translationMemory.Clear();
            ApplyMode();
            Motion.Enter(Direction, 0, 0, 140);
            Motion.Enter(PreviewScroll, 0, 0, 140);
            if (settings.AudioRouting is { Valid: true } plan && (sarHost != null || AudioRouting.ShouldRestore(plan, japan)))
            {
                await RebuildSarAsync(plan, false, false);
                ResetSarDraft(); LoadDevices(); RefreshSarStatus();
            }
            else Feedback.Text = "";
            return;
        }
        JapanMode.IsChecked = settings.JapanMode;
        HongKongMode.IsChecked = !settings.JapanMode;
        SyncModeIndicator(true);
    }

    void RefreshLanguageControls()
    {
        RefreshSelfTest();
        ModePicker.IsEnabled = running == null && !pickingArea && !VoiceBusy && !routeChanging && !applyingSar && !driverInstalling;
        IncomingJapaneseToggle.IsEnabled = ModePicker.IsEnabled && !settings.OutgoingJapanese;
    }

    void ToggleIncomingJapanese(object sender, RoutedEventArgs e)
    {
        bool next = IncomingJapaneseToggle.IsChecked == true;
        if (ready && !refreshing && IncomingJapaneseToggle.IsEnabled && !settings.OutgoingJapanese &&
            next != settings.IncomingJapanese && TrySave(settings with { IncomingJapanese = next }))
        {
            settings.IncomingJapanese = next;
            translationMemory.Clear();
            RefreshIncomingLanguage();
            RefreshLabels();
            RefreshPauseBinding();
            RenderSample();
        }
        IncomingJapaneseToggle.IsChecked = settings.ListenJapanese;
    }

    void RefreshIncomingLanguage()
    {
        IncomingJapaneseToggle.IsChecked = settings.ListenJapanese;
        RefreshLanguageControls();
        TranslationCard.SetMode(settings.ListenJapanese, settings.OutgoingJapanese);
        SpeechCard.SetMode(settings.TeamVoiceEnabled && settings.ListenJapanese, settings.OutgoingJapanese);
        ChatToggle.ToolTip = settings.ListenJapanese
            ? "读取聊天选区\n日语或英语占一半或以上的私聊也可能发送给翻译服务"
            : "读取聊天选区\n英语占一半或以上的私聊也可能发送给翻译服务";
    }

    void ApplyMode()
    {
        bool jp = settings.OutgoingJapanese;
        JapanMode.IsChecked = jp;
        HongKongMode.IsChecked = !jp;
        SyncModeIndicator(ready);
        ChatToggle.IsChecked = settings.ReadsChat;
        ChatToggle.IsEnabled = ChatJump.IsEnabled = ChatCard.IsEnabled = AreaButton.IsEnabled = true;
        ChatJump.Visibility = ChatCard.Visibility = AreaButton.Visibility = AreaKeyLabel.Visibility =
            ChatFilterSlot.Visibility = Visibility.Visible;
        ChatToggle.Content = "文字聊天";
        DictationToggle.Content = DictationLabel.Text = settings.DictationLabel;
        AutomationProperties.SetName(DictationButton, settings.DictationLabel + "快捷键");
        VoiceOutputSlot.Visibility = VoiceOutputToggle.Visibility = VoiceOutputCard.Visibility = Visibility.Visible;
        VoiceOutputJump.Content = settings.VoiceOutputLabel;
        VoiceOutputCardTitle.Text = settings.VoiceOutputLabel;
        AutomationProperties.SetName(VoiceOutputToggle, settings.VoiceOutputLabel);
        string voiceLabel = jp ? "日语音色" : "英文音色";
        VoiceOutputVoiceLabel.Text = voiceLabel;
        AutomationProperties.SetName(VoiceOutputVoiceCombo, voiceLabel);
        string destLabel = jp ? "日文播报到" : "英文播报到";
        EnglishDestinationLabel.Text = destLabel;
        AutomationProperties.SetName(EnglishDestination, destLabel);
        RefreshVoiceOutputKeyChoices();
        SyncVoiceControls();
        RefreshSarModeVisibility();
        if (ready && (SettingsPanel.Visibility == Visibility.Visible || ModelsPanel.Visibility == Visibility.Visible)) RefreshVoiceDevices();
        RefreshIncomingLanguage();
        RefreshChatArea();
        RefreshCaptionHints();
        RefreshAudioOptions();
        RenderSample();
    }

    bool JapaneseAsrUnavailable => settings.TeamVoiceEnabled && settings.ListenJapanese && models.Current.Speech.Protocol == "hy";
}
