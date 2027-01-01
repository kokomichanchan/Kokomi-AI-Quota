// 悬浮窗、托盘和任务栏上的写法和判断。规则和网页的 web/format.js 一样,改一处要改两处
using System;
using System.Collections.Generic;
using System.Linq;

internal sealed class Fmt : Kit
{
    public static string Tokens(double v)
    {
        if (v == 0) return "0";
        if (v >= 1e8) return Json.Number(double.Parse(Fixed(v / 1e8, v >= 1e10 ? 0 : 2), Plain)) + " 亿";
        if (v >= 1e4) return Fixed(v / 1e4, v >= 1e6 ? 0 : 1) + " 万";
        return Grouped(Round(v));
    }
    public static string Usd(double v) { return "$" + (v >= 1000 ? Grouped(Round(v)) : Fixed(v, 2)); }

    public static string Money(object amount, string currency)
    {
        double? v = Num(amount);
        if (v == null) return currency == "无限" ? "无限" : "—";
        string sign = currency == "CNY" ? "¥" : currency == "USD" ? "$" : "";
        double cents = Round(v.Value * 100) / 100;
        return sign + Grouped(v.Value, sign != "" && cents != Math.Floor(cents) ? 2 : 0, 2) + (sign != "" ? "" : " " + currency); // 整数不带小数点,别的都写满两位:¥7.80
    }
    /// <summary>余额怎么写:名字本身就是单位的(Anlas)只写数字,后面由界面补上它的图标</summary>
    public static string Amount(JObj b) { string c = S(b, "currency"); return c != "" && S(b, "label") == c ? Money(b["amount"], "").Trim() : Money(b["amount"], c); }

    public static string Duration(double ms)
    {
        double min = Math.Max(0, Round(ms / MINUTE));
        if (min >= 1440) return Math.Floor(min / 1440) + " 天 " + Math.Floor(min % 1440 / 60) + " 小时";
        if (min >= 60) return Math.Floor(min / 60) + " 小时 " + min % 60 + " 分";
        return min + " 分钟";
    }
    /// <summary>匀速恢复的额度(NovelAI 的 V5)每天恢复多少</summary>
    public static string Rate(JObj w)
    {
        double per = N(w, "perDay");
        string text = S(w, "perDayText");
        return per > 0 ? "每天恢复 " + Json.Number(Round(per * 10) / 10) + "%" + (text != "" ? "(" + text + ")" : "") : "";
    }
    /// <summary>今天 01:18 / 明天 09:00 / 1/3 22:00</summary>
    public static string Clock(double ts, double now)
    {
        DateTime d = Local(ts);
        string hm = d.ToString("HH:mm", Plain);
        if (d.Date == Local(now).Date) return "今天 " + hm;
        if (d.Date == Local(now + DAY).Date) return "明天 " + hm;
        return d.Month + "/" + d.Day + " " + hm;
    }
    public static string Ago(double ts, double now) { return now - ts < MINUTE ? "刚刚" : Duration(now - ts) + "前"; }
    /// <summary>地方小时用的短写法:刚刚 / 14 分钟前 / 3 小时前 / 2 天前</summary>
    public static string AgoShort(double ts, double now)
    {
        double min = Math.Floor((now - ts) / MINUTE);
        return min < 1 ? "刚刚" : min < 60 ? min + " 分钟前" : min < 1440 ? Math.Floor(min / 60) + " 小时前" : Math.Floor(min / 1440) + " 天前";
    }

    /// <summary>和“匀速使用”比快慢。elapsed 是周期已过的百分比;周期刚开始(不到 5%)样本太少,不下结论</summary>
    public static JObj Pace(JObj w, double now)
    {
        double period = N(w, "periodMs"), resets = N(w, "resetsAt");
        if (period == 0 || resets == 0 || resets <= now) return null;
        double passed = Math.Min(1, Math.Max(0, 1 - (resets - now) / period)), used = N(w, "usedPercent"), projected = passed > 0 ? used / passed : 0;
        string status = used >= 100 ? "over" : used <= 0 ? "good" : passed >= 0.05 ? projected <= 80 ? "good" : projected <= 100 ? "tight" : "over" : null;
        return O("elapsed", passed * 100, "status", status);
    }
    public static string Severity(JObj w, double notifyAt) { double used = N(w, "usedPercent"); return used >= notifyAt ? "crit" : used >= 70 ? "warn" : "ok"; }
    /// <summary>余额的状态:用完了、按最近的花法撑不过三天、正常</summary>
    public static string BalanceLevel(JObj b)
    {
        double? left = Num(Get(b, "spend", "daysLeft"));
        return !Is(b, "track") ? "ok" : N(b, "amount") <= 0 ? "crit" : left != null && left < 3 ? "warn" : "ok";
    }

    private static string SpanText(JObj s) { return "近 " + Math.Max(1, Round(N(s, "days"))) + " 天"; }
    /// <summary>
    /// 余额类账号的花费,只写余额变化能算准的:记录还没盖满那段时间就是“—”。total 以用户照官网填的累计数为起点,没填也是“—”。
    /// 悬浮窗一列只放得下六七个字,大数少写几位小数
    /// </summary>
    public static JObj SpendCells(JObj b)
    {
        JObj s = Obj(b, "spend");
        Func<object, string> cash = v => Money(N(v) < 1000 ? N(v) : Round(N(v)), S(b, "currency"));
        return O("today", Is(s, "fullDay") ? cash(s["today"]) : "—", "week", Is(s, "fullWeek") ? cash(s["week"]) : "—", "month", Is(s, "fullMonth") ? cash(s["month"]) : "—", "total", s["total"] == null ? "—" : cash(s["total"]));
    }
    /// <summary>余额下面那一句;还没什么可说的返回空</summary>
    public static string SpendText(JObj b)
    {
        JObj s = Obj(b, "spend");
        if (s == null) return "";
        double week = N(s, "week");
        if (N(s, "days") < 1) return week > 0 ? "刚开始记录,已花 " + Money(week, S(b, "currency")) : "";
        return SpanText(s) + (week <= 0 ? "没有花费" : "花 " + Money(week, S(b, "currency")));
    }

    /// <summary>一项额度多长时间重置一次;API Key 类的平台没给周期长度,看名字。看不出来是 null</summary>
    public static double? Span(JObj w)
    {
        string label = S(w, "label");
        if (N(w, "periodMs") != 0) return N(w, "periodMs");
        return Test("小时", label) ? 5 * HOUR : Test("周", label) ? 7 * DAY : Test("本月|每月", label) ? 30 * DAY : Test("每日|今日", label) ? DAY : (double?)null;
    }
    /// <summary>
    /// 全工具统一的先后:周期长的在前(上面、左边),短的在后(下面、右边),也就是先本周、后 5 小时。
    /// 各家接口给的顺序不一样,都从这里过一遍。成组的(反重力的 Gemini 和 Claude/GPT、Codex 里单独计的模型)先分组再排
    /// </summary>
    public static List<JObj> InOrder(IEnumerable<JObj> windows)
    {
        Func<JObj, string> groupOf = w => Is(w, "aux") ? "aux" : S(w, "group");
        // 匀速恢复的(NovelAI 的 V5)是主要那项,排最前;看不出周期的排最后
        Func<JObj, double> length = w => Span(w) ?? (w.Has("fullAt") ? double.PositiveInfinity : 0);
        return windows.GroupBy(groupOf).OrderBy(g => g.Key == "aux").SelectMany(g => g.OrderByDescending(length)).ToList();
    }
    /// <summary>缩略显示和提醒看的那几项:附带额度(反重力的 Claude/GPT)不算;只有附带额度时照常看</summary>
    public static List<JObj> Leading(IEnumerable<JObj> windows)
    {
        var all = windows.ToList();
        var main = all.Where(w => !Is(w, "aux")).ToList();
        return main.Count > 0 ? main : all;
    }
    /// <summary>档位已经单独放在框里时,名字末尾就不再重复一遍:“Claude Max” + [Max] 显示成 “Claude” + [Max]</summary>
    public static string Title(string label, string plan, string scale)
    {
        string end = new[] { scale != "" ? plan + " " + scale : "", scale != "" ? plan + scale : "", plan }.FirstOrDefault(e => e != "" && label.EndsWith(e, StringComparison.OrdinalIgnoreCase));
        if (end == null) return label;
        string rest = label.Substring(0, label.Length - end.Length);
        if (!Test(@"[\s·_-]$", rest)) return label;
        rest = Swap(@"[\s·_-]+$", rest, "");
        return rest != "" ? rest : label;
    }
    /// <summary>官方限时加倍的小标签:双倍 / 3 倍</summary>
    public static string Boost(JObj b) { return N(b, "times") == 2 ? "双倍" : Str(b["times"]) + " 倍"; }
    /// <summary>Tibo 的原话。他在美国西岸,说的今天、明天不是这里的</summary>
    public static string Said(JObj r)
    {
        string text = S(r, "text");
        return text == "" ? "" : "「" + text + "」" + (Test("[今明后]天|今晚|tonight|today|tomorrow", text, true) ? "(美国时间)" : "");
    }
    /// <summary>Codex 预告的下一次重置大概什么时候:说了准点写准点,没说的写网站推测的那一段,都没有就是“时间没说”</summary>
    public static string Coming(JObj next, double now)
    {
        if (Yes(next["due"])) return Clock(N(next, "due"), now);
        if (!Yes(next["from"]) || !Yes(next["to"])) return "时间没说";
        string from = Clock(N(next, "from"), now), to = Clock(N(next, "to"), now);
        return "约 " + from + " – " + (from.Split(' ')[0] == to.Split(' ')[0] ? to.Split(' ')[1] : to);
    }
    /// <summary>
    /// 预告的倒计时。说了准点的数到那一刻;只有一段推测时间的,先数到最早,再数到最晚。
    /// 每段 { at: 数到什么时候, name, lead: 写在前面的字 },都数完了写 end;连大概时间都没有的返回 null
    /// </summary>
    public static JObj Count(JObj next)
    {
        const string name = "预告重置";
        if (Yes(next["due"])) return O("steps", A(O("at", next["due"], "name", name, "lead", "还有")), "end", O("name", name, "text", "到点了,等消息"));
        if (!Yes(next["from"]) || !Yes(next["to"])) return null;
        return O("steps", A(O("at", next["from"], "name", name, "lead", "最早还有"), O("at", next["to"], "name", "随时会重置", "lead", "最晚还有")), "end", O("name", name, "text", "比推测的晚,还没消息"));
    }

    private static readonly JObj Logos = O("claude", "claude.svg", "codex", "codex.svg", "antigravity", "antigravity.png", "gemini", "gemini.png", "deepseek", "deepseek.svg", "moonshot", "kimi.svg", "kimicode", "kimi.svg", "zhipu", "zai.svg", "minimax", "minimax.svg", "openrouter", "openrouter.png", "novelai", "novelai.svg", "takoma", "takoma.png");
    /// <summary>这个平台的 logo(web/logos 里的文件名);没有图的返回 null。mono:本身是黑色的,跟着文字颜色走,深色底上才看得见</summary>
    public static JObj Logo(string provider)
    {
        string file = S(Logos, provider);
        return file == "" ? null : O("file", file, "mono", new[] { "codex.svg", "kimi.svg", "zai.svg", "novelai.svg" }.Contains(file));
    }

    /// <summary>账号里最紧张的那一项(已经过了重置时间、还没刷新的不算)</summary>
    public static JObj Tightest(IEnumerable<JObj> windows, double now)
    {
        List<JObj> pool = Leading(windows), live = pool.Where(w => N(w, "resetsAt") == 0 || N(w, "resetsAt") > now).ToList();
        JObj worst = null;
        foreach (JObj w in live.Count > 0 ? live : pool)
            if (worst == null || N(w, "usedPercent") > N(worst, "usedPercent") || (N(w, "usedPercent") == N(worst, "usedPercent") && N(w, "resetsAt") > N(worst, "resetsAt"))) worst = w;
        return worst;
    }
    /// <summary>显示的是旧数据:查询一直失败超过半小时,或重置时间过了五分钟还没拿到新的</summary>
    public static bool Stale(JObj a, double now)
    {
        double at = N(a, "fetchedAt");
        return at != 0 && ((a["error"] != null && now - at > 30 * MINUTE) || Objs(a, "windows").Any(w => N(w, "resetsAt") != 0 && N(w, "resetsAt") < now - 5 * MINUTE && at < N(w, "resetsAt")));
    }
}
