using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Wayu;

public partial class BillingPanel : UserControl
{
    string id = "";
    Func<string, bool> saveId = _ => false;
    Func<BillingCredentials?> read = () => null;
    Func<BillingCredentials?, bool> write = _ => false;
    LogScope log;
    CancellationTokenSource? pending;
    internal BillingClient Client { get; set; } = new();

    public BillingPanel() => InitializeComponent();

    internal void ShowEstimate(UsageEstimate usage)
    {
        Estimate.Text = usage.Display;
        SpeechCost.Text = UsageEstimate.Yuan(usage.Speech);
        TranslationCost.Text = UsageEstimate.Yuan(usage.Translation);
        SpeechUsage.Text = $"{usage.AudioMs / 1000m:0.0##} 秒";
        TranslationUsage.Text = $"输入 {usage.Input:N0}   ·   输出 {usage.Output:N0} Tokens";
        EstimateNote.Text = (usage.LocalDurations > 0 ? $"{usage.LocalDurations} 次转写按本机提交时长估算。" : "") +
            (usage.Missing > 0 ? $"另有 {usage.Missing} 次用量未知，未计入。" : "");
        EstimateNote.Visibility = EstimateNote.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void Attach(string keyId, Func<string, bool> saveId, Func<BillingCredentials?> read,
        Func<BillingCredentials?, bool> write, LogScope log)
    {
        id = keyId;
        this.saveId = saveId;
        this.read = read;
        this.write = write;
        this.log = log;
    }

    internal void Open()
    {
        UpdateDates(opening: true);
        RefreshSetup();
    }

    internal void Leave()
    {
        pending?.Cancel();
        BillDate.IsDropDownOpen = false;
        SecretId.Clear();
        SecretKey.Clear();
    }

    void RefreshSetup()
    {
        bool credentials = read() is { Valid: true };
        bool ready = credentials && BillingClient.ValidId(id);
        KeyLabel.Text = id.Length >= 4 ? $"Key ID 尾号  ·  {id[^4..]}" : "未设置 Key ID";
        Saved.Text = credentials ? "凭据已保存" : "未配置凭据";
        Clear.IsEnabled = credentials;
        EditForm(!ready);
        if (!ready) Reset(id.Length > 0 ? "查询前请保存 CAM 查账凭据。" : "查询前请保存 Key ID 和查账凭据。");
    }

    void EditForm(bool show)
    {
        CopyPolicy.Content = "复制只读策略";
        Fields.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        Edit.Content = show ? "收起" : "配置";
        KeyId.Text = id;
        SecretId.Clear();
        SecretKey.Clear();
        SettingError.Visibility = Visibility.Collapsed;
    }

    void EditClick(object sender, RoutedEventArgs e) => EditForm(Fields.Visibility != Visibility.Visible);

    internal const string ReadOnlyPolicy = """
        {
          "version": "2.0",
          "statement": [
            {
              "effect": "allow",
              "action": ["finance:DescribeAllocationBillDetail"],
              "resource": ["*"]
            }
          ]
        }
        """;

    void CopyPolicyClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(ReadOnlyPolicy);
            CopyPolicy.Content = "已复制策略";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            Problem("剪贴板被占用，请稍后重试。");
        }
    }

    void Problem(string message)
    {
        SettingError.Text = message;
        SettingError.Visibility = Visibility.Visible;
        SettingError.BringIntoView();
    }

    void SaveClick(object sender, RoutedEventArgs e)
    {
        string newId = KeyId.Text.Trim();
        if (!BillingClient.ValidId(newId))
        {
            Problem("请填写 ak- 开头的完整 Key ID，切勿填写翻译密钥。");
            return;
        }
        var pair = new BillingCredentials(SecretId.Password.Trim(), SecretKey.Password.Trim());
        bool replace = pair.SecretId.Length != 0 || pair.SecretKey.Length != 0;
        if (replace && !pair.Valid)
        {
            Problem("请同时填写 CAM 子用户的 SecretId（AKID 开头）和 SecretKey。");
            return;
        }
        if (newId != id && !saveId(newId))
        {
            Problem("无法保存 Key ID，请检查本机配置目录权限。");
            return;
        }
        id = newId;
        Reset("设置已保存，点击「查询账单」获取所选日期的已出账费用。");
        if (replace && !write(pair))
        {
            RefreshSetup();
            EditForm(true);
            Problem("Key ID 已保存，查账凭据写入失败，请检查 Windows 凭据管理器。");
            return;
        }
        RefreshSetup();
        if (!replace && Fields.Visibility == Visibility.Visible) Reset("Key ID 已保存。配置 CAM 凭据后可查询云端账单。");
    }

    void ClearClick(object sender, RoutedEventArgs e)
    {
        if (!write(null)) { Problem("无法删除查账凭据，请检查 Windows 凭据管理器。"); return; }
        RefreshSetup();
        Reset("已清除查账凭据。翻译密钥和 Key ID 已保留。");
    }

    void UpdateDates(bool opening = false)
    {
        var today = Client.BeijingNow.Date;
        if (BillDate.DisplayDateEnd == today) return;
        var start = new DateTime(today.Year, today.Month, 1).AddMonths(-11);
        // TokenHub first supported per-key allocations on 2026-05-16.
        var launch = new DateTime(2026, 5, 16);
        if (start < launch && launch <= today) start = launch;
        // Opening the page on a new Beijing day selects yesterday again. A query never advances the chosen date.
        if (opening || BillDate.SelectedDate < start || BillDate.SelectedDate > today) BillDate.SelectedDate = null;
        BillDate.DisplayDateStart = start;
        BillDate.DisplayDateEnd = today;
        BillDate.SelectedDate ??= today == start ? today : today.AddDays(-1);
        UpdateSteps();
    }

    void CalendarOpened(object sender, RoutedEventArgs e) => UpdateDates();

    void UpdateSteps()
    {
        PreviousDay.IsEnabled = BillDate.SelectedDate > BillDate.DisplayDateStart;
        NextDay.IsEnabled = BillDate.SelectedDate < BillDate.DisplayDateEnd;
    }

    void StepDayClick(object sender, RoutedEventArgs e)
    {
        UpdateDates();
        if (BillDate.SelectedDate is not DateTime selected) return;
        var date = selected.AddDays(sender == PreviousDay ? -1 : 1);
        if (date >= BillDate.DisplayDateStart && date <= BillDate.DisplayDateEnd) BillDate.SelectedDate = date;
    }

    void DateChanged(object sender, SelectionChangedEventArgs e)
    {
        pending?.Cancel();
        UpdateSteps();
        var today = Client.BeijingNow.Date;
        Reset(BillDate.SelectedDate == today ? "今天的费用次日出账，可先查看上方实时预估。" :
            BillDate.SelectedDate == today.AddDays(-1) ? "已选昨天。点击「查询账单」查看已出账费用。" :
            "点击「查询账单」查看所选日期的已出账费用。");
    }

    void Reset(string message)
    {
        Cash.Text = Cost.Text = Voucher.Text = Incentive.Text = "—";
        Totals.Visibility = Visibility.Collapsed;
        Status.Foreground = (Brush)FindResource("Muted");
        Status.Text = message;
    }

    async void QueryClick(object sender, RoutedEventArgs e)
    {
        if (pending != null) { pending.Cancel(); return; }
        if (Fields.Visibility == Visibility.Visible &&
            (KeyId.Text.Trim() != id || SecretId.Password.Length > 0 || SecretKey.Password.Length > 0))
        {
            Problem("请先保存修改，或点击「收起」放弃修改。");
            return;
        }
        var credentials = read();
        if (credentials is not { Valid: true } || !BillingClient.ValidId(id))
        {
            RefreshSetup();
            if (id.Length == 0) KeyId.Focus();
            else SecretId.Focus();
            return;
        }
        UpdateDates();
        if (BillDate.SelectedDate is not DateTime selected) return;
        var date = DateOnly.FromDateTime(selected);
        string label = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        using var cancel = new CancellationTokenSource();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        pending = cancel;
        EditForm(false);
        DateControls.IsEnabled = Edit.IsEnabled = false;
        Query.Content = "取消查询";
        Reset($"正在读取 {label} 的分账明细…");
        try
        {
            log.Info("billing.query");
            var bill = await Client.QueryAsync(date, id, credentials, timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            log.Info("billing.ok");
            var now = Client.BeijingNow;
            if (bill == null)
            {
                Reset($"{label} 暂无匹配账单。" + (selected == now.Date
                    ? "今天的费用次日出账，可先查看上方实时预估。"
                    : selected == now.Date.AddDays(-1) ? "昨天的明细可能仍在生成，请稍后再查。" : "请核对 Key ID 和结算日期。"));
                return;
            }
            Cost.Text = bill.CostText;
            Cash.Text = bill.CashText;
            Voucher.Text = bill.VoucherText;
            Incentive.Text = bill.IncentiveText;
            Totals.Visibility = Visibility.Visible;
            Status.Text = $"结算日 {label}   ·   {bill.Entries} 条分账明细   ·   北京时间 {now:HH:mm} 更新";
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { Reset("已取消查询。"); }
        catch (Exception ex)
        {
            log.Error("billing.failed", ex);
            Reset(BillingClient.Explain(ex));
            Status.Foreground = Brushes.Firebrick;
        }
        finally
        {
            pending = null;
            DateControls.IsEnabled = Edit.IsEnabled = true;
            Query.Content = "查询账单";
        }
    }

    void OpenConsole(object sender, RoutedEventArgs e)
    {
        try
        {
            using var browser = Process.Start(new ProcessStartInfo("https://console.cloud.tencent.com/expense")
                { UseShellExecute = true });
        }
        catch (Exception) { Status.Text = "未能打开浏览器，请前往腾讯云费用中心 → 分账管理 → 分账账单。"; }
    }
}
