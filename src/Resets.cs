// Codex 的临时重置:OpenAI 管 Codex 的 Tibo(@thsottiaux)不定期给大家清零额度,消息只发在 X 上。
// X 不登录读不了,这里用 tibosay.com 整理好的公开接口(它的条款写明可以给状态栏小工具用),平时二十分钟看一次。
// 请求里不带任何本机信息。它不是官方的,所以再拿自己的额度记录核对:这个号到底收到没有
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

internal sealed class Resets : Kit
{
    private static readonly string From = Env("AIQ_RESETS_FROM") != "" ? Env("AIQ_RESETS_FROM") : "https://tibosay.com/api/codex/v1";
    private static readonly string StateFile = Path.Combine(Store.DataDir, "codex-resets.json");
    private const int Keep = 6;

    private JObj news = O("last", A(), "next", null, "at", 0);
    private double askedAt;
    private bool busy;

    public Resets()
    {
        JObj saved = TryJson(StateFile) as JObj;
        if (Get(saved, "last") is JArr) news = saved;
    }

    /// <summary>X 的帖子编号里就带着发出的时间</summary>
    private static double? PostedAt(string url) { string id = Part("/status/([0-9]{16,20})$", url); ulong n; return ulong.TryParse(id, out n) ? (double)((n >> 22) + 1288834974657) : (double?)null; }
    /// <summary>去掉开头 @ 的人和短链接,只留他说的话</summary>
    private static string Words(string text)
    {
        string said = Swap(@"^(@\w+\s+)+", Swap(@"\s+", Swap(@"https?://\S+", text, ""), " ").Trim(), "").Trim();
        return said.Length > 90 ? said.Substring(0, 88) + "…" : said;
    }
    private static JObj ReadPost(JObj r)
    {
        string url = S(r, "source", "url");
        if (!Test(@"^https://x\.com/\w+/status/[0-9]+$", url)) url = "";
        double? at = PostedAt(url) ?? When(Get(r, "announced_at"));
        if (S(r, "id") == "" || at == null) return null;
        return O("id", S(r, "id"), "at", at, "banked", Test("bank", S(r, "reset_type"), true), "text", Words(S(r, "text_zh") != "" ? S(r, "text_zh") : S(r, "text")), "url", url);
    }
    private static JArr Latest(IEnumerable<JObj> posts) { return new JArr(posts.GroupBy(p => S(p, "id")).Select(g => g.Last()).OrderByDescending(p => N(p, "at")).Take(Keep)); }

    /// <summary>接口给的内容 → 只留要用的:最近几次,和已经说好的下一次</summary>
    public static JObj ReadNews(object status, object resets)
    {
        JObj data = Obj(status, "data");
        if (data == null) throw new Trouble("重置消息的格式变了");
        JArr last = Latest(new[] { Obj(data, "latest_reset") }.Concat(Objs(resets, "data")).Where(r => S(r, "status") == "executed").Select(ReadPost).Where(p => p != null));
        JObj coming = Obj(data, "scheduled_reset"), plan = S(coming, "status") == "scheduled" ? ReadPost(coming) : null;
        // 只说了“明天”没说几点的,用网站推测的那一段;没人宣布、纯靠概率猜的不要
        JObj guess = S(data, "oracle", "mode") == "scheduled" ? Obj(data, "oracle") : null;
        if (plan != null && N(last.Count > 0 ? last[0] : null, "at") > N(plan, "at")) plan = null;
        return O("last", last, "next", plan == null ? null : plan.Put("due", When(coming["scheduled_for"])).Put("from", When(Get(guess, "windowStartUtc"))).Put("to", When(Get(guess, "windowEndUtc")))
            .Put("until", When(Get(data, "active_watch", "expires_at")) ?? N(plan, "at") + 48 * HOUR));
    }

    private static bool Wanted { get { return Yes(Store.Settings["codexResets"]) && Store.Accounts.Any(a => Yes(a["enabled"]) && S(a, "provider") == "codex"); } }
    public void Start() { Loop.After(3000, () => Check()); Loop.Every(MINUTE, () => Check()); }

    /// <summary>预告的时间已经到了(或进了推测的那一段),还没听说重置</summary>
    private bool Due { get { JObj next = Obj(news, "next"); double? at = Num(next, "due") ?? Num(next, "from"); return at != null && Now > at && Now < N(next, "until"); } }

    private static async Task<object> Ask(string what)
    {
        Reply r = await Http.Ask(From + what, 20000, O("User-Agent", "Kokomi-AI-Quota"));
        if (!r.Ok) throw new Trouble("HTTP " + r.Status);
        if (r.Json == null) throw new Trouble("返回的内容看不懂");
        return r.Json;
    }
    /// <summary>平时二十分钟看一次,预告的时间到了就十分钟一次;用户点了刷新的话,五分钟内看过才不看</summary>
    public async void Check(bool byHand = false)
    {
        if (!Wanted || busy || Now - askedAt < (byHand ? 5 : Due ? 10 : 20) * MINUTE) return;
        busy = true;
        askedAt = Now;
        try
        {
            object status = await Ask("/status");
            // 以前那几次只在有新的一次时才重新要
            bool known = List(news, "last").Count > 1 && Objs(news, "last").Any(p => S(p, "id") == S(status, "data", "latest_reset", "id"));
            JObj got = ReadNews(status, known ? null : await Ask("/resets?limit=" + Keep));
            news = O("last", Latest(Objs(news, "last").Concat(Objs(got, "last"))), "next", got["next"], "at", Now);
            WriteWhole(StateFile, Json.Write(news));
            App.Changed();
        }
        catch (Exception e)
        {
            askedAt = Now + 40 * MINUTE; // 一小时后再试,期间照旧显示上次的
            Log.Write("Codex 重置消息:" + Http.Explain(e).Message);
        }
        finally { busy = false; }
    }

    /// <summary>
    /// 这个号收到那次重置没有。重置以后每周额度会从那时候重新起算,所以看这一周是不是正好从宣布前后开始的;
    /// 再看记录:额度有没有在到期之前就清零。
    /// true 收到 | false 没收到 | null 看不出来(当时没用过、还没查到、正好碰上自己到期)
    /// </summary>
    private static bool? Got(string id, JObj reset)
    {
        if (Is(reset, "banked")) return null;
        JObj week = Objs(App.Quota.SnapshotOf(id), "windows").Where(w => S(w, "id").StartsWith("codex:") && N(w, "periodMs") > DAY).OrderByDescending(w => N(w, "periodMs")).FirstOrDefault();
        if (week == null) return null;
        double at = N(reset, "at"), period = N(week, "periodMs");
        Func<object, double, bool> fresh = (resetsAt, within) => N(resetsAt) - period >= at - 15 * MINUTE && N(resetsAt) - period <= at + within;
        if (fresh(week["resetsAt"], 2 * HOUR)) return true;
        var rows = App.Db.All("SELECT ts, used, resets_at FROM history WHERE account_id=? AND window_id=? AND ts BETWEEN ? AND ? ORDER BY ts", id, week["id"], at - 5 * DAY, at + 30 * HOUR);
        // 他有时候按下去了才说,往前让一刻钟
        JObj before = rows.LastOrDefault(r => N(r, "ts") <= at - 15 * MINUTE);
        if (N(before, "used") < 2 || N(before, "resets_at") == 0) return null;
        var after = rows.Where(r => N(r, "ts") > N(before, "ts") && N(r, "ts") < N(before, "resets_at") - 10 * MINUTE).ToList();
        JObj drop = after.FirstOrDefault(r => N(r, "used") < N(before, "used") - 1);
        if (drop != null) return fresh(drop["resets_at"], 30 * HOUR) ? true : (bool?)null; // 少了却不是重新起算的:换了账号之类,不下结论
        return after.Any(r => N(r, "ts") >= at + 3 * HOUR) ? false : (bool?)null;
    }

    public JObj View(JObj account)
    {
        if (S(account, "provider") != "codex" || !Yes(account["enabled"]) || !Yes(Store.Settings["codexResets"])) return null;
        var last = Objs(news, "last").ToList();
        if (last.Count == 0) return null;
        string id = S(account, "id");
        JObj next = Obj(news, "next");
        var results = last.Where(r => !Is(r, "banked")).Select(r => Got(id, r)).ToList();
        bool coming = next != null && Now < N(next, "until") && !(N(last[0], "at") > N(next, "at"));
        if (coming) { next = next.Copy(); next.Remove("until"); }
        return O("last", last[0].Copy().Put("got", Got(id, last[0])), "next", coming ? next : null,
            "never", results.Count(r => r == false) >= 2 && !results.Contains(true)); // 前几次都没收到,多半不在范围里
    }

    /// <summary>托盘说一声:刚重置了、刚宣布要重置。收不到的号不打扰</summary>
    public IEnumerable<JObj> Alerts()
    {
        if (!Yes(Store.Settings["notify"])) yield break;
        JObj mine = Store.Accounts.Select(View).FirstOrDefault(v => v != null && !Is(v, "never"));
        if (mine == null) yield break;
        JObj last = Obj(mine, "last"), next = Obj(mine, "next");
        if (Now - N(last, "at") < 3 * HOUR) yield return O("key", "cx|" + S(last, "id"), "title", Is(last, "banked") ? "Codex 送了一次重置" : "Codex 额度重置了", "body", last["text"]);
        if (next != null && Now - N(next, "at") < 12 * HOUR) yield return O("key", "cx|" + S(next, "id"), "title", "Codex 预告要重置", "body", next["text"]);
    }
}
