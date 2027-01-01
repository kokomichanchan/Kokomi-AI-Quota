// Codex:通过官方 `codex app-server` 协议读取账号与额度
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

internal sealed class Codex : Provider
{
    public Codex()
    {
        Type = "codex"; Name = "Codex"; Login = true;
        Fields = A(O("key", "configDir", "label", "CODEX_HOME 目录(留空=新建独立目录)", "placeholder", "例如 C:\\Users\\你\\.codex"));
    }

    /// <summary>calls:[名字, 方法, 参数]…。返回 { 名字: 回话 };额度(rate)拿到就算成功,附加信息超时不算失败</summary>
    private static async Task<JObj> Rpc(string bin, Dictionary<string, string> env, object[][] calls)
    {
        Child child = Tools.Spawn(bin, new[] { "app-server" }, env, Store.ProbeDir, true);
        var results = new JObj();
        Loop.Forget(Drain(child.Err), "codex");
        try
        {
            Action<JObj> say = msg =>
            {
                byte[] line = Utf8.GetBytes(Json.Write(msg) + "\n");
                try { child.In.Write(line, 0, line.Length); child.In.Flush(); } catch (IOException) { }
            };
            say(O("id", 0, "method", "initialize", "params", O("clientInfo", O("name", "ai-quota", "title", "AI Quota", "version", "1.0.0"))));
            Task late = Loop.Sleep(60000);
            var read = new StreamReader(child.Out, Utf8);
            while (results.Count < calls.Length)
            {
                Task<string> next = read.ReadLineAsync();
                bool timely = await Task.WhenAny(next, late) == next;
                string line = timely && next.Status == TaskStatus.RanToCompletion ? next.Result : null;
                if (line == null)
                {
                    if (results["rate"] != null) break;
                    throw new Trouble("unavailable", timely ? "codex 进程意外退出" : "Codex 响应超时");
                }
                JObj msg = Json.TryRead(line) as JObj;
                if (msg == null || !IsNumber(msg["id"])) continue;
                int id = (int)N(msg, "id");
                if (id == 0)
                {
                    say(O("method", "initialized"));
                    for (int i = 0; i < calls.Length; i++) say(O("id", i + 1, "method", calls[i][1], "params", calls[i][2]));
                }
                else if (id > 0 && id <= calls.Length) results[(string)calls[id - 1][0]] = msg;
            }
            return results;
        }
        finally { child.KillTree(); child.CloseStreams(); }
    }
    private static async Task Drain(Stream s) { var trash = new byte[4096]; try { while (await s.ReadAsync(trash, 0, trash.Length) > 0) { } } catch (IOException) { } catch (ObjectDisposedException) { } }

    // 账号级的官方 token 数(含其他设备)。服务器以后可能只给最近一段,所以和上次记下的合并
    private static JObj Official(JObj result, JObj previous)
    {
        if (result == null) return previous;
        var days = new Dictionary<string, object>();
        foreach (JObj d in Objs(previous, "daily")) days[S(d, "day")] = d["tokens"];
        foreach (JObj b in Objs(result, "dailyUsageBuckets")) days[S(b, "startDate")] = N(b, "tokens");
        return O("total", Num(Get(result, "summary", "lifetimeTokens")), "daily", new JArr(days.OrderByDescending(d => d.Key, StringComparer.Ordinal).Select(d => O("day", d.Key, "tokens", d.Value))));
    }

    private static JObj WindowFrom(JObj w, string id, string name)
    {
        double? mins = Num(w, "windowDurationMins");
        double m = mins ?? 0;
        string label = m == 300 ? "5 小时" : m == 1440 ? "每日" : m == 10080 ? "本周" : m >= 40000 ? "本月" : m == 0 ? "额度" : m >= 2880 ? Round(m / 1440) + " 天" : Round(m / 60) + " 小时";
        return O("id", id + ":" + (mins == null ? "null" : Json.Number(m)), "label", name != "" ? name + " · " + label : label, "usedPercent", ClampPct(N(w, "usedPercent")),
            "resetsAt", Yes(w["resetsAt"]) ? (object)(N(w, "resetsAt") * 1000) : null, "periodMs", m != 0 ? (object)(m * MINUTE) : null);
    }

    // 代号对照和 Codex 自己的叫法一致;Pro 按月费分三档,官方没有公布互相差几倍
    public static JObj PlanOf(string type)
    {
        string raw = type.ToLowerInvariant(), plan, scale = null;
        switch (raw)
        {
            case "": case "unknown": plan = null; break;
            case "prolite": plan = "Pro"; scale = "100"; break;
            case "pro": plan = "Pro"; scale = "200"; break;
            case "promax": plan = "Pro"; scale = "500"; break;
            case "team": case "self_serve_business_usage_based": plan = "Business"; break;
            case "self_serve_business_prolite": plan = "Business Premium"; break;
            case "business": case "ent26": plan = "Enterprise"; break;
            default: plan = raw.StartsWith("enterprise") ? "Enterprise" : string.Join(" ", raw.Split(new[] { '_' }, StringSplitOptions.RemoveEmptyEntries).Select(Cap)); break;
        }
        return O("plan", plan, "scale", scale);
    }

    private static Dictionary<string, string> EnvFor(string dir)
    {
        if (dir == "") return Tools.CleanEnv();
        Directory.CreateDirectory(dir);
        return Tools.CleanEnv("CODEX_HOME", dir);
    }

    public override async Task<JObj> Query(JObj account, Context ctx)
    {
        string bin = Tools.FindBinary("codex");
        if (bin == null) throw Missing("没找到 codex 命令(请安装 Codex 桌面版或 CLI)");
        JObj r = await Rpc(bin, EnvFor(DirOf(account)), new[] {
            new object[] { "account", "account/read", O("refreshToken", false) },
            new object[] { "rate", "account/rateLimits/read", O() },
            new object[] { "usage", "account/usage/read", null },
        });
        JObj acct = Obj(r, "account", "result", "account");
        if (acct == null) throw new Trouble("signed_out", "未登录");
        if (S(acct, "type") != "chatgpt") throw new Trouble("unavailable", "当前是 API Key 登录,没有订阅额度");
        JObj rate = Obj(r, "rate", "result");
        if (rate == null)
        {
            string msg = S(r, "rate", "error", "message");
            if (Test("401|unauthor|token|log ?in", msg, true)) throw new Trouble("signed_out", "登录已过期");
            throw new Trouble(Test("429|rate", msg, true) ? "rate_limited" : "unavailable", msg != "" ? Cut(msg, 160) : "没有拿到额度");
        }
        string chatgptId = S(r, "account", "result", "workspaceRouting", "chatgptAccountId");
        if (chatgptId == "") chatgptId = S(rate, "accountId");
        JArr windows = A(), balances = A(), notes = A();
        JObj byId = Obj(rate, "rateLimitsByLimitId");
        foreach (JObj set in byId != null && byId.Count > 0 ? byId.Values.OfType<JObj>() : new[] { Obj(rate, "rateLimits") ?? O() })
        {
            string limit = S(set, "limitId"), prefix = limit == "codex" ? "" : S(set, "limitName") != "" ? S(set, "limitName") : limit;
            foreach (string key in new[] { "primary", "secondary" })
            {
                JObj w = Obj(set, key);
                if (w == null) continue;
                JObj window = WindowFrom(w, limit + ":" + key, prefix);
                if (prefix != "") window["group"] = limit;
                windows.Add(window);
            }
            JObj credits = Obj(set, "credits");
            if (limit == "codex" && Yes(Get(credits, "hasCredits"))) balances.Add(O("id", "credits", "label", "附加积分", "amount", Num(credits, "balance"), "currency", Yes(credits["unlimited"]) ? "无限" : "积分"));
        }
        JObj reset = Obj(rate, "rateLimitResetCredits");
        if (Yes(Get(reset, "availableCount")))
        {
            // 最早到期的那张重置券什么时候作废,过期就白给了
            var ends = Objs(reset, "credits").Where(c => S(c, "status") == "available" && Yes(c["expiresAt"])).Select(c => N(c, "expiresAt")).ToList();
            DateTime until = ends.Count > 0 ? Local(ends.Min() * 1000) : DateTime.MinValue;
            notes.Add("可用的限额重置次数:" + S(reset, "availableCount") + (ends.Count > 0 ? ",最早 " + until.Month + "月" + until.Day + "日到期" : ""));
        }
        JObj usage = Obj(r, "usage", "result");
        double lifetime = N(usage, "summary", "lifetimeTokens");
        if (lifetime != 0) notes.Add("官方累计 token:" + Fixed(lifetime / 1e6, 1) + "M");
        string planType = S(rate, "rateLimits", "planType"), identity = "codex:" + S(acct, "email") + "|" + chatgptId;
        return PlanOf(planType != "" ? planType : S(acct, "planType"))
            .Put("identity", O("key", identity, "email", acct["email"])).Put("windows", windows).Put("balances", balances).Put("notes", notes)
            .Put("official", Official(usage, S(ctx.Previous, "identity", "key") == identity ? Obj(ctx.Previous, "official") : null));
    }

    public override JObj LoginCommand(JObj account)
    {
        string bin = Tools.FindBinary("codex"), dir = DirOf(account), label = S(account, "label");
        if (bin == null) throw Missing("没找到 codex 命令");
        if (dir != "") Directory.CreateDirectory(dir);
        return O("title", "登录 " + label, "bin", bin, "args", A("login"), "env", dir != "" ? O("CODEX_HOME", dir) : O(),
            "tips", A("正在为「" + label + "」登录 ChatGPT 账号。", "浏览器里登着别的号时,请用无痕窗口打开下面的链接。"));
    }
}
