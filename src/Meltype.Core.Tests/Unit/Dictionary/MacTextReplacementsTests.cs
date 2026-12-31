// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Meltype Contributors

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Meltype.Dictionary;

namespace Meltype.Tests;

/// <summary>
/// macOS のテキスト置換の DB (<see cref="MacTextReplacements"/>) と、その単語を使うユーザー辞書。
/// 一時フォルダーに架空の単語で DB を作る (この Mac の ~/Library/KeyboardServices は読まない)。libsqlite3 は macOS にしかないので、ほかの OS では飛ばす。
/// </summary>
[SupportedOSPlatform("macos")]
public static partial class MacTextReplacementsTests
{
    [Fact]
    public static void Read_SkipsDeletedAndUnusableEntries()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "macOS のみ");
        using var directory = new TempDirectory();
        var path = directory.File("TextReplacements.db");
        Assert.Empty(MacTextReplacements.Read(path).Words);
        using (var db = new TestDb(path))
        {
            db.Insert("ゆきしろ", "雪代");
            db.Insert("メルタイプ", "Meltype");
            db.Insert("さくじょ", "削除済み", deleted: true);
            db.Execute("INSERT INTO ZTEXTREPLACEMENTENTRY (ZWASDELETED, ZSHORTCUT, ZPHRASE) VALUES (0, 'えすけーぷ', 'a' || char(27) || 'b'), (0, 'ふくすう', '1 行目' || char(10) || '2 行目'), (0, NULL, '読みなし'), (NULL, 'しの', '紫乃')");
        }
        var result = MacTextReplacements.Read(path);
        Assert.Equal([new UserWord("ゆきしろ", "雪代"), new UserWord("めるたいぷ", "Meltype"), new UserWord("しの", "紫乃")], result.Words);
        Assert.Equal(3, result.Skipped);
    }

    [Fact]
    public static void UserDictionary_UsesTextReplacements_AndRereadsWhenTheDbChanges()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "macOS のみ");
        using var directory = new TempDirectory();
        var userdict = directory.Write("userdict.txt", "ゆきしろ\t雪城\n");
        var path = directory.File("TextReplacements.db");
        var dictionary = new UserDictionary(userdict, builtIn: false, textReplacements: path);
        Assert.Equal("雪城", string.Join(",", dictionary.Lookup("ゆきしろ")), "DB がなければ userdict.txt の単語のみ");

        // システム設定と同じく WAL にし、接続を開いたままにする (変更は .db-wal にのみ入り、.db の更新時刻は変わらない)
        using var db = new TestDb(path, wal: true);
        db.Insert("ゆきしろ", "雪代");
        db.Insert("めるたいぷ", "Meltype");
        var logged = Meltype.Diagnostics.Log.Capture(() => Assert.True(dictionary.Refresh()));
        Assert.Contains(logged, e => e.Message.Contains("2 語", StringComparison.Ordinal));
        Assert.DoesNotContain(logged, e => e.Message.Contains("雪代", StringComparison.Ordinal) || e.Message.Contains("Meltype", StringComparison.Ordinal));
        Assert.Equal("雪城,雪代", string.Join(",", dictionary.Lookup("ゆきしろ")), "userdict.txt の登録が先");
        Assert.Equal("Meltype", dictionary.Lookup("めるたいぷ").Single());
        Assert.Contains(new UserWord("めるたいぷ", "Meltype"), dictionary.EngineWords().Words);
        Assert.Contains(new UserWord("めるたいぷ", "Meltype"), dictionary.Registered);
        Assert.Equal(1, dictionary.Count, "テキスト置換の単語は userdict.txt の単語に数えない");

        // 中身を変えても、更新時刻が同じなら DB を開かない
        var version = dictionary.Version;
        var (dbTime, walTime) = (File.GetLastWriteTimeUtc(path), File.GetLastWriteTimeUtc(path + "-wal"));
        db.Insert("しの", "紫乃");
        File.SetLastWriteTimeUtc(path, dbTime);
        File.SetLastWriteTimeUtc(path + "-wal", walTime);
        dictionary.Refresh();
        Assert.Empty(dictionary.Lookup("しの"));
        Assert.Equal(version, dictionary.Version);
        Touch(path + "-wal");
        dictionary.Refresh();
        Assert.Equal("紫乃", dictionary.Lookup("しの").Single());

        version = dictionary.Version;
        Touch(path + "-wal");
        dictionary.Refresh();
        Assert.Equal(version, dictionary.Version, "更新時刻のみ変わって単語が同じなら、変換エンジンに送り直さない");

        db.Execute("UPDATE ZTEXTREPLACEMENTENTRY SET ZWASDELETED = 1 WHERE ZSHORTCUT = 'めるたいぷ'");
        Touch(path + "-wal");
        dictionary.Refresh();
        Assert.Empty(dictionary.Lookup("めるたいぷ"));

        dictionary.Add("てすと", "テスト");
        Assert.DoesNotContain("紫乃", File.ReadAllText(userdict), StringComparison.Ordinal);
    }

    [Fact]
    public static void UserDictionary_KeepsThePreviousWordsWhileTheDbIsUnreadable()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "macOS のみ");
        using var directory = new TempDirectory();
        var userdict = directory.File("userdict.txt");
        var path = directory.File("TextReplacements.db");
        using (var db = new TestDb(path)) db.Insert("ゆきしろ", "雪代");
        var dictionary = new UserDictionary(userdict, builtIn: false, textReplacements: path);
        Assert.Equal("雪代", dictionary.Lookup("ゆきしろ").Single());

        // テーブルのない DB に差し替える
        File.Delete(path);
        using (var db = new SqliteConnection(path)) db.Execute("CREATE TABLE OTHER (X INTEGER)");
        Touch(path);
        var failedTime = File.GetLastWriteTimeUtc(path);
        var version = dictionary.Version;
        var warnings = Meltype.Diagnostics.Log.Capture(() =>
        {
            Assert.True(dictionary.Refresh(), "テキスト置換を読めなくても userdict.txt は使える");
            Assert.True(dictionary.Refresh());
        }).Where(e => e.Level == Meltype.Diagnostics.LogLevel.Warn).ToList();
        Assert.Equal(1, warnings.Count, "同じ更新時刻のまま読めなければ、警告を繰り返さない");
        Assert.DoesNotContain("雪代", warnings[0].Message, StringComparison.Ordinal);
        Assert.Equal(version, dictionary.Version);
        Assert.Equal("雪代", dictionary.Lookup("ゆきしろ").Single(), "前に読めた単語のまま");
        Assert.Null(dictionary.Add("てすと", "テスト"));

        // 書いている途中 (BUSY) でなければ、更新時刻が変わるまで開き直さない
        using (var db = new SqliteConnection(path)) db.Execute("DROP TABLE OTHER");
        using (var db = new TestDb(path)) db.Insert("しの", "紫乃");
        File.SetLastWriteTimeUtc(path, failedTime);
        dictionary.Refresh();
        Assert.Equal("雪代", dictionary.Lookup("ゆきしろ").Single());
        Assert.Empty(dictionary.Lookup("しの"));
        Touch(path);
        dictionary.Refresh();
        Assert.Empty(dictionary.Lookup("ゆきしろ"));
        Assert.Equal("紫乃", dictionary.Lookup("しの").Single());
    }

    [Fact]
    public static void UserDictionary_RereadsWithTheSameTimeAfterBusy()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "macOS のみ");
        using var directory = new TempDirectory();
        var path = directory.File("TextReplacements.db");
        using (var db = new TestDb(path)) db.Insert("ゆきしろ", "雪代");
        var dictionary = new UserDictionary(directory.File("userdict.txt"), builtIn: false, textReplacements: path);

        // ほかのプロセスが書いている途中 (排他のロックを持っている) なら BUSY で読めない
        using var writer = new SqliteConnection(path);
        writer.Execute("BEGIN EXCLUSIVE");
        writer.Execute("INSERT INTO ZTEXTREPLACEMENTENTRY (ZWASDELETED, ZSHORTCUT, ZPHRASE) VALUES (0, 'しの', '紫乃')");
        Touch(path);
        var busyTime = File.GetLastWriteTimeUtc(path);
        Assert.Throws<MacTextReplacements.BusyException>(() => MacTextReplacements.Read(path));
        dictionary.Refresh();
        Assert.Empty(dictionary.Lookup("しの"));

        // 書き終われば、同じ更新時刻のままでも次の Refresh で読む
        writer.Execute("COMMIT");
        File.SetLastWriteTimeUtc(path, busyTime);
        dictionary.Refresh();
        Assert.Equal("紫乃", dictionary.Lookup("しの").Single());
    }

    [Fact]
    public static void UserDictionary_UsesChangedTextReplacementsWhileUserdictIsUnreadable()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "macOS のみ");
        using var directory = new TempDirectory();
        var userdict = directory.Write("userdict.txt", "ゆきしろ\t雪城\n");
        var path = directory.File("TextReplacements.db");
        using (var db = new TestDb(path)) db.Insert("めるたいぷ", "Meltype");
        var dictionary = new UserDictionary(userdict, builtIn: false, textReplacements: path);
        File.SetUnixFileMode(userdict, UnixFileMode.None);
        try
        {
            Touch(userdict);
            using (var db = new TestDb(path)) db.Insert("しの", "紫乃");
            Touch(path);
            var version = dictionary.Version;
            Assert.False(dictionary.Refresh(), "userdict.txt を読めない");
            Assert.NotNull(dictionary.Add("てすと", "テスト"));
            Assert.True(dictionary.Version > version, "テキスト置換の単語は変換エンジンに送り直す");
            Assert.Equal("紫乃", dictionary.Lookup("しの").Single());
            Assert.Contains(new UserWord("しの", "紫乃"), dictionary.EngineWords().Words);
            Assert.Contains(new UserWord("しの", "紫乃"), dictionary.Registered);
            Assert.Equal("雪城", dictionary.Lookup("ゆきしろ").Single(), "userdict.txt の単語は前に読んだまま");
        }
        finally
        {
            File.SetUnixFileMode(userdict, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    // 更新時刻の分解能より短い間に書いても、変わったと分かるようにずらす
    private static void Touch(string path) => File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(1));

    /// <summary>テキスト置換の DB と同じテーブルを作る。</summary>
    private sealed class TestDb : IDisposable
    {
        private readonly SqliteConnection _connection;

        public TestDb(string path, bool wal = false)
        {
            _connection = new SqliteConnection(path);
            if (wal) _connection.Execute("PRAGMA journal_mode=WAL");
            _connection.Execute("CREATE TABLE IF NOT EXISTS ZTEXTREPLACEMENTENTRY (Z_PK INTEGER PRIMARY KEY, ZWASDELETED INTEGER, ZPHRASE VARCHAR, ZSHORTCUT VARCHAR)");
        }

        public void Insert(string shortcut, string phrase, bool deleted = false) =>
            Execute($"INSERT INTO ZTEXTREPLACEMENTENTRY (ZWASDELETED, ZSHORTCUT, ZPHRASE) VALUES ({(deleted ? 1 : 0)}, '{shortcut}', '{phrase}')");

        public void Execute(string sql) => _connection.Execute(sql);

        public void Dispose() => _connection.Dispose();
    }

    private sealed partial class SqliteConnection : IDisposable
    {
        private readonly nint _db;

        public SqliteConnection(string path)
        {
            // SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE
            var rc = sqlite3_open_v2(path, out _db, 0x6, null);
            if (rc != 0) throw new InvalidOperationException($"SQLite のエラー {rc}");
        }

        public void Execute(string sql)
        {
            var rc = sqlite3_exec(_db, sql, 0, 0, out var error);
            if (rc != 0) throw new InvalidOperationException($"SQLite のエラー {rc}: {Marshal.PtrToStringUTF8(error)}");
        }

        public void Dispose() => _ = sqlite3_close_v2(_db);

        [LibraryImport("/usr/lib/libsqlite3.dylib", StringMarshalling = StringMarshalling.Utf8)]
        private static partial int sqlite3_open_v2(string filename, out nint db, int flags, string? vfs);

        [LibraryImport("/usr/lib/libsqlite3.dylib", StringMarshalling = StringMarshalling.Utf8)]
        private static partial int sqlite3_exec(nint db, string sql, nint callback, nint argument, out nint error);

        [LibraryImport("/usr/lib/libsqlite3.dylib")]
        private static partial int sqlite3_close_v2(nint db);
    }
}
