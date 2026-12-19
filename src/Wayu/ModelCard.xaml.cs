using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Wayu;

public partial class ModelCard : UserControl
{
    ModelStore store = null!;
    Action saved = null!;
    LogScope log;
    bool voice, loading, replacing, clearing, hasSavedKey;
    Guid? copyFrom;
    Provider[] vendors = [];
    string[] protocols = [];
    CancellationTokenSource? request;
    internal Func<ModelClient, CancellationToken, Task<(string Text, long Ms)>> Probe { get; set; } =
        (service, ct) => ConnectionTest.RunAsync(service, ct);
    internal Func<ModelClient, CancellationToken, Task<string[]>> ListModels { get; set; } =
        (service, ct) => service.ModelsAsync(ct);

    public ModelCard() => InitializeComponent();

    internal void Attach(bool speech, ModelStore settings, Action onSaved, LogScope scope)
    {
        voice = speech;
        store = settings;
        saved = onSaved;
        log = scope;
        loading = true;
        vendors = Providers.All.Where(p => !voice || p.Audio != null).ToArray();
        Vendor.ItemsSource = vendors.Select(p => p.Name).ToArray();
        protocols = Providers.Protocols.Keys.Where(p => Providers.VoiceProtocol(p) == voice).ToArray();
        Protocol.ItemsSource = protocols.Select(id => Providers.Protocols[id]).ToArray();
        Title.Text = voice ? "语音识别" : "翻译";
        Icon.Text = voice ? "\uE720" : "\uE8C1";
        Summary.Text = voice ? "队友语音、本人语音和中译英" : "文字聊天、语音译文和中译英";
        Summary.ToolTip = voice ? "本机使用 Silero VAD 6.3 检测人声，只将语音片段交给识别服务。" : null;
        Test.Content = TestLabel;
        Test.ToolTip = voice ? "发送 Windows 合成的固定短句，不打开麦克风或队友声道。" : "只发送固定英文短句，不使用自定义提示词。";
        Reset();
    }

    // Observe the actual editable text, including paste, IME and keyboard selection.
    static readonly DependencyPropertyDescriptor ModelText =
        DependencyPropertyDescriptor.FromProperty(ComboBox.TextProperty, typeof(ComboBox));

    internal void Detach()
    {
        Cancel();
        ModelText.RemoveValueChanged(Model, ModelChanged);
        KeyInput.Clear();
    }

    string TestLabel => voice ? "测试语音" : "测试翻译";
    Provider Selected => vendors[Vendor.SelectedIndex];
    ModelProfile Current => store.Current.For(voice);
    ModelProfile Draft => new()
    {
        Provider = Selected.Id, Address = Address.Text.Trim(), Model = Model.Text.Trim(),
        Protocol = protocols[Protocol.SelectedIndex], Workspace = Workspace.Text.Trim(),
        ModelsPath = ModelsPath.Text.Trim(), LocalWithoutKey = Local.IsChecked == true
    };
    internal bool Changed => !loading && store != null && (replacing || clearing || copyFrom != null ||
        HasInput || Draft != (Current with { Credential = Guid.Empty }));

    bool HasInput
    {
        get { using var password = KeyInput.SecurePassword; return password.Length > 0; }
    }

    static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    internal void Reset()
    {
        hasSavedKey = !Current.LocalWithoutKey && store.Configured(voice);
        LoadProfile(Current);
    }

    void LoadProfile(ModelProfile profile)
    {
        loading = true;
        Cancel();
        Vendor.SelectedIndex = Array.FindIndex(vendors, p => p.Id == profile.Provider);
        Address.Text = profile.Address;
        Workspace.Text = profile.Workspace;
        Protocol.SelectedIndex = Array.IndexOf(protocols, profile.Protocol);
        ModelsPath.Text = profile.ModelsPath;
        Local.IsChecked = profile.LocalWithoutKey;
        bool custom = Selected.Id == "custom";
        Protocol.IsEnabled = custom;
        Address.IsReadOnly = Selected.Id == "bailian";
        AddressLabel.Text = custom ? "API 地址（完整请求地址）" : "API 地址";
        Address.ToolTip = custom ? "填写完整的请求地址，包含接口路径。" : "填写含版本路径的基址，如 https://example.com/v1";
        Catalog.Visibility = Show(custom);
        Tenant.Visibility = Show(Selected.Id is "bailian" or "anthropic");
        TenantLabel.Text = Selected.Id == "bailian" ? "业务空间 ID" : "工作区 ID（仅组织级密钥需要）";
        Advanced.Visibility = Show(Selected.Id is "compatible" or "custom" or "bailian" || profile.Address != Selected.Address);
        ClearDraftKey();
        SetModels(Selected.Models(voice), profile.Model);
        loading = false;
        Refresh();
    }

    void SetModels(string[] items, string text)
    {
        ModelText.RemoveValueChanged(Model, ModelChanged);
        Model.ItemsSource = items;
        Model.Text = text;
        ModelText.AddValueChanged(Model, ModelChanged);
    }

    void ClearDraftKey()
    {
        replacing = clearing = false;
        copyFrom = null;
        KeyInput.Clear();
    }

    void SelectVendor(object sender, SelectionChangedEventArgs e)
    {
        if (loading || store == null || Vendor.SelectedIndex < 0) return;
        LoadProfile(Selected.Id == Current.Provider ? Current : Selected.Preset(voice));
    }

    void ToggleAdvanced(object sender, RoutedEventArgs e)
    {
        Advanced.Visibility = Show(Advanced.Visibility != Visibility.Visible);
        Refresh();
    }

    void TargetChanged(object sender, RoutedEventArgs e)
    {
        if (loading || store == null) return;
        loading = true;
        Cancel();
        ClearDraftKey();
        if (sender == Workspace && Selected.Id == "bailian") Address.Text = Providers.BailianBase(Workspace.Text.Trim());
        if (sender != Local) Local.IsChecked = false;
        SetModels(Selected.Models(voice), Model.Text);
        loading = false;
        Refresh();
    }

    void ModelChanged(object? sender, EventArgs e)
    {
        if (loading || store == null) return;
        Cancel();
        Refresh();
    }

    void KeyChanged(object sender, RoutedEventArgs e)
    {
        if (loading || store == null) return;
        Cancel();
        SetModels(Selected.Models(voice), Model.Text);
        Refresh();
    }

    ModelEndpoint? Preview(out string issue)
    {
        issue = "";
        try { return ModelEndpoint.Resolve(Draft, voice, requireModel: false); }
        catch (HubException ex) { issue = ex.Message; return null; }
    }

    bool CanReuse(ModelEndpoint? endpoint) => hasSavedKey && endpoint != null &&
        ModelEndpoint.Resolve(Current, voice).Scope == endpoint.Scope;

    internal void Refresh()
    {
        if (copyFrom != null && copyFrom != store.Current.Translation.Credential)
        {
            copyFrom = null;
            Cancel();
        }
        bool expanded = Advanced.Visibility == Visibility.Visible;
        More.Tag = expanded ? "\uE70E" : "\uE70D";
        var endpoint = Preview(out var issue);
        bool custom = Selected.Id is "custom" or "compatible" ||
            Selected.Id != "bailian" && Address.Text.Trim() != Selected.Address;
        bool local = Local.IsChecked == true;
        Local.Visibility = Show(Selected.Id is "compatible" or "custom" && ModelEndpoint.IsLocal(Address.Text.Trim()));
        Destination.Visibility = Show(expanded || custom || Selected.Id == "bailian");
        Target.Text = endpoint == null ? issue :
            (custom ? "自定义地址  ·  " : "请求地址  ·  ") + endpoint.Request.AbsoluteUri;
        Target.Foreground = endpoint == null || custom ? (Brush)FindResource("WarningInk") : (Brush)FindResource("Muted");
        bool reuse = CanReuse(endpoint);
        bool stored = local || copyFrom != null || clearing || reuse && !replacing;
        Stored.Visibility = Show(stored);
        KeyInput.Visibility = Show(!stored);
        KeyStatus.Text = local ? "仅本机 · 无密钥" : clearing ? "保存后清除" :
            copyFrom != null ? "翻译密钥副本 · 未保存" : "已保存";
        Replace.Visibility = Show(reuse && !local && !clearing && copyFrom == null);
        Clear.Visibility = Show(expanded && reuse && !clearing);
        Copy.Visibility = Show(voice && !reuse && !stored && !HasInput &&
            endpoint?.OfficialTencent == true && store.Current.Translation.Credential != Guid.Empty &&
            ModelEndpoint.Resolve(store.Current.Translation, false).OfficialTencent);
        Undo.Visibility = Show(Changed);
        Save.IsEnabled = Changed;
        Fetch.IsEnabled = Selected.Id != "custom" || ModelsPath.Text.Trim().Length != 0;
        Fetch.ToolTip = Fetch.IsEnabled ? "向当前地址获取候选模型，也可以直接填写名称。" : "可手动填写，也可在高级设置中填写模型列表路径。";
    }

    void ReplaceKey(object sender, RoutedEventArgs e)
    {
        Cancel();
        replacing = true;
        Refresh();
        KeyInput.Focus();
    }

    void RemoveKey(object sender, RoutedEventArgs e)
    {
        Reset();
        clearing = true;
        Refresh();
        Report("点「保存」清除此项密钥。其他服务和旧版备份不受影响。", true);
    }

    void CopyKey(object sender, RoutedEventArgs e)
    {
        Cancel();
        copyFrom = store.Current.Translation.Credential;
        Refresh();
    }

    void Discard(object sender, RoutedEventArgs e)
    {
        Reset();
        saved();
    }

    string Input(ModelEndpoint endpoint)
    {
        if (clearing || endpoint.Profile.LocalWithoutKey) return "";
        if (copyFrom != null)
        {
            if (copyFrom != store.Current.Translation.Credential) throw new HubException("翻译密钥已更改，请重新选择。");
            return store.CopyTranslationKey(endpoint);
        }
        string input = KeyInput.Password.Trim();
        if (input.Length > 0 || replacing) Providers.ValidateKey(input);
        return input;
    }

    void SaveClick(object sender, RoutedEventArgs e)
    {
        Cancel();
        try
        {
            var endpoint = ModelEndpoint.Resolve(Draft, voice);
            store.Save(endpoint, Input(endpoint), clearing);
            bool removed = clearing;
            Reset();
            saved();
            Report(store.Warning ?? (removed ? "已清除此项密钥。" : "配置已保存。"), store.Warning != null);
        }
        catch (Exception ex) { Report(ModelClient.Explain(ex), true); }
    }

    internal void Cancel()
    {
        request?.Cancel();
        request = null;
        Fetch.Content = "获取模型";
        Test.Content = TestLabel;
        Result.Visibility = Visibility.Collapsed;
        Result.Text = "";
    }

    void Report(string text, bool error = false)
    {
        Result.Foreground = error ? (Brush)FindResource("ErrorInk") : (Brush)FindResource("AccentInk");
        Result.Text = text;
        Result.Visibility = Visibility.Visible;
    }

    async void RunRequest(object sender, RoutedEventArgs e)
    {
        bool list = sender == Fetch;
        bool cancel = request != null && Equals(((Button)sender).Content, "取消");
        Cancel();
        if (cancel) return;
        using var current = request = new CancellationTokenSource(TimeSpan.FromSeconds(list ? 25 : 21));
        string stage = voice ? "stage=asr" : "stage=translation";
        try
        {
            if (clearing) throw new HubException("请先保存或撤销清除操作。");
            var endpoint = ModelEndpoint.Resolve(Draft, voice, requireModel: !list);
            var key = Input(endpoint);
            if (key.Length == 0 && !endpoint.Profile.LocalWithoutKey) key = store.Read(endpoint);
            if (!endpoint.Profile.LocalWithoutKey) Providers.ValidateKey(key);
            var service = new ModelClient(endpoint, key);
            ((Button)sender).Content = "取消";
            Report(list ? "正在获取模型…" : "正在测试…");
            log.Info(list ? "models.list" : "connection.test", stage);
            if (list)
            {
                string[] items = await ListModels(service, current.Token);
                if (request != current) return;
                current.Token.ThrowIfCancellationRequested();
                SetModels(items.Length == 0 ? Selected.Models(voice) : items, Model.Text);
                Report(items.Length == 0 ? "没有匹配的模型，可手动填写。" :
                    $"从服务商获取了 {items.Length} 个候选模型{(Changed ? "（未保存）" : "")}。");
                if (items.Length > 0 && IsVisible) Model.IsDropDownOpen = true;
            }
            else
            {
                var (text, ms) = await Probe(service, current.Token);
                if (request != current) return;
                current.Token.ThrowIfCancellationRequested();
                log.Info("connection.ok", $"{stage} ms={ms}");
                var sample = key.Length > 0 && text.Contains(key, StringComparison.Ordinal) ? "" :
                    "  ·  " + (text.Length > 80 ? text[..80] + "…" : text);
                Report($"正常{(Changed ? "（未保存）" : "")}  ·  {ms} ms{sample}");
            }
        }
        catch (Exception ex)
        {
            if (request != current) return;
            log.Error(list ? "models.failed" : "connection.failed", ex, stage);
            Report(ModelClient.Explain(ex) + (list ? " 可手动填写模型名称。" : ""), true);
        }
        finally
        {
            if (request == current)
            {
                request = null;
                ((Button)sender).Content = list ? "获取模型" : TestLabel;
            }
        }
    }
}
