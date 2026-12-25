using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MusicPlayer.Application;
using MusicPlayer.Domain;

namespace MusicPlayer.Desktop;

public partial class MainWindow
{
    private void RetryDownloads(object sender, RoutedEventArgs e) => model.ResumeDownloads();

    private void ImportFavorites(object sender, RoutedEventArgs e) => Run(async () =>
    {
        var button = (Button)sender;
        button.IsEnabled = false;
        try
        {
            var folders = await model.FoldersAsync();
            if (folders.Count == 0) { model.Report("当前账号没有可读取的收藏夹。"); return; }
            var dialog = new ImportWindow(folders, model.Playlists) { Owner = this };
            if (dialog.ShowDialog() != true || dialog.Folder is null) return;
            await model.ImportAsync(dialog.Folder, dialog.Target, dialog.NewName);
            Views.SelectedIndex = 0;
        }
        finally { button.IsEnabled = true; }
    });

    private void ToggleBatchSelection(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ListBox list } button) return;
        bool selecting = list.SelectionMode == SelectionMode.Extended;
        list.SelectionMode = selecting ? SelectionMode.Multiple : SelectionMode.Extended;
        SetBatchButtonText(button, selecting ? "完成选择" : "批量选择");
        list.Tag = selecting ? "True" : "False";
        if (list == LibraryRows)
        {
            LibrarySelectionBar.Visibility = selecting ? Visibility.Visible : Visibility.Collapsed;
            UpdateLibrarySelection();
        }
        if (!selecting)
        {
            list.UnselectAll();
            if (list == LibraryRows) model.ClearLibrarySelection();
            else if (list == HistoryRows) model.ClearHistorySelection();
            else if (list == SearchRows) model.ClearSearchSelection();
        }
        else list.Focus();
    }

    private static void SetBatchButtonText(Button button, string text)
    {
        if (button.Content is StackPanel panel)
        {
            var label = panel.Children.OfType<TextBlock>().FirstOrDefault();
            if (label is not null) { label.Text = text; return; }
        }
    }

    private void LibrarySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        model.CaptureLibraryPageSelection(LibraryRows.SelectedItems.Cast<TrackRow>().Select(row => row.Item));
        UpdateLibrarySelection();
    }

    private void HistorySelectionChanged(object sender, SelectionChangedEventArgs e) =>
        model.CaptureHistoryPageSelection(HistoryRows.SelectedItems.Cast<HistoryEntry>());

    private void SearchSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        model.CaptureSearchPageSelection(SearchRows.SelectedItems.Cast<SearchHit>());

    private void UpdateLibrarySelection()
    {
        if (LibrarySelectionCount is null || LibrarySelectionMeterFill is null) return;
        int selected = model.LibrarySelection.ListSelection.Count > 0
            ? model.LibrarySelection.ListSelection.Count
            : model.LibrarySelection.PageSelection.Count;
        int total = model.LibrarySelection.ListSelection.Count > 0
            ? model.LibrarySelection.ListTotal
            : LibraryRows.Items.Count;
        LibrarySelectionCount.Text = $"{selected} / {total} 已选";
        LibrarySelectionMeterFill.Width = total == 0 ? 0 : Math.Max(0, 64d * selected / total);
        if (SelectAllCheckGlyph is not null && SelectAllBox is not null)
        {
            bool all = total > 0 && selected == total;
            SelectAllCheckGlyph.Visibility = all ? Visibility.Visible : Visibility.Collapsed;
            SelectAllBox.Background = (Brush)FindResource(all ? "Accent" : "FieldBrush");
            SelectAllBox.BorderBrush = (Brush)FindResource(all ? "Accent" : "LineStrongBrush");
        }
    }

    private void SelectPageRows(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ListBox list }) return;
        list.SelectAll();
        if (list == LibraryRows) model.SelectCurrentLibraryPage();
        else if (list == HistoryRows) model.SelectCurrentHistoryPage();
        else if (list == SearchRows) model.CaptureSearchPageSelection(SearchRows.Items.Cast<SearchHit>());
    }

    private async void SelectEntireList(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is not Button button) return;
            button.IsEnabled = false;
            if (button.Tag is ListBox list && list == LibraryRows)
            {
                await model.SelectEntireLibraryAsync();
                model.Report($"已选择歌单全部 {model.LibrarySelection.ListSelection.Count} 首。");
            }
            else if (button.Tag is ListBox historyList && historyList == HistoryRows)
            {
                await model.SelectEntireHistoryAsync();
                model.Report($"已选择播放历史全部 {model.HistorySelection.ListSelection.Count} 条。");
            }
        }
        catch (OperationCanceledException) { }
        finally { if (sender is Button button) button.IsEnabled = true; }
    }

    private void PreviousLibraryPage(object sender, RoutedEventArgs e) => model.ShowLibraryPage(model.LibraryPage.Number - 1);
    private void NextLibraryPage(object sender, RoutedEventArgs e) => model.ShowLibraryPage(model.LibraryPage.Number + 1);
    private void PreviousHistoryPage(object sender, RoutedEventArgs e) => Run(() => model.MoveHistoryPageAsync(-1));
    private void NextHistoryPage(object sender, RoutedEventArgs e) => Run(() => model.MoveHistoryPageAsync(1));

    private static List<T> InDisplayOrder<T>(ListBox list)
    {
        var selected = list.SelectedItems.Cast<T>().ToHashSet();
        return list.Items.Cast<T>().Where(selected.Contains).ToList();
    }

    private void CopyLibraryRows(object sender, RoutedEventArgs e) =>
        CopyItems(model.LibrarySelection.ListSelection.Count > 0
            ? (model.Current?.Items ?? []).Where(item => model.LibrarySelection.ListSelection.Contains($"track:{item.Track.Bvid}:{item.Track.Part}")).ToList()
            : InDisplayOrder<TrackRow>(LibraryRows).Select(r => r.Item).ToList(), list: true,
            selectionScope: model.LibrarySelection.ListSelection.Count > 0 ? SelectionScope.List : SelectionScope.Page);

    private void CopyHistoryRows(object sender, RoutedEventArgs e) =>
        CopyItems(InDisplayOrder<HistoryEntry>(HistoryRows).Select(r => r.Item).ToList(), history: true,
            selectionScope: model.HistorySelection.ListSelection.Count > 0 ? SelectionScope.List : SelectionScope.Page);
    private void CopySearchRows(object sender, RoutedEventArgs e) =>
        CopyItems(InDisplayOrder<SearchHit>(SearchRows).Select(r => new PlaylistItem(new(r.Bvid), r.Title)).ToList(), search: true);

    private void CopyItems(IReadOnlyList<PlaylistItem> items, bool list = false, bool history = false, bool search = false,
        SelectionScope selectionScope = SelectionScope.Page)
    {
        int selectedCount = history && selectionScope == SelectionScope.List
            ? model.HistorySelection.ListSelection.Count : items.Count;
        if (selectedCount == 0) { model.Report("请先选择曲目。"); return; }
        var targets = new ComboBox
        {
            ItemsSource = model.Playlists,
            DisplayMemberPath = "Name",
            SelectedItem = model.Playlists.First(p => p.Id == Playlist.DefaultId),
            MinHeight = 32
        };
        if (Prompt("批量加入歌单", $"将选中的 {selectedCount} 条加入", targets) && targets.SelectedItem is Playlist target)
        {
            if (list) Run(() => model.BatchAddSelectedAsync(target.Id, selectionScope));
            else if (history) Run(() => model.BatchAddHistorySelectedAsync(target.Id, selectionScope));
            else if (search) Run(() => model.BatchAddSearchSelectedAsync(target.Id));
        }
    }

    private void RemoveLibraryRows(object sender, RoutedEventArgs e)
    {
        if (model.Current is not { } list) return;
        var listScope = model.LibrarySelection.ListSelection.Count > 0 ? SelectionScope.List : SelectionScope.Page;
        var tracks = listScope == SelectionScope.List
            ? (model.Current?.Items ?? []).Where(item => model.LibrarySelection.ListSelection.Contains($"track:{item.Track.Bvid}:{item.Track.Part}")).Select(item => item.Track).ToList()
            : InDisplayOrder<TrackRow>(LibraryRows).Select(r => r.Item.Track).ToList();
        if (tracks.Count == 0) { model.Report("请先选择要移除的曲目。"); return; }
        int last = tracks.Count(model.IsLastReference);
        string detail = last > 0 ? $"其中 {last} 首仅在此歌单中，其常驻缓存也将回收。" : "";
        if (Confirm($"从「{list.Name}」移除 {tracks.Count} 首？{detail}"))
            Run(() => model.BatchRemoveSelectedAsync(listScope));
    }

    private void DeleteHistoryRows(object sender, RoutedEventArgs e)
    {
        var listScope = model.HistorySelection.ListSelection.Count > 0 ? SelectionScope.List : SelectionScope.Page;
        int selected = listScope == SelectionScope.List ? model.HistorySelection.ListSelection.Count : HistoryRows.SelectedItems.Count;
        if (selected == 0) { model.Report("请先选择要删除的记录。"); return; }
        if (Confirm($"删除选中的 {selected} 条播放记录？")) Run(() => model.BatchDeleteHistoryAsync(listScope));
    }

    private void PlaySelectedLibraryRows(object sender, RoutedEventArgs e)
    {
        var scope = model.LibrarySelection.ListSelection.Count > 0 ? SelectionScope.List : SelectionScope.Page;
        Run(() => model.BatchPlaySelectedAsync(scope));
    }

    private void PlaySelectedHistoryRows(object sender, RoutedEventArgs e)
    {
        var scope = model.HistorySelection.ListSelection.Count > 0 ? SelectionScope.List : SelectionScope.Page;
        Run(() => model.BatchPlayHistorySelectedAsync(scope));
    }

    private void ReplayHistory(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is HistoryEntry entry) Run(() => model.ReplayAsync(entry.Item));
    }
}
