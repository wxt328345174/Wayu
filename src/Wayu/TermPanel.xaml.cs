using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Wayu;

public partial class TermPanel : UserControl
{
    sealed record Row(GameTerm Term, bool Personal)
    {
        public string Status => !Term.Enabled ? "禁用" : Personal ? "个人" : "内置";
        public string Mode => Term.HongKong && Term.Japan ? "共用" : Term.HongKong ? "港服" : "日服";
        public string Tip => Term.Search;
    }

    Options settings = null!;
    Func<Options,bool> save = null!;
    string editing = "";
    const string FileFilter = "JSON 个人词库|*.json|CSV 表格|*.csv";
    public TermPanel()
    {
        InitializeComponent();
        Category.ItemsSource = (string[])["全部分类", .. GameTerm.Categories];
        Category.SelectedIndex = 0;
        Kind.ItemsSource = GameTerm.Categories;
    }

    internal void Attach(Options options, Func<Options,bool> persist)
    {
        settings = options;
        save = persist;
    }

    void Filter(object sender, RoutedEventArgs e)
    {
        if (settings != null) Refresh();
    }

    internal void Refresh()
    {
        var ids = settings.PersonalTerms.Where(t => t?.Valid() == true).Select(t => t.Id).ToHashSet();
        var list = TermBook.Merge(settings.PersonalTerms, Scope.SelectedIndex switch { 1 => false, 2 => true, _ => null })
            .Select(t => new Row(t, ids.Contains(t.Id) && settings.PersonalTerms.Contains(t)))
            .Where(r => (Category.SelectedIndex <= 0 || r.Term.Category == Category.SelectedItem as string) &&
                r.Term.Search.Contains(Search.Text.Trim(), StringComparison.OrdinalIgnoreCase) &&
                Origin.SelectedIndex switch { 1 => r.Personal, 2 => !r.Personal, 3 => !r.Term.Enabled, _ => true }).ToArray();
        Rows.ItemsSource = list;
        Count.Text = $"显示 {list.Length} 条    ·    个人词库 {ids.Count} 条";
    }

    void AddClick(object sender, RoutedEventArgs e) => Edit(new(Guid.NewGuid().ToString("N"),
        Category.SelectedIndex > 0 ? (string)Category.SelectedItem : "游戏黑话", "", "",
        HongKong: Scope.SelectedIndex != 2, Japan: Scope.SelectedIndex != 1));
    void EditClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Row row }) Edit(row.Term);
    }

    internal void Edit(GameTerm t)
    {
        editing = t.Id;
        bool personal = settings.PersonalTerms.Any(x => x?.Id == t.Id);
        bool builtIn = TermBook.Defaults.Any(x => x.Id == t.Id);
        Heading.Text = builtIn ? "编辑内置术语" : personal ? "编辑个人术语" : "添加术语";
        Remove.Content = builtIn ? "恢复默认" : "删除术语";
        Remove.Visibility = personal ? Visibility.Visible : Visibility.Collapsed;
        Kind.SelectedItem = t.Category;
        Zh.Text = t.Chinese; En.Text = t.English; Ja.Text = t.Japanese;
        ZhAlt.Text = t.ZhAliases; EnAlt.Text = t.EnAliases; JaAlt.Text = t.JaAliases;
        HK.IsChecked = t.HongKong; JP.IsChecked = t.Japan;
        Incoming.IsChecked = t.Incoming; Outgoing.IsChecked = t.Outgoing;
        Hotword.IsChecked = t.Hotword; Enabled.IsChecked = t.Enabled;
        Warning.Text = "";
        Browser.Visibility = Visibility.Collapsed;
        Editor.Visibility = Visibility.Visible;
        Zh.Focus();
    }

    void CancelClick(object sender, RoutedEventArgs e)
    {
        Editor.Visibility = Visibility.Collapsed;
        Browser.Visibility = Visibility.Visible;
    }

    bool Confirm(string question) => MessageBox.Show(Window.GetWindow(this), question, "游戏术语",
        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    void SaveClick(object sender, RoutedEventArgs e)
    {
        var term = new GameTerm(editing, (string)Kind.SelectedItem, Zh.Text.Trim(), En.Text.Trim(), Ja.Text.Trim(),
            ZhAlt.Text.Trim(), EnAlt.Text.Trim(), JaAlt.Text.Trim(), HK.IsChecked == true, JP.IsChecked == true,
            Incoming.IsChecked == true, Outgoing.IsChecked == true, Hotword.IsChecked == true, Enabled.IsChecked == true);
        if (!term.Valid())
        {
            Warning.Text = "请检查名称，至少选择一个模式和一种用途。";
            return;
        }
        var other = TermBook.Merge(settings.PersonalTerms).FirstOrDefault(t => Conflicts(term, t));
        if (other != null && !Confirm($"与「{other.Chinese} · {other.English}」有相同的名称或别名。相同匹配优先使用本条，继续保存吗？")) return;
        Commit([term, .. settings.PersonalTerms.Where(t => t?.Id != editing)]);
    }

    internal static bool Conflicts(GameTerm a, GameTerm b)
    {
        if (a.Id == b.Id || !a.Enabled || !b.Enabled || !(a.Japan && b.Japan || a.HongKong && b.HongKong)) return false;
        bool Overlap(string lang) => a.Names(lang).Select(Lexicon.NormalizeEnglish).Intersect(b.Names(lang).Select(Lexicon.NormalizeEnglish)).Any();
        return a.Incoming && b.Incoming && (Overlap("en") || a.Japan && b.Japan && Overlap("ja")) ||
               a.Outgoing && b.Outgoing && Overlap("zh");
    }

    void RemoveClick(object sender, RoutedEventArgs e)
    {
        if (Confirm("确定移除该条个人设置吗？若有内置词条，将恢复默认值。"))
            Commit([.. settings.PersonalTerms.Where(t => t?.Id != editing)]);
    }

    void ResetAll(object sender, RoutedEventArgs e)
    {
        if (Confirm("确定删除全部个人术语并恢复内置词库吗？可先导出个人词库作为备份。")) Commit([]);
    }

    internal void Commit(GameTerm[] terms)
    {
        if (!IsEnabled || terms.Length > 2000 || !save(settings with { PersonalTerms = terms }))
        {
            Count.Text = Warning.Text = terms.Length > 2000 ? "个人词库最多 2000 条。" : "未保存，请重试。";
            return;
        }
        settings.PersonalTerms = terms;
        CancelClick(this, new());
        Refresh();
    }

    void Import(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = FileFilter };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            if (new FileInfo(dialog.FileName).Length > 8_000_000) throw new InvalidDataException();
            var entries = TermFiles.Read(File.ReadAllText(dialog.FileName, new UTF8Encoding(false, true)),
                dialog.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase));
            if (entries.Length == 0) { Count.Text = "文件中没有个人术语。"; return; }
            if (Confirm($"合并 {entries.Length} 条个人术语？同一编号将覆盖原设置，重名时优先使用导入词条。启用的热词和匹配项可能发给模型。"))
                Commit([.. entries.Concat(settings.PersonalTerms).DistinctBy(t => t.Id)]);
        }
        catch (Exception) { Count.Text = "导入失败，请检查 UTF-8 编码、列名和词条内容。"; }
    }

    void Export(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = FileFilter, FileName = "瓦语个人词库", AddExtension = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            if (ProfileStore.Local.Reserved(dialog.FileName)) { Count.Text = "请另选导出位置，避免覆盖程序配置。"; return; }
            bool csv = dialog.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase);
            File.WriteAllText(dialog.FileName, TermFiles.Write(settings.PersonalTerms, csv), new UTF8Encoding(csv));
            Count.Text = $"已导出 {settings.PersonalTerms.Length} 条个人术语。";
        }
        catch (Exception) { Count.Text = "导出失败，请检查保存路径。"; }
    }
}
