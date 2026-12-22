using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Wayu;

public partial class ModelCard : UserControl
{
    internal sealed record ModelChoice(string Id, bool Recommended)
    {
        public override string ToString() => Id;
    }

    ModelStore store = null!;
    Action saved = null!;
    LogScope log;
    bool voice, loading, replacing, clearing;
    Guid? copyFrom;
    Provider[] vendors = [];
    string[] protocols = [];
    CancellationTokenSource? request;
    internal Func<ModelClient, CancellationToken, Task<(string Text, long Ms)>> Probe { get; set; }

    bool japan;
    public ModelCard()
    {
        InitializeComponent();
        Probe = (service, ct) => ConnectionTest.RunAsync(service, ct, japan: japan);
    }
    internal void SetMode(bool jp)
    {
        japan = jp;
        Title.ToolTip = voice ? jp ? "队友语音和中译日" : "队友语音和中译英"
            : jp ? "日英混合语音译中和中译日" : "文字聊天、语音译文和中译英";
        Test.ToolTip = voice ? $"发送内置{(jp ? "日文" : "英文")}测试音频，可能计费。不会打开麦克风或队友声道。" :
            jp ? "发送固定日英混合短句，可能计费。" : "发送固定英文短句，可能计费。";
    }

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
        SetMode(false);
        Test.Content = TestLabel;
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
        Protocol = protocols[Protocol.SelectedIndex], Workspace = Workspace.Text.Trim()
    };
    internal bool Changed => !loading && store != null && (replacing || clearing || copyFrom != null ||
        HasInput || Draft != (Current with { Credential = Guid.Empty }));

    bool HasInput
    {
        get { using var password = KeyInput.SecurePassword; return password.Length > 0; }
    }

    static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    internal void Reset() => LoadProfile(Current);

    internal void OnPageOpened()
    {
        // An empty default can coexist with a remembered workspace. Preview it as a draft only.
        if (!Changed && Current.IsUnconfiguredBailian)
        {
            var remembered = store.Recall(Current.Provider, voice);
            if (remembered.Credential != Guid.Empty && store.HasSavedKey(ModelEndpoint.Resolve(remembered, voice)))
            {
                LoadProfile(remembered);
                return;
            }
        }
        Refresh();
    }

    void LoadProfile(ModelProfile profile)
    {
        loading = true;
        Cancel();
        Vendor.SelectedIndex = Array.FindIndex(vendors, p => p.Id == profile.Provider);
        Address.Text = profile.Address;
        Workspace.Text = profile.Workspace;
        Protocol.SelectedIndex = Array.IndexOf(protocols, profile.Protocol);
        Protocol.IsEnabled = false;
        bool silicon = Selected.Id == Providers.SiliconId;
        Address.IsReadOnly = Selected.Id == "bailian" || silicon;
        AddressLabel.Text = "API 地址";
        Address.ToolTip = Selected.Id == "bailian" ? "根据业务空间 ID 自动填写" : $"官方基址：{Selected.Address}";
        Model.IsEditable = profile.Protocol != "deepseek-asr" && !silicon;
        ModelNote.Visibility = Show(silicon);
        ModelNote.Text = !silicon ? "" : voice ? "SenseVoiceSmall 免费" :
            "Hunyuan-MT-7B 免费。免费项限流时不会自动切换到收费模型。";
        Tenant.Visibility = Show(Selected.Id == "bailian");
        TenantLabel.Text = "业务空间 ID";
        Advanced.Visibility = Show(Selected.Id == "bailian" || profile.Address != Selected.Address);
        ClearDraftKey();
        SetModels(profile.Model);
        loading = false;
        Refresh();
    }

    void SetModels(string text)
    {
        ModelText.RemoveValueChanged(Model, ModelChanged);
        var vendor = Selected;
        Model.ItemsSource = vendor.Models(voice)
            .Select(id => new ModelChoice(id, Providers.IsRecommendedModel(vendor.Id, voice, id)))
            .OrderByDescending(choice => choice.Recommended).ToArray();
        // Both the selected value and the edit text remain the raw ID, never the presentation label.
        Model.SelectedValue = text;
        if (Model.IsEditable) Model.Text = text;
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
        LoadProfile(store.Recall(Selected.Id, voice));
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
        Refresh();
    }

    ModelEndpoint? Preview(out string issue)
    {
        issue = "";
        try { return ModelEndpoint.Resolve(Draft, voice, requireModel: false); }
        catch (HubException ex) { issue = ex.Message; return null; }
    }

    bool CanReuse(ModelEndpoint? endpoint) => endpoint != null && store.HasSavedKey(endpoint);

    internal void Refresh()
    {
        Model.Tag = Providers.IsRecommendedModel(Selected.Id, voice, Model.Text.Trim())
            ? Resources["SelectedRecommendation"] : null;
        if (copyFrom != null && copyFrom != store.Current.Translation.Credential)
        {
            copyFrom = null;
            Cancel();
        }
        bool expanded = Advanced.Visibility == Visibility.Visible;
        More.Tag = expanded ? "\uE70E" : "\uE70D";
        var endpoint = Preview(out var issue);
        bool customAddress = Selected.Id != "bailian" && Address.Text.Trim() != Selected.Address;
        Destination.Visibility = Show(expanded || customAddress || Selected.Id == "bailian");
        Target.Text = endpoint == null ? issue :
            (customAddress ? "自定义地址  ·  " : "请求地址  ·  ") + endpoint.EffectiveRequest.AbsoluteUri;
        Target.Foreground = endpoint == null || customAddress ? (Brush)FindResource("WarningInk") : (Brush)FindResource("Muted");
        bool reuse = CanReuse(endpoint);
        bool stored = copyFrom != null || clearing || reuse && !replacing;
        Stored.Visibility = Show(stored);
        KeyInput.Visibility = Show(!stored);
        KeyStatus.Text = clearing ? "保存后清除" :
            copyFrom != null ? "翻译密钥副本 · 未保存" : "已保存";
        Replace.Visibility = Show(reuse && !clearing && copyFrom == null);
        Clear.Visibility = Show(expanded && reuse && !clearing);
        Copy.Visibility = Show(voice && !reuse && !stored && !HasInput && store.CanCopyTranslationKey(endpoint));
        Undo.Visibility = Show(Changed);
        Save.IsEnabled = Changed;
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
        LoadProfile(store.Recall(Selected.Id, voice));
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
        if (clearing) return "";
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
            Reset();
            saved();
        }
        catch (Exception ex) { Report(ModelClient.Explain(ex), true); }
    }

    internal void Cancel()
    {
        request?.Cancel();
        request = null;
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
        bool cancel = request != null && Equals(Test.Content, "取消");
        Cancel();
        if (cancel) return;
        using var current = request = new CancellationTokenSource(TimeSpan.FromSeconds(21));
        string stage = voice ? "stage=asr" : "stage=translation";
        try
        {
            if (clearing) throw new HubException("请先保存或撤销清除操作。");
            var endpoint = ModelEndpoint.Resolve(Draft, voice);
            var key = Input(endpoint);
            if (key.Length == 0) key = store.Read(endpoint);
            Providers.ValidateKey(key);
            var service = new ModelClient(endpoint, key);
            Test.Content = "取消";
            Report("正在测试…");
            log.Info("connection.test", stage);
            var (text, ms) = await Probe(service, current.Token);
            if (request != current) return;
            current.Token.ThrowIfCancellationRequested();
            log.Info("connection.ok", $"{stage} ms={ms}");
            var locale = voice ? CaptionText.OriginalLanguage(text, Source.Voice, japan) : CaptionLanguage.Chinese;
            var clean = CaptionText.Format(text, locale);
            var sample = text.Contains(key, StringComparison.Ordinal) || clean.Contains(key, StringComparison.Ordinal) ? "" :
                "  ·  " + (clean.Length > 80 ? clean[..80] + "…" : clean);
            Report($"正常{(Changed ? "（未保存）" : "")}  ·  {ms} ms{sample}");
        }
        catch (Exception ex)
        {
            if (request != current) return;
            log.Error("connection.failed", ex, stage);
            Report(ModelClient.Explain(ex), true);
        }
        finally
        {
            if (request == current)
            {
                request = null;
                Test.Content = TestLabel;
            }
        }
    }
}
