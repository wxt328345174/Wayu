using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Wayu;

public partial class MainWindow
{
    void SwitchMode(object sender, RoutedEventArgs e)
    {
        bool japan = sender == JapanMode;
        if (!ready || settings.JapanMode == japan) return;
        if (running != null || pickingArea || !PromptInput.IsReadOnly)
        {
            Feedback.Text = "请先暂停翻译并保存或取消提示词编辑。";
        }
        else if (TrySave(settings with { JapanMode = japan }))
        {
            settings.JapanMode = japan;
            ApplyMode();
            Feedback.Text = "";
            return;
        }
        JapanMode.IsChecked = settings.JapanMode;
        HongKongMode.IsChecked = !settings.JapanMode;
    }

    void ApplyMode()
    {
        bool jp = settings.JapanMode;
        string target = jp ? "日文" : "英文";
        JapanMode.IsChecked = jp;
        HongKongMode.IsChecked = !jp;
        ChatToggle.IsChecked = settings.ReadsChat;
        ChatToggle.IsEnabled = ChatJump.IsEnabled = ChatCard.IsEnabled = AreaButton.IsEnabled = !jp;
        ChatToggle.Content = jp ? "文字聊天（日服暂未开放）" : "文字聊天";
        ChatToggle.ToolTip = jp ? "日服不读取屏幕。" : "读取聊天选区，英文私聊也可能发送给翻译服务。";
        DictationToggle.Content = DictationLabel.Text = settings.DictationLabel;
        DictationButton.ToolTip = $"开启{settings.DictationLabel}后，按住说中文，松开复制{target}。";
        AutomationProperties.SetName(DictationButton, settings.DictationLabel + "快捷键");
        TeamLanguageBox.Visibility = jp ? Visibility.Collapsed : Visibility.Visible;
        JapanLanguage.Visibility = jp ? Visibility.Visible : Visibility.Collapsed;
        TranslationCard.SetMode(jp);
        SpeechCard.SetMode(jp);
        List<SettingChoice> choices = [
            new("out", $"按键翻译 · {settings.DictationLabel}提示词"),
            new("voice", "队内语音 · 翻译提示词")
        ];
        if (!jp) choices.Add(new("chat", "文字聊天 · 翻译提示词"));
        choices.AddRange([
            new("voiceContext", "队内语音 · 识别提示词"), new("dictationContext", "按键录音 · 识别提示词"),
            new("voiceWords", "队内语音 · 识别热词"), new("dictationWords", "按键录音 · 识别热词"),
            new("format", "游戏术语 · 提示词格式")
        ]);
        PromptKind.ItemsSource = choices;
        PromptKind.SelectedIndex = 0;
        SetPromptEditing(false);
        ShowRules();
        RefreshCaptionHints();
        RefreshAudioOptions();
        Render(CaptionBoard.Sample(jp));
    }

    string PromptSlot => (PromptKind.SelectedItem as SettingChoice)?.Value ?? "out";
    bool SpeechSlot => PromptSlot.EndsWith("Words") || PromptSlot.EndsWith("Context");
    int PromptLimit => PromptSlot.EndsWith("Words") ? TranslationPlan.MaxWordText : SpeechSlot ? TranslationPlan.MaxSpeechContext : Lexicon.MaxEnglishPromptLength;
    string DefaultPrompt => DefaultFor(PromptSlot);
    string DefaultFor(string slot) => PromptCatalog.DefaultFor(settings, models.Current.Translation, slot);
    string? OverrideFor(string slot) => PromptCatalog.OverrideFor(settings, slot);
    string? CustomPrompt
    {
        get => OverrideFor(PromptSlot);
        set
        {
            var r = settings.Rules;
            if (PromptSlot == "out") settings.OutgoingPrompt = value;
            else settings.Rules = PromptSlot switch
            {
                "format" => r with { TermTemplate = value },
                "voice" => r with { VoicePrompt = value },
                "chat" => r with { ChatPrompt = value },
                "voiceContext" => r with { VoiceContext = value },
                "dictationContext" => r with { DictationContext = value },
                "voiceWords" => r with { VoiceWords = value },
                "dictationWords" => r with { DictationWords = value },
                _ => r
            };
        }
    }

    void PromptKindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PromptKind.SelectedItem is not SettingChoice item) return;
        AutomationProperties.SetName(PromptInput, item.Label);
        SetPromptEditing(false);
    }

    bool SpeechReferences => models.Current.Speech.Protocol == "qwen" && ModelEndpoint.QwenSync(models.Current.Speech.Model);
    bool WeightedWords => SpeechReferences && ModelEndpoint.IsQwenAudioAsr(models.Current.Speech.Model);
    bool QwenTranslation => models.Current.Translation.Provider == "bailian" && Lexicon.IsQwenMt(models.Current.Translation.Model);
    bool JapaneseAsrUnavailable => settings.JapanMode && models.Current.Speech.Protocol == "hy";

    string PromptStatusText()
    {
        var r = settings.Rules;
        string state = PromptSlot switch
        {
            _ when SpeechSlot && !SpeechReferences => "当前模型不使用",
            "format" when QwenTranslation => "使用接口格式",
            "voiceWords" or "dictationWords" when !r.UseHotwords => "已关闭",
            "voiceContext" or "dictationContext" when !r.UseSpeechContext => "已关闭",
            "format" when !r.UseTerms => "已关闭",
            "voiceWords" or "dictationWords" when WeightedWords &&
                TranslationPlan.ParseWords(SavedPrompt).Any(w => !TranslationPlan.ValidWeightedWord(w)) => "已跳过不符合长度的热词",
            "voiceWords" or "dictationWords" when !WeightedWords => "文本词表",
            "voiceContext" or "dictationContext" when WeightedWords && SavedPrompt.Length > TranslationPlan.MaxWeightedContext => $"仅发送前 {TranslationPlan.MaxWeightedContext} 字",
            _ => "当前生效"
        };
        return state + (CustomPrompt == null ? " · 默认" : " · 自定义");
    }

    void ShowRules()
    {
        var rules = settings.Rules;
        UseTerms.IsChecked = rules.UseTerms;
        UseHotwords.IsEnabled = UseContext.IsEnabled = SpeechReferences;
        UseHotwords.IsChecked = SpeechReferences && rules.UseHotwords;
        UseContext.IsChecked = SpeechReferences && rules.UseSpeechContext;
        bool silicon = models.Current.Speech.Provider == Providers.SiliconId;
        TeamLanguageBox.IsEnabled = !silicon;
        TeamLanguageBox.ToolTip = silicon ? "硅基流动使用自动语种识别，不发送语种提示。" : null;
        JapanLanguage.Text = silicon ? "自动识别（不指定语种）" :
            JapaneseAsrUnavailable ? "当前语音模型未列出日语支持" : "自动（日语和英语混合）";
        if (PromptInput.IsReadOnly) SetPromptStatus(true, PromptStatusText());
        string? speechTip = !SpeechReferences ? $"{models.Current.Speech.Model} 不支持识别提示词和热词。" : null;
        UseContext.ToolTip = speechTip ?? (WeightedWords ? $"识别提示词最多发送 {TranslationPlan.MaxWeightedContext} 字。" : null);
        UseHotwords.ToolTip = speechTip ?? (WeightedWords ? "使用加权热词。" : "热词作为参考文本发送，不设置权重。");
    }

    void SaveRules(object sender, RoutedEventArgs e)
    {
        var rules = settings.Rules;
        settings.Rules = rules with
        {
            UseTerms = UseTerms.IsChecked == true,
            UseHotwords = SpeechReferences ? UseHotwords.IsChecked == true : rules.UseHotwords,
            UseSpeechContext = SpeechReferences ? UseContext.IsChecked == true : rules.UseSpeechContext
        };
        if (running != null || !Persist()) settings.Rules = rules;
        ShowRules();
    }
}
