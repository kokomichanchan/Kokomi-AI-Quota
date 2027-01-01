// 找官方命令行工具、运行它们、打开登录终端和网页窗口
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

internal sealed class Ran { public int Code; public string Out = "", Err = ""; public bool TimedOut; }

internal sealed class Tools : Kit
{
    public static string Cmd { get { return Env("ComSpec") != "" ? Env("ComSpec") : Path.Combine(Environment.SystemDirectory, "cmd.exe"); } }
    public static readonly string PowerShell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");

    /// <summary>自己的环境变量。pass:哪些留下</summary>
    private static Dictionary<string, string> EnvWhere(Func<string, bool> pass)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry e in Environment.GetEnvironmentVariables()) if (pass((string)e.Key)) env[(string)e.Key] = (string)e.Value;
        return env;
    }
    /// <summary>子进程环境:去掉 CLAUDE* / ANTHROPIC*,避免继承外层会话或中转地址</summary>
    public static Dictionary<string, string> CleanEnv(params string[] extra)
    {
        // PSModulePath:从新版 PowerShell 里启动时带着它的模块路径,Windows 自带的 PowerShell 会因此连基本命令都找不到
        var env = EnvWhere(k => !Test("^(CLAUDE|ANTHROPIC|PSModulePath$)", k, true));
        for (int i = 0; i < extra.Length; i += 2) env[extra[i]] = extra[i + 1];
        return env;
    }
    /// <summary>给 Windows 自带的 PowerShell 用的环境</summary>
    public static Dictionary<string, string> ShellEnv() { return EnvWhere(k => !k.Equals("PSModulePath", StringComparison.OrdinalIgnoreCase)); }

    private static string FromPath(string name)
    {
        string[] dirs = Env("PATH").Split(';').Select(d => d.Trim().Trim('"')).Where(d => d != "").ToArray();
        foreach (string ext in new[] { ".exe", ".cmd", ".bat" })
            foreach (string dir in dirs)
                try { string file = Path.Combine(dir, name + ext); if (File.Exists(file)) return file; } catch (ArgumentException) { }
        return null;
    }

    private static string NewestCodex()
    {
        string root = Path.Combine(Store.LocalData, "OpenAI", "Codex", "bin");
        return Names(root).Select(d => Path.Combine(root, d, "codex.exe")).Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
    }

    /// <summary>找 claude / codex / agy 命令;设置里写了位置的用设置的。没有返回 null</summary>
    public static string FindBinary(string name)
    {
        string chosen = S(Store.Settings, "binaries", name);
        if (IsFile(chosen)) return chosen;
        string[] usual = name == "claude" ? new[] { Path.Combine(Store.Home, ".local", "bin", "claude.exe"), Path.Combine(Store.Roaming, "npm", "claude.cmd") }
            : name == "codex" ? new[] { Path.Combine(Store.Roaming, "npm", "codex.cmd") } : new[] { Path.Combine(Store.LocalData, "agy", "bin", "agy.exe") };
        return (name == "codex" ? NewestCodex() : null) ?? FromPath(name) ?? usual.FirstOrDefault(File.Exists);
    }

    private static string CmdQuote(string s) { return Test("[\\s\"&|<>^()]", s) ? "\"" + s.Replace("\"", "\"\"") + "\"" : s; }

    /// <summary>不显示窗口地运行一个命令行工具(.cmd / .bat 经过 cmd)</summary>
    public static Child Spawn(string bin, string[] args, Dictionary<string, string> env, string dir, bool input = false)
    {
        try
        {
            if (Test(@"\.(cmd|bat)$", bin, true)) return Child.Start(Cmd, "cmd.exe /d /s /c \"" + string.Join(" ", new[] { bin }.Concat(args).Select(CmdQuote)) + "\"", env, dir, true, input, true);
            return Child.Start(bin, string.Join(" ", new[] { "\"" + bin + "\"" }.Concat(args.Select(Child.Quote))), env, dir, true, input, true);
        }
        catch (Win32Exception e) { throw new Trouble("unavailable", "无法启动 " + Path.GetFileNameWithoutExtension(bin) + ":" + e.Message); }
    }

    private static async Task<string> ReadAll(Stream s)
    {
        var all = new MemoryStream();
        try { await s.CopyToAsync(all); } catch (IOException) { } catch (ObjectDisposedException) { }
        return Utf8.GetString(all.ToArray());
    }

    /// <summary>运行到结束,拿回它说的话</summary>
    public static async Task<Ran> Run(string bin, string[] args, Dictionary<string, string> env, string dir, double timeoutMs = 60000, string say = null)
    {
        var ran = new Ran();
        Child child;
        try { child = Spawn(bin, args, env, dir, say != null); } catch (Trouble e) { ran.Code = -1; ran.Err = e.Message; return ran; }
        if (say != null)
        {
            byte[] words = Utf8.GetBytes(say);
            try { child.In.Write(words, 0, words.Length); } catch (IOException) { } // 它没听完就退了
            try { child.In.Dispose(); } catch (IOException) { }
        }
        Task<string> said = ReadAll(child.Out), wrong = ReadAll(child.Err);
        Task all = Task.WhenAll(said, wrong, child.Exit);
        if (!await Loop.Within(all, timeoutMs))
        {
            ran.TimedOut = true;
            child.KillTree();
            if (!await Loop.Within(all, 3000)) child.CloseStreams(); // 还有别的程序攥着它的输出
        }
        if (said.IsCompleted) ran.Out = said.Result;
        if (wrong.IsCompleted) ran.Err = wrong.Result;
        ran.Code = child.Exit.IsCompleted ? child.Exit.Result : -1;
        if (!ran.TimedOut) child.CloseStreams();
        return ran;
    }

    // 单引号字符串转义(PowerShell 把弯引号也当引号)
    private static string Ps(string s) { return "'" + Swap("['\u2018\u2019\u201a\u201b]", s, "$0$0") + "'"; }

    /// <summary>打开一个可见的终端窗口跑登录命令(登录必须由用户本人完成)。how:{ title, bin, args, env, tips }</summary>
    public static void OpenLoginTerminal(string id, JObj how)
    {
        // 用 .ps1 而不是 .cmd:批处理在 UTF-8 代码页下解析中文会错位
        string file = Path.Combine(Store.DataDir, "login-" + Swap(@"[^A-Za-z0-9_-]", id, "") + ".ps1");
        var lines = new List<string> {
            "$Host.UI.RawUI.WindowTitle = " + Ps(S(how, "title")),
            "Get-ChildItem env: | Where-Object { $_.Name -match '^(CLAUDE|ANTHROPIC)' } | ForEach-Object { Remove-Item -LiteralPath \"env:$($_.Name)\" -ErrorAction SilentlyContinue }",
        };
        lines.AddRange((Obj(how, "env") ?? O()).Select(e => "$env:" + e.Key + " = " + Ps(Str(e.Value))));
        lines.Add("Write-Host ''");
        lines.AddRange(List(how, "tips").Select(t => "Write-Host " + Ps("  " + t)));
        lines.Add("Write-Host ''");
        lines.Add("& " + Ps(S(how, "bin")) + " " + string.Join(" ", List(how, "args").Select(a => Ps(Str(a)))));
        lines.Add("Write-Host ''");
        lines.Add("Read-Host " + Ps("  完成后按回车关闭这个窗口,回到额度表点「刷新」") + " | Out-Null");
        File.WriteAllText(file, string.Join("\r\n", lines) + "\r\n", new UTF8Encoding(true));
        Child.Start(Cmd, "cmd.exe /d /s /c \"start \"\" powershell -NoProfile -ExecutionPolicy Bypass -File \"" + file + "\"\"", ShellEnv(), null, true);
    }

    /// <summary>用独立窗口打开主页面;没有 Edge 和 Chrome 就用默认浏览器</summary>
    public static void OpenAppWindow(string url)
    {
        string[] places = { Env("ProgramFiles(x86)"), Env("ProgramFiles"), Env("ProgramFiles") };
        string[] files = { @"Microsoft\Edge\Application\msedge.exe", @"Microsoft\Edge\Application\msedge.exe", @"Google\Chrome\Application\chrome.exe" };
        string browser = places.Select((p, i) => p == "" ? "" : Path.Combine(p, files[i])).FirstOrDefault(IsFile);
        if (browser != null) Child.Start(browser, "\"" + browser + "\" --app=" + url + " --window-size=1200,860");
        else OpenUrl(url);
    }

    /// <summary>用默认浏览器打开</summary>
    public static void OpenUrl(string url) { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
}
