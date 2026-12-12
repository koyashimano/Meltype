// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Meltype Contributors

using System.Runtime.InteropServices;

namespace Meltype.Dictionary;

/// <summary>
/// macOS の「テキスト置換」(ユーザ辞書) の DB (Core Data の SQLite) を読む。
/// NSSpellChecker.userReplacementsDictionary は英字の短縮形しか返さないので、DB を直接読む。
/// </summary>
internal static partial class MacTextReplacements
{
    /// <summary>この Mac のユーザーのテキスト置換の DB。</summary>
    public static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "KeyboardServices", "TextReplacements.db");

    /// <summary>
    /// 削除していない項目を単語にする (<see cref="UserDictionaryFile.MacWord"/>)。Skipped は使えずに飛ばした項目の数。DB がなければ 0 語。
    /// ほかのプロセスが書いている途中なら <see cref="BusyException"/>、開けない・テーブルがないなどで読めなければ IOException。
    /// </summary>
    public static (List<UserWord> Words, int Skipped) Read(string path)
    {
        var words = new List<UserWord>();
        var skipped = 0;
        if (!File.Exists(path)) return (words, skipped);
        // DB は WAL なので、最近の変更は .db-wal にある。immutable=1 やファイルのコピーで読むと、その分を読めない。
        // busy timeout を付けないので、書いているプロセス (システム設定) が書き終わるのを待たない (BUSY なら読めなかったことにして、後で読み直す)
        var rc = sqlite3_open_v2(path, out var db, SqliteOpenReadOnly, null);
        try
        {
            if (rc != SqliteOk) throw Error(db, rc);
            // Core Data は削除の印を 1 にする。NULL の行は削除していない項目として扱う
            rc = sqlite3_prepare_v2(db, "SELECT ZSHORTCUT, ZPHRASE FROM ZTEXTREPLACEMENTENTRY WHERE ZWASDELETED IS NOT 1", -1, out var statement, 0);
            try
            {
                if (rc != SqliteOk) throw Error(db, rc);
                while ((rc = sqlite3_step(statement)) == SqliteRow)
                {
                    if (UserDictionaryFile.MacWord(Marshal.PtrToStringUTF8(sqlite3_column_text(statement, 0)), Marshal.PtrToStringUTF8(sqlite3_column_text(statement, 1))) is { } word) words.Add(word);
                    else skipped++;
                }
                if (rc != SqliteDone) throw Error(db, rc);
            }
            finally
            {
                // 返す値は最後の sqlite3_step のエラーで、上で見ている
                _ = sqlite3_finalize(statement);
            }
        }
        finally
        {
            // 開けなかったときも、確保した接続があれば閉じる。close_v2 は文が残っていても閉じる予約をして SQLITE_OK を返すので、返す値は見ない
            _ = sqlite3_close_v2(db);
        }
        return (words, skipped);
    }

    /// <summary>ほかのプロセスが書いている途中で読めなかった (SQLITE_BUSY・SQLITE_LOCKED)。書き終われば読める。</summary>
    public sealed class BusyException(string message) : IOException(message);

    // 単語の中身は入れない (メールアドレスなどが入っていることがある)。拡張の結果コードも下位 8 ビットは元のコード
    private static IOException Error(nint db, int rc)
    {
        var message = $"SQLite のエラー {rc}: {(db == 0 ? "" : Marshal.PtrToStringUTF8(sqlite3_errmsg(db)))}";
        return (rc & 0xFF) is SqliteBusy or SqliteLocked ? new BusyException(message) : new IOException(message);
    }

    private const int SqliteOk = 0;
    private const int SqliteBusy = 5;
    private const int SqliteLocked = 6;
    private const int SqliteRow = 100;
    private const int SqliteDone = 101;
    private const int SqliteOpenReadOnly = 0x1;
    // macOS に入っている SQLite (ファイルはなく、dyld の共有キャッシュから読む)
    private const string Library = "/usr/lib/libsqlite3.dylib";

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int sqlite3_open_v2(string filename, out nint db, int flags, string? vfs);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int sqlite3_prepare_v2(nint db, string sql, int bytes, out nint statement, nint tail);

    [LibraryImport(Library)]
    private static partial int sqlite3_step(nint statement);

    [LibraryImport(Library)]
    private static partial nint sqlite3_column_text(nint statement, int column);

    [LibraryImport(Library)]
    private static partial int sqlite3_finalize(nint statement);

    [LibraryImport(Library)]
    private static partial int sqlite3_close_v2(nint db);

    [LibraryImport(Library)]
    private static partial nint sqlite3_errmsg(nint db);
}
