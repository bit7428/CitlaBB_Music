using System.Drawing;
using System.Windows;
using Forms = System.Windows.Forms;

namespace MusicPlayer.Desktop;

internal sealed class TrayController : IDisposable
{
    private readonly Forms.ContextMenuStrip menu = new();
    private readonly Forms.NotifyIcon icon;
    private bool disposed;

    public TrayController(Window window, Action restore, Action exit)
    {
        menu.Items.Add("恢复主窗口", null, (_, _) => window.Dispatcher.BeginInvoke(restore));
        menu.Items.Add("退出播放器", null, (_, _) => window.Dispatcher.BeginInvoke(exit));
        icon = new Forms.NotifyIcon { Text = "Citla 音乐播放器", Icon = SystemIcons.Application, ContextMenuStrip = menu, Visible = true };
        icon.DoubleClick += (_, _) => window.Dispatcher.BeginInvoke(restore);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        icon.Visible = false;
        icon.Dispose();
        menu.Dispose();
    }
}
