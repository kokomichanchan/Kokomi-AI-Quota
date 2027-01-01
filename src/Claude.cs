// Claude:只调用官方 claude 命令(auth status / get_usage / /usage),不读取也不使用任何令牌
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

internal sealed class Claude : Provider
{
    public Claude()
    {
        Type = "claude"; Name = "Claude"; Login = true;
        Fields = A(O("key", "configDir", "label", "配置目录(留空=新建独立目录)", "placeholder", "例如 C:\\Users\\你\\.claude"));
    }

    // ---------- 重置时间 ----------
    [DllImport("icu.dll", CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ucal_getWindowsTimeZoneID(string id, int length, StringBuilder name, int capacity, ref int error);

    /// <summary>"Europe/London" 这样的名字 → Windows 的时区;没写的用本机的;认不出来返回 null</summary>
    private static TimeZoneInfo Zone(string iana)
    {
        if (iana == "") return TimeZoneInfo.Local;
        if (Test("^(utc|gmt|etc/utc)$", iana, true)) return TimeZoneInfo.Utc;
        try
        {
            var name = new StringBuilder(128);
            int error = 0, length = ucal_getWindowsTimeZoneID(iana, iana.Length, name, name.Capacity, ref error);
            if (length > 0 && error <= 0) return TimeZoneInfo.FindSystemTimeZoneById(name.ToString());
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        catch (TimeZoneNotFoundException) { }
        return null;
    }
    private static double ToMs(DateTime wall, TimeZoneInfo zone)
    {
        double target = Ms(DateTime.SpecifyKind(wall, DateTimeKind.Utc)), guess = target;
        for (int i = 0; i < 2; i++) guess += target - Ms(DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(Utc(guess), zone), DateTimeKind.Utc));
        return guess;
    }

    /// <summary>"Dec 27, 3:20am (Europe/London)" / "3am" → 时间戳</summary>
    public static double? ParseReset(string text, double now)
    {
        var m = Find(@"^(?:([A-Za-z]{3})[a-z]*\s+([0-9]{1,2})(?:,\s*([0-9]{4}))?(?:,|\s+at)?\s+)?([0-9]{1,2})(?::([0-9]{2}))?\s*([ap])m(?:\s*\(([^)]+)\))?", (text ?? "").Trim(), true);
        if (!m.Success) return null;
        Func<int, string> g = i => m.Groups[i].Value;
        TimeZoneInfo zone = Zone(g(7));
        if (zone == null) return null;
        try
        {
            DateTime today = TimeZoneInfo.ConvertTimeFromUtc(Utc(now), zone).Date;
            double hour = N(g(4)) % 12 + (g(6).ToLowerInvariant() == "p" ? 12 : 0), minute = N(g(5));
            if (g(1) != "")
            {
                int month = Array.IndexOf(new[] { "jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec" }, g(1).ToLowerInvariant()) + 1;
                if (month == 0) return null;
                Func<int, double> at = y => ToMs(new DateTime(y, month, 1).AddDays(N(g(2)) - 1).AddHours(hour).AddMinutes(minute), zone);
                int year = g(3) != "" ? (int)N(g(3)) : today.Year;
                double ts = at(year);
                return g(3) == "" && ts < now - 2 * DAY ? at(year + 1) : ts;
            }
            double soon = ToMs(today.AddHours(hour).AddMinutes(minute), zone);
            return soon < now - MINUTE ? ToMs(today.AddDays(1).AddHours(hour).AddMinutes(minute), zone) : soon;
        }
        catch (ArgumentException) { return null; }
    }

    // ---------- /usage 的文字 ----------
    private static JObj WindowFor(string label)
    {
        if (Test("^current session$", label, true)) return O("id", "session", "label", "5 小时", "periodMs", 5 * HOUR);
        var week = Find(@"^current week(?:\s*\((.+)\))?$", label, true);
        if (week.Success)
        {
            string scope = week.Groups[1].Success ? week.Groups[1].Value : "all models";
            if (Test("all models", scope, true)) return O("id", "week", "label", "本周 · 全部模型", "periodMs", 7 * DAY);
            return O("id", "week:" + scope.ToLowerInvariant(), "label", "本周 · " + Swap(@"\s*only$", scope, "", true), "periodMs", 7 * DAY);
        }
        return O("id", label.ToLowerInvariant(), "label", label, "periodMs", null);
    }

    public static JObj ParseUsage(string text, double now)
    {
        JArr windows = A(), balances = A(), notes = A();
        foreach (string line in (text ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            var m = Find(@"^\s*([^:]+?):\s*([0-9]+(?:\.[0-9]+)?)%\s*used(?:\s*[·•]\s*resets?\s+(.+?))?\s*$", line, true);
            if (m.Success)
            {
                windows.Add(WindowFor(m.Groups[1].Value.Trim()).Put("usedPercent", ClampPct(N(m.Groups[2].Value))).Put("resetsAt", ParseReset(m.Groups[3].Value, now)));
                continue;
            }
            m = Find(@"^\s*(extra usage[^:]*):\s*\$([0-9,.]+)\s*(?:\/|of)\s*\$([0-9,.]+)", line, true);
            if (m.Success)
            {
                double used = N(m.Groups[2].Value.Replace(",", "")), total = N(m.Groups[3].Value.Replace(",", ""));
                balances.Add(O("id", "extra", "label", "额外用量(已花 / 上限)", "amount", total - used, "total", total, "used", used, "currency", "USD"));
                continue;
            }
            m = Find(@"^Last (24h|7d)\s*·\s*([0-9,]+) requests?\s*·\s*([0-9,]+) sessions?", line.Trim(), true);
            if (m.Success) notes.Add((m.Groups[1].Value == "24h" ? "近 24 小时" : "近 7 天") + ":" + m.Groups[2].Value + " 次请求 · " + m.Groups[3].Value + " 个会话(仅本机)");
        }
        return O("windows", windows, "balances", balances, "notes", notes);
    }

    // ---------- get_usage 的回话 ----------
    private static double? ResetAt(object v)
    {
        double? ms = IsNumber(v) ? N(v) * 1000 : When(v);
        return ms == null ? ms : Round(ms.Value / MINUTE) * MINUTE; // 官网给的时刻会差上几毫秒到一秒
    }
    /// <summary>和 /usage 打出来的是同样的几项,名字和取整也照它的来。没拿到额度时 windows 是空的</summary>
    public static JObj ReadUsage(JObj answer)
    {
        JObj limits = Obj(answer, "rate_limits"), extra = Obj(limits, "extra_usage");
        JArr windows = A(), balances = A();
        Action<string, JObj> add = (label, w) =>
        {
            if (w != null && IsNumber(w["utilization"])) windows.Add(WindowFor(label).Put("usedPercent", ClampPct(Math.Floor(N(w, "utilization")))).Put("resetsAt", ResetAt(w["resets_at"])));
        };
        add("Current session", Obj(limits, "five_hour"));
        add("Current week (all models)", Obj(limits, "seven_day"));
        if (Test("^(max|team|)$", S(answer, "subscription_type"))) add("Current week (Sonnet only)", Obj(limits, "seven_day_sonnet"));
        foreach (JObj m in Objs(limits, "model_scoped")) add("Current week (" + S(m, "display_name") + ")", m);
        if (Yes(Get(extra, "is_enabled")) && N(extra, "monthly_limit") > 0)
        {
            double unit = Math.Pow(10, Num(extra, "decimal_places") ?? 2), used = N(extra, "used_credits") / unit, total = N(extra, "monthly_limit") / unit;
            balances.Add(O("id", "extra", "label", "额外用量(已花 / 上限)", "amount", total - used, "total", total, "used", used, "currency", OrText(S(extra, "currency").ToUpperInvariant(), "USD")));
        }
        return O("windows", windows, "balances", balances, "notes", A());
    }

    /// <summary>近 24 小时和近 7 天在本机用了多少次,从自己的用量记录里数。/usage 也给这两行,可它要把日志全翻一遍,用得多的账号得等半分钟</summary>
    private static JArr LocalUse(string id)
    {
        var notes = A();
        double now = Now;
        try
        {
            using (var db = new Db(Store.DbPath, true))
                foreach (int days in new[] { 1, 7 })
                {
                    JObj n = db.One("SELECT count(*) asked, count(DISTINCT session) talks FROM usage WHERE source='claude' AND account_id=? AND machine='' AND ts>=?", id, now - days * DAY);
                    if (N(n, "asked") > 0) notes.Add((days == 1 ? "近 24 小时" : "近 7 天") + ":" + S(n, "asked") + " 次请求 · " + S(n, "talks") + " 个会话(仅本机)");
                }
        }
        catch (SqlError) { } // 正忙着写,这次就不显示这两行
        return notes;
    }

    private static JObj LastLine(string said, Func<JObj, bool> wanted)
    {
        return said.Split('\n').Reverse().Where(l => l.StartsWith("{")).Select(l => Json.TryRead(l.Trim()) as JObj).FirstOrDefault(j => j != null && wanted(j));
    }

    // ---------- 档位 ----------
    /// <summary>
    /// auth status 报的档位是登录那一刻存下的,之后升级降级都不会变;
    /// claude 自己定期更新的账号资料(profile)才是现在的,确认是同一个账号就以它为准。返回 { plan, scale }
    /// </summary>
    public static JObj PlanOf(JObj auth, JObj profile)
    {
        string raw = S(auth, "planTier");
        if (raw == "" || Test("^(max_)?other$", raw)) raw = S(auth, "subscriptionType");
        JObj now = S(auth, "orgId") != "" && S(profile, "organizationUuid") == S(auth, "orgId") ? profile : null;
        string kind = Part("^claude_(free|pro|max|team|enterprise)$", S(now, "organizationType"));
        if (kind != "" && kind != "max") raw = kind;
        else if (kind != "" && S(now, "organizationRateLimitTier") != "") raw = OrText(Find("max_[0-9]+x$", S(now, "organizationRateLimitTier")).Value, kind);
        // Max 20x 现已改名 Ultra,Max 5x 改叫 Max;接口返回的档位代号没变。
        // 倍率照官网现在写的每周用量(Pro 的几倍):代号里还是 20x 的 Ultra 如今是 10x
        if (raw == "max_5x") return O("plan", "Max", "scale", "5x");
        if (raw == "max_20x") return O("plan", "Ultra", "scale", "10x");
        if (kind != "" && raw == kind && S(now, "planDisplayName") != "") return O("plan", S(now, "planDisplayName"), "scale", null);
        string[] words = raw.Split(new[] { '_' }, StringSplitOptions.RemoveEmptyEntries);
        string scale = words.FirstOrDefault(w => Test("^[0-9]+x$", w, true)), plan = string.Join(" ", words.Where(w => w != scale).Select(Cap));
        return O("plan", plan != "" ? plan : null, "scale", scale);
    }
    private static string OrText(string a, string b) { return a != "" ? a : b; }

    /// <summary>
    /// 官方限时加倍(2026 年节日活动是用掉的只算一半):活动的倍数和起止时间由官网下发,claude 存在本机,提前结束也会跟着撤。
    /// 每次活动的代号都不一样,所以认内容:写着“几倍用量”、有起止时间。没有返回 null
    /// </summary>
    public static JObj BoostOf(JObj saved, string plan)
    {
        if (plan == "" || plan == "Free") return null;
        foreach (JObj flag in O().Put(Obj(saved, "cachedFeatureFlags")).Put(Obj(saved, "cachedGrowthBookFeatures")).Values.OfType<JObj>())
        {
            double times = N(Part(@"^([0-9]+(?:\.[0-9]+)?)x$", S(flag, "label"), 1, true));
            double? from = When(flag["from"]), to = When(flag["to"]);
            if (times > 1 && from < to && Test(@"[0-9]x usage", S(flag, "notice"), true)) return O("times", times, "from", from, "to", to);
        }
        return null;
    }

    /// <summary>
    /// 登录失效了没有。auth status 只看本机存着登录就说登着,而额度接口碰到失效的登录回的也是 429,
    /// 看着和限流一样;要看日志里续期是不是被官网退回、别的接口是不是都回 401
    /// </summary>
    public static bool LostLogin(string debug) { return Test(@"oauth/token,\s*status=40[01]\b", debug) && Test(@"(?:HTTP|status code|fetch failed:?) \(?401\b", debug, true); }

    private static Dictionary<string, string> EnvFor(JObj account) { string dir = DirOf(account); return dir != "" ? Tools.CleanEnv("CLAUDE_CONFIG_DIR", dir) : Tools.CleanEnv(); }
    /// <summary>claude 存在本机的资料:账号档位、功能开关这些,登录令牌不在这个文件里</summary>
    private static JObj SavedOf(JObj account) { string dir = DirOf(account); return TryJson(dir != "" ? dir : Store.Home, ".claude.json") as JObj ?? O(); }

    public override async Task<JObj> Query(JObj account, Context ctx)
    {
        string bin = Tools.FindBinary("claude");
        if (bin == null) throw Missing("没找到 claude 命令(请先安装 Claude Code)");
        var env = EnvFor(account);
        Ran asked = await Tools.Run(bin, new[] { "auth", "status", "--json" }, env, Store.ProbeDir, 45000);
        int brace = asked.Out.IndexOf('{');
        JObj auth = brace < 0 ? null : Json.TryRead(asked.Out.Substring(brace)) as JObj;
        if (auth == null) throw new Trouble("unavailable", asked.TimedOut ? "claude 响应超时" : "无法读取 Claude 登录状态,请更新 Claude Code");
        if (!Yes(auth["loggedIn"])) throw new Trouble("signed_out", "未登录或登录已过期");
        if (S(auth, "authMethod") != "claude.ai") throw new Trouble("unavailable", "这个目录用的是 API Key,没有订阅额度");

        JObj identity = O("key", "claude:" + S(auth, "email") + "|" + S(auth, "orgId"), "email", auth["email"]);
        // 同一账号刚查过就直接复用,减少 429
        JObj twin = ctx.Fresh(S(identity, "key"));
        if (twin != null)
        {
            JObj mine = SavedOf(account), tier = PlanOf(auth, Obj(mine, "oauthAccount"));
            return twin.Put("identity", identity).Put(tier).Put("boost", BoostOf(mine, S(tier, "plan")));
        }

        // 限流时 CLI 的正文里什么都不说,只有调试日志写着接口回了几号、要等多少秒,所以让它写一份日志,看完就删
        string log = Path.Combine(Store.ProbeDir, "usage-" + S(account, "id") + ".log");
        string[] quiet = { "--no-session-persistence", "--strict-mcp-config", "--settings", Store.NoHooksPath }, logged = { "--debug-file", log };
        // 先只问额度(一两秒);旧版 CLI 不会答这个,再用 /usage,那个会顺带把本机日志全统计一遍,可能要半分钟
        string ask = Json.Write(O("type", "control_request", "request_id", "aiq", "request", O("subtype", "get_usage", "skip_behaviors", true))) + "\n";
        Task<JArr> local = Task.Run(() => LocalUse(S(account, "id")));
        Ran res = await Tools.Run(bin, new[] { "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose" }.Concat(quiet).Concat(logged).ToArray(), env, Store.ProbeDir, 60000, ask);
        JObj told = Obj(LastLine(res.Out, j => S(j, "type") == "control_response" && S(j, "response", "subtype") == "success"), "response", "response");
        if (told == null && !res.TimedOut)
        {
            string[] args = new[] { "-p", "/usage", "--output-format", "json" }.Concat(quiet).ToArray();
            res = await Tools.Run(bin, args.Concat(logged).ToArray(), env, Store.ProbeDir, 90000);
            if (Test("unknown option", res.Err, true)) res = await Tools.Run(bin, args, env, Store.ProbeDir, 90000); // 更旧的连写日志的参数也没有
        }
        string debug = TryText(log);
        DropFile(log);

        double now = Now;
        JObj saved = SavedOf(account); // 查额度时 claude 可能顺带更新了资料,所以查完再读
        JObj plan = PlanOf(auth, Obj(saved, "oauthAccount"));
        JObj got = told ?? (res.TimedOut ? null : LastLine(res.Out, j => true));
        if (got == null) throw new Trouble("unavailable", res.TimedOut ? "查询超时" : Cut(OrText(FirstLine(res.Err), "claude 没有返回结果"), 160));
        JObj parsed = told != null ? ReadUsage(told).Put("notes", await local) : ParseUsage(S(got, "result"), now);
        if (List(parsed, "windows").Count == 0)
        {
            if (LostLogin(debug)) throw new Trouble("signed_out", "登录失效了,官网不再续期,要重新登录一次");
            // 调试日志里的拒绝:状态码,和要等多少秒
            string status = OrText(Part("Failed to load usage data:.*?status code ([0-9]{3})", debug), Part("fetchUtilization: ([0-9]{3}) remembered", debug));
            if (status == "429") throw new Trouble("rate_limited", "Claude 的额度查询接口限流了(429),不影响正常使用") { Wait = N(Part("not asking again for ([0-9]+)s", debug)) };
            if (status != "") throw new Trouble("unavailable", "Claude 没给出额度数据(HTTP " + status + ")");
            // 看不出原因就当限流,慢慢退避(15 → 30 → 60 分钟),不能过一两分钟就再问
            throw new Trouble("rate_limited", "Claude 暂时没给出额度数据(常见原因是查询接口限流),过一阵自动重试");
        }
        if (S(plan, "plan") == "Ultra")
            List(parsed, "notes").Insert(0, Objs(parsed, "windows").Any(w => S(w, "id") == "session") ? "还有 5 小时限制:Ultra 通过官方的自动验证后才会去掉" : "Ultra 没有 5 小时限制,只看本周额度");
        return O("plan", plan["plan"], "scale", plan["scale"], "boost", BoostOf(saved, S(plan, "plan")), "identity", identity).Put(parsed);
    }

    public override JObj LoginCommand(JObj account)
    {
        string bin = Tools.FindBinary("claude"), dir = DirOf(account), label = S(account, "label");
        if (bin == null) throw Missing("没找到 claude 命令");
        return O("title", "登录 " + label, "bin", bin, "args", A("auth", "login"), "env", dir != "" ? O("CLAUDE_CONFIG_DIR", dir) : O(), "tips", A(
            "正在为「" + label + "」登录。",
            "注意:浏览器里如果还登着另一个 Claude 账号,会自动登成那个号。",
            "请先在网页上退出,或把下面显示的链接复制到无痕窗口里打开。"));
    }
}
