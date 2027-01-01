// 后台程序入口。只监听 127.0.0.1。
//   AIQuota.exe                      启动后台(已经在运行就什么都不做)
//   AIQuota.exe --open               启动后台并打开主页面
//   AIQuota.exe --swap <json>        换新版(Swap.cs)
//   AIQuota.exe --watch-signin <pid> 看着一个登录窗口,登好了替用户关掉(SignedIn.cs)
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

internal sealed class Program : Kit
{
    private static JObj given; // 更新和重启时,上一个后台交过来的东西
    private static bool open;

    private static int Main(string[] args)
    {
        int watch = Array.IndexOf(args, "--watch-signin"), swap = Array.IndexOf(args, "--swap");
        if (watch >= 0) { SignedIn.Watch(int.Parse(args[watch + 1]), args.Contains("--switch")); return 0; }
        AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Write("意外退出 " + e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (s, e) => { Log.Error("没人接的错误", e.Exception); e.SetObserved(); };
        Http.Start();
        if (swap >= 0) { Loop.Run(() => global::Swap.Run(args[swap + 1])); return 0; }
        AppDomain.CurrentDomain.ProcessExit += (s, e) => Widget.Stop(); // 退出时把悬浮窗带走;更新时已经交给新版的不算
        open = args.Contains("--open");
        given = Relay.TakeOver(); // 更新和重启时,先到这里候着,等旧的让位
        Loop.Run(Start);
        return 0;
    }

    private static async Task Start()
    {
        int fixedPort = (int)N(Env("AIQ_PORT"));
        Store.EnsureDirs();
        Store.Load();
        App.Port = (int)N(Or(Get(given, "port"), fixedPort, Store.Settings["port"]));

        // 先占端口,占到了再碰数据库:多开一个不会留下什么
        var api = new Api();
        Task ready = null;
        var starting = new TaskCompletionSource<bool>();
        ready = starting.Task;
        api.Server = new Server(async (req, res) => { await ready; await api.Handle(req, res); });
        for (int tries = 0; !api.Server.Listen(App.Port); tries++)
        {
            if (await AlreadyRunning())
            {
                if (open) await OpenMain();
                Environment.Exit(0);
            }
            if (tries >= 10) throw new Trouble("端口都被占着,启动不了");
            App.Port++;
        }

        App.Db = Store.OpenDb();
        Prices.Start();
        if (Store.FirstRun) Store.Settings["welcome"] = true;
        bool named = S(Store.Settings, "machineId") != "";
        if (!named) Store.Settings["machineId"] = RandomHex(4);
        if (Store.FirstRun || !named) Store.Save();
        App.Quota = new Quota();
        App.Scanner = new Scanner();
        App.Activity = new Activity();
        App.Bills = new Inbox();
        App.Updater = new Updater();
        App.Resets = new Resets();
        starting.SetResult(true);
        Log.Write("扣扣米 AI 额度表 " + Place.Version + " http://127.0.0.1:" + App.Port + "/");

        App.Quota.Tick();
        Loop.Every(15e3, App.Quota.Tick);
        App.Scanner.Run();
        Loop.Every(5 * MINUTE, App.Scanner.Run);
        App.Bills.Start();
        App.Resets.Start();
        App.UpdatePrices();
        Loop.Every(6 * HOUR, App.UpdatePrices);
        // 上次退出时网页登录窗口还开着:等它关了就去读,不用等到下一轮刷新
        foreach (JObj a in Store.Accounts.Where(a => Yes(a["enabled"]) && Yes(a["web"]) && S(App.Quota.SnapshotOf(S(a, "id")), "web", "state") == "open"))
        {
            string id = S(a, "id");
            Loop.Forget(Takoma.ResumeWeb(a, () => Loop.Forget(App.Quota.Refresh(id, true), "查询")), "登录窗口");
        }
        Widget.Adopt(Obj(given, "widget"));
        Loop.Forget(ShowWidget(), "悬浮窗");
        App.Updater.Start();
        if (Store.FirstRun) Loop.Forget(Finder.Discover(), "自动找账号");
        try { Widget.SyncAutostart(); } catch (Exception e) { Log.Error("开机启动项", e); }
        if (open) Loop.Forget(OpenMain(), "打开主页面");
        if (Place.Install != null) Loop.After(5000, () => Install.Tidy(10));
    }

    /// <summary>已经下载好的新版,趁悬浮窗还没出来先换上</summary>
    private static async Task ShowWidget() { if (!await App.Updater.AtStart() && Widget.Wanted) Widget.Start(); }

    private static string Url { get { return "http://127.0.0.1:" + App.Port + "/"; } }
    /// <summary>启动时要打开主页面:已经有窗口就用它,没有才新开</summary>
    private static async Task OpenMain() { if (!await Task.Run(() => Desk.Focus(Widget.PageTitle))) Tools.OpenAppWindow(Url); }
    private static async Task<bool> AlreadyRunning()
    {
        try { return S((await Http.Ask(Url + "api/ping", 1500)).Json, "app") == Api.AppId; } catch (Trouble) { return false; }
    }
}

/// <summary>安装版的文件夹:从旧版更新过来后,换上新的启动器,收走不再用的东西</summary>
internal sealed class Install : Kit
{
    public static void Tidy(int tries)
    {
        Action again = () => { if (tries > 0) Loop.After(3 * MINUTE, () => Tidy(tries - 1)); };
        try
        {
            string mine = Path.Combine(Place.Root, "launcher.exe"), outside = Path.Combine(Place.Install, Place.Launcher);
            if (TryText(Place.CurrentFile).Trim() != Place.Version || !File.Exists(mine)) { again(); return; } // 还没算换成
            if (!File.Exists(outside) || Sha256(ReadBytes(mine)) != Sha256(ReadBytes(outside))) WriteWhole(outside, ReadBytes(mine));
            // 旧版自带的运行环境,和只能靠它跑的那几版。现在还有程序占着的话,下次启动再收
            string runtime = Path.Combine(Place.Install, "runtime");
            if (!Directory.Exists(runtime)) return;
            foreach (string version in Names(Place.Versions)) if (version != Place.Version && !File.Exists(Path.Combine(Place.Versions, version, Place.Program))) DropDir(Path.Combine(Place.Versions, version));
            if (!DropDir(runtime, 3)) again();
        }
        catch (Exception e) { Log.Error("整理安装文件夹", e); again(); }
    }
}
