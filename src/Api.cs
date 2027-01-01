// 网页和悬浮窗来要东西时,都到这里
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;

internal sealed class Api : Kit
{
    public const string AppId = "koukoumi-ai-quota";
    private static readonly double Started = Now;
    private static readonly string HostName = Dns.GetHostName(), PagePrint = Place.PagePrint();
    private static readonly string Web = Path.Combine(Place.Root, "web");
    private static readonly JObj Types = O(".html", "text/html", ".js", "text/javascript", ".css", "text/css", ".png", "image/png", ".ico", "image/x-icon", ".svg", "image/svg+xml");
    private readonly Proxy proxy = new Proxy();
    private object nav; // 已经开着的页面靠它切到设置页
    public Server Server;

    // ---------- 回话 ----------
    private static async Task Send(Answer res, int status, byte[] body, string type)
    {
        res.Header("Content-Type", type.StartsWith("image/") ? type : type + "; charset=utf-8");
        res.Header("Cache-Control", "no-store");
        res.Header("X-Content-Type-Options", "nosniff");
        res.Header("Content-Security-Policy", "default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; frame-ancestors 'none'");
        await res.Send(status, body);
    }
    private static Task Send(Answer res, int status, object body) { return Send(res, status, Utf8.GetBytes(Json.Write(body)), "application/json"); }
    private static Task Lost(Answer res, string why = "not found") { return Send(res, 404, O("error", why)); }
    private static Task Done(Answer res) { return Send(res, 200, O("ok", true)); }

    public async Task Handle(Ask req, Answer res)
    {
        string wrong = null;
        try { await Route(req, res); }
        catch (Trouble e) { wrong = e.Message; }
        catch (IOException) { if (res.Sent) throw; wrong = "读写出错"; }
        catch (Exception e) { if (e is ObjectDisposedException) throw; Log.Error(req.Method + " " + req.Path, e); wrong = e.Message; }
        if (wrong != null && !res.Sent) await Send(res, 400, O("error", wrong));
    }

    private async Task Route(Ask req, Answer res)
    {
        // 防 DNS 重绑定:只接受本机地址
        string host = req.Header("host"), port = App.Port.ToString();
        if (host != "127.0.0.1:" + port && host != "localhost:" + port) { await Send(res, 403, O("error", "bad host")); return; }
        if (req.Path.StartsWith("/proxy/"))
        {
            App.Proxying++;
            try { await proxy.Handle(req, res); } finally { App.Proxying--; }
            return;
        }
        if (req.Path.StartsWith("/api/"))
        {
            if (req.Method == "GET") await Look(req, res);
            else if (req.Header("x-aiq") != "1") await Send(res, 403, O("error", "forbidden")); // 写操作必须来自本页面(自定义头让别的网站无法跨域调用)
            else await Act(req, res);
            if (req.Method != "GET") App.Changed();
            return;
        }
        if (req.Path == "/licenses") { await Send(res, 200, Utf8.GetBytes(TryText(Place.Root, "LICENSE") + "\n\n" + TryText(Place.Root, "第三方许可.txt")), "text/plain"); return; }
        string name = req.Path == "/" ? "index.html" : req.Path.Substring(1), file = Path.Combine(Web, name.Replace('/', '\\'));
        if (!Test(@"^(logos/)?[A-Za-z0-9_-]+\.(html|js|css|png|ico|svg)$", name) || !File.Exists(file)) { await Lost(res); return; }
        await Send(res, 200, ReadBytes(file), S(Types, Path.GetExtension(name)));
    }

    // ---------- 看 ----------
    private async Task Look(Ask req, Answer res)
    {
        switch (req.Path)
        {
            case "/api/ping": await Send(res, 200, O("app", AppId, "version", Place.Version)); return;
            case "/api/state":
                if (Num(req.Q("after")) == App.Revision) await App.NextChange(res); // 主页面也这样等着:哪个账号先查完,马上就知道
                if (res.Gone) return;
                await Send(res, 200, O(
                    "rev", App.Revision, "instance", PagePrint, "version", Place.Version, "installed", Place.Install != null, "update", App.Updater.View(), "startedAt", Started, "refresh", App.Quota.Rhythm.View(), "accounts", App.Quota.View(), "providers", Provider.Meta(),
                    "scan", App.Scanner.State(), "settings", Store.Settings, "dataDir", Is(Store.Settings, "maskEmail") ? Store.DataDir.Replace(Store.Home, "~") : Store.DataDir,
                    "proxyBase", "http://127.0.0.1:" + App.Port + "/proxy/", "hostName", HostName, "widget", Widget.State().Put("defaultTitle", Widget.UsualTitle), "autostart", Widget.Autostarts, "nav", nav, "bills", App.Bills.Rev));
                return;
            case "/api/widget":
                Widget.NoteStrip(req.Q("strip") ?? "");
                if (Num(req.Q("after")) == App.Revision) await App.NextChange(res);
                if (res.Gone) return;
                res.Header("X-Rev", Json.Number(App.Revision));
                JObj model = Widget.Model(App.Quota.View());
                var alerts = new JArr(List(model, "alerts").Concat(App.Resets.Alerts()).Concat(App.Updater.Alerts()));
                await Send(res, 200, O("token", leaving ? "bye" : Widget.Token, "autostart", Widget.Autostarts).Put(model).Put("alerts", alerts));
                return;
            case "/api/stats": await Send(res, 200, Stats.Compute(App.Db, Num(req.Q("days")) ?? 30, req.Q("source") ?? "", req.Q("machine") ?? "")); return;
            case "/api/prices": await Send(res, 200, new Prices().Listing(App.Db.All("SELECT model, sum(input+cache_write+cache_read+output) tokens FROM usage GROUP BY model ORDER BY tokens DESC"))); return;
            case "/api/looks": await Send(res, 200, O("skins", new JArr(Skins.All.Select(k => Skins.For(S(k, "id"), Obj(Store.Widget, "clear")))), "brand", Skins.Brand())); return;
            case "/api/found": await Send(res, 200, await Finder.OnThisPc()); return;
            case "/api/details": await Send(res, 200, App.Quota.Details()); return;
            case "/api/history": await Send(res, 200, Quota.History(req.Q("id") ?? "")); return;
            case "/api/export.csv":
                res.Header("Content-Disposition", "attachment; filename=\"ai-token-usage.csv\"");
                await Send(res, 200, Utf8.GetBytes(Stats.Csv(App.Db)), "text/csv");
                return;
            default: await Lost(res); return;
        }
    }

    // ---------- 改 ----------
    private static async Task<JObj> Body(Ask req, long limit = 100000)
    {
        string text = Utf8.GetString(await req.Body(limit));
        if (text == "") return O();
        try { return Json.Read(text) as JObj ?? O(); } catch (FormatException) { throw new Trouble("内容看不懂"); }
    }
    private static void Again(string id, bool manual = false) { Loop.Forget(App.Quota.Refresh(id, manual), "查询"); }

    private async Task Act(Ask req, Answer res)
    {
        string path = req.Path, paper = Part("^/api/accounts/([A-Za-z0-9_-]+)/bill$", path);
        if (path != "/api/quit") App.Touched = Now; // 刚有人在用:更新先等等
        JObj body = await Body(req, paper != "" ? 12000000 : 100000);
        if (paper != "" && req.Method == "POST") // 导入官网下载的账单:{ data: base64, at: 下载时间 }
        {
            JObj account = Store.Account(paper);
            if (account == null || Provider.Of(S(account, "provider")).BillPage == "") { await Lost(res, "这个账号不能导入账单"); return; }
            byte[] data;
            try { data = Convert.FromBase64String(S(body, "data")); } catch (FormatException) { throw new Trouble("这不是 DeepSeek 的账单"); }
            JArr spans = Bill.Save(paper, data, body["at"]);
            App.Bills.Done(paper);
            await Send(res, 200, O("spans", spans));
            return;
        }
        var match = Find("^/api/accounts/([A-Za-z0-9_-]+)(/login)?$", path);
        if (match.Success) { await OnAccount(req.Method, match.Groups[1].Value, match.Groups[2].Success, body, res); return; }
        if (req.Method != "POST") { await Lost(res); return; }
        switch (path)
        {
            case "/api/refresh":
                string one = S(body, "id");
                if (one == "") App.Quota.Rhythm.Restart(Now);
                var ids = one != "" ? new List<string> { one } : Store.Accounts.Where(a => Yes(a["enabled"])).Select(a => S(a, "id")).ToList();
                foreach (string id in ids) if (one == "" && App.Quota.Held(id)) App.Quota.Skip(id); else Again(id, true);
                if (Store.Accounts.Any(a => S(a, "provider") == "codex" && ids.Contains(S(a, "id")))) App.Resets.Check(true);
                await Done(res);
                return;
            case "/api/open":
                string tab = S(body, "tab") == "settings" ? "settings" : "";
                if (tab != "") nav = O("tab", tab, "id", Now);
                if (!(body["window"] is bool) || Is(body, "window")) Tools.OpenAppWindow("http://127.0.0.1:" + App.Port + "/" + (tab != "" ? "#" + tab : ""));
                await Done(res);
                return;
            case "/api/autostart": Widget.SetAutostart(Is(body, "enabled")); await Done(res); return;
            case "/api/found":
                List<string> added = await Finder.Add(List(body, "ids"));
                foreach (string id in added) Again(id);
                await Send(res, 200, O("added", added.Count));
                return;
            case "/api/update":
                if (S(body, "action") == "install") await App.Updater.Install(); else await App.Updater.Check();
                await Send(res, 200, App.Updater.View());
                return;
            case "/api/scan": App.Scanner.Run(); await Done(res); return;
            case "/api/prices": Prices.Set(S(body, "model"), Obj(body, "price")); await Done(res); return;
            case "/api/check": await Send(res, 200, await Accounts.Check(S(body, "provider"), S(body, "id"), Obj(body, "fields"))); return;
            case "/api/accounts":
                string fresh = S(Accounts.Add(S(body, "provider"), S(body, "label"), Obj(body, "fields"), Is(body, "useDefault")), "id");
                Again(fresh);
                await Send(res, 200, O("id", fresh));
                return;
            case "/api/settings": Settle(body); await Done(res); return;
            case "/api/restart": await Restart(); await Done(res); return;
            case "/api/quit":
                // handover:更新时让位。悬浮窗留着不关,数据库收好尾再走
                bool over = Is(body, "handover");
                await Send(res, 200, over ? O("ok", true, "widget", Widget.HandOver()) : O("ok", true));
                Loop.After(over ? 30 : 200, App.Leave);
                return;
            default: await Lost(res); return;
        }
    }

    private async Task OnAccount(string method, string id, bool login, JObj body, Answer res)
    {
        JObj account = Store.Account(id);
        Provider provider = account == null ? null : Provider.Of(S(account, "provider"));
        if (login && method == "POST")
        {
            bool web = provider != null && provider.HasWeb(account);
            if (provider == null || (!provider.Login && !web)) { await Lost(res, "这个账号不需要登录"); return; }
            if (web && !Yes(account["web"])) { account["web"] = true; Store.Save(); }
            Action<double> recheck = seconds => Loop.After(seconds * 1000, () => App.Quota.Recheck(id));
            JObj how = provider.LoginCommand(account);
            if (how == null)
            {
                // 登录窗口一关就去查
                Loop.Forget(provider.OpenLogin(account, () => recheck(web ? 0.5 : 2), S(App.Quota.SnapshotOf(id), "web", "state")), "打开登录窗口");
                recheck(0); // 先把卡片换成“登录窗口还开着”
            }
            else
            {
                Tools.OpenLoginTerminal(id, how);
                foreach (double s in new double[] { 30, 75, 150, 300 }) recheck(s); // 登录过程中每隔一会儿自动重查
                App.Touched = Now + 300e3; // 登完要补查几次,这期间不换版本
            }
            await Done(res);
        }
        else if (login && method == "DELETE") // 关掉可选的网页登录:删掉那份登录,从此不显示它带来的数
        {
            if (account == null || !Yes(account["web"])) { await Lost(res, "这个账号没有网页登录"); return; }
            if (Takoma.WebOpen(id)) throw new Trouble("登录窗口还开着,先关掉它");
            account.Remove("web");
            Store.Save();
            await Takoma.ForgetWeb(id);
            App.Quota.DropWindow(id, "legacy");
            await Done(res);
        }
        else if (!login && method == "PATCH")
        {
            if (Accounts.Update(id, body)) { App.Quota.Forget(id); Again(id); }
            double? spent = IsNumber(body["spent"]) ? Num(body["spent"]) : null;
            if (body.Has("spent") && (body["spent"] == null || spent >= 0))
            {
                App.Quota.SetSpent(id, spent);
                Again(id); // 马上对一次余额,从这一刻往后累计
            }
            await Done(res);
        }
        else if (!login && method == "DELETE") { Accounts.Remove(id); App.Quota.Forget(id); await Done(res); }
        else await Lost(res);
    }

    // ---------- 设置 ----------
    private static string FolderOf(object value, string complaint)
    {
        string dir = Str(value).Trim();
        if (dir == "") return "";
        bool good = false;
        try { good = Test(@"^([A-Za-z]:[\\/]|\\\\)", dir) && Directory.Exists(dir); } catch (ArgumentException) { }
        if (!good) throw new Trouble(complaint);
        return dir;
    }

    private static void Settle(JObj body)
    {
        JObj s = Store.Settings, w = Obj(body, "widget"), set = Store.Widget;
        Action<JObj, JObj, string, string[]> choice = (from, to, key, all) => { if (all.Contains(Get(from, key) as string)) to[key] = from[key]; };
        Action<JObj, JObj, string[]> flags = (from, to, keys) => { foreach (string key in keys) if (Get(from, key) is bool) to[key] = from[key]; };
        Action<JObj, JObj, string, double, double> number = (from, to, key, least, most) => { double? v = Num(from, key); if (v >= least && v <= most) to[key] = v.Value; };
        choice(body, s, "display", new[] { "remaining", "used" });
        choice(body, s, "theme", new[] { "auto", "light", "dark" });
        choice(body, s, "update", new[] { "silent", "ask", "off" });
        flags(body, s, new[] { "notify", "maskEmail", "autoPrices", "codexResets" });
        if (body["welcome"] is bool && !Is(body, "welcome")) s["welcome"] = false;
        number(body, s, "notifyAt", 50, 100);
        number(body, s, "refreshEvery", 5, 240);
        if (Num(body, "refreshEvery") >= 5 && Num(body, "refreshEvery") <= 240) App.Quota.Rhythm.Restart(Now);
        if (S(body, "barPreset") == "blue") s["barColors"] = O();
        if (S(body, "barPreset") == "brand") s["barColors"] = Skins.Brand();
        foreach (var c in Obj(body, "barColors") ?? O()) if (Provider.Of(c.Key) != null && Test("^#[0-9a-f]{6}$", c.Value as string, true)) ((JObj)s["barColors"])[c.Key] = S(c.Value).ToLowerInvariant();
        if (w != null)
        {
            flags(w, set, new[] { "window", "tray", "strip", "topmost" });
            // recall 变大,悬浮窗就归位(主屏幕右下角)。平时它只待在用户拖到的位置
            if (Is(w, "recall")) { set["recall"] = Now; set["window"] = true; }
            choice(w, set, "stripSide", new[] { "left", "right" });
            choice(w, set, "skin", Skins.All.Select(k => S(k, "id")).ToArray());
            if (w["stripSkip"] is JArr) set["stripSkip"] = new JArr(Store.Accounts.Select(a => a["id"]).Where(id => List(w, "stripSkip").Contains(id)));
            if (w["title"] is string) set["title"] = First(Swap(@"\s+", S(w, "title"), " ").Trim(), 24);
            foreach (var c in Obj(w, "clear") ?? O())
            {
                if (!Skins.All.Any(k => S(k, "id") == c.Key)) continue;
                JObj clear = (JObj)set["clear"];
                double? v = Num(c.Value);
                if (c.Value == null) clear.Remove(c.Key); // 恢复这种样式自带的
                else if (v >= 0 && v <= 100) clear[c.Key] = Round(v.Value);
            }
            number(w, set, "zoom", 70, 200);
            set["zoom"] = Round(N(set, "zoom"));
            number(w, set, "opacity", 40, 100);
        }
        if (body["billDir"] is string) { s["billDir"] = FolderOf(body["billDir"], "要填一个已经存在的完整路径"); App.Bills.Check(); }
        if (Obj(body, "proxy") != null)
        {
            flags(Obj(body, "proxy"), Obj(s, "proxy"), new[] { "enabled" });
            if (Yes(Get(body, "proxy", "upstreams"))) Obj(s, "proxy")["upstreams"] = Proxy.CheckUpstreams(Get(body, "proxy", "upstreams"), App.Port);
        }
        JObj sync = Obj(body, "sync");
        if (sync != null)
        {
            string dir = FolderOf(sync["dir"] ?? Get(s, "sync", "dir"), "同步文件夹要填一个已经存在的完整路径");
            if (dir != S(s, "sync", "dir")) Sync.Forget(App.Db);
            s["sync"] = O("dir", dir, "name", Cut(Str(sync["name"] ?? Get(s, "sync", "name")).Trim(), 60));
        }
        Store.Save();
        if (w != null) { if (Widget.Wanted) Widget.Start(); else Widget.Stop(); }
        if (sync != null) App.Scanner.Run();
        if (body.Has("autoPrices")) App.UpdatePrices();
        if (Yes(body["codexResets"])) App.Resets.Check(true);
    }
    /// <summary>前几个字,一个表情算一个</summary>
    private static string First(string text, int count)
    {
        int at = 0;
        for (int n = 0; n < count && at < text.Length; n++) at += char.IsSurrogatePair(text, at) ? 2 : 1;
        return text.Substring(0, at);
    }

    // ---------- 重启 ----------
    private bool restarting, leaving; // leaving:要走了。悬浮窗下次来问时暗号对不上,会自己收拾好退出
    /// <summary>重启:先把新的叫起来候着,起得来才让位;起不来就报错,这边照常运行</summary>
    private async Task Restart()
    {
        if (restarting) return;
        if (App.Updater.Swapping) throw new Trouble("正在换新版,换好会自己重新启动");
        restarting = true;
        Relay next = null;
        string wrong = null;
        try { next = Relay.Launch(Place.Exe, Environment.CurrentDirectory); await next.Ready(); } catch (Exception e) { wrong = e.Message; }
        if (wrong != null)
        {
            restarting = false;
            if (next != null) next.Child.Kill();
            throw new Trouble("没能重启:" + wrong.TrimEnd('。', '.') + "。现在这个还在照常运行");
        }
        Loop.After(50, () => Loop.Forget(Yield(next), "重启")); // 先让页面收到回话
    }
    private async Task Yield(Relay next)
    {
        leaving = true;
        App.Changed();
        await Widget.Leave(3000);
        Server.Close();
        try { await next.Go(O("port", App.Port, "after", System.Diagnostics.Process.GetCurrentProcess().Id)); } finally { App.Leave(); }
    }
}
