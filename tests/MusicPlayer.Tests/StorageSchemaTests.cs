using Microsoft.Data.Sqlite;
using MusicPlayer.Infrastructure;
using Xunit;

namespace MusicPlayer.Tests;

public sealed class StorageSchemaTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("MusicPlayer-store-").FullName;

    [Fact]
    public async Task ReopeningKeepsOneProtectedDefaultPlaylist()
    {
        var store = new LocalStore(root);
        await store.InitializeAsync(default);
        await store.InitializeAsync(default);

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Directory.GetFiles(root, "*.db").Single(),
            Pooling = false
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM Playlists WHERE Name = '默认歌单'";
        Assert.Equal(1L, (long)cmd.ExecuteScalar()!);
        cmd.CommandText = "DELETE FROM Playlists WHERE Name = '默认歌单'";
        Assert.Throws<SqliteException>(() => cmd.ExecuteNonQuery());
    }

    public void Dispose() => Directory.Delete(root, true);
}
