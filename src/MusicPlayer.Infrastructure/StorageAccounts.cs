using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using MusicPlayer.Application;
using MusicPlayer.Domain;

namespace MusicPlayer.Infrastructure;

public sealed partial class LocalStore
{
    public Task<IReadOnlyList<BilibiliAccount>> AccountsAsync(CancellationToken ct) =>
        Work<IReadOnlyList<BilibiliAccount>>(db =>
        {
            using var command = Command(db, null, "SELECT Uid,Name,IsVip FROM Accounts ORDER BY Name,Uid");
            using var reader = command.ExecuteReader();
            var accounts = new List<BilibiliAccount>();
            while (reader.Read()) accounts.Add(ReadAccount(reader));
            return accounts;
        }, ct);

    public Task<AccountSession?> CurrentAsync(CancellationToken ct) => Work(db =>
    {
        var raw = Scalar(db, null, "SELECT Value FROM AppSettings WHERE Key='current_uid'") as string;
        return long.TryParse(raw, out var uid) ? ReadSession(db, null, uid) : null;
    }, ct);

    public Task SaveAsync(AccountSession session, CancellationToken ct) => Work(db =>
    {
        var account = session.Account;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(account.Uid);
        var plaintext = Encoding.UTF8.GetBytes(session.Cookies);
        byte[] encrypted;
        try
        {
            encrypted = ProtectedData.Protect(plaintext, BitConverter.GetBytes(account.Uid), DataProtectionScope.CurrentUser);
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
        using var tx = db.BeginTransaction();
        Execute(db, tx, """
            INSERT INTO Accounts(Uid,Name,IsVip,ProtectedCookies) VALUES($p0,$p1,$p2,$p3)
            ON CONFLICT(Uid) DO UPDATE SET Name=excluded.Name,IsVip=excluded.IsVip,ProtectedCookies=excluded.ProtectedCookies
            """, account.Uid, account.Name, account.IsVip, encrypted);
        SetCurrent(db, tx, account.Uid);
        tx.Commit();
        return true;
    }, ct);

    public Task<AccountSession> SelectAsync(long uid, CancellationToken ct) => Work(db =>
    {
        using var tx = db.BeginTransaction();
        var session = ReadSession(db, tx, uid) ?? throw new InvalidOperationException("该账号尚未保存。");
        SetCurrent(db, tx, uid);
        tx.Commit();
        return session;
    }, ct);

    private static void SetCurrent(SqliteConnection db, SqliteTransaction tx, long uid) =>
        Execute(db, tx, """
            INSERT INTO AppSettings(Key,Value) VALUES('current_uid',$p0)
            ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value
            """, uid);

    private static BilibiliAccount ReadAccount(SqliteDataReader reader) =>
        new(reader.GetInt64(0), reader.GetString(1), reader.GetBoolean(2));

    private static AccountSession? ReadSession(SqliteConnection db, SqliteTransaction? tx, long uid)
    {
        using var cmd = Command(db, tx, "SELECT Uid,Name,IsVip,ProtectedCookies FROM Accounts WHERE Uid=$p0", uid);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        byte[] plaintext;
        try
        {
            plaintext = ProtectedData.Unprotect(reader.GetFieldValue<byte[]>(3), BitConverter.GetBytes(uid), DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException)
        {
            throw new GatewayException(FailureKind.Expired, "无法读取已保存的登录信息，请重新扫码。");
        }
        try { return new(ReadAccount(reader), Encoding.UTF8.GetString(plaintext)); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }
}
