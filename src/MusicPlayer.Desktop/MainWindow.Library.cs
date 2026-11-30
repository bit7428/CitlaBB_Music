using System.Windows;
using System.Windows.Controls;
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

    private void SelectLibraryRows(object sender, RoutedEventArgs e) => LibraryRows.SelectAll();
    private void SelectHistoryRows(object sender, RoutedEventArgs e) => HistoryRows.SelectAll();

    private static List<T> InDisplayOrder<T>(ListBox list)
    {
        var selected = list.SelectedItems.Cast<T>().ToHashSet();
        return list.Items.Cast<T>().Where(selected.Contains).ToList();
    }

    private void CopyLibraryRows(object sender, RoutedEventArgs e) =>
        CopyItems(InDisplayOrder<TrackRow>(LibraryRows).Select(r => r.Item).ToList());

    private void CopyHistoryRows(object sender, RoutedEventArgs e) =>
        CopyItems(InDisplayOrder<HistoryEntry>(HistoryRows).Select(r => r.Item).ToList());

    private void CopyItems(IReadOnlyList<PlaylistItem> items)
    {
        if (items.Count == 0) { model.Report("请先选择曲目。"); return; }
        var targets = new ComboBox
        {
            ItemsSource = model.Playlists,
            DisplayMemberPath = "Name",
            SelectedItem = model.Playlists.First(p => p.Id == Playlist.DefaultId),
            MinHeight = 32
        };
        if (Prompt("批量加入歌单", $"将选中的 {items.Count} 条加入", targets) && targets.SelectedItem is Playlist target)
            Run(() => model.BatchAddAsync(target.Id, items));
    }

    private void RemoveLibraryRows(object sender, RoutedEventArgs e)
    {
        if (model.Current is not { } list) return;
        var tracks = InDisplayOrder<TrackRow>(LibraryRows).Select(r => r.Item.Track).ToList();
        if (tracks.Count == 0) { model.Report("请先选择要移除的曲目。"); return; }
        int last = tracks.Count(model.IsLastReference);
        string detail = last > 0 ? $"其中 {last} 首仅在此歌单中，其常驻缓存也将回收。" : "";
        if (Confirm($"从「{list.Name}」移除 {tracks.Count} 首？{detail}"))
            Run(() => model.BatchRemoveAsync(list.Id, tracks));
    }

    private void DeleteHistoryRows(object sender, RoutedEventArgs e)
    {
        var ids = InDisplayOrder<HistoryEntry>(HistoryRows).Select(r => r.Id).ToList();
        if (ids.Count == 0) { model.Report("请先选择要删除的记录。"); return; }
        if (Confirm($"删除选中的 {ids.Count} 条播放记录？")) Run(() => model.RemoveHistoryAsync(ids));
    }

    private void ReplayHistory(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is HistoryEntry entry) Run(() => model.ReplayAsync(entry.Item));
    }
}
