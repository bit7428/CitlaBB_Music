using System.Windows;
using System.Windows.Controls;
using MusicPlayer.Application;

namespace MusicPlayer.Desktop;

internal sealed class CloseOptionsWindow : Window
{
    public CloseChoice? Choice { get; private set; }

    public CloseOptionsWindow(CloseBehavior? current = null)
    {
        bool isSettings = current.HasValue;
        Title = isSettings ? "播放器设置" : "关闭播放器";
        Width = 360;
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

    private static RadioButton Option(string text) => new()
    {
        Content = text, GroupName = "CloseBehavior", Margin = new Thickness(0, 5, 0, 5)
    };
}
