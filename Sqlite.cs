using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace NetPulse.Core;

/// <summary>
/// A very small wrapper over the SQLite that ships with Windows 10 and 11 (winsqlite3.dll),
/// so no third-party package is needed. On other systems it loads libsqlite3, for tests.
/// </summary>
public sealed class Sqlite : IDisposable
{
    const string Lib = "winsqlite3";
    const int OK = 0, ROW = 100, DONE = 101;
    static readonly IntPtr Transient = new(-1);

    static Sqlite()
    {
        NativeLibrary.SetDllImportResolver(typeof(Sqlite).Assembly, (name, asm, path) =>
            name == Lib && !OperatingSystem.IsWindows()
                ? NativeLibrary.Load("libsqlite3.so.0", asm, null)
                : IntPtr.Zero);
    }

    [DllImport(Lib)] static extern int sqlite3_open_v2(byte[] file, out IntPtr db, int flags, IntPtr vfs);
    [DllImport(Lib)] static extern int sqlite3_close_v2(IntPtr db);
    [DllImport(Lib)] static extern int sqlite3_busy_timeout(IntPtr db, int ms);
    [DllImport(Lib)] static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int n, out IntPtr stmt, IntPtr tail);
    [DllImport(Lib)] static extern int sqlite3_step(IntPtr stmt);
    [DllImport(Lib)] static extern int sqlite3_finalize(IntPtr stmt);
    [DllImport(Lib)] static extern int sqlite3_bind_int64(IntPtr stmt, int i, long v);
    [DllImport(Lib)] static extern int sqlite3_bind_text(IntPtr stmt, int i, byte[] v, int n, IntPtr destructor);
    [DllImport(Lib)] static extern int sqlite3_column_count(IntPtr stmt);
    [DllImport(Lib)] static extern int sqlite3_column_type(IntPtr stmt, int i);
    [DllImport(Lib)] static extern long sqlite3_column_int64(IntPtr stmt, int i);
    [DllImport(Lib)] static extern IntPtr sqlite3_column_text(IntPtr stmt, int i);
    [DllImport(Lib)] static extern int sqlite3_column_bytes(IntPtr stmt, int i);
    [DllImport(Lib)] static extern IntPtr sqlite3_errmsg(IntPtr db);

    IntPtr _db;

    static byte[] Utf8Z(string s) => Encoding.UTF8.GetBytes(s + "\0");

    public Sqlite(string file)
    {
        int rc = sqlite3_open_v2(Utf8Z(file), out _db, 0x2 | 0x4 /* read-write, create */, IntPtr.Zero);
        if (rc != OK)
        {
            var message = Error();
            Dispose();
            throw new IOException($"Cannot open database: {message}");
        }
        sqlite3_busy_timeout(_db, 3000);
    }

    string Error() => Marshal.PtrToStringUTF8(sqlite3_errmsg(_db)) ?? "unknown SQLite error";

    /// <summary>Runs one statement. Parameters are long or string. Rows hold long, string or null.</summary>
    public List<object?[]> Run(string sql, params object[] args)
    {
        if (sqlite3_prepare_v2(_db, Utf8Z(sql), -1, out var stmt, IntPtr.Zero) != OK)
            throw new IOException(Error());
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                int rc;
                if (args[i] is string s)
                {
                    var bytes = Utf8Z(s);
                    rc = sqlite3_bind_text(stmt, i + 1, bytes, bytes.Length - 1, Transient);
                }
                else rc = sqlite3_bind_int64(stmt, i + 1, Convert.ToInt64(args[i]));
                if (rc != OK) throw new IOException(Error());
            }

            var rows = new List<object?[]>();
            int step;
            while ((step = sqlite3_step(stmt)) == ROW)
            {
                var row = new object?[sqlite3_column_count(stmt)];
                for (int c = 0; c < row.Length; c++)
                {
                    row[c] = sqlite3_column_type(stmt, c) switch
                    {
                        1 => sqlite3_column_int64(stmt, c),
                        5 => null,
                        _ => Marshal.PtrToStringUTF8(sqlite3_column_text(stmt, c), sqlite3_column_bytes(stmt, c))
                    };
                }
                rows.Add(row);
            }
            if (step != DONE) throw new IOException(Error());
            return rows;
        }
        finally { sqlite3_finalize(stmt); }
    }

    public void Dispose()
    {
        if (_db != IntPtr.Zero) sqlite3_close_v2(_db);
        _db = IntPtr.Zero;
    }
}
