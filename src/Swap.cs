// 换版本的“监工”,由旧版启动、独立运行:
//   1. 先把新版叫起来候着(程序坏了在这一步就会露馅,旧版完全不受影响)
//   2. 请旧版让位,备份配置和统计,放行新版
//   3. 新版能正常应答才算换成;否则停掉它,还原备份,把旧版重新叫起来
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Win32;

internal sealed class Swap : Kit
{
    private static readonly string[] Keep = { "config.json", "prices.json", "data.db", "data.db-wal" };
    private static readonly string Backup = Path.Combine(Store.DataDir, "backup-before-update"), LogFile = Path.Combine(Store.DataDir, "update.log");
    private readonly string root, from, to, service;
    private readonly int port, old;
    private readonly HttpClient client = Http.Make(false, false);
    private Swap(JObj job)
    {
        root = S(job, "root"); from = S(job, "from"); to = S(job, "to"); port = (int)N(job, "port"); old = (int)N(job, "pid");
        service = "http://127.0.0.1:" + port;
    }

    public static async Task Run(string job)
    {
        try { File.Delete(LogFile); } catch (IOException) { }
        await new Swap((JObj)Json.Read(job)).Work();
        Environment.Exit(0);
    }

    private static void Say(string text) { try { File.AppendAllText(LogFile, Stamp(Now) + " " + text + "\r\n"); } catch (IOException) { } }

    private async Task<JObj> Ask(string route, JObj body = null)
    {
        using (var ask = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, service + route))
        {
            if (body != null) { ask.Headers.Add("X-AIQ", "1"); ask.Content = new StringContent(Json.Write(body), Utf8, "application/json"); }
            using (var stop = new System.Threading.CancellationTokenSource(5000))
            using (HttpResponseMessage got = await client.SendAsync(ask, stop.Token)) return got.IsSuccessStatusCode ? Json.TryRead(await got.Content.ReadAsStringAsync()) as JObj : null;
        }
    }

    private Relay Launch(string version) { return Relay.Launch(Path.Combine(root, "versions", version, Place.Program), root); }
    private static async Task Stop(Relay one) { one.Child.Kill(); await Loop.Within(one.Child.Exit, 5000); }

    /// <summary>它真的在干活:应答的是这一版,状态和悬浮窗的数据都拼得出来</summary>
    private async Task<bool> Works(Relay one, string version)
    {
        for (double end = Now + (Env("AIQ_UPDATE_EVERY") != "" ? 8e3 : 40e3); Now < end; await Loop.Sleep(40))
        {
            if (one.Child.Gone) throw new Trouble("启动后又退出了");
            try { if (S(await Ask("/api/ping"), "version") == version && await Ask("/api/state") != null && await Ask("/api/widget") != null) return true; }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) { }
        }
        return false;
    }

    private static void BackUp()
    {
        DropDir(Backup, 5);
        Directory.CreateDirectory(Backup);
        foreach (string name in Keep) if (File.Exists(Path.Combine(Store.DataDir, name))) File.Copy(Path.Combine(Store.DataDir, name), Path.Combine(Backup, name), true);
    }
    private static void PutBack()
    {
        foreach (string name in Keep.Concat(new[] { "data.db-shm" }))
        {
            string saved = Path.Combine(Backup, name), file = Path.Combine(Store.DataDir, name);
            if (File.Exists(saved)) File.Copy(saved, file, true);
            else if (name.StartsWith("data.db-")) DropFile(file);
        }
    }
    private void Finish(bool ok, string reason = "")
    {
        Say(ok ? "换成了 " + to : "没换成:" + reason);
        WriteWhole(Updater.ResultFile, Json.Write(O("ok", ok, "version", to, "from", from, "reason", reason, "at", Now)));
    }

    private async Task Work()
    {
        Say(from + " → " + to);
        Relay next = null;
        string wrong = "";
        try { next = Launch(to); await next.Ready(); } catch (Exception e) { wrong = e.Message; }
        if (wrong != "") { if (next != null) await Stop(next); Finish(false, wrong); return; }

        // 旧版让位:交出端口、数据库和悬浮窗
        JObj widget = null;
        try { widget = Obj(await Ask("/api/quit", O("handover", true)), "widget"); } catch (Exception e) { Say("旧版没应答:" + e.Message); }
        if (!await Loop.Until(10e3, () => !Child.Alive(old))) { await Stop(next); Finish(false, "旧版没有退出"); return; }
        double left = Now;
        bool saved = false;
        try
        {
            BackUp();
            saved = true;
            await next.Go(O("port", port, "widget", widget));
            if (!await Works(next, to)) throw new Trouble("启动后一直没有应答");
            Say("空档 " + (Now - left) + " 毫秒");
            WriteWhole(Path.Combine(root, "current.txt"), to);
            Finish(true);
        }
        catch (Exception e) { wrong = e.Message; }
        if (wrong == "") { Tidy(); return; }
        await Stop(next);
        if (saved) PutBack();
        Finish(false, wrong);
        bool back = false;
        try { Relay again = Launch(from); await again.Ready(); await again.Go(O("port", port, "widget", widget)); back = await Works(again, from); } catch (Exception e) { Say(e.Message); }
        Say(back ? "已退回 " + from : "旧版也没能启动");
    }

    private void Tidy()
    {
        // Windows「应用」列表里的版本号也跟着改(没登记过就不管)
        try { using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\KokomiAIQuota" + (Env("AIQ_SETUP_SANDBOX") != "" ? "-test" : ""), true)) if (key != null) key.SetValue("DisplayVersion", to); }
        catch (Exception e) { Say(e.Message); }
        // 只留现在这一版和上一版。删不掉的(还有程序在用)下次再说
        foreach (string name in Names(Path.Combine(root, "versions"))) if (name != to && name != from) DropDir(Path.Combine(root, "versions", name));
    }
}
