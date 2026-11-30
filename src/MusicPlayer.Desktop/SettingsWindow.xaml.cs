using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using MusicPlayer.Application;

namespace MusicPlayer.Desktop;

public sealed partial class SettingsWindow : Window
{
    private readonly CacheLocation cache;

    public CloseChoice? Choice { get; private set; }
    public bool CacheMoveRequested { get; private set; }
    public bool CacheMoveCanceled { get; private set; }
    public string? CacheFolder { get; private set; }

    public SettingsWindow(CloseBehavior current, CacheLocation cache)
    {
        InitializeComponent();
        this.cache = cache;
        AskRadio.IsChecked = current == CloseBehavior.Ask;
        HideRadio.IsChecked = current == CloseBehavior.Hide;
        ExitRadio.IsChecked = current == CloseBehavior.Exit;
        if (current == CloseBehavior.Ask) AskRadio.IsChecked = true;
        ActivePath.Text = cache.Active;
        PathTag.Text = cache.Active.EndsWith(Path.Combine("MusicPlayer", "Audio"), StringComparison.OrdinalIgnoreCase) ? "默认" : "自定义";
        CancelPendingButton.IsEnabled = cache.Pending is not null;
        RenderState();
    }

    private void RenderState()
    {
        var ok = (Brush)FindResource("OkBrush");
        var warn = (Brush)FindResource("WarnBrush");
        var danger = (Brush)FindResource("DangerBrush");
        var muted = (Brush)FindResource("Text3Brush");
        var info = (Brush)FindResource("Text4Brush");
        if (cache.MoveFailed)
        {
            CacheBadgeText.Text = "迁移失败";
            CacheBadgeText.Foreground = danger;
            CacheBadge.BorderBrush = danger;
            CacheBadge.Background = (Brush)FindResource("DangerDimBrush");
            CacheStatePanel.BorderBrush = danger;
            CacheStatePanel.Background = (Brush)FindResource("DangerDimBrush");
            CacheStateIcon.Data = (Geometry)FindResource("IconAlert");
            CacheStateIcon.Fill = danger;
            CacheStateTitle.Text = "上次迁移失败，仍使用原目录";
            CacheStateTitle.Foreground = (Brush)FindResource("DangerBrush");
            CacheStateDetail.Text = "目标位置不可写或空间不足。迁移在写入前停止，没有音频文件被删除。";
            FooterHint.Text = "原目录可继续播放与缓存。";
        }
        else if (cache.Pending is { } target)
        {
            CacheBadgeText.Text = "待迁移";
            CacheBadgeText.Foreground = warn;
            CacheBadge.BorderBrush = warn;
            CacheBadge.Background = (Brush)FindResource("WarnDimBrush");
            PendingPanel.Visibility = Visibility.Visible;
            PendingPath.Text = target;
            CacheStatePanel.BorderBrush = (Brush)FindResource("LineStrongBrush");
            CacheStateTitle.Text = "迁移计划已保存";
            CacheStateTitle.Foreground = warn;
            CacheStateDetail.Text = "请从托盘或悬浮窗彻底退出，再重新打开播放器。";
            FooterHint.Text = "迁移完成前，原目录仍可正常播放。";
        }
        else
        {
            CacheBadgeText.Text = "已保存";
            CacheBadgeText.Foreground = ok;
            CacheBadge.BorderBrush = (Brush)FindResource("LineStrongBrush");
            CacheBadge.Background = (Brush)FindResource("Panel2Brush");
            CacheStatePanel.BorderBrush = (Brush)FindResource("LineStrongBrush");
            CacheStatePanel.Background = (Brush)FindResource("Panel2Brush");
            CacheStateIcon.Data = (Geometry)FindResource("IconInfo");
            CacheStateIcon.Fill = muted;
            CacheStateTitle.Text = "当前缓存位置可用";
            CacheStateTitle.Foreground = (Brush)FindResource("Text2Brush");
            CacheStateDetail.Text = "只移动音频文件，数据库始终固定在 %LOCALAPPDATA%\\MusicPlayer。";
            FooterHint.Text = "保存后从托盘或悬浮窗彻底退出，再重新打开。";
        }
        if (cache.MoveFailed) PendingPanel.Visibility = Visibility.Collapsed;
        CacheStateDetail.Foreground = info;
    }

    private void SetMove(string? folder, string description, string target)
    {
        CacheFolder = folder;
        CacheMoveRequested = true;
        CacheMoveCanceled = false;
        PendingPanel.Visibility = Visibility.Visible;
        PendingPath.Text = target;
        CacheBadgeText.Text = "待迁移";
        CacheBadgeText.Foreground = (Brush)FindResource("WarnBrush");
        CacheStateTitle.Text = "已记录迁移计划";
        CacheStateTitle.Foreground = (Brush)FindResource("WarnBrush");
        CacheStateDetail.Text = description;
        FooterHint.Text = "保存后从托盘或悬浮窗彻底退出，再重新打开。";
        CancelPendingButton.IsEnabled = true;
    }

    private void PickFolder(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = "选择音频缓存的上级文件夹" };
        if (picker.ShowDialog(this) != true) return;
        var target = Path.Combine(picker.FolderName, "Citla Music Audio-8f3c2d1a");
        SetMove(picker.FolderName, $"保存并重新打开后，在所选位置创建缓存目录：{picker.FolderName}", target);
    }

    private void ResetFolder(object sender, RoutedEventArgs e)
    {
        var target = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MusicPlayer", "Audio");
        SetMove(null, "保存并重新打开后，将迁回默认目录。", target);
    }

    private void CancelPending(object sender, RoutedEventArgs e)
    {
        CacheMoveRequested = false;
        CacheMoveCanceled = true;
        CacheFolder = null;
        PendingPanel.Visibility = Visibility.Collapsed;
        CacheBadgeText.Text = "已取消";
        CacheBadgeText.Foreground = (Brush)FindResource("Text3Brush");
        CacheStateTitle.Text = "保存后取消待进行的迁移";
        CacheStateTitle.Foreground = (Brush)FindResource("Text2Brush");
        CacheStateDetail.Text = "当前目录保持不变，不会复制或删除音频文件。";
        FooterHint.Text = "点击保存应用取消操作。";
        CancelPendingButton.IsEnabled = false;
    }

    private void SaveSettings(object sender, RoutedEventArgs e)
    {
        var behavior = AskRadio.IsChecked == true ? CloseBehavior.Ask
            : ExitRadio.IsChecked == true ? CloseBehavior.Exit
            : CloseBehavior.Hide;
        Choice = new(behavior, false);
        DialogResult = true;
    }

    private void CloseWindow(object sender, RoutedEventArgs e) => Close();

    private void HeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        try { DragMove(); } catch (InvalidOperationException) { }
        e.Handled = true;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowFrameHelper.Apply(this);
    }
}
