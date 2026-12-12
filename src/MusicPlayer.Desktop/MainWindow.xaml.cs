using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using MusicPlayer.Application;
using MusicPlayer.Domain;

namespace MusicPlayer.Desktop;

public partial class MainWindow : Window
{
    private readonly PlayerViewModel model;
    private readonly IBilibiliGateway gateway;
    private readonly IPlayerPreferences preferences;
    private readonly ICacheLocationSettings cacheLocations;
    private readonly TrayController tray;
    private SystemMediaPanel? mediaPanel;
    private FloatingWindow? floating;
    private bool closePending;
    private bool settingsPending;
    private bool exiting;
    private bool selectingAccount;

    public MainWindow(PlayerViewModel model, IBilibiliGateway gateway, IPlayerPreferences preferences, ICacheLocationSettings cacheLocations)
    {
        this.model = model;
        this.gateway = gateway;
        this.preferences = preferences;
        this.cacheLocations = cacheLocations;
        InitializeComponent();
        DataContext = model;
        tray = new TrayController(this, RestoreMain, ExitPlayer);
        model.PropertyChanged += ModelPropertyChanged;
        IsVisibleChanged += (_, _) => model.SetLibraryVisible(IsVisible);
        Loaded += (_, _) => UpdateViewChrome();
    }

    private void ModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlayerViewModel.Current) or nameof(PlayerViewModel.LibraryPage)
            or nameof(PlayerViewModel.LibraryQuery) or nameof(PlayerViewModel.Rows)
            or nameof(PlayerViewModel.Hits) or nameof(PlayerViewModel.LastQuery)
            or nameof(PlayerViewModel.HistoryPage))
            Dispatcher.BeginInvoke(UpdateViewChrome);
    }

    private void UpdateViewChrome()
    {
        if (PageTitle is null || DeletePlaylistButton is null) return;
        DeletePlaylistButton.Visibility = Views.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        switch (Views.SelectedIndex)
        {
            case 0:
                PageCrumb.Text = "我的歌单";
                PageTitle.Text = model.Current?.Name ?? "";
                PageMeta.Text = $"共 {model.Current?.Items.Count ?? 0} 首 · 每页 {ListPage<PlaylistItem>.Size} 条";
                break;
            case 1:
                PageCrumb.Text = "B 站 · 搜索";
                PageTitle.Text = "搜索结果";
                PageMeta.Text = string.IsNullOrWhiteSpace(model.LastQuery)
                    ? "输入关键词搜索 B 站视频"
                    : $"“{model.LastQuery}” · 本页 {model.Hits.Count} 条";
                break;
            default:
                PageCrumb.Text = "资料库 · 历史";
                PageTitle.Text = "播放历史";
                PageMeta.Text = $"最近 {model.HistoryPage.Total} 次实际开播 · 每页 {ListPage<HistoryEntry>.Size} 条";
                break;
        }
        bool empty = model.LibraryPage.Total == 0;
        bool filtering = !string.IsNullOrWhiteSpace(model.LibraryQuery);
        EmptyPlaylistState.Visibility = empty && !filtering ? Visibility.Visible : Visibility.Collapsed;
        NoMatchState.Visibility = empty && filtering ? Visibility.Visible : Visibility.Collapsed;
        NoMatchTitle.Text = string.IsNullOrWhiteSpace(model.LibraryQuery)
            ? "没有符合条件的曲目" : $"没有匹配「{model.LibraryQuery}」的曲目";
    }

    private void ViewsChanged(object sender, SelectionChangedEventArgs e) => UpdateViewChrome();

    private void GoToSearch(object sender, RoutedEventArgs e)
    {
        Views.SelectedIndex = 1;
        Keyword.Focus();
    }

    private void ClearLibraryFilter(object sender, RoutedEventArgs e)
    {
        model.LibraryQuery = "";
        LibrarySearch.Focus();
    }

    private void HeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && IsInteractive(source)) return;
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            e.Handled = true;
            return;
        }
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch (InvalidOperationException) { }
            e.Handled = true;
        }
    }

    private static bool IsInteractive(DependencyObject source)
    {
        for (var current = source; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is ButtonBase or ComboBox or TextBox or Slider) return true;
            if (current is Window) break;
        }
        return false;
    }

    private void MinimizeWindow(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeWindow(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseWindow(object sender, RoutedEventArgs e) => Close();

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        WindowFrameHelper.Apply(this);
        var dpi = VisualTreeHelper.GetDpi(this);
        var work = System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
        MaxWidth = work.Width / dpi.DpiScaleX;
        MaxHeight = work.Height / dpi.DpiScaleY;
        Width = Math.Min(Width, Math.Max(MinWidth, MaxWidth));
        Height = Math.Min(Height, Math.Max(MinHeight, MaxHeight));
        Left = work.Left / dpi.DpiScaleX + Math.Max(0, (MaxWidth - Width) / 2);
        Top = work.Top / dpi.DpiScaleY + Math.Max(0, (MaxHeight - Height) / 2);
        mediaPanel = SystemMediaPanel.TryAttach(handle, model, Dispatcher, Run);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (!MediaKeys.HandleBracket(e, model, Run)) base.OnPreviewKeyDown(e);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (exiting || Dispatcher.HasShutdownStarted) return;
        e.Cancel = true;
        if (closePending || settingsPending) return;
        closePending = true;
        // Defer the dialog and visibility changes until WPF has processed the cancellation.
        Dispatcher.BeginInvoke(() => Run(ChooseCloseActionAsync));
    }

    private async Task ChooseCloseActionAsync()
    {
        try
        {
            var action = await WindowClosing.DecideAsync(preferences, () =>
            {
                var dialog = new CloseOptionsWindow { Owner = this };
                return dialog.ShowDialog() == true ? dialog.Choice : null;
            }, model.Closing);
            if (exiting || Dispatcher.HasShutdownStarted) return;
            if (action == CloseBehavior.Hide) ShowFloating();
            if (action == CloseBehavior.Exit) ExitPlayer();
        }
        finally { closePending = false; }
    }

    private void EnterFloating(object sender, RoutedEventArgs e) => ShowFloating();

    private void ShowFloating()
    {
        if (exiting) return;
        bool firstShow = floating is null;
        floating ??= new FloatingWindow(model, RestoreMain, ExitPlayer, Run);
        if (firstShow) floating.PlaceNear(new WindowInteropHelper(this).Handle);
        floating.Show();
        Hide();
    }

    private void RestoreMain()
    {
        if (exiting) return;
        floating?.Hide();
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void ExitPlayer()
    {
        if (exiting) return;
        PrepareExit();
        System.Windows.Application.Current.Shutdown();
    }

    internal void PrepareExit()
    {
        mediaPanel?.Dispose();
        tray.Dispose();
        exiting = true;
        floating?.Dispose();
        floating = null;
    }

    private void OpenSettings(object sender, RoutedEventArgs e) => Run(async () =>
    {
        if (closePending || settingsPending) return;
        settingsPending = true;
        try
        {
            var current = await preferences.GetCloseBehaviorAsync(model.Closing);
            if (exiting || !IsVisible) return;
            var dialog = new SettingsWindow(current, await cacheLocations.GetCacheLocationAsync(model.Closing)) { Owner = this };
            if (dialog.ShowDialog() != true || dialog.Choice is null) return;
            var message = "已保存播放器设置。";
            if (dialog.CacheMoveRequested)
            {
                try { await cacheLocations.ScheduleCacheMoveAsync(dialog.CacheFolder, model.Closing); }
                catch (ArgumentException error) { model.Report(error.Message); return; }
                var saved = await cacheLocations.GetCacheLocationAsync(model.Closing);
                if (saved.Pending is not null) message = "重新打开播放器后迁移音频缓存。请从托盘或悬浮窗彻底退出后再打开。";
            }
            else if (dialog.CacheMoveCanceled) await cacheLocations.CancelCacheMoveAsync(model.Closing);
            await preferences.SetCloseBehaviorAsync(dialog.Choice.Action, model.Closing);
            model.Report(message);
        }
        finally { settingsPending = false; }
    });

    private async void Run(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (GatewayException error) { model.Report(error.Message); }
        catch (ArgumentException) { model.Report("请输入有效的名称或关键词。"); }
        catch (InvalidOperationException) { model.Report(model.ActiveAccount is null ? "请先扫码登录。" : "操作未完成，请刷新后重试。"); }
        catch { model.Report("操作失败，请检查网络连接及可用磁盘空间。"); }
    }

    private void AccountChanged(object sender, SelectionChangedEventArgs e)
    {
        if (selectingAccount || AccountPicker.SelectedItem is not BilibiliAccount account
            || account.Uid == model.ActiveAccount?.Uid) return;
        Run(async () =>
        {
            selectingAccount = true;
            AccountPicker.IsEnabled = false;
            try { await model.SwitchAsync(account.Uid); }
            finally { selectingAccount = false; AccountPicker.IsEnabled = true; }
        });
    }

    private void Login(object sender, RoutedEventArgs e)
    {
        var dialog = new LoginWindow(gateway) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Session is { } account)
            Run(() => model.AcceptLoginAsync(account));
    }

    private void ListChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LibraryPicker.SelectedItem is not Playlist list || list == model.Current) return;
        model.SelectPlaylist(list);
        if (LibraryPicker.IsKeyboardFocusWithin || LibraryPicker.IsMouseOver) Views.SelectedIndex = 0;
    }

    private void CreateList(object sender, RoutedEventArgs e)
    {
        var field = new TextBox { MaxLength = 150 };
        if (Prompt("新建歌单", "歌单名称", field))
        {
            Views.SelectedIndex = 0;
            Run(() => model.CreateAsync(field.Text));
        }
    }

    private void DeleteList(object sender, RoutedEventArgs e)
    {
        if (model.Current is not { } list || !model.CanDelete) return;
        var suffix = list.Items.Any(i => model.IsLastReference(i.Track)) ? "仅在此歌单中的歌曲缓存也将被回收。" : "";
        if (Confirm($"删除「{list.Name}」？{suffix}")) Run(() => model.DeleteAsync(list));
    }

    private void Search(object sender, RoutedEventArgs e) => SubmitSearch();
    private void KeywordKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        SubmitSearch();
    }
    private void SubmitSearch()
    {
        Views.SelectedIndex = 1;
        Run(() => model.SearchAsync(Keyword.Text, 1));
    }
    private void PrevPage(object sender, RoutedEventArgs e) => Run(() => model.SearchAsync(model.LastQuery, model.Page - 1));
    private void NextPage(object sender, RoutedEventArgs e) => Run(() => model.SearchAsync(model.LastQuery, model.Page + 1));

    private void Preview(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is SearchHit hit) Run(() => model.PreviewAsync(hit));
    }

    private void AddToList(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is not SearchHit hit) return;
        var field = new ComboBox
        {
            ItemsSource = model.Playlists,
            DisplayMemberPath = "Name",
            SelectedItem = model.Playlists.FirstOrDefault(p => p.Id == Playlist.DefaultId),
            MinHeight = 32
        };
        if (Prompt("加入歌单", hit.Title, field) && field.SelectedItem is Playlist list)
            Run(() => model.AddAsync(hit, list.Id));
    }

    private void PlayRow(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is TrackRow row) Run(() => model.PlayAsync(row));
    }
    private void PlaySelected(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is TextBlock && sender is ListBox { SelectionMode: SelectionMode.Extended, SelectedItem: TrackRow row })
            Run(() => model.PlayAsync(row));
    }
    private void CacheRow(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is TrackRow { CacheStatusKnown: true } row)
            Run(() => row.Cached ? model.ClearAsync(row) : model.CacheAsync(row));
    }
    private void RemoveRow(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is not TrackRow row || model.Current is not { } list) return;
        if (model.IsLastReference(row.Item.Track) && !Confirm($"移除「{row.Title}」？这是最后一个歌单引用，其应用缓存也将被回收。")) return;
        Run(() => model.RemoveAsync(list, row.Item.Track));
    }
    private void Previous(object sender, RoutedEventArgs e) => Run(model.PreviousAsync);
    private void Next(object sender, RoutedEventArgs e) => Run(model.NextAsync);
    private void Pause(object sender, RoutedEventArgs e) => model.Pause();
    private void ModeChanged(object sender, SelectionChangedEventArgs e) =>
        model.Mode((PlaybackMode)((ComboBox)sender).SelectedIndex);

    private bool Confirm(string message) => MessageBox.Show(this, message, "Citla 音乐播放器",
        MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK;

    private bool Prompt(string title, string label, Control field)
    {
        var dialog = new Window
        {
            Owner = this,
            Title = title,
            Width = 360,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize
        };
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        panel.Children.Add(field);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };
        var ok = new Button { Content = "确定", IsDefault = true, Style = (Style)FindResource("Primary") };
        ok.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(new Button { Content = "取消", IsCancel = true });
        buttons.Children.Add(ok);
        panel.Children.Add(buttons);
        dialog.Content = panel;
        dialog.Loaded += (_, _) => field.Focus();
        return dialog.ShowDialog() == true;
    }
}
