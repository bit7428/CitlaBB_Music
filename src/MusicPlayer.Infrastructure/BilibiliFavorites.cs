using System.Net;
using MusicPlayer.Application;
using MusicPlayer.Domain;

namespace MusicPlayer.Infrastructure;

public sealed partial class BilibiliGateway : ITrackImportSource
{
    public async Task<IReadOnlyList<ImportFolder>> FoldersAsync(AccountSession account, CancellationToken ct)
    {
        var jar = Restore(account);
        var nav = await ReadAsync(Api + "/x/web-interface/nav", jar, ct).ConfigureAwait(false);
        if (VerifiedAccount(nav).Uid != account.Account.Uid) throw Failure(FailureKind.Expired);
        var uid = account.Account.Uid;
        var owned = await ReadAsync($"{Api}/x/v3/fav/folder/created/list-all?up_mid={uid}", jar, ct, allowEmpty: true).ConfigureAwait(false);
        var folders = new Dictionary<long, ImportFolder>();
        void Append(System.Text.Json.JsonElement data, bool collected)
        {
            foreach (var entry in ArrayItems(data, "list"))
            {
                // The collected list can also contain video seasons; they use a separate API.
                if (collected && Number(entry, "type") == 21) continue;
                if (Number(entry, "id") is long id && id > 0 && String(entry, "title") is string title)
                    folders.TryAdd(id, new(id, WebUtility.HtmlDecode(title)));
            }
        }
        Append(owned, false);
        for (int page = 1; ; page++)
        {
            var collected = await ReadAsync($"{Api}/x/v3/fav/folder/collected/list?up_mid={uid}&pn={page}&ps=20&platform=web", jar, ct, allowEmpty: true).ConfigureAwait(false);
            Append(collected, true);
            if (!Enabled(collected, "has_more") || !ArrayItems(collected, "list").Any()) break;
        }
        return folders.Values.ToList();
    }

    public async Task<ImportPage> PageAsync(AccountSession account, ImportFolder folder, int page, CancellationToken ct)
    {
        var data = await ReadAsync($"{Api}/x/v3/fav/resource/list?media_id={folder.Id}&pn={page}&ps=40",
            Restore(account), ct).ConfigureAwait(false);
        int unavailable = 0;
        var items = new List<PlaylistItem>();
        foreach (var entry in ArrayItems(data, "medias"))
        {
            var bvid = String(entry, "bvid") ?? String(entry, "bv_id");
            var title = String(entry, "title");
            if (Number(entry, "type") != 2 || ((Number(entry, "attr") ?? 0) & 1) != 0 ||
                string.IsNullOrWhiteSpace(bvid) || string.IsNullOrWhiteSpace(title) || title == "已失效视频")
            {
                unavailable++;
                continue;
            }
            items.Add(new(new(bvid), WebUtility.HtmlDecode(title)));
        }
        return new(items, unavailable, Enabled(data, "has_more"));
    }
}
