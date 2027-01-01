// SQLite:用 Windows 自带的 winsqlite3.dll,不用另外带库
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

internal sealed class SqlError : Exception
{
    public readonly int Code;
    public SqlError(int code, string message) : base(message) { Code = code; }
    /// <summary>别人正在写,等一会儿再来</summary>
    public bool Busy { get { return (Code & 255) == 5 || (Code & 255) == 6; } }
}

internal static class Native3
{
    private const string Dll = "winsqlite3.dll";
    [DllImport(Dll)] internal static extern int sqlite3_open_v2(byte[] name, out IntPtr db, int flags, IntPtr vfs);
    [DllImport(Dll)] internal static extern int sqlite3_close_v2(IntPtr db);
    [DllImport(Dll)] internal static extern IntPtr sqlite3_errmsg(IntPtr db);
    [DllImport(Dll)] internal static extern int sqlite3_extended_errcode(IntPtr db);
    [DllImport(Dll)] internal static extern int sqlite3_busy_timeout(IntPtr db, int ms);
    [DllImport(Dll)] internal static extern int sqlite3_prepare_v2(IntPtr db, IntPtr sql, int bytes, out IntPtr stmt, out IntPtr tail);
    [DllImport(Dll)] internal static extern int sqlite3_step(IntPtr stmt);
    [DllImport(Dll)] internal static extern int sqlite3_reset(IntPtr stmt);
    [DllImport(Dll)] internal static extern int sqlite3_clear_bindings(IntPtr stmt);
    [DllImport(Dll)] internal static extern int sqlite3_finalize(IntPtr stmt);
    [DllImport(Dll)] internal static extern int sqlite3_bind_null(IntPtr stmt, int i);
    [DllImport(Dll)] internal static extern int sqlite3_bind_int64(IntPtr stmt, int i, long v);
    [DllImport(Dll)] internal static extern int sqlite3_bind_double(IntPtr stmt, int i, double v);
    [DllImport(Dll)] internal static extern int sqlite3_bind_text(IntPtr stmt, int i, byte[] v, int bytes, IntPtr free);
    [DllImport(Dll)] internal static extern int sqlite3_column_count(IntPtr stmt);
    [DllImport(Dll)] internal static extern IntPtr sqlite3_column_name(IntPtr stmt, int i);
    [DllImport(Dll)] internal static extern int sqlite3_column_type(IntPtr stmt, int i);
    [DllImport(Dll)] internal static extern long sqlite3_column_int64(IntPtr stmt, int i);
    [DllImport(Dll)] internal static extern double sqlite3_column_double(IntPtr stmt, int i);
    [DllImport(Dll)] internal static extern IntPtr sqlite3_column_text(IntPtr stmt, int i);
    [DllImport(Dll)] internal static extern IntPtr sqlite3_column_blob(IntPtr stmt, int i);
    [DllImport(Dll)] internal static extern int sqlite3_column_bytes(IntPtr stmt, int i);
    [DllImport(Dll)] internal static extern int sqlite3_libversion_number();
}

/// <summary>一个数据库连接,只在一个线程里用</summary>
internal sealed class Db : IDisposable
{
    internal IntPtr Handle;
    private readonly Dictionary<string, Stmt> kept = new Dictionary<string, Stmt>();

    public static int Version { get { return Native3.sqlite3_libversion_number(); } }

    public Db(string file, bool readOnly = false)
    {
        int code = Native3.sqlite3_open_v2(Encoding.UTF8.GetBytes(file + "\0"), out Handle, readOnly ? 1 : 2 | 4, IntPtr.Zero);
        if (code != 0) { string why = Message(); Native3.sqlite3_close_v2(Handle); Handle = IntPtr.Zero; throw new SqlError(code, why); }
    }

    private string Message() { return Handle == IntPtr.Zero ? "数据库打不开" : Text(Native3.sqlite3_errmsg(Handle), -1); }
    internal SqlError Error() { return new SqlError(Native3.sqlite3_extended_errcode(Handle), Message()); }
    public int Timeout { set { Native3.sqlite3_busy_timeout(Handle, value); } }

    internal static string Text(IntPtr p, int length)
    {
        if (p == IntPtr.Zero) return null;
        if (length < 0) for (length = 0; Marshal.ReadByte(p, length) != 0;) length++;
        var data = new byte[length];
        Marshal.Copy(p, data, 0, length);
        return Encoding.UTF8.GetString(data);
    }

    /// <summary>执行一串语句,不要结果</summary>
    public void Exec(string sql)
    {
        IntPtr text = ToNative(sql), at = text;
        try
        {
            while (Marshal.ReadByte(at) != 0)
            {
                IntPtr stmt, tail;
                if (Native3.sqlite3_prepare_v2(Handle, at, -1, out stmt, out tail) != 0) throw Error();
                at = tail;
                if (stmt == IntPtr.Zero) continue;
                int code;
                do code = Native3.sqlite3_step(stmt); while (code == 100);
                SqlError error = code == 101 ? null : Error();
                Native3.sqlite3_finalize(stmt);
                if (error != null) throw error;
            }
        }
        finally { Marshal.FreeHGlobal(text); }
    }

    private static IntPtr ToNative(string sql)
    {
        byte[] data = Encoding.UTF8.GetBytes(sql + "\0");
        IntPtr p = Marshal.AllocHGlobal(data.Length);
        Marshal.Copy(data, 0, p, data.Length);
        return p;
    }

    /// <summary>同一句只准备一次</summary>
    public Stmt Prepare(string sql)
    {
        Stmt s;
        if (kept.TryGetValue(sql, out s)) return s;
        IntPtr text = ToNative(sql), stmt, tail;
        try { if (Native3.sqlite3_prepare_v2(Handle, text, -1, out stmt, out tail) != 0) throw Error(); }
        finally { Marshal.FreeHGlobal(text); }
        return kept[sql] = new Stmt(this, stmt);
    }
    public void Run(string sql, params object[] args) { Prepare(sql).Run(args); }
    public JObj One(string sql, params object[] args) { return Prepare(sql).One(args); }
    public List<JObj> All(string sql, params object[] args) { return Prepare(sql).All(args); }

    /// <summary>一起成,或者一起不成</summary>
    public void Together(Action work)
    {
        Exec("BEGIN");
        try { work(); Exec("COMMIT"); } catch { try { Exec("ROLLBACK"); } catch (SqlError) { } throw; }
    }

    public void Dispose()
    {
        if (Handle == IntPtr.Zero) return;
        foreach (Stmt s in kept.Values) s.Close();
        kept.Clear();
        Native3.sqlite3_close_v2(Handle);
        Handle = IntPtr.Zero;
    }
}

internal sealed class Stmt
{
    private static readonly IntPtr CopyIt = new IntPtr(-1);
    private readonly Db db;
    private IntPtr stmt;
    private string[] names;
    internal Stmt(Db db, IntPtr stmt) { this.db = db; this.stmt = stmt; }
    internal void Close() { Native3.sqlite3_finalize(stmt); stmt = IntPtr.Zero; }

    private void Bind(object[] args)
    {
        Native3.sqlite3_reset(stmt);
        for (int i = 0; i < args.Length; i++)
        {
            object v = args[i];
            int code;
            if (v == null) code = Native3.sqlite3_bind_null(stmt, i + 1);
            else if (v is string) { byte[] data = Encoding.UTF8.GetBytes((string)v); code = Native3.sqlite3_bind_text(stmt, i + 1, data.Length == 0 ? new byte[1] : data, data.Length, CopyIt); }
            else if (v is long || v is int) code = Native3.sqlite3_bind_int64(stmt, i + 1, Convert.ToInt64(v));
            else if (v is bool) code = Native3.sqlite3_bind_int64(stmt, i + 1, (bool)v ? 1 : 0);
            else
            {
                double d = Convert.ToDouble(v);
                code = d == Math.Floor(d) && Math.Abs(d) < 9e15 ? Native3.sqlite3_bind_int64(stmt, i + 1, (long)d) : Native3.sqlite3_bind_double(stmt, i + 1, d);
            }
            if (code != 0) throw db.Error();
        }
    }

    private bool Step()
    {
        int code = Native3.sqlite3_step(stmt);
        if (code == 100) return true;
        if (code == 101) { Native3.sqlite3_reset(stmt); return false; }
        SqlError error = db.Error();
        Native3.sqlite3_reset(stmt);
        throw error;
    }

    private JObj Row()
    {
        if (names == null)
        {
            names = new string[Native3.sqlite3_column_count(stmt)];
            for (int i = 0; i < names.Length; i++) names[i] = Db.Text(Native3.sqlite3_column_name(stmt, i), -1);
        }
        var row = new JObj();
        for (int i = 0; i < names.Length; i++) row[names[i]] = Cell(i);
        return row;
    }
    private object Cell(int i)
    {
        switch (Native3.sqlite3_column_type(stmt, i))
        {
            case 1: return (double)Native3.sqlite3_column_int64(stmt, i);
            case 2: return Native3.sqlite3_column_double(stmt, i);
            case 3: { IntPtr p = Native3.sqlite3_column_text(stmt, i); return Db.Text(p, Native3.sqlite3_column_bytes(stmt, i)); }
            case 4:
                {
                    IntPtr p = Native3.sqlite3_column_blob(stmt, i);
                    var data = new byte[Native3.sqlite3_column_bytes(stmt, i)];
                    if (data.Length > 0) Marshal.Copy(p, data, 0, data.Length);
                    return data;
                }
            default: return null;
        }
    }

    public void Run(params object[] args) { Bind(args); while (Step()) { } }
    public JObj One(params object[] args)
    {
        Bind(args);
        if (!Step()) return null;
        JObj row = Row();
        Native3.sqlite3_reset(stmt);
        return row;
    }
    public List<JObj> All(params object[] args)
    {
        Bind(args);
        var rows = new List<JObj>();
        while (Step()) rows.Add(Row());
        return rows;
    }
    /// <summary>行特别多时用:每行直接按列取,不拼对象</summary>
    public void Scan(Action<Stmt> row, params object[] args) { Bind(args); while (Step()) row(this); }
    public double D(int i) { return Native3.sqlite3_column_double(stmt, i); }
    public string T(int i) { IntPtr p = Native3.sqlite3_column_text(stmt, i); return Db.Text(p, Native3.sqlite3_column_bytes(stmt, i)) ?? ""; }
}
