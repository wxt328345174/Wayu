using System.Windows;
using System.Windows.Automation;

namespace Wayu;

public partial class MainWindow
{
    void SwitchMode(object sender, RoutedEventArgs e)
    {
        bool japan = sender == JapanMode;
        if (!ready || settings.JapanMode == japan) return;
        if (running != null || pickingArea)
        {
            Feedback.Text = "请先暂停翻译再切换模式";
        }
        else if (TrySave(settings with { JapanMode = japan }))
        {
            settings.JapanMode = japan;
            translationMemory.Clear();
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
        JapanMode.IsChecked = jp;
        HongKongMode.IsChecked = !jp;
        ChatToggle.IsChecked = settings.ReadsChat;
        ChatToggle.IsEnabled = ChatJump.IsEnabled = ChatCard.IsEnabled = AreaButton.IsEnabled = !jp;
        ChatToggle.Content = jp ? "文字聊天（日服暂未开放）" : "文字聊天";
        ChatToggle.ToolTip = jp ? "日服不读取屏幕" : "读取聊天选区\n英语占一半或以上的私聊也可能发送给翻译服务";
        ChatFilterSlot.Visibility = jp ? Visibility.Collapsed : Visibility.Visible;
        DictationToggle.Content = DictationLabel.Text = settings.DictationLabel;
        AutomationProperties.SetName(DictationButton, settings.DictationLabel + "快捷键");
        DirectSlot.Visibility = DirectSendToggle.Visibility = DirectSendLabel.Visibility = DirectSendButton.Visibility =
            DirectSendGuide.Visibility = jp ? Visibility.Collapsed : Visibility.Visible;
        TranslationCard.SetMode(jp);
        SpeechCard.SetMode(jp);
        RefreshChatArea();
        RefreshCaptionHints();
        RefreshAudioOptions();
        RenderSample();
    }

    bool JapaneseAsrUnavailable => settings.JapanMode && models.Current.Speech.Protocol == "hy";
}
