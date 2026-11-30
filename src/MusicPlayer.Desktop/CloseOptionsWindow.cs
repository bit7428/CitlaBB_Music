using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MusicPlayer.Application;

namespace MusicPlayer.Desktop;

internal sealed class CloseOptionsWindow : Window
{
    public CloseChoice? Choice { get; private set; }
    public bool CacheMoveRequested { get; private set; }
    public bool CacheMoveCanceled { get; private set; }
    public string? CacheFolder { get; private set; }

    public CloseOptionsWindow(CloseBehavior? current = null, CacheLocation? cache = null)
    {
        bool isSettings = current.HasValue;
        Title = isSettings ? "播放器设置" : "关闭播放器";
        Width = cache is null ? 360 : 530;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock
        {
            Text = isSettings ? "关闭主窗口时" : "关闭主窗口后要做什么？",
            FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10)
        });
        var hide = Option("隐藏到后台，显示悬浮控制器");
        var exit = Option("退出播放器");
        var ask = Option("每次询问");
        if (isSettings) panel.Children.Add(ask);
        panel.Children.Add(hide);
        panel.Children.Add(exit);
        hide.IsChecked = current == CloseBehavior.Hide || !isSettings;
        exit.IsChecked = current == CloseBehavior.Exit;
        ask.IsChecked = current == CloseBehavior.Ask;

        var remember = new CheckBox { Content = "记住我的选择", Margin = new Thickness(0, 12, 0, 0) };
        if (!isSettings) panel.Children.Add(remember);
        if (cache is not null) AddCacheOptions(panel, cache);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0)
        };
        var ok = new Button { Content = isSettings ? "保存" : "确定", IsDefault = true, Style = (Style)FindResource("Primary") };
        ok.Click += (_, _) =>
        {
            var selected = ask.IsChecked == true ? CloseBehavior.Ask :
                exit.IsChecked == true ? CloseBehavior.Exit : CloseBehavior.Hide;
            Choice = new(selected, remember.IsChecked == true);
            DialogResult = true;
        };
        buttons.Children.Add(new Button { Content = "取消", IsCancel = true });
        buttons.Children.Add(ok);
        panel.Children.Add(buttons);
        Content = panel;
    }

    private void AddCacheOptions(StackPanel panel, CacheLocation cache)
    {
        panel.Children.Add(new TextBlock { Text = "音频缓存位置", FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 6) });
        var active = new TextBox { Text = cache.Active, IsReadOnly = true };
        AutomationProperties.SetName(active, "当前音频缓存路径");
        panel.Children.Add(active);
        var hint = new TextBlock
        {
            Text = cache.MoveFailed ? "上次迁移失败，仍使用原目录。"
                : cache.Pending is { } path ? $"待迁移到 {path}" : "",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0)
        };
        panel.Children.Add(hint);
        var commands = new WrapPanel { Margin = new Thickness(0, 8, 0, 6) };
        var pick = new Button { Content = "选择文件夹" };
        pick.Click += (_, _) =>
        {
            var picker = new Microsoft.Win32.OpenFolderDialog { Title = "选择音频缓存的上级文件夹" };
            if (picker.ShowDialog(this) != true) return;
            SetMove(picker.FolderName, $"保存并重新打开后，在所选位置创建缓存目录：{picker.FolderName}");
        };
        var reset = new Button { Content = "恢复默认" };
        reset.Click += (_, _) => SetMove(null, "保存并重新打开后，将迁回默认目录。");
        var cancel = new Button { Content = "取消待迁移", IsEnabled = cache.Pending is not null };
        cancel.Click += (_, _) =>
        {
            CacheMoveRequested = false;
            CacheMoveCanceled = true;
            hint.Text = "保存后取消待进行的迁移。";
        };
        commands.Children.Add(pick);
        commands.Children.Add(reset);
        commands.Children.Add(cancel);
        panel.Children.Add(commands);
        panel.Children.Add(new TextBlock { Text = "仅移动音频文件。账号和歌单资料仍存放在本机资料库。", TextWrapping = TextWrapping.Wrap });

        void SetMove(string? folder, string description)
        {
            CacheFolder = folder;
            CacheMoveRequested = true;
            CacheMoveCanceled = false;
            hint.Text = description;
        }
    }

    private static RadioButton Option(string text) => new()
    {
        Content = text, GroupName = "CloseBehavior", Margin = new Thickness(0, 5, 0, 5)
    };
}
