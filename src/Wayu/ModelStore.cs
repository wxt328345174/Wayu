namespace Wayu;

internal sealed class ModelStore
{
    internal const string LegacyTarget = "Wayu/TokenHub";
    readonly Options options;
    readonly IModelVault vault;
    readonly Action<Options> persist;
    public ModelAccounts Current => options.Services ?? ModelAccounts.Defaults(options.Model);
    public bool MigrationPending => options.Services == null;
    public string? Warning { get; private set; }

    public ModelStore(Options options, IModelVault vault, Action<Options> persist)
    {
        this.options = options;
        this.vault = vault;
        this.persist = persist;
        if (options.Services is { } services)
        {
            // Keep a valid sibling when one profile is missing or damaged. Never restore a shared key here.
            options.Services = new(Check(services.Translation, false), Check(services.Speech, true));
        }
        else Migrate();
    }

    ModelProfile Check(ModelProfile? profile, bool voice)
    {
        if (profile != null)
        {
            try { return ModelEndpoint.Resolve(profile, voice).Profile; }
            catch (HubException) { }
        }
        Warning = "部分服务配置无效，请在「模型配置」中重新设置。";
        return Providers.Tencent.Preset(voice);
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

    void Commit(ModelAccounts accounts)
    {
        try { persist(options with { Services = accounts }); }
        catch (Exception) { throw new HubException("配置保存失败，原配置仍然有效。"); }
        options.Services = accounts;
    }

    void Migrate()
    {
        var staged = new List<string>();
        try
        {
            var old = vault.Read(LegacyTarget) ?? throw new HubException("无法读取旧密钥。");
            var accounts = ModelAccounts.Defaults(options.Model);
            if (old.Length == 0) { options.Services = accounts; return; }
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
        if (saved.Profile.LocalWithoutKey) return "";
        string target;
        if (MigrationPending && saved.OfficialTencent) target = LegacyTarget;
        else if (saved.Profile.Credential != Guid.Empty) target = saved.Target(saved.Profile.Credential);
        else return "";
        return vault.Read(target) ?? throw new HubException("无法读取 Windows 凭据管理器，请稍后重试。");
    }

    public string Read(ModelEndpoint endpoint)
    {
        var saved = ModelEndpoint.Resolve(Current.For(endpoint.Voice), endpoint.Voice);
        return endpoint.Scope != saved.Scope ? "" : ReadSaved(saved);
    }

    public bool Configured(bool voice)
    {
        var endpoint = ModelEndpoint.Resolve(Current.For(voice), voice);
        try { return endpoint.Profile.LocalWithoutKey || ReadSaved(endpoint).Length > 0; }
        catch (HubException) { return false; }
    }

    public string CopyTranslationKey(ModelEndpoint destination)
    {
        var source = ModelEndpoint.Resolve(Current.Translation, false);
        if (!destination.Voice || !destination.OfficialTencent || !source.OfficialTencent)
            throw new HubException("仅两项都使用广州官方地址时可复制密钥。");
        string key = ReadSaved(source);
        Providers.ValidateKey(key);
        return key;
    }

    public ModelClient Client(bool voice)
    {
        var endpoint = ModelEndpoint.Resolve(Current.For(voice), voice);
        return new ModelClient(endpoint, ReadSaved(endpoint));
    }

    public void Save(ModelEndpoint draft, string replacement, bool clear)
    {
        if (MigrationPending) Migrate();
        if (MigrationPending) throw new HubException(Warning!);
        var endpoint = ModelEndpoint.Resolve(draft.Profile, draft.Voice);
        var previous = ModelEndpoint.Resolve(Current.For(draft.Voice), draft.Voice);
        var next = endpoint.Profile with { Credential = Guid.Empty };
        var staged = new List<string>();
        if (clear && previous.Scope != endpoint.Scope) throw new HubException("请先还原地址，再清除已保存的密钥。");
        try
        {
            if (!clear && !next.LocalWithoutKey)
            {
                if (replacement.Length > 0) next = Stage(endpoint, replacement, staged);
                else
                {
                    endpoint.ValidateCredential(Read(endpoint));
                    next = next with { Credential = previous.Profile.Credential };
                }
            }
            Commit(Current.Change(draft.Voice, next));
        }
        catch
        {
            foreach (var target in staged) vault.Write(target, "");
            throw;
        }

        Warning = null;
        var old = previous.Profile.Credential;
        if (old != Guid.Empty && old != next.Credential && !vault.Write(previous.Target(old), ""))
            Warning = "新设置已生效，但旧凭据未能删除，请在 Windows 凭据管理器中检查。";
    }
}
