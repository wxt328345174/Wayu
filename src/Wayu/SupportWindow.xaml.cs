using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace Wayu;

internal sealed class SupportFiles(string folder, Action<string> copy)
{
    public static SupportFiles Installed => new(Path.Combine(AppContext.BaseDirectory, "support"), Clipboard.SetText);

    public string? ReadGroup()
    {
        try
        {
            string path = Path.Combine(folder, "qq-group.txt");
            if (new FileInfo(path) is not { Exists: true, Length: <= 64 }) return null;
            var digits = File.ReadAllText(path).Trim();
            return digits.Length is >= 5 and <= 12 && digits[0] != '0' && digits.All(char.IsAsciiDigit) ? digits : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public bool TryCopy(string digits)
    {
        try { copy(digits); return true; }
        catch (Exception) { return false; }
    }

    public BitmapSource? ReadCode(string name)
    {
        try
        {
            var path = Path.Combine(folder, "codes", name + ".png");
            using var input = File.OpenRead(path);
            if (input.Length is 0 or > 4194304) return null;
            var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnDemand);
            if (decoder is not PngBitmapDecoder) return null;
            var frame = decoder.Frames[0];
            if (frame.PixelWidth > 4096 || frame.PixelWidth != frame.PixelHeight) return null;
            var image = new WriteableBitmap(frame);
            image.Freeze();
            return image;
        }
        catch (Exception) { return null; } // Leave the placeholder if an optional file is corrupt or unavailable.
    }
}

public partial class SupportWindow : Window
{
    readonly SupportFiles files;
    readonly string? group;
    Button? enlarged;

    internal SupportWindow(SupportFiles files, string? group, BitmapSource? weChat = null, BitmapSource? alipay = null)
    {
        InitializeComponent();
        this.files = files;
        this.group = group;
        WeChat.Content = weChat ?? files.ReadCode("wechat");
        Alipay.Content = alipay ?? files.ReadCode("alipay");
        QQ.Content = files.ReadCode("qq");
        if (group == null) return;
        GroupLabel.Text = $"群号 {group}";
        CopyGroup.IsEnabled = true;
    }

    void CopyClick(object sender, RoutedEventArgs e)
    {
        if (group != null) CopyGroup.Content = files.TryCopy(group) ? "已复制" : "复制失败，重试";
    }

    void Enlarge(object sender, RoutedEventArgs e) => ShowCode((Button)sender);

    internal void ShowCode(Button button)
    {
        if (button.Content is not BitmapSource image) return;
        enlarged = button;
        ZoomCode.Content = image;
        ZoomLabel.Text = System.Windows.Automation.AutomationProperties.GetName(button);
        Cards.Visibility = Visibility.Hidden;
        Zoom.Visibility = Visibility.Visible;
        BackButton.Focus();
    }

    void Back(object sender, RoutedEventArgs e) => ShowAll();

    internal void ShowAll()
    {
        Zoom.Visibility = Visibility.Collapsed;
        Cards.Visibility = Visibility.Visible;
        ZoomCode.Content = null;
        enlarged?.Focus();
        enlarged = null;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && enlarged != null)
        {
            ShowAll();
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }
}
