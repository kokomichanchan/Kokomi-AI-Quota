// Gemini App(网页版和桌面版共用的额度,和反重力分开):没有官方接口。
// 做法是在单独一份浏览器配置里由用户自己登录,之后打开官方用量页,看页面自己拿到了什么。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

internal sealed class Gemini : Provider
{
    public Gemini()
    {
        Type = "gemini"; Name = "Gemini"; Login = true; Isolated = true;
        Fields = A(O("key", "configDir", "label", "浏览器配置目录"));
    }

    private static string PageUrl { get { return Env("AIQ_GEMINI_URL") != "" ? Env("AIQ_GEMINI_URL") : "https://gemini.google.com/usage"; } }
    private static string ProfileOf(JObj account) { return Path.Combine(DirOf(account), "edge"); }

    private static JObj Window(string kind, double used, double? resetsAt)
    {
        return (kind == "week" ? O("id", "week", "label", "本周", "periodMs", 7 * DAY) : O("id", "five_hour", "label", "当前用量 · 5 小时", "periodMs", 5 * HOUR))
            .Put("usedPercent", ClampPct(used)).Put("resetsAt", resetsAt == null || resetsAt == 0 ? null : resetsAt);
    }
    private static JArr Sorted(IEnumerable<JObj> windows) { return new JArr(windows.OrderBy(w => N(w, "periodMs"))); }

    /// <summary>带用量数据的请求:页面本身(数据直接嵌在里面),以及它之后可能发的两种查询</summary>
    private static bool Wanted(Uri url)
    {
        return url.AbsolutePath.EndsWith("/usage") || url.AbsolutePath.EndsWith("/executeQuery") || (url.AbsolutePath.EndsWith("/batchexecute") && Browser.QueryOf(url, "rpcids").Split(',').Contains("qpEbW"));
    }

    private static List<object> FindAll(object node, string key, List<object> found = null)
    {
        found = found ?? new List<object>();
        var o = node as JObj;
        if (o != null && o.Has(key)) found.Add(o[key]);
        foreach (object child in o != null ? o.Values : (IEnumerable<object>)(node as JArr ?? Nothing)) FindAll(child, key, found);
        return found;
    }

    // GraphQL 写法:…getUsageInfo.pools[{ poolType, percentageUsed: 0~1, gxu.windowRefreshesAt }]
    private static JObj FromQuery(object json)
    {
        // 页面里可能有好几份:有的只带剩余点数、没有百分比,读错那份会显示成“没用过”
        var found = FindAll(json, "getUsageInfo").OfType<JObj>().ToList();
        JObj info = found.FirstOrDefault(i => Objs(i, "pools").Any(p => p.Has("percentageUsed") || Yes(p["gxu"]))) ?? found.FirstOrDefault();
        if (info == null) return FindAll(json, "viewer").Contains(null) ? O("signedOut", true) : null;
        var windows = new List<JObj>();
        foreach (JObj pool in Objs(info, "pools"))
        {
            string type = S(pool, "poolType"), kind = type == "GXU_FIVE_HOURLY" ? "five_hour" : type == "GXU_WEEKLY" ? "week" : "";
            double? used = Num(pool["percentageUsed"] ?? 0.0); // 一点没用时接口会省略这个字段
            if (kind != "" && used != null) windows.Add(Window(kind, used.Value * 100, When(Get(pool, "gxu", "windowRefreshesAt"))));
        }
        if (windows.Count == 0) return null;
        // 档位代号取自 Gemini 网页自己的代码:NEON 是低一档的 Ultra,HELIUM 是 Plus;倍率是官方写的“AI Pro 的几倍”
        string plan = null, scale = null;
        switch (S(info, "subscriptionTier"))
        {
            case "TIER0": plan = "Free"; break;
            case "TIER_HELIUM": plan = "Plus"; break;
            case "TIER1": plan = "Pro"; break;
            case "TIER_NEON": plan = "Ultra"; scale = "5x"; break;
            case "TIER2": plan = "Ultra"; scale = "20x"; break;
        }
        return O("windows", Sorted(windows), "plan", plan, "scale", scale);
    }

    // batchexecute 写法:每行 [[_, 类型, _], 单位, 已用百分比, [重置时间秒], …],类型 2 是按算力算的那两条
    private static JObj FromRpc(string text, double now)
    {
        foreach (string line in text.Split('\n'))
        {
            if (!line.StartsWith("[")) continue;
            foreach (object frame in Json.TryRead(line) as JArr ?? Nothing)
            {
                if (S(frame, 0) != "wrb.fr" || S(frame, 1) != "qpEbW" || !(Get(frame, 2) is string)) continue;
                var meters = List(Json.TryRead(S(frame, 2)), 0).Where(r => N(r, 0, 1) == 2 && Num(Get(r, 2)) != null)
                    .Select(r => new { Used = N(r, 2), Resets = N(r, 3, 0) * 1000 }).OrderBy(m => m.Resets == 0 ? double.PositiveInfinity : m.Resets).ToList();
                if (meters.Count == 0) continue;
                string[] kinds = meters.Count > 1 ? new[] { "five_hour", "week" } : new[] { meters[0].Resets - now <= 6 * HOUR ? "five_hour" : "week" };
                return O("windows", Sorted(kinds.Select((kind, i) => Window(kind, meters[i].Used, meters[i].Resets))), "plan", null);
            }
        }
        return null;
    }

    // 页面源码里预先嵌好的查询结果:<script data-bg3-relay-preload>{ events: [{ chunk: "<JSON 字符串>" }] }</script>
    private static JObj FromPage(string html)
    {
        var order = new List<string>();
        var streams = new Dictionary<string, string>(); // 一个结果分好几段写进页面,按 id 接起来才是完整的 JSON
        foreach (Match script in Rx(@"<script\b[^>]*\bdata-bg3-relay-preload\b[^>]*>([\s\S]*?)</script>").Matches(html))
            foreach (JObj e in Objs(Json.TryRead(script.Groups[1].Value), "events"))
            {
                if (!(e["chunk"] is string)) continue;
                string id = S(e, "id"), had;
                if (!streams.TryGetValue(id, out had)) order.Add(id);
                streams[id] = had + S(e, "chunk");
            }
        JObj result = FromQuery(new JArr(order.Select(id => Json.TryRead(streams[id])).Where(v => v != null)));
        return result != null && result["windows"] != null ? result : null; // 是不是没登录,由页面上有没有“登录”按钮来定
    }

    public static JObj ParseResponse(string body, double now)
    {
        if (body.StartsWith("<")) return FromPage(body);
        if (body.Contains("\"wrb.fr\"")) return FromRpc(body, now);
        return FromQuery(Json.TryRead(Swap(@"^\)\]\}'", body, "")));
    }

    // 兜底:页面上的字。「重置时间:5:29」是最近的下一个 5:29,「12月27日15:29」带日期
    private static double? ResetFrom(string text, double now)
    {
        var m = Find(@"重置时间[:：]\s*(?:([0-9]{1,2})月([0-9]{1,2})日)?\s*([0-9]{1,2}):([0-9]{2})", text);
        if (!m.Success) return null;
        Func<int, int> g = i => (int)N(m.Groups[i].Value);
        DateTime today = Local(now).Date;
        DateTime day = m.Groups[1].Success ? new DateTime(today.Year, Math.Max(1, Math.Min(12, g(1))), 1).AddDays(g(2) - 1) : today;
        double at = FromLocal(day.AddHours(g(3)).AddMinutes(g(4)));
        return at >= now - HOUR ? at : FromLocal((m.Groups[1].Success ? day.AddYears(1) : day.AddDays(1)).AddHours(g(3)).AddMinutes(g(4)));
    }
    public static JArr ParseText(string text, double now)
    {
        var marks = new[] { new { Kind = "five_hour", At = Find("当前用量|Current usage", text, true) }, new { Kind = "week", At = Find("每周限额|Weekly limit", text, true) } }.Where(m => m.At.Success).OrderBy(m => m.At.Index).ToList();
        var windows = new List<JObj>();
        for (int i = 0; i < marks.Count; i++)
        {
            int from = marks[i].At.Index, to = i + 1 < marks.Count ? marks[i + 1].At.Index : Math.Min(text.Length, from + 200);
            string block = text.Substring(from, to - from);
            var used = Find(@"已使用\s*([0-9]+(?:\.[0-9]+)?)\s*%|([0-9]+(?:\.[0-9]+)?)\s*%\s*used", block, true);
            if (used.Success) windows.Add(Window(marks[i].Kind, N(used.Groups[used.Groups[1].Success ? 1 : 2].Value), ResetFrom(block, now)));
        }
        return windows.Count > 0 ? Sorted(windows) : null;
    }

    // 没登录时页面不一定跳到登录域名,可能只是摆一个“登录”按钮
    private static bool LoggedOut(Page p) { return p.Host == "accounts.google.com" || (p.SignIn && p.Account == ""); }

    public override async Task<JObj> Query(JObj account, Context ctx)
    {
        if (Browser.FindEdge() == null) throw Missing("没找到 Edge 浏览器");
        string dir = DirOf(account) != "" ? ProfileOf(account) : "";
        // 没登录过就根本不去打开 Google 的页面
        if (dir == "" || !Directory.Exists(dir)) throw new Trouble("signed_out", "还没登录:点“登录”,在弹出的浏览器窗口里登你的 Google 账号");
        if (Browser.Signing(dir) || Browser.Busy(dir)) throw new Trouble("unavailable", "登录窗口还开着,关掉它就开始查询");

        Page page = await Browser.Read(dir, PageUrl, new Reading { Wanted = Wanted, Parse = body => ParseResponse(body, Now), Stop = LoggedOut });
        JArr windows = Get(page.Value, "windows") as JArr;
        if (windows == null && (LoggedOut(page) || Is(page.Value, "signedOut"))) throw new Trouble("signed_out", "未登录或登录已过期");
        windows = windows ?? ParseText(page.Text, Now);
        if (windows == null)
        {
            // 认不出数据时记一笔页面发过哪些请求(只有地址,没有内容),方便跟着页面改版
            try { File.AppendAllText(Path.Combine(Store.DataDir, "gemini.log"), Stamp(Now) + " 没认出用量数据 host=" + page.Host + "\n  " + string.Join("\n  ", page.Requests.Take(40)) + "\n"); } catch { }
            throw new Trouble("unavailable", "用量页没给出认得的数据(可能页面改版了),详情看数据目录里的 gemini.log") { RetryAfter = 30 }; // 重开一次页面不便宜,隔久一点
        }
        string email = Mail(page.Account);
        return O("plan", Get(page.Value, "plan"), "scale", Get(page.Value, "scale"), "identity", email != "" ? O("key", "gemini:" + email, "email", email) : null, "windows", windows, "balances", A(), "notes", A());
    }

    public override Task OpenLogin(JObj account, Action onClose, string current) { return Browser.SignInAt(ProfileOf(account), PageUrl, onClose); }
}
