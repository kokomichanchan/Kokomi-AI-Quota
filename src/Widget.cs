// 桌面悬浮窗、托盘图标和任务栏额度:内容在这里拼好,widget.ps1 只负责画
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

internal sealed class Widget : Kit
{
    public const string PageTitle = "扣扣米 AI 额度表"; // 和 web/index.html 的 <title> 一样:靠它认出已经打开的主页面窗口
    public const string UsualTitle = "扣扣米的能量值"; // 设置里没填标题时用这个
    private const int TipLimit = 127;
    private static readonly JObj Labels = O("open", "打开主界面", "settings", "设置", "refresh", "立即刷新", "show", "显示悬浮窗", "topmost", "悬浮窗置顶", "expand", "全部展开",
        "home", "悬浮窗归位", "up", "上移", "down", "下移", "tray", "托盘图标和提醒", "strip", "任务栏额度", "autostart", "开机自动启动", "restart", "重启整个工具", "quit", "退出整个工具", "alerts", "额度提醒");
    private static readonly string[] Levels = { "ok", "warn", "crit" };
    private static readonly JObj Brand = Skins.Brand();

    // ---------- 图标 ----------
    private static string WebFile(string name) { return Path.Combine(Place.Root, "web", name); }
    private static readonly Dictionary<string, JObj> shapes = new Dictionary<string, JObj>();
    /// <summary>单色 logo 把矢量路径交给悬浮窗自己画(十几个像素大,缩小位图会糊);彩色渐变的还是用图片</summary>
    private static JObj LogoParts(string provider)
    {
        JObj logo = Fmt.Logo(provider), parts;
        if (logo == null) return O("logo", "", "logoPath", "", "logoColor", "");
        string file = Path.Combine(WebFile("logos"), S(logo, "file"));
        if (!file.EndsWith(".svg")) return O("logo", file, "logoPath", "", "logoColor", "");
        if (!shapes.TryGetValue(file, out parts))
        {
            string svg = TryText(file);
            shapes[file] = parts = O("logo", "", "logoPath", Part(" d=\"([^\"]+)\"", svg), "logoColor", Is(logo, "mono") ? "" : Part(" fill=\"(#[0-9a-f]{6})\"", svg, 1, true));
        }
        return parts;
    }
    // 点数类余额数字后面跟的小图标(NovelAI 官网的 Anlas 图),网页那边在 style.css 里用同一个文件
    private static string anlasPath;
    private static string MarkOf(JObj b) { return S(b, "id") != "anlas" ? "" : anlasPath ?? (anlasPath = Part(" d=\"([^\"]+)\"", TryText(WebFile("logos"), "anlas.svg"))); }

    // ---------- 一行一行 ----------
    /// <summary>
    /// 托盘提示:一个账号一行,数字是总额度(周或月),没有这种长周期的才写它仅有的那一项。Windows 最多放 127 个字,
    /// 放不下时先省倍率,再省档位(改用账号原名),还放不下就整个账号地省,不把一行切成半截
    /// </summary>
    private static string Tip(List<JObj> accounts)
    {
        foreach (bool scale in new[] { true, false })
        {
            string all = string.Join("\n", accounts.Select(a => Join(" ", S(a, "title"), S(a, "plan"), scale ? S(a, "scale") : "", S(a, "total"))));
            if (all.Length <= TipLimit) return all;
        }
        var lines = accounts.Select(a => Join(" ", S(a, "name"), S(a, "total"))).ToList();
        string text = string.Join("\n", lines);
        for (int shown = lines.Count - 1; text.Length > TipLimit && shown > 0; shown--) text = string.Join("\n", lines.Take(shown).Concat(new[] { "还有 " + (lines.Count - shown) + " 个账号" }));
        return Cut(text, TipLimit);
    }

    private static string ShortName(JObj w)
    {
        double span = Fmt.Span(w) ?? 0;
        return span >= 20 * DAY ? "本月" : span > DAY ? "本周" : span == DAY ? "每日" : Round(span / HOUR) + " 小时";
    }
    /// <summary>总额度:周或月那一项,优先“全部模型”的</summary>
    private static JObj TotalOf(List<JObj> windows) { var main = Fmt.Leading(windows); return main.FirstOrDefault(w => S(w, "id") == "week") ?? main.FirstOrDefault(w => Fmt.Span(w) > DAY); }
    /// <summary>收起时左右两栏:左边总额度,右边短周期(5 小时 / 每日);凑不齐两种返回 null</summary>
    private static JObj[] PairOf(List<JObj> windows)
    {
        JObj whole = TotalOf(windows), quick = Fmt.Leading(windows).FirstOrDefault(w => Fmt.Span(w) <= DAY);
        return whole != null && quick != null ? new[] { whole, quick } : null;
    }

    private static readonly Dictionary<string, double> hot = new Dictionary<string, double>(); // 报过“快用完”的额度,用来在它恢复时说一声
    private static JArr AlertsFor(IEnumerable<JObj> accounts, double notifyAt, double now)
    {
        var list = new JArr();
        foreach (JObj a in accounts)
            foreach (JObj w in Fmt.Leading(Objs(a, "windows")))
            {
                string id = S(a, "id") + "|" + S(w, "id");
                double resets = N(w, "resetsAt"), used = N(w, "usedPercent"), had;
                bool known = hot.TryGetValue(id, out had);
                // 匀速恢复的额度(fullAt)没有重置时间,按变紧张的那一天算一轮
                double cycle = resets != 0 ? Round(resets / 600e3) : w.Has("fullAt") ? (known ? had : Math.Floor(now / DAY)) : 0;
                if (used >= notifyAt)
                {
                    hot[id] = cycle;
                    list.Add(O("key", "n|" + id + "|" + Json.Number(cycle), "title", S(a, "label") + " 快用完了", "body", S(w, "label") + " 已用 " + Round(used) + "%" + (resets > now ? "," + Fmt.Duration(resets - now) + "后重置" : "")));
                }
                else if (known && used < 50) list.Add(O("key", "r|" + id + "|" + Json.Number(had), "title", S(a, "label") + " 额度恢复了", "body", S(w, "label") + " 现在剩 " + Round(100 - used) + "%"));
            }
        return list;
    }

    private static JObj Line(string label, string value, string level = "ok", string sub = "") { return O("label", label, "value", value, "level", level, "bar", null, "pace", null, "sub", sub); }

    /// <summary>
    /// 展开后的余额账号:余额已经在标题行,这里是一张小表,今天 / 7 天 / 30 天各花了多少钱、多少 token。
    /// 花费按余额的变化算,哪台电脑、哪个程序用的都算在内;还没记到那么久的格子放“—”
    /// </summary>
    private static IEnumerable<object> BalanceRows(List<JObj> balances)
    {
        List<JObj> extra = new List<JObj>(), lines = new List<JObj>();
        bool several = balances.Count(b => Yes(b["track"])) > 1;
        for (int i = 0; i < balances.Count; i++)
        {
            JObj b = balances[i];
            string currency = S(b, "currency");
            if (i > 0) extra.Add(Line(S(b, "label"), Fmt.Money(b["amount"], currency), Fmt.BalanceLevel(b)));
            if (N(b, "granted") > 0) extra.Add(Line("赠送", Fmt.Money(b["granted"], currency)));
            if (b["spend"] == null) continue;
            JObj c = Fmt.SpendCells(b);
            lines.Add(O("label", several ? "花费 " + currency : "花费", "values", A(c["today"], c["week"], c["month"], c["total"])));
        }
        for (int i = 0; i < extra.Count; i += 2) yield return O("pair", new JArr(extra.Skip(i).Take(2)));
        if (lines.Count > 0) yield return O("table", O("corner", "", "head", A("今天", "7 天", "30 天", "总共"), "lines", new JArr(lines)));
    }

    /// <summary>预告的下一次重置:收起、展开都框起来,悬浮窗自己一秒一秒往下数。收不到的号不框</summary>
    private static JObj NewsOf(JObj r, double now)
    {
        JObj next = Obj(r, "next");
        if (next == null || Is(r, "never")) return null;
        return O("name", "预告重置", "when", Fmt.Coming(next, now), "said", S(next, "text") != "" ? "Tibo:" + Fmt.Said(next) : "", "day", "天").Put(Fmt.Count(next) ?? O());
    }
    /// <summary>Codex 展开后最下面:上一次临时重置;收不到的号,预告也写在这里</summary>
    private static IEnumerable<object> ResetRows(JObj r, double now)
    {
        JObj last = Obj(r, "last"), next = Obj(r, "next");
        bool quiet = next != null && Is(r, "never");
        if (quiet) yield return Line("预告重置", Fmt.Coming(next, now), "ok", "前几次这个号都没收到");
        yield return Line(Is(last, "banked") ? "上次送重置券" : "上次临时重置", Fmt.Clock(N(last, "at"), now), "ok", Is(last, "got") ? "这个号收到了" : last["got"] is bool && !quiet ? "这个号没收到" : "");
    }

    /// <summary>
    /// 任务栏上那一条:每个账号一个 logo 加一两个数字,上面本周,下面短周期(5 小时 / 每日);只有一种就写一个。
    /// tip 是鼠标指着这个账号时的说明,那里才写得下每个数字是什么
    /// </summary>
    private static JObj Strip(List<JObj> accounts)
    {
        JObj set = Store.Widget;
        var items = accounts.Where(a => !List(set, "stripSkip").Contains(a["id"])).Select(a =>
        {
            var rows = Objs(a, "rows").ToList();
            var cells = Objs(a, "pair").ToList();
            if (cells.Count == 0 || cells.Any(c => c["bar"] == null)) cells = rows.Where(r => r["bar"] != null && a["bar"] != null && N(r, "bar") == N(a, "bar")).Take(1).ToList();
            string value = S(a, "value");
            double busy = N(a, "activity", "busy"), waiting = N(a, "activity", "waiting");
            var tip = new List<string> { Join(" ", S(a, "title"), S(a, "plan"), S(a, "scale")), Join(" · ", busy > 0 ? busy + " 个会话运行中" : "", waiting > 0 ? waiting + " 个在等你回话" : "") };
            if (cells.Count == 0) tip.Add(Join(" · ", value, S(a, "sub")));
            else
            {
                tip.AddRange(cells.Select(c => Join(" · ", S(c, "label") + " " + S(c, "value"), S(c, "sub"))));
                tip.Add(Join(" · ", rows.Where(r => r.Has("bar") && r["bar"] == null && S(r, "value") != "").Select(r => S(r, "label") + " " + S(r, "value")).ToArray()));
            }
            if (a["news"] != null) tip.Add(S(a, "news", "name") + " " + S(a, "news", "when"));
            tip.Add(S(a, "extra"));
            tip.Add(S(a, "note"));
            if (S(a, "when") != "") tip.Add("上次没查成,这是 " + S(a, "when") + "的数据");
            return O("id", a["id"], "color", a["color"], "logo", a["logo"], "logoPath", a["logoPath"], "logoColor", a["logoColor"],
                "dim", S(a, "when") != "" || S(a, "note") != "", // 数据是旧的或者没有
                "lines", cells.Count > 0 ? new JArr(cells.Select(c => O("text", Round(N(c, "bar")) + "%", "level", c["level"]))) : A(O("text", value == "未登录" || value == "待验证" ? "—" : value, "level", a["level"])), // 余额,或者什么都没有
                "dot", waiting > 0 ? "waiting" : busy > 0 ? "busy" : "", "tip", new JArr(tip.Where(t => t != "")));
        });
        return O("show", Yes(set["strip"]), "side", S(set, "stripSide") == "left" ? "left" : "right", "items", new JArr(items));
    }

    // ---------- 整个内容 ----------
    public static JObj Model(JArr view)
    {
        double now = Now, notifyAt = N(Store.Settings, "notifyAt");
        bool remaining = S(Store.Settings, "display") == "remaining";
        Func<JObj, double> percent = w => remaining ? 100 - N(w, "usedPercent") : N(w, "usedPercent");
        Func<JObj, string> value = w => (remaining ? "剩 " : "用 ") + Round(percent(w)) + "%";
        Func<JObj, string> reset = w => N(w, "fullAt") > now ? Fmt.Duration(N(w, "fullAt") - now) + "后回满" : N(w, "resetsAt") == 0 ? "" : N(w, "resetsAt") <= now ? "等待刷新" : Fmt.Duration(N(w, "resetsAt") - now) + "后重置";
        Func<JObj, JObj> row = w =>
        {
            JObj pace = Fmt.Pace(w, now);
            double elapsed = N(pace, "elapsed");
            return O("label", w["label"], "value", value(w), "level", Fmt.Severity(w, notifyAt), "bar", percent(w), "pace", pace != null ? (object)(remaining ? 100 - elapsed : elapsed) : null, "sub", Join(" · ", S(w, "detail"), reset(w)));
        };
        // 恢复速率:短的接在后面,带张数的另起一行(悬浮窗窄,一行放不下)
        Func<JObj, string> subWithRate = w => Join(S(w, "perDayText") != "" ? "\n" : " · ", S(row(w), "sub"), Fmt.Rate(w));

        var enabled = view.OfType<JObj>().Where(a => Yes(a["enabled"])).ToList();
        var accounts = enabled.Select(a =>
        {
            List<JObj> windows = Objs(a, "windows").ToList(), balances = Objs(a, "balances").ToList();
            JObj tight = Fmt.Tightest(windows, now), head = tight == null ? null : row(tight), balance = balances.FirstOrDefault(), total = TotalOf(windows);
            bool purse = balance != null && Yes(balance["track"]) && windows.Count == 0; // 只有余额的账号:展开后余额仍留在标题行
            JObj[] two = PairOf(windows);
            // 没有长短两种周期、但有 Anlas 的(NovelAI、Takoma):左边额度,右边 Anlas
            JObj anlas = two == null && head != null ? balances.FirstOrDefault(b => S(b, "id") == "anlas") : null;
            JArr pair = two != null ? new JArr(two.Select(w => row(w).Put("label", ShortName(w)))) : anlas == null ? null
                : A(head.Copy().Put("sub", reset(tight)), O("label", anlas["label"], "value", Fmt.Amount(anlas), "mark", MarkOf(anlas), "level", "ok", "bar", null, "pace", null, "sub", ""));
            // 两栏之外还有更紧的一项(比如某个模型单独的周额度),收起时也要看得到
            string extra = two != null && tight != null && !two.Contains(tight) && S(head, "level") != "ok" && two.All(w => N(tight, "usedPercent") > N(w, "usedPercent")) ? S(tight, "label") + " " + value(tight) : "";
            JObj error = Obj(a, "error");
            string code = S(error, "code"), id = S(a, "id"), type = S(a, "provider"), logo = S(a, "logo") != "" ? S(a, "logo") : type;
            bool signedOut = code == "signed_out" || code == "no_key" || code == "bad_key", verify = code == "verify";
            double fetchedAt = N(a, "fetchedAt");
            // 平时只在标题那里说一次多久前刷新的;这一轮没查成的账号,数据比别家旧,单独标出来
            string when = error != null && fetchedAt != 0 ? Fmt.AgoShort(fetchedAt, now) : "";
            string shown = head != null ? S(head, "value") : balance != null ? Fmt.Money(balance["amount"], S(balance, "currency")) : signedOut ? "未登录" : verify ? "待验证" : "—";
            string note = "", age = ""; // age:数据多旧,展开账号才显示
            if (signedOut) note = Is(a, "canLogin") ? "需要重新登录" : "Key 不可用";
            else if (verify) note = "Google 要你验证账号";
            else if (Fmt.Stale(a, now)) age = "数据是 " + Fmt.Ago(fetchedAt, now) + "的";
            else if (error != null && fetchedAt == 0) note = S(error, "message");
            JObj boost = Obj(a, "boost"), resets = Obj(a, "resets");
            var rows = new JArr(windows.Select(w => row(w).Put("sub", subWithRate(w))));
            if (purse) rows.AddRange(BalanceRows(balances));
            else rows.AddRange(balances.Select(b => O("label", b["label"], "value", Fmt.Amount(b), "mark", MarkOf(b), "level", Fmt.BalanceLevel(b), "bar", null, "pace", null, "sub", S(b, "detail") != "" ? S(b, "detail") : Fmt.SpendText(b))));
            if (boost != null) rows.Add(Line(Fmt.Boost(boost) + "额度", "还有 " + Fmt.Duration(N(boost, "to") - now)));
            if (resets != null) rows.AddRange(ResetRows(resets, now));
            return O("id", id, "name", a["label"], "title", Fmt.Title(S(a, "label"), S(a, "plan"), S(a, "scale")),
                "color", S(Brand, logo) != "" ? S(Brand, logo) : "#f2a600",
                "barColor", S(Store.Settings, "barColors", type), // 空 = 跟皮肤(默认蓝)
                "plan", S(a, "plan"), "scale", S(a, "scale"), "boost", boost != null ? Fmt.Boost(boost) : "").Put(LogoParts(logo)).Put(O(
                "value", shown, "total", total != null ? value(total) : shown, // 托盘提示里写的
                "openValue", purse ? shown : "",
                "level", head != null ? S(head, "level") : signedOut || verify ? "warn" : balance != null ? Fmt.BalanceLevel(balance) : "ok",
                "bar", Get(head, "bar"), "pace", Get(head, "pace"),
                "sub", head != null ? Join(" · ", S(head, "label"), S(head, "sub")) : balance == null ? "" : Yes(balance["track"]) ? Fmt.SpendText(balance) : S(balance, "label"),
                "pair", pair, "aside", anlas != null ? S(tight, "detail") : "", // 收起时放在名字那一行的右边:约多少张
                "extra", extra, "news", NewsOf(resets, now), "activity", a["activity"], "note", note, "age", when != "" ? "" : age, "when", when, "at", a["fetchedAt"], "flop", a["flop"],
                "flopOver", Is(a, "loading") || error == null, // 又在查了,或者已经查成功:提醒不用等满十秒
                "rows", rows));
        }).ToList();
        // 取查成了的里面最早的一个:单独刷新某一家,不会让整块都显得刚刷新过
        double lastAt = enabled.Where(a => a["error"] == null && N(a, "fetchedAt") != 0).Select(a => N(a, "fetchedAt")).DefaultIfEmpty(0).Min();
        JObj set = Store.Widget;
        return O("title", S(set, "title") != "" ? S(set, "title") : UsualTitle, "when", lastAt != 0 ? Fmt.AgoShort(lastAt, now) : "", // 上次统一刷新,放在标题右边
            "pageTitle", PageTitle, "theme", Store.Settings["theme"], "window", set["window"], "tray", set["tray"], "recall", set["recall"], "topmost", set["topmost"], "opacity", set["opacity"], "zoom", set["zoom"],
            "skin", Skins.For(S(set, "skin"), Obj(set, "clear")), "labels", Labels, "busy", enabled.Any(a => Is(a, "loading")),
            "level", Levels[accounts.Select(a => Math.Max(0, Array.IndexOf(Levels, S(a, "level")))).DefaultIfEmpty(0).Max()],
            "tooltip", Tip(accounts), "strip", Strip(accounts), "accounts", new JArr(accounts), "alerts", Yes(Store.Settings["notify"]) ? AlertsFor(enabled, notifyAt, now) : A());
    }

    // ---------- 进程 ----------
    /// <summary>每次启动后台换一个:旧的悬浮窗发现对不上就自己退出,换成新版本</summary>
    public static string Token = RandomHex(4);
    /// <summary>悬浮窗、托盘图标和任务栏额度在同一个进程里,有一个开着就要跑</summary>
    public static bool Wanted { get { return Yes(Store.Widget["window"]) || Yes(Store.Widget["tray"]) || Yes(Store.Widget["strip"]); } }

    private static int process; // 进程号;没开是 0
    private static string lastError = "", strip = "off";
    /// <summary>任务栏那一条现在怎么样,悬浮窗进程每次来取数据时带上:shown 显示着,full 放不下先藏起来,error 嵌不进去</summary>
    public static void NoteStrip(string state) { if (new[] { "off", "wait", "shown", "full", "error" }.Contains(state)) strip = state; }
    public static bool Running { get { return process != 0; } }
    public static JObj State() { return O("supported", true, "running", Running, "error", lastError, "strip", Running ? strip : "off"); }

    public static void Start()
    {
        if (process != 0 || Env("AIQ_NO_WIDGET") != "") return;
        lastError = "";
        string complaints = Path.Combine(Store.DataDir, "widget-error.log");
        string[] args = { "-NoProfile", "-NoLogo", "-STA", "-ExecutionPolicy", "RemoteSigned", "-File", Path.Combine(Place.Root, "server", "widget.ps1"),
            "-Port", App.Port.ToString(), "-DataDir", Store.DataDir, "-IconPath", WebFile("icon.png"), "-Token", Token };
        try
        {
            Child child = Child.Start(Tools.PowerShell, string.Join(" ", new[] { Tools.PowerShell }.Concat(args).Select(Child.Quote)), Tools.CleanEnv(), Store.DataDir, hidden: true, errors: complaints);
            process = child.Id;
            Loop.Forget(Watch(child, complaints), "悬浮窗");
        }
        catch (Exception e) { lastError = "悬浮窗启动失败(" + e.Message + ")"; Log.Write(lastError); }
    }
    private static async Task Watch(Child child, string complaints)
    {
        int code = await child.Exit;
        if (process != child.Id) return; // 是我们自己关的
        process = 0;
        if (code == 0) return;
        lastError = "悬浮窗启动失败(代码 " + code + ")";
        Log.Write(lastError + " " + Tail(TryText(complaints), 2000));
    }

    public static void Stop()
    {
        int id = process;
        process = 0;
        if (id != 0) try { using (var p = System.Diagnostics.Process.GetProcessById(id)) p.Kill(); } catch { }
    }
    /// <summary>重启前等悬浮窗自己收拾好退出(直接结束它,任务栏会留下一个假的托盘图标);卡住了没反应就结束它</summary>
    public static async Task Leave(double ms) { int id = process; if (id != 0) await Loop.Until(ms, () => !Child.Alive(id), 30); Stop(); }

    /// <summary>更新前交出悬浮窗:让它继续开着,把进程号和暗号告诉新版</summary>
    public static JObj HandOver()
    {
        JObj given = process == 0 ? null : O("pid", process, "token", Token, "print", Place.WidgetPrint(Place.Root));
        process = 0;
        return given;
    }
    /// <summary>更新后接手旧版留下的悬浮窗。悬浮窗的程序也变了就不接,旧的发现暗号对不上会自己退出,再开新的</summary>
    public static void Adopt(JObj given)
    {
        int id = (int)N(given, "pid");
        if (given == null || S(given, "print") != Place.WidgetPrint(Place.Root) || !Child.Alive(id)) return;
        Token = S(given, "token");
        process = id;
        System.Threading.Timer watch = null;
        watch = Loop.Every(3000, () => // 不是自己开的:认准进程号,隔几秒看一眼还在不在
        {
            if (process == id && Child.Alive(id)) return;
            Loop.Clear(watch);
            if (process == id) process = 0;
        });
    }

    // ---------- 开机自启 ----------
    private static string Home { get { return Place.Install ?? Place.Root; } } // 安装版更新后文件夹会换,启动项认的是外面那一层
    private static string Target { get { return Place.Install != null ? Path.Combine(Place.Install, Place.Launcher) : Place.Exe; } }
    private static string Shortcut { get { return Path.Combine(Env("AIQ_STARTUP_DIR") != "" ? Env("AIQ_STARTUP_DIR") : Path.Combine(Store.Roaming, @"Microsoft\Windows\Start Menu\Programs\Startup"), "扣扣米AI额度表(开机自启).lnk"); } }
    public static bool Autostarts { get { return File.Exists(Shortcut); } }

    public static void SetAutostart(bool on)
    {
        if (!on) File.Delete(Shortcut);
        else
        {
            try { Desk.WriteLink(Shortcut, Target, "--background", Home); } catch (Trouble e) { throw new Trouble("没能创建开机启动项:" + e.Message); }
        }
        Store.Settings["autostart"] = on;
        Store.Settings["autostartFor"] = on ? Home : "";
        Store.Save();
    }
    /// <summary>启动时让开机启动项和设置对上。用户手动删掉过就当是关了,不自己建回来</summary>
    public static void SyncAutostart()
    {
        if (!Yes(Store.Settings["autostart"])) return;
        bool mine = S(Store.Settings, "autostartFor") == Home;
        if (mine && !Autostarts) SetAutostart(false);
        else if (!mine || !Desk.LinkTarget(Shortcut).Equals(Target, StringComparison.OrdinalIgnoreCase)) SetAutostart(true); // 文件夹挪了,或者还是旧版建的
    }
}
