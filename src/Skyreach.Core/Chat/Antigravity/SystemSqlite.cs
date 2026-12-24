using System.Runtime.InteropServices;
using System.Text;

namespace Skyreach.Core.Chat.Antigravity;

/// <summary>Reads another app's database with the SQLite that is part of Windows.</summary>
internal static partial class SystemSqlite
{
    private const string Library = "winsqlite3";
    private const int ReadOnly = 1, Row = 100, Done = 101;

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int sqlite3_open_v2(string path, out nint db, int flags, nint vfs);
    [LibraryImport(Library)] private static partial int sqlite3_close_v2(nint db);
    [LibraryImport(Library)] private static partial int sqlite3_busy_timeout(nint db, int milliseconds);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int sqlite3_prepare_v2(nint db, string sql, int length, out nint statement, nint tail);
    [LibraryImport(Library)] private static partial int sqlite3_bind_int64(nint statement, int index, long value);
    [LibraryImport(Library)] private static partial int sqlite3_step(nint statement);
    [LibraryImport(Library)] private static partial int sqlite3_finalize(nint statement);
    [LibraryImport(Library)] private static partial long sqlite3_column_int64(nint statement, int column);
    [LibraryImport(Library)] private static partial nint sqlite3_column_blob(nint statement, int column);
    [LibraryImport(Library)] private static partial int sqlite3_column_bytes(nint statement, int column);

    /// <summary>The current row. Only valid inside the callback.</summary>
    internal readonly struct Record(nint statement)
    {
        public long Number(int column) => sqlite3_column_int64(statement, column);
        public byte[] Bytes(int column)
        {
            var data = sqlite3_column_blob(statement, column);
            var bytes = new byte[data == 0 ? 0 : sqlite3_column_bytes(statement, column)];
            if (bytes.Length > 0) Marshal.Copy(data, bytes, 0, bytes.Length);
            return bytes;
        }
        public string Text(int column) => Encoding.UTF8.GetString(Bytes(column));
    }

    /// <summary>Every "?" in the query takes a number, so no text ever becomes part of the SQL.</summary>
    public static List<T> Query<T>(string path, string sql, Func<Record, T> read, params long[] values)
    {
        if (!File.Exists(path)) throw new IOException("The database does not exist.");
        nint db = 0, statement = 0;
        try
        {
            Check(sqlite3_open_v2(path, out db, ReadOnly, 0));
            sqlite3_busy_timeout(db, 2000);
            Check(sqlite3_prepare_v2(db, sql, -1, out statement, 0));
            for (var i = 0; i < values.Length; i++) Check(sqlite3_bind_int64(statement, i + 1, values[i]));
            var rows = new List<T>();
            int state;
            while ((state = sqlite3_step(statement)) == Row) rows.Add(read(new Record(statement)));
            return state == Done ? rows : throw new IOException($"SQLite error {state}.");
        }
        catch (DllNotFoundException) { throw new IOException("This system has no SQLite."); }
        finally
        {
            if (statement != 0) sqlite3_finalize(statement);
            if (db != 0) sqlite3_close_v2(db);
        }
    }

    private static void Check(int code)
    {
        if (code != 0) throw new IOException($"SQLite error {code}.");
    }
}
