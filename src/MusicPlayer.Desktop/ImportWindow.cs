using System.Windows;
using System.Windows.Controls;
using MusicPlayer.Application;
using MusicPlayer.Domain;

namespace MusicPlayer.Desktop;

internal sealed class ImportWindow : Window
{
    private sealed record Destination(Guid? Id, string Name);
    private readonly ComboBox source = new() { DisplayMemberPath = "Name", MinHeight = 32 };
    private readonly ComboBox destination = new() { DisplayMemberPath = "Name", MinHeight = 32 };
    private readonly TextBox name = new() { MaxLength = 150 };
    public ImportFolder? Folder => source.SelectedItem as ImportFolder;
    public Guid? Target => (destination.SelectedItem as Destination)?.Id;
    public string? NewName => Target is null ? name.Text.Trim() : null;

    public ImportWindow(IReadOnlyList<ImportFolder> folders, IReadOnlyList<Playlist> playlists)
    {
        Title = "导入 B 站收藏夹";
        Width = 400;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new Thickness(20) };
        AddField(panel, "B 站收藏夹", source);
        AddField(panel, "导入到", destination);
        var label = AddField(panel, "新歌单名称", name);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var ok = new Button { Content = "开始导入", IsDefault = true, Style = (Style)FindResource("Primary") };
        buttons.Children.Add(new Button { Content = "取消", IsCancel = true });
        buttons.Children.Add(ok);
        panel.Children.Add(buttons);
        Content = panel;
        void Update()
        {
            label.Visibility = name.Visibility = Target is null ? Visibility.Visible : Visibility.Collapsed;
            ok.IsEnabled = Folder is not null && (Target is not null || !string.IsNullOrWhiteSpace(name.Text));
        }
        source.SelectionChanged += (_, _) => { name.Text = Folder?.Name ?? ""; Update(); };
        name.TextChanged += (_, _) => Update();
        destination.SelectionChanged += (_, _) => Update();
        source.ItemsSource = folders;
        source.SelectedIndex = 0;
        destination.ItemsSource = new[] { new Destination(null, "新建本地歌单") }.Concat(playlists.Select(p => new Destination(p.Id, p.Name)));
        destination.SelectedIndex = 0;
        ok.Click += (_, _) => DialogResult = true;
    }

    private static TextBlock AddField(Panel panel, string title, Control control)
    {
        var label = new TextBlock { Text = title, Margin = new Thickness(0, 8, 0, 4) };
        System.Windows.Automation.AutomationProperties.SetName(control, title);
        panel.Children.Add(label);
        panel.Children.Add(control);
        return label;
    }
}
