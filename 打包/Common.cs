// 启动器和安装程序共用的部分。编译器是 Windows 自带的 csc(C# 5)
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Reflection;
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

    private static List<Process> NodesIn(string root)
    {
        string node = Path.Combine(root, "runtime", "node.exe");
        return Process.GetProcessesByName("node").Where(p =>
        {
            try { return string.Equals(p.MainModule.FileName, node, StringComparison.OrdinalIgnoreCase); } catch { return false; }
        }).ToList();
    }

    /// <summary>请后台正常退出(悬浮窗跟着关)。十秒还没走的,只结束这个文件夹里自带的 node</summary>
    public static bool StopService(string root)
    {
        int port = FindService();
        if (port != 0) try { Ask(port, "POST", "/api/quit"); } catch { }
        for (int i = 0; i < 100; i++)
        {
            if (NodesIn(root).Count == 0 && (port == 0 || FindService() != port)) return true;
            Thread.Sleep(100);
        }
        foreach (var p in NodesIn(root)) try { p.Kill(); p.WaitForExit(3000); } catch { }
        return NodesIn(root).Count == 0;
    }

    // ---------- 快捷方式 ----------
    private static object Call(object o, string name, BindingFlags kind, params object[] args) { return o.GetType().InvokeMember(name, kind, null, o, args); }
    private static object Link(string file)
    {
        object shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        return Call(shell, "CreateShortcut", BindingFlags.InvokeMethod, file);
    }
    public static void WriteLink(string file, string exe)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file));
        object link = Link(file);
        Call(link, "TargetPath", BindingFlags.SetProperty, exe);
        Call(link, "WorkingDirectory", BindingFlags.SetProperty, Path.GetDirectoryName(exe));
        Call(link, "Description", BindingFlags.SetProperty, AppName);
        Call(link, "Save", BindingFlags.InvokeMethod);
    }
    /// <summary>只删指向这个文件夹的那个快捷方式</summary>
    public static void DropLink(string file, string root)
    {
        try
        {
            if (!File.Exists(file)) return;
            string target = (string)Call(Link(file), "TargetPath", BindingFlags.GetProperty);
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
