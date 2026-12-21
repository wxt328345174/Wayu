namespace Wayu;

internal sealed class ModelStore
{
    internal const string LegacyTarget = "Wayu/TokenHub";
    readonly Options options;
    readonly IModelVault vault;
    readonly Action<Options> persist;
    public ModelAccounts Current => options.Services ?? (MigrationPending ? ModelAccounts.LegacyTencent(options.Model) : ModelAccounts.Defaults());
    public bool MigrationPending => options.Services == null;
    public string? Warning { get; private set; }

    static string SlotKey(string provider, bool voice) => (voice ? "asr:" : "mt:") + provider;

    public ModelStore(Options options, IModelVault vault, Action<Options> persist)
    {
        this.options = options;
        this.vault = vault;
        this.persist = persist;
        if (options.SavedModels is { Count: > 0 } saved)
        {
            var valid = new Dictionary<string, ModelProfile>(StringComparer.Ordinal);
            foreach (var (key, profile) in saved)
            {
                if (profile == null) continue;
                bool isVoice = key.StartsWith("asr:", StringComparison.Ordinal);
                if (!isVoice && !key.StartsWith("mt:", StringComparison.Ordinal)) continue;
                try
                {
                    var resolved = ModelEndpoint.Resolve(profile, isVoice).Profile;
                    if (key == SlotKey(resolved.Provider, isVoice))
                        valid[key] = resolved;
                }
                catch (HubException) { }
            }
            options.SavedModels = valid.Count > 0 ? valid : null;
        }
        if (options.Services is { } services)
        {
            // Keep a valid sibling when one profile is missing or damaged. Never restore a shared key here.
            options.Services = new(Check(services.Translation, false), Check(services.Speech, true));
        }
        else Migrate();
    }

    static ModelEndpoint? TryResolve(ModelProfile? profile, bool voice)
    {
        if (profile == null || profile.IsUnconfiguredBailian) return null;
        try { return ModelEndpoint.Resolve(profile, voice); }
        catch (HubException) { return null; }
    }

    static bool IsValidUnconfiguredBailian(ModelProfile profile, bool voice) =>
        profile.IsUnconfiguredBailian &&
        profile.Protocol == (voice ? Providers.Bailian.AudioProtocol : Providers.Bailian.TextProtocol) &&
        Providers.ValidModel(profile.Model) && (!voice || ModelEndpoint.QwenSync(profile.Model));

    ModelProfile Check(ModelProfile? profile, bool voice)
    {
        if (profile != null)
        {
            if (IsValidUnconfiguredBailian(profile, voice)) return profile;
            try { return ModelEndpoint.Resolve(profile, voice).Profile; }
            catch (HubException) { }
        }
        Warning = "部分服务配置无效，请在「模型配置」中重新设置。";
        return ModelAccounts.Defaults().For(voice);
    }

    // Write and verify fresh targets before publishing their IDs in the atomic settings file.
    // Until both operations succeed, even an unrelated autosave must still describe the old setup.
    ModelProfile Stage(ModelEndpoint endpoint, string key, List<string> staged)
    {
        endpoint.ValidateCredential(key);
        Guid id = Guid.NewGuid();
        string target = endpoint.Target(id);
        if (!vault.Write(target, key)) throw new HubException("无法写入 Windows 凭据管理器。");
        staged.Add(target);
        if (vault.Read(target) != key) throw new HubException("无法核对已保存的密钥。");
        return endpoint.Profile with { Credential = id };
    }

    void Commit(ModelAccounts accounts, Dictionary<string, ModelProfile>? savedModels = null)
    {
        var updated = savedModels ?? options.SavedModels;
        try { persist(options with { Services = accounts, SavedModels = updated }); }
        catch (Exception) { throw new HubException("配置保存失败，原配置仍然有效。"); }
        options.Services = accounts;
        options.SavedModels = updated;
    }

    void Migrate()
    {
        var staged = new List<string>();
        try
        {
            var old = vault.Read(LegacyTarget) ?? throw new HubException("无法读取旧密钥。");
            if (old.Length == 0) { options.Services = ModelAccounts.Defaults(); return; }
            var accounts = ModelAccounts.LegacyTencent(options.Model);
            var mt = Stage(ModelEndpoint.Resolve(accounts.Translation, false), old, staged);
            var asr = Stage(ModelEndpoint.Resolve(accounts.Speech, true), old, staged);
            Commit(new(mt, asr));
            Warning = null;
        }
        catch (HubException)
        {
            foreach (var target in staged) vault.Write(target, "");
            Warning = "旧密钥暂未分开保存。仍沿用原腾讯云配置，请检查凭据管理器或设置目录。";
        }
    }

    string ReadSaved(ModelEndpoint saved)
    {
        string target;
        if (MigrationPending && saved.OfficialTencent) target = LegacyTarget;
        else if (saved.Profile.Credential != Guid.Empty) target = saved.Target(saved.Profile.Credential);
        else return "";
        return vault.Read(target) ?? throw new HubException("无法读取 Windows 凭据管理器，请稍后重试。");
    }

    ModelEndpoint? FindSaved(ModelEndpoint target)
    {
        var active = TryResolve(Current.For(target.Voice), target.Voice);
        if (active != null && active.Scope == target.Scope) return active;
        if (options.SavedModels != null &&
            options.SavedModels.TryGetValue(SlotKey(target.Profile.Provider, target.Voice), out var remembered))
        {
            var endpoint = TryResolve(remembered, target.Voice);
            if (endpoint != null && endpoint.Scope == target.Scope) return endpoint;
        }
        return null;
    }

    ModelEndpoint? FindVendorSaved(string provider, bool voice)
    {
        var active = Current.For(voice);
        if (active.Provider == provider)
        {
            var resolved = TryResolve(active, voice);
            if (resolved != null) return resolved;
        }
        if (options.SavedModels != null &&
            options.SavedModels.TryGetValue(SlotKey(provider, voice), out var remembered))
            return TryResolve(remembered, voice);
        return null;
    }

    public ModelProfile Recall(string provider, bool voice)
    {
        var existing = FindVendorSaved(provider, voice);
        if (existing != null) return existing.Profile;
        var active = Current.For(voice);
        if (active.Provider == provider) return active;
        return Providers.Find(provider, voice)!.Preset(voice);
    }

    public string Read(ModelEndpoint endpoint)
    {
        var saved = FindSaved(endpoint);
        return saved == null ? "" : ReadSaved(saved);
    }

    public bool HasSavedKey(ModelEndpoint endpoint)
    {
        var saved = FindSaved(endpoint);
        if (saved == null) return false;
        try { return ReadSaved(saved).Length > 0; }
        catch (HubException) { return false; }
    }

    public bool Configured(bool voice)
    {
        var endpoint = TryResolve(Current.For(voice), voice);
        if (endpoint == null) return false;
        try { return ReadSaved(endpoint).Length > 0; }
        catch (HubException) { return false; }
    }

    static bool SameKeyOrigin(ModelEndpoint source, ModelEndpoint destination) =>
        source.OfficialTencent && destination.OfficialTencent ||
        source.OfficialDeepSeek && destination.OfficialDeepSeek ||
        source.OfficialSilicon && destination.OfficialSilicon ||
        source.OfficialBailian && destination.OfficialBailian && source.Profile.Workspace == destination.Profile.Workspace;

    public bool CanCopyTranslationKey(ModelEndpoint? destination)
    {
        if (destination is not { Voice: true } || Current.Translation.Credential == Guid.Empty) return false;
        var source = TryResolve(Current.Translation, false);
        return source != null && SameKeyOrigin(source, destination);
    }

    public string CopyTranslationKey(ModelEndpoint destination)
    {
        var source = TryResolve(Current.Translation, false);
        if (source == null || !destination.Voice || !SameKeyOrigin(source, destination))
            throw new HubException("仅两项使用相同的官方服务地址和业务空间时可复制密钥。");
        string key = ReadSaved(source);
        Providers.ValidateKey(key);
        return key;
    }

    public ModelClient Client(bool voice)
    {
        var profile = Current.For(voice);
        if (profile.IsUnconfiguredBailian) return ModelClient.Unconfigured(voice);
        var endpoint = ModelEndpoint.Resolve(profile, voice);
        return new ModelClient(endpoint, ReadSaved(endpoint));
    }

    public void Save(ModelEndpoint draft, string replacement, bool clear)
    {
        if (MigrationPending) Migrate();
        if (MigrationPending) throw new HubException(Warning!);
        var endpoint = ModelEndpoint.Resolve(draft.Profile, draft.Voice);
        var activePrevious = TryResolve(Current.For(draft.Voice), draft.Voice);
        var slotPrevious = FindSaved(endpoint);
        var vendorPrevious = FindVendorSaved(endpoint.Profile.Provider, draft.Voice);
        var next = endpoint.Profile with { Credential = Guid.Empty };
        var staged = new List<string>();
        if (clear && slotPrevious == null) throw new HubException("请先还原地址，再清除已保存的密钥。");
        try
        {
            if (!clear)
            {
                if (replacement.Length > 0) next = Stage(endpoint, replacement, staged);
                else
                {
                    endpoint.ValidateCredential(Read(endpoint));
                    next = next with { Credential = slotPrevious!.Profile.Credential };
                }
            }
            var nextSaved = options.SavedModels != null
                ? new Dictionary<string, ModelProfile>(options.SavedModels, StringComparer.Ordinal)
                : new Dictionary<string, ModelProfile>(StringComparer.Ordinal);
            if (activePrevious != null)
                nextSaved[SlotKey(activePrevious.Profile.Provider, draft.Voice)] = activePrevious.Profile;
            nextSaved[SlotKey(next.Provider, draft.Voice)] = next;
            Commit(Current.Change(draft.Voice, next), nextSaved);
        }
        catch
        {
            foreach (var target in staged) vault.Write(target, "");
            throw;
        }

        Warning = null;
        if (vendorPrevious != null)
        {
            var old = vendorPrevious.Profile.Credential;
            if (old != Guid.Empty && old != next.Credential && !vault.Write(vendorPrevious.Target(old), ""))
                Warning = "新设置已生效，但旧凭据未能删除，请在 Windows 凭据管理器中检查。";
        }
    }
}
