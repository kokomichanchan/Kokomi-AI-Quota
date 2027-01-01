// 这一份程序是哪一版、装在哪里。
// 安装版的文件夹:
//   扣扣米AI额度表.exe    启动器
//   current.txt           现在用哪一版
//   versions\1.00\        一版程序一个文件夹,更新就是在旁边再放一个
// 直接拿源码运行的没有 versions 这一层,只提示有新版,不会自己去改文件。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;

internal sealed class Place : Kit
{
    public static readonly string Exe = Assembly.GetExecutingAssembly().Location;
    public static readonly string Root = Path.GetDirectoryName(Exe);
    public static readonly string Version = ReadText(Path.Combine(Root, "version.txt")).Trim();
    public const string Launcher = "扣扣米AI额度表.exe";
    public const string Program = "AIQuota.exe"; // 后台程序在每一版文件夹里的名字

    /// <summary>安装在哪个文件夹;直接拿源码运行的是 null</summary>
    public static readonly string Install = FindInstall();
    public static string CurrentFile { get { return Path.Combine(Install, "current.txt"); } }
    public static string Versions { get { return Path.Combine(Install, "versions"); } }

    private static string FindInstall()
    {
        string versions = Path.GetDirectoryName(Root), home = versions == null ? null : Path.GetDirectoryName(versions);
        return home != null && Path.GetFileName(versions) == "versions" && File.Exists(Path.Combine(home, "current.txt")) ? home : null;
    }

    /// <summary>比较「1.09」和「1.10」这样的版本号:a 新返回正数,一样返回 0</summary>
    public static int Compare(string a, string b)
    {
        double[] x = a.Split('.').Select(p => N(p)).ToArray(), y = b.Split('.').Select(p => N(p)).ToArray();
        for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            double one = i < x.Length ? x[i] : 0, two = i < y.Length ? y[i] : 0;
            if (one != two) return one > two ? 1 : -1;
        }
        return 0;
    }

    private static string Print(IEnumerable<string> files)
    {
        using (var sum = SHA1.Create())
        {
            foreach (string file in files)
            {
                byte[] name = Utf8.GetBytes(Path.GetFileName(file) + "\0"), data = ReadBytes(file);
                sum.TransformBlock(name, 0, name.Length, null, 0);
                sum.TransformBlock(data, 0, data.Length, null, 0);
            }
            sum.TransformFinalBlock(new byte[0], 0, 0);
            return Cut(Hex(sum.Hash), 12);
        }
    }
    private static IEnumerable<string> FilesIn(string dir, string name) { return Names(dir).Where(f => Test(name, f)).Select(f => Path.Combine(dir, f)); }

    /// <summary>悬浮窗用到的文件的指纹:新旧两版一样,更新时悬浮窗就不用重开</summary>
    public static string WidgetPrint(string root)
    {
        return Print(new[] { "widget.ps1", "strip.ps1", "window.ps1" }.Select(f => Path.Combine(root, "server", f)).Concat(FilesIn(Path.Combine(root, "web"), @"^icon.*\.png$")));
    }
    /// <summary>网页文件的指纹:变了,已经打开的页面才需要重新载入</summary>
    public static string PagePrint() { return Print(FilesIn(Path.Combine(Root, "web"), @"\.(js|css|html)$")); }
}
