// 启动别的程序。自己调 CreateProcess:只把说好的几个管道交给它,别的(端口、数据库)一样都不带过去
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

internal sealed class Child
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfoEx
    {
        public int Size; public string Reserved, Desktop, Title; public int X, Y, W, H, CharsX, CharsY, Fill, Flags;
        public short Show, Reserved2Size; public IntPtr Reserved2, In, Out, Err; public IntPtr Attributes;
    }
    [StructLayout(LayoutKind.Sequential)] private struct ProcessInfo { public IntPtr Process, Thread; public int Id, ThreadId; }
    [StructLayout(LayoutKind.Sequential)] private struct Security { public int Size; public IntPtr Descriptor; public int Inherit; }
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool CreateProcessW(string app, StringBuilder line, IntPtr a, IntPtr b, bool inherit, uint flags, IntPtr env, string dir, ref StartupInfoEx info, out ProcessInfo got);
    [DllImport("kernel32", SetLastError = true)] private static extern bool CreatePipe(out IntPtr read, out IntPtr write, ref Security security, int size);
    [DllImport("kernel32", SetLastError = true)] private static extern bool SetHandleInformation(IntPtr h, uint mask, uint flags);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] private static extern IntPtr CreateFileW(string name, uint access, uint share, ref Security security, uint how, uint flags, IntPtr template);
    [DllImport("kernel32", SetLastError = true)] private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
    [DllImport("kernel32", SetLastError = true)] private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr what, IntPtr value, IntPtr size, IntPtr a, IntPtr b);
    [DllImport("kernel32")] private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32")] private static extern bool GetExitCodeProcess(IntPtr h, out int code);
    [DllImport("kernel32")] private static extern bool TerminateProcess(IntPtr h, uint code);

    public int Id;
    public Stream In, Out, Err, ToExtra, FromExtra; // Extra:另外两条管道,调试浏览器时用
    /// <summary>退出时完成,值是退出码</summary>
    public Task<int> Exit;
    private IntPtr handle;
    public bool Gone { get { return Exit.IsCompleted; } }

    private sealed class Held : WaitHandle { public Held(IntPtr h) { SafeWaitHandle = new SafeWaitHandle(h, true); } }

    /// <summary>照 Windows 的规矩给参数加引号</summary>
    public static string Quote(string arg)
    {
        if (arg != "" && arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return arg;
        var sb = new StringBuilder("\"");
        int slashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\') { slashes++; continue; }
            sb.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c);
            slashes = 0;
        }
        return sb.Append('\\', slashes * 2).Append('"').ToString();
    }

    private static IntPtr Pipe(bool weWrite, out Stream ours, List<IntPtr> theirs)
    {
        var s = new Security { Size = Marshal.SizeOf(typeof(Security)), Inherit = 1 };
        IntPtr read, write;
        if (!CreatePipe(out read, out write, ref s, 65536)) throw new Win32Exception();
        IntPtr mine = weWrite ? write : read, other = weWrite ? read : write;
        SetHandleInformation(mine, 1, 0);
        ours = new FileStream(new SafeFileHandle(mine, true), weWrite ? FileAccess.Write : FileAccess.Read, 4096, false);
        theirs.Add(other);
        return other;
    }

    /// <summary>
    /// line:整条命令行。hidden:不显示窗口(命令行工具)。env:null 就是和自己一样。
    /// input / output:接住它的输入 / 输出。extra:在 3、4 号位置再给两条管道。errors:出错的话写进哪个文件
    /// </summary>
    public static Child Start(string app, string line, Dictionary<string, string> env = null, string dir = null, bool hidden = false, bool input = false, bool output = false, bool extra = false, string errors = null)
    {
        var child = new Child();
        var theirs = new List<IntPtr>();
        IntPtr block = IntPtr.Zero, list = IntPtr.Zero, handles = IntPtr.Zero, table = IntPtr.Zero;
        try
        {
            var info = new StartupInfoEx { Size = Marshal.SizeOf(typeof(StartupInfoEx)) };
            uint flags = 0x400 | 0x80000; // 环境是 Unicode、带扩展信息
            if (hidden) { flags |= 0x08000000; info.Flags |= 1; }
            if (input || output || extra || errors != null)
            {
                var s = new Security { Size = Marshal.SizeOf(typeof(Security)), Inherit = 1 };
                IntPtr nul = CreateFileW("NUL", 0xC0000000, 3, ref s, 3, 0, IntPtr.Zero);
                theirs.Add(nul);
                info.In = input ? Pipe(true, out child.In, theirs) : nul;
                info.Out = output ? Pipe(false, out child.Out, theirs) : nul;
                info.Err = output ? Pipe(false, out child.Err, theirs) : nul;
                if (errors != null) { info.Err = CreateFileW(errors, 0x100004 /* 追加 */, 7, ref s, 2 /* 从头写 */, 0x80, IntPtr.Zero); theirs.Add(info.Err); }
                info.Flags |= 0x100;
                if (extra)
                {
                    IntPtr three = Pipe(true, out child.ToExtra, theirs), four = Pipe(false, out child.FromExtra, theirs);
                    // C 运行库的约定:个数、每个的标志、每个的句柄
                    IntPtr[] five = { info.In, info.Out, info.Err, three, four };
                    int size = 4 + 5 + 5 * IntPtr.Size;
                    table = Marshal.AllocHGlobal(size);
                    Marshal.WriteInt32(table, 5);
                    for (int i = 0; i < 5; i++)
                    {
                        Marshal.WriteByte(table, 4 + i, (byte)(i < 3 ? 0x41 : 0x09)); // 开着的设备、开着的管道
                        Marshal.Copy(BitConverter.GetBytes(five[i].ToInt64()), 0, table + 9 + i * IntPtr.Size, IntPtr.Size);
                    }
                    info.Reserved2 = table;
                    info.Reserved2Size = (short)size;
                }
                IntPtr need = IntPtr.Zero;
                InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref need);
                list = Marshal.AllocHGlobal(need);
                if (!InitializeProcThreadAttributeList(list, 1, 0, ref need)) throw new Win32Exception();
                handles = Marshal.AllocHGlobal(theirs.Count * IntPtr.Size);
                Marshal.Copy(theirs.ToArray(), 0, handles, theirs.Count);
                if (!UpdateProcThreadAttribute(list, 0, (IntPtr)0x20002, handles, (IntPtr)(theirs.Count * IntPtr.Size), IntPtr.Zero, IntPtr.Zero)) throw new Win32Exception();
                info.Attributes = list;
            }
            if (env != null)
            {
                string text = string.Concat(env.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => p.Key + "=" + p.Value + "\0")) + "\0";
                block = Marshal.StringToHGlobalUni(text);
            }
            ProcessInfo got;
            if (!CreateProcessW(app, new StringBuilder(line), IntPtr.Zero, IntPtr.Zero, theirs.Count > 0, flags, block, dir, ref info, out got)) throw new Win32Exception();
            CloseHandle(got.Thread);
            child.Id = got.Id;
            child.handle = got.Process;
            var done = new TaskCompletionSource<int>();
            child.Exit = done.Task;
            var held = new Held(got.Process);
            RegisteredWaitHandle wait = null;
            wait = ThreadPool.RegisterWaitForSingleObject(held, delegate
            {
                int code;
                GetExitCodeProcess(got.Process, out code);
                lock (child) { child.handle = IntPtr.Zero; held.Dispose(); }
                done.SetResult(code);
            }, null, -1, true);
            return child;
        }
        catch { child.CloseStreams(); throw; }
        finally
        {
            foreach (IntPtr h in theirs) CloseHandle(h);
            if (list != IntPtr.Zero) { DeleteProcThreadAttributeList(list); Marshal.FreeHGlobal(list); }
            foreach (IntPtr m in new[] { block, handles, table }) if (m != IntPtr.Zero) Marshal.FreeHGlobal(m);
        }
    }

    public void CloseStreams() { foreach (Stream s in new[] { In, Out, Err, ToExtra, FromExtra }) if (s != null) try { s.Dispose(); } catch { } }

    public void Kill() { lock (this) if (handle != IntPtr.Zero) TerminateProcess(handle, 1); }

    /// <summary>连它开的程序一起关掉</summary>
    public void KillTree()
    {
        if (Gone) return;
        List<Row> all = Rows();
        DateTime born = Born(Id);
        Kill();
        KillUnder(Id, born, all);
    }

    // ---------- 正在运行的程序 ----------
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Entry
    {
        public int Size, Usage, Id; public IntPtr Heap; public int Module, Threads, Parent, Priority, Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
    }
    [DllImport("kernel32", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint what, int id);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr snap, ref Entry e);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(IntPtr snap, ref Entry e);
    public sealed class Row { public int Id, Parent; public string Name; }

    public static List<Row> Rows()
    {
        var rows = new List<Row>();
        IntPtr snap = CreateToolhelp32Snapshot(2, 0);
        if (snap == new IntPtr(-1)) return rows;
        var e = new Entry { Size = Marshal.SizeOf(typeof(Entry)) };
        for (bool more = Process32FirstW(snap, ref e); more; more = Process32NextW(snap, ref e)) rows.Add(new Row { Id = e.Id, Parent = e.Parent, Name = e.Name });
        CloseHandle(snap);
        return rows;
    }

    private static DateTime Born(int id) { try { using (Process p = Process.GetProcessById(id)) return p.StartTime; } catch { return DateTime.MinValue; } }

    private static void KillUnder(int parent, DateTime since, List<Row> all)
    {
        foreach (Row r in all.Where(r => r.Parent == parent && r.Id != parent && r.Id != 0))
        {
            // 编号会被重复使用:比父进程还早开的,不是它开的
            DateTime born = Born(r.Id);
            if (since == DateTime.MinValue || born < since) continue;
            try { using (Process p = Process.GetProcessById(r.Id)) p.Kill(); } catch { }
            KillUnder(r.Id, born, all);
        }
    }

    public static bool Alive(int id) { try { using (Process p = Process.GetProcessById(id)) return !p.HasExited; } catch (Win32Exception) { return true; /* 在跑,只是不让看 */ } catch { return false; } }
    /// <summary>关掉一个程序,连它开的一起</summary>
    public static void KillTree(int id) { List<Row> all = Rows(); DateTime born = Born(id); try { using (Process p = Process.GetProcessById(id)) p.Kill(); } catch { } KillUnder(id, born, all); }
}
