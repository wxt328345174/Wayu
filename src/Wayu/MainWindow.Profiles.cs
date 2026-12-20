using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace Wayu;

public partial class MainWindow
{
    bool showBaseline;
    string DefaultKey(string slot) => PromptCatalog.Key(settings, models.Current.Translation, slot);
    string? PreviousDefault => settings.PromptDefaults?.GetValueOrDefault(DefaultKey(PromptSlot));

    void RememberDefault()
    {
        var values = settings.PromptDefaults == null ? new Dictionary<string,string>() : new(settings.PromptDefaults);
        string key = DefaultKey(PromptSlot);
        // A new edit belongs to the current template, never to an older model's reference.
        foreach (string old in values.Keys.Where(k => k.StartsWith(key[..(key.LastIndexOf('/') + 1)], StringComparison.Ordinal)).ToArray())
            values.Remove(old);
        if (CustomPrompt != null) values[key] = DefaultPrompt;
        settings.PromptDefaults = values;
    }

    void RefreshComparison()
    {
        ComparePanel.Visibility = Visibility.Collapsed;
        ComparePrompt.Visibility = PromptInput.IsReadOnly && CustomPrompt != null ? Visibility.Visible : Visibility.Collapsed;
        ComparePrompt.Content = "查看差异";
        if (PromptKind.ItemsSource is not IEnumerable<SettingChoice> choices) return;
        var changed = new List<string>();
        foreach (var choice in choices)
        {
            if (OverrideFor(choice.Value) == null) continue;
            string key = DefaultKey(choice.Value);
            if (settings.PromptDefaults?.GetValueOrDefault(key) is not { } saved)
            {
                // A legacy customization has no historical default. Start tracking from this build.
                settings.PromptDefaults = new Dictionary<string,string>(settings.PromptDefaults ?? []) { [key] = DefaultFor(choice.Value) };
                continue;
            }
            if (saved != DefaultFor(choice.Value)) changed.Add(choice.Label);
        }
        PromptJump.Content = changed.Count == 0 ? "提示词与热词" : $"提示词与热词 · {changed.Count} 项更新";
        PromptJump.ToolTip = changed.Count == 0 ? null : string.Join("、", changed);
        if (CustomPrompt != null && PreviousDefault != DefaultPrompt)
            ComparePrompt.Content = "默认已更新 · 查看差异";
        PromptUpdates.Text = changed.Count == 0 ? "" : "已保留你的修改。以下项目有新版默认提示词　" + string.Join("、", changed);
        PromptUpdates.Visibility = changed.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    void ComparePromptClick(object sender, RoutedEventArgs e)
    {
        if (ComparePanel.Visibility == Visibility.Visible) { RefreshComparison(); return; }
        showBaseline = false;
        DrawComparison();
    }

    void ToggleBaselineClick(object sender, RoutedEventArgs e)
    {
        showBaseline = !showBaseline;
        DrawComparison();
    }

    void DrawComparison()
    {
        var prior = PreviousDefault;
        bool updated = prior != null && prior != DefaultPrompt;
        ToggleBaseline.Visibility = updated ? Visibility.Visible : Visibility.Collapsed;
        ToggleBaseline.Content = showBaseline ? "对比我的版本" : "对比上次默认";
        string left = showBaseline && prior != null ? prior : SavedPrompt;
        PreviousTitle.Text = showBaseline ? "上次默认 · 原有内容" : "我的版本 · 原有内容";
        DiffHelp.Text = left == DefaultPrompt ? "两份内容相同。" : "填入草稿后，点击保存才会生效。";
        DiffBefore.Inlines.Clear();
        DiffAfter.Inlines.Clear();
        foreach (var (side, text) in PromptDifference.Compare(left, DefaultPrompt))
        {
            if (side <= 0) DiffBefore.Inlines.Add(new Run(text) { Background = side == 0 ? null : Brushes.MistyRose });
            if (side >= 0) DiffAfter.Inlines.Add(new Run(text) { Background = side == 0 ? null : new SolidColorBrush(Color.FromRgb(190, 237, 212)) });
        }
        ComparePanel.Visibility = Visibility.Visible;
        ComparePrompt.Content = "收起差异";
        ComparePanel.BringIntoView();
    }

    void KeepMineClick(object sender, RoutedEventArgs e)
    {
        if (running != null || CustomPrompt == null) return;
        var previous = settings.PromptDefaults;
        settings.PromptDefaults = new Dictionary<string,string>(previous ?? []) { [DefaultKey(PromptSlot)] = DefaultPrompt };
        if (!Persist()) { settings.PromptDefaults = previous; return; }
        RefreshComparison();
        Confirm("已保留个人版本。");
    }

    void UseNewDefaultClick(object sender, RoutedEventArgs e)
    {
        if (running != null) return;
        SetPromptEditing(true);
        ResetPrompt(sender, e);
        PromptInput.BringIntoView();
    }
}

internal static class PromptDifference
{
    // Grapheme boundaries keep emoji, combining marks and kana intact.
    internal static IEnumerable<(int Side, string Text)> Compare(string before, string after)
    {
        static string[] Elements(string s)
        {
            var it = StringInfo.GetTextElementEnumerator(s);
            List<string> result = [];
            while (it.MoveNext()) result.Add(it.GetTextElement());
            return [.. result];
        }

        string[] a = Elements(before), b = Elements(after);
        if ((long)a.Length * b.Length > 4_000_000)
        {
            yield return (-1, before);
            yield return (1, after);
            yield break;
        }
        var common = new ushort[a.Length + 1, b.Length + 1];
        for (int x = a.Length - 1; x >= 0; x--)
            for (int y = b.Length - 1; y >= 0; y--)
                common[x,y] = a[x] == b[y] ? (ushort)(common[x+1,y+1] + 1) : Math.Max(common[x+1,y], common[x,y+1]);

        int i = 0, j = 0, side = 0;
        var run = new System.Text.StringBuilder();
        while (i < a.Length || j < b.Length)
        {
            int op = i == a.Length ? 1 : j == b.Length ? -1 : a[i] == b[j] ? 0 :
                common[i+1,j] >= common[i,j+1] ? -1 : 1;
            if (side != op && run.Length > 0) { yield return (side, run.ToString()); run.Clear(); }
            side = op;
            run.Append(op == 1 ? b[j] : a[i]);
            if (op <= 0) i++;
            if (op >= 0) j++;
        }
        if (run.Length > 0) yield return (side, run.ToString());
    }
}
