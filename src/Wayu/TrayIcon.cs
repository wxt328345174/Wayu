using System.Windows;
using Forms = System.Windows.Forms;
using Icon = System.Drawing.Icon;

namespace Wayu;

// Keep the notification icon alive across Window.Hide()/Show(), independent of capture.
internal sealed class TrayIcon : IDisposable
{
    readonly Forms.NotifyIcon tray;
    readonly Forms.ContextMenuStrip menu = new();
    readonly Forms.ToolStripMenuItem pause;
    readonly Icon icon;
    public TrayIcon(Action restore, Func<Task> stop, Func<Task> exit)
    {
        var resource = Application.GetResourceStream(new Uri("/Wayu;component/Assets/Wayu.ico", UriKind.Relative));
        using var stream = resource.Stream;
        icon = new Icon(stream, Forms.SystemInformation.SmallIconSize);
        menu.ShowImageMargin = false;
        menu.Items.Add("打开瓦语", null, (_, _) => restore());
        pause = new Forms.ToolStripMenuItem("暂停翻译", null, async (_, _) => await stop()) { Visible = false };
        menu.Items.Add(pause);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出瓦语", null, async (_, _) => await exit());
        tray = new Forms.NotifyIcon { Icon = icon, ContextMenuStrip = menu, Text = "瓦语 · 已暂停" };
        tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) restore(); };
        tray.BalloonTipClicked += (_, _) => restore();
        tray.Visible = true;
    }

    public void Update(string state, string? stopAction)
    {
        string tooltip = "瓦语 · " + state;
        if (tray.Text != tooltip) tray.Text = tooltip;
        if (stopAction != null) pause.Text = stopAction;
        pause.Visible = stopAction != null;
    }

    public void ReportBlocked(string page) =>
        tray.ShowBalloonTip(4000, "瓦语 · 未开始翻译", $"请打开瓦语，在「{page}」查看原因并修复。", Forms.ToolTipIcon.Warning);

    public void Dispose()
    {
        tray.Visible = false;
        tray.Dispose();
        menu.Dispose();
        icon.Dispose();
    }
}
