// 和 Windows 桌面打交道:找窗口、叫到前台、多久没动过鼠标键盘、快捷方式
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;

internal static class Desk
{
    private delegate bool EnumProc(IntPtr window, IntPtr state);
    private struct Spot { public int X, Y; }
    private struct Box { public int Left, Top, Right, Bottom; }
    private struct LastInput { public uint Size, Tick; }
    [DllImport("user32")] private static extern bool EnumWindows(EnumProc callback, IntPtr state);
    [DllImport("user32")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(IntPtr window, StringBuilder text, int max);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr window, StringBuilder text, int max);
    [DllImport("user32")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32")] private static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("user32")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32")] private static extern IntPtr WindowFromPoint(Spot spot);
    [DllImport("user32")] private static extern IntPtr GetAncestor(IntPtr window, uint kind);
    [DllImport("user32")] private static extern bool GetWindowRect(IntPtr window, out Box box);
    [DllImport("user32")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32")] private static extern int GetWindowLongW(IntPtr window, int index);
    [DllImport("user32")] private static extern bool GetLastInputInfo(ref LastInput info);

    private static string ClassOf(IntPtr window) { var kind = new StringBuilder(64); GetClassNameW(window, kind, 64); return kind.ToString(); }

    /// <summary>标题对得上的浏览器窗口,先找最上面的</summary>
    private static IntPtr Find(string title)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows(delegate(IntPtr window, IntPtr state)
        {
            if (!IsWindowVisible(window)) return true;
            string kind = ClassOf(window);
            if (!kind.StartsWith("Chrome_WidgetWin") && kind != "MozillaWindowClass") return true;
            var text = new StringBuilder(512);
            GetWindowTextW(window, text, 512);
            string name = text.ToString();
            if (name != title && !name.StartsWith(title + " ")) return true;
            found = window;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>现在大半都看得见,没有最小化、没被别的窗口挡着。任务栏和它弹出来的面板不算挡</summary>
    private static bool InView(IntPtr window)
    {
        Box box;
        if (!IsWindowVisible(window) || IsIconic(window) || !GetWindowRect(window, out box)) return false;
        int mine = 0, others = 0;
        for (int i = 1; i <= 5; i++)
            for (int j = 1; j <= 5; j++)
            {
                IntPtr hit = GetAncestor(WindowFromPoint(new Spot { X = box.Left + (box.Right - box.Left) * i / 6, Y = box.Top + (box.Bottom - box.Top) * j / 6 }), 2);
                if (hit == window) { mine++; continue; }
                if (hit == IntPtr.Zero) continue;
                string name = ClassOf(hit);
                if (!name.StartsWith("Shell_") && !name.StartsWith("TopLevelWindowForOverflow") && !name.StartsWith("NotifyIconOverflow") && !name.StartsWith("Xaml_Windowed")) others++;
            }
        return mine > others;
    }
    /// <summary>已经是当前窗口了也可能被挡着,再激活一次不会有变化:先置顶一下,再变回普通窗口</summary>
    private static void Raise(IntPtr window)
    {
        if ((GetWindowLongW(window, -20) & 8) != 0 || InView(window)) return;
        SetWindowPos(window, new IntPtr(-1), 0, 0, 0, 0, 0x13);
        SetWindowPos(window, new IntPtr(-2), 0, 0, 0, 0, 0x13);
    }

    /// <summary>把开着的页面窗口叫到前台;没有返回 false。会等一小会儿,别在主线程上调</summary>
    public static bool Focus(string title)
    {
        IntPtr window = Find(title);
        if (window == IntPtr.Zero) return false;
        if (IsIconic(window))
        {
            ShowWindowAsync(window, 9); // 还原,等它好了再往前叫
            for (int i = 0; i < 50 && IsIconic(window); i++) Thread.Sleep(20);
        }
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0) { keybd_event(0x12, 0, 0, UIntPtr.Zero); keybd_event(0x12, 0, 2, UIntPtr.Zero); } // 不在前台的程序没资格换前台窗口,点一下 ALT 就有了
            SetForegroundWindow(window);
            for (int i = 0; i < 10; i++) { if (GetForegroundWindow() == window) { Raise(window); return true; } Thread.Sleep(20); }
        }
        Raise(window);
        return true;
    }

    /// <summary>多少秒没动过鼠标键盘</summary>
    public static double IdleSeconds
    {
        get
        {
            var info = new LastInput { Size = (uint)Marshal.SizeOf(typeof(LastInput)) };
            return GetLastInputInfo(ref info) ? unchecked((uint)Environment.TickCount - info.Tick) / 1000.0 : 0;
        }
    }

    // ---------- 快捷方式 ----------
    // 不用 WScript.Shell:它只认系统语言里有的字,英文版 Windows 上中文文件名会失败
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int size, IntPtr data, uint flags);
        void GetIDList(out IntPtr list);
        void SetIDList(IntPtr list);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder text, int size);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int size);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int size);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short key);
        void SetHotkey(short key);
        void GetShowCmd(out int show);
        void SetShowCmd(int show);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int size, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string file, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string file, uint reserved);
        void Resolve(IntPtr window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }
    /// <summary>这个接口要在 STA 线程里用</summary>
    private static void WithLink(Action<IShellLinkW> work)
    {
        Exception error = null;
        var thread = new Thread(delegate()
        {
            try { work((IShellLinkW)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046")))); }
            catch (Exception e) { error = e; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null) throw new Trouble(error.Message);
    }
    public static void WriteLink(string file, string target, string args, string dir)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file));
        WithLink(delegate(IShellLinkW link)
        {
            link.SetPath(target); link.SetArguments(args); link.SetWorkingDirectory(dir); link.SetShowCmd(1);
            ((IPersistFile)link).Save(file, true);
        });
    }
    /// <summary>快捷方式指向哪个文件;读不出来是空的</summary>
    public static string LinkTarget(string file)
    {
        string target = "";
        try
        {
            WithLink(delegate(IShellLinkW link)
            {
                ((IPersistFile)link).Load(file, 0);
                var path = new StringBuilder(1024);
                link.GetPath(path, path.Capacity, IntPtr.Zero, 4); // 4:原样给,不去找它还在不在
                target = path.ToString();
            });
        }
        catch (Trouble) { }
        return target;
    }
}
