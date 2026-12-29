using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SolidworksMcp;

// The Toolbox catalogue is an installed SQLite database. Open it read-only with
// the Windows system library. Only enumerate fixed tables and catalogue references.
internal sealed class ToolboxTables : IDisposable
{
    const string Sqlite = "winsqlite3.dll";
    [DllImport(Sqlite)] static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string file, out SafeSqliteHandle db, int flags, nint vfs);
    [DllImport(Sqlite)] static extern int sqlite3_close_v2(nint db);
    [DllImport(Sqlite)] static extern int sqlite3_close(nint db);
    [DllImport(Sqlite)] static extern int sqlite3_prepare_v2(SafeSqliteHandle db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int size, out nint stmt, nint tail);
    [DllImport(Sqlite)] static extern int sqlite3_step(nint stmt);
    [DllImport(Sqlite)] static extern int sqlite3_finalize(nint stmt);
    [DllImport(Sqlite)] static extern int sqlite3_column_count(nint stmt);
    [DllImport(Sqlite)] static extern nint sqlite3_column_name(nint stmt, int index);
    [DllImport(Sqlite)] static extern nint sqlite3_column_text(nint stmt, int index);
    [DllImport(Sqlite)] static extern nint sqlite3_errmsg(SafeSqliteHandle db);

    internal sealed class SafeSqliteHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeSqliteHandle() : base(ownsHandle: true) { }

        internal SafeSqliteHandle(nint existingHandle, bool ownsHandle = true) : base(ownsHandle)
        {
            SetHandle(existingHandle);
        }

        protected override bool ReleaseHandle()
        {
            int rc = sqlite3_close_v2(handle);
            if (rc != 0)
                rc = sqlite3_close(handle);
            return rc == 0;
        }
    }

    readonly SafeSqliteHandle database;
    internal SafeSqliteHandle Handle => database;

    internal sealed class Row() : Dictionary<string,string>(StringComparer.OrdinalIgnoreCase)
    {
        internal string Field(string name) => this.GetValueOrDefault(name.Trim(), "");
        internal bool Enabled => Field("enabled") != "0";
    }

    public ToolboxTables(string file)
    {
        if (!File.Exists(file)) throw new FileNotFoundException("找不到 Toolbox 数据库。", file);
        if (sqlite3_open_v2(file, out database, 1, 0) != 0)
        {
            var error = database.IsInvalid
                ? new InvalidOperationException("Toolbox 只读查询失败。")
                : Error();
            database.Dispose();
            throw error;
        }
    }

    InvalidOperationException Error() => new("Toolbox 只读查询失败。" + Marshal.PtrToStringUTF8(sqlite3_errmsg(database)));

    internal Row[] Read(string table)
    {
        ObjectDisposedException.ThrowIf(database.IsClosed || database.IsInvalid, this);
        if (table.Length is 0 or > 200 || table.Contains('\0')) throw new InvalidDataException("表名无效。");
        var sql = "SELECT * FROM \"" + table.Replace("\"", "\"\"") + "\"";
        if (sqlite3_prepare_v2(database, sql, -1, out var stmt, 0) != 0) throw Error();
        try
        {
            var columns = Enumerable.Range(0, sqlite3_column_count(stmt))
                .Select(i => Marshal.PtrToStringUTF8(sqlite3_column_name(stmt, i))!.Trim()).ToArray();
            var rows = new List<Row>();
            while (true)
            {
                int rc = sqlite3_step(stmt);
                if (rc == 101) return rows.ToArray(); // SQLITE_DONE
                if (rc != 100) throw Error();
                if (rows.Count >= 100_000) throw new InvalidDataException("Toolbox 单表超过 100000 行。");
                var row = new Row();
                for (int i = 0; i < columns.Length; i++)
                    row[columns[i]] = Marshal.PtrToStringUTF8(sqlite3_column_text(stmt, i))?.Trim() ?? "";
                if (row.Enabled) rows.Add(row);
            }
        }
        finally { sqlite3_finalize(stmt); }
    }

    public void Dispose()
    {
        database.Dispose();
    }
}
