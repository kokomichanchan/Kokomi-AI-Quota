// 启动器和安装程序共用的部分。编译器是 Windows 自带的 csc(C# 5)
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

internal static class Common
{
    public const string AppName = "扣扣米 AI 额度表";
    public const string ExeName = "扣扣米AI额度表.exe";
    private const string AppId = "koukoumi-ai-quota";

    // 测试用:快捷方式和注册表改到别处,不碰真的桌面和开始菜单
    private static readonly string Sandbox = Environment.GetEnvironmentVariable("AIQ_SETUP_SANDBOX");
    public static string UninstallKey { get { return @"Software\Microsoft\Windows\CurrentVersion\Uninstall\KokomiAIQuota" + (string.IsNullOrEmpty(Sandbox) ? "" : "-test"); } }
    private static string Special(Environment.SpecialFolder folder, string name)
    {
        if (string.IsNullOrEmpty(Sandbox)) return Environment.GetFolderPath(folder);
        return Directory.CreateDirectory(Path.Combine(Sandbox, name)).FullName;
    }
    public static string DesktopLink { get { return Path.Combine(Special(Environment.SpecialFolder.DesktopDirectory, "Desktop"), AppName + ".lnk"); } }
    public static string MenuLink { get { return Path.Combine(Special(Environment.SpecialFolder.Programs, "Programs"), AppName + ".lnk"); } }
    public static string StartupLink
    {
        get
        {
            string dir = Environment.GetEnvironmentVariable("AIQ_STARTUP_DIR");
            return Path.Combine(string.IsNullOrEmpty(dir) ? Special(Environment.SpecialFolder.Startup, "Startup") : dir, "扣扣米AI额度表(开机自启).lnk");
        }
    }

    public static string DataDir
    {
        get
        {
            string dir = Environment.GetEnvironmentVariable("AIQ_HOME");
            return string.IsNullOrEmpty(dir) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ai-quota") : dir;
        }
    }

    public static string Read(string file)
    {
        try { return File.ReadAllText(file, Encoding.UTF8).Trim(); } catch { return ""; }
    }
    /// <summary>打包时放进 exe 里的一小段文字</summary>
    public static string ReadInside(string name)
    {
        using (var r = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream(name), Encoding.UTF8)) return r.ReadToEnd().Trim();
    }
    public static bool IsVersion(string v) { return Regex.IsMatch(v ?? "", @"^\d+\.\d{2}$"); }
    public static Version ToVersion(string v) { return new Version(v); }

    /// <summary>这个文件夹里现在用的是哪一版;没装过返回空</summary>
    public static string CurrentVersion(string root)
    {
        string v = Read(Path.Combine(root, "current.txt"));
        if (IsVersion(v) && File.Exists(Path.Combine(root, "versions", v, "server", "main.js"))) return v;
        try
        {
            return Directory.GetDirectories(Path.Combine(root, "versions")).Select(Path.GetFileName)
                .Where(n => IsVersion(n) && File.Exists(Path.Combine(root, "versions", n, "server", "main.js"))).OrderByDescending(ToVersion).FirstOrDefault() ?? "";
        }
        catch { return ""; }
    }

    // ---------- 正在运行的后台 ----------
    private static string Ask(int port, string method, string path)
    {
        var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + path);
        req.Proxy = null; req.Method = method; req.Timeout = 3000; req.ReadWriteTimeout = 3000;
        if (method == "POST")
        {
            req.Headers["X-AIQ"] = "1"; req.ContentType = "application/json";
            using (var s = req.GetRequestStream()) s.Write(new byte[] { (byte)'{', (byte)'}' }, 0, 2);
        }
        using (var res = req.GetResponse())
        using (var r = new StreamReader(res.GetResponseStream(), Encoding.UTF8)) return r.ReadToEnd();
    }

    /// <summary>后台在哪个端口;没在运行返回 0</summary>
    private static int FindService()
    {
        int first;
        string fixedPort = Environment.GetEnvironmentVariable("AIQ_PORT");
        var m = Regex.Match(Read(Path.Combine(DataDir, "config.json")), "\"port\"\\s*:\\s*(\\d+)");
        if (!int.TryParse(string.IsNullOrEmpty(fixedPort) ? m.Groups[1].Value : fixedPort, out first)) first = 47831;
        var listening = new HashSet<int>(IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(e => e.Port));
        for (int port = first; port <= first + 10; port++)
        {
            if (!listening.Contains(port)) continue;
            try { if (Ask(port, "GET", "/api/ping").Contains(AppId)) return port; } catch { }
        }
        return 0;
    }

    /// <summary>从这个文件夹里跑起来的后台。1.05 和以前的是自带的 node</summary>
    private static List<Process> ServicesIn(string root)
    {
        return Process.GetProcessesByName("AIQuota").Concat(Process.GetProcessesByName("node")).Where(p =>
        {
            try { return p.MainModule.FileName.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase); } catch { return false; }
        }).ToList();
    }

    /// <summary>请后台正常退出(悬浮窗跟着关)。十秒还没走的,只结束从这个文件夹里跑起来的</summary>
    public static bool StopService(string root)
    {
        int port = FindService();
        if (port != 0) try { Ask(port, "POST", "/api/quit"); } catch { }
        for (int i = 0; i < 100; i++)
        {
            if (ServicesIn(root).Count == 0 && (port == 0 || FindService() != port)) return true;
            Thread.Sleep(100);
        }
        foreach (var p in ServicesIn(root)) try { p.Kill(); p.WaitForExit(3000); } catch { }
        return ServicesIn(root).Count == 0;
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
    /// <summary>快捷方式要在 STA 线程里弄,安装是在后台线程里跑的</summary>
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
        if (error != null) throw new Exception("没能建快捷方式:" + error.Message, error);
    }
    public static void WriteLink(string file, string exe)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file));
        WithLink(delegate(IShellLinkW link)
        {
            link.SetPath(exe);
            link.SetWorkingDirectory(Path.GetDirectoryName(exe));
            link.SetDescription(AppName);
            ((IPersistFile)link).Save(file, true);
        });
    }
    /// <summary>只删指向这个文件夹的那个快捷方式</summary>
    public static void DropLink(string file, string root)
    {
        try
        {
            if (!File.Exists(file)) return;
            string target = "";
            WithLink(delegate(IShellLinkW link)
            {
                ((IPersistFile)link).Load(file, 0);
                var path = new StringBuilder(1024);
                link.GetPath(path, path.Capacity, IntPtr.Zero, 4); // 4:原样给,不去找它还在不在
                target = path.ToString();
            });
            if (target.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) File.Delete(file);
        }
        catch { }
    }

    /// <summary>删掉文件夹。刚退出的程序可能还占着一会儿,多试几次</summary>
    public static bool DeleteDir(string dir)
    {
        for (int i = 0; i < 20; i++)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); return true; }
            catch { Thread.Sleep(250); }
        }
        return !Directory.Exists(dir);
    }
}
