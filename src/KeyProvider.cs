// 用 API Key 查余额 / 套餐额度的平台。每个账号一个 Key,可以挂任意多个。
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

internal sealed class KeyProvider : Provider
{
    private readonly Func<string, JObj, Task<JObj>> fetch;
    private KeyProvider(string type, string name, JArr fields, Func<string, JObj, Task<JObj>> ask) { Type = type; Name = name; Fields = fields; fetch = ask; }

    public override async Task<JObj> Query(JObj account, Context ctx)
    {
        JObj f = Obj(account, "fields") ?? O();
        string env = S(f, "envKey"), key = S(f, "apiKey");
        if (key == "" && env != "") key = Env(env);
        if (key == "") throw new Trouble("no_key", env != "" ? "环境变量 " + env + " 里没有 Key" : "还没填 API Key");
        key = key.Trim();
        return O("plan", null, "windows", A(), "balances", A(), "notes", A()).Put(await fetch(key, f)).Put("identity", O("key", Type + ":" + ShortHash(key), "email", "Key …" + Tail(key, 4)));
    }

    private static JArr KeyField(string env, params JObj[] more)
    {
        var fields = A(O("key", "apiKey", "label", "API Key", "secret", true), O("key", "envKey", "label", "或者填环境变量名(如 " + env + ")", "placeholder", env));
        fields.AddRange(more);
        return fields;
    }
    private static JObj Region() { return O("key", "region", "label", "站点", "options", A("cn", "global")); }
    private static JObj Bearer(string key) { return O("Authorization", "Bearer " + key); }
    private static async Task<JObj> Get(string url, string key) { return Http.Check(await Http.Query(url, Bearer(key))); }
    private static JObj Balance(string label, double? amount, string currency) { return O("id", label, "label", label, "amount", amount, "currency", currency); }
    /// <summary>会越花越少的余额:记下变化,好算花了多少</summary>
    private static JObj Purse(string label, double? amount, string currency) { return Balance(label, amount, currency).Put("track", true); }
    private static double? Time(object v) { if (v == null || v is string && (string)v == "") return null; double? n = Num(v); return n != null ? (n > 1e12 ? n : n * 1000) : When(v); }

    private static async Task<JObj> DeepSeek(string key, JObj f)
    {
        JObj j = await Get("https://api.deepseek.com/user/balance", key);
        var all = Objs(j, "balance_infos").Select(b => Purse("余额", Num(b, "total_balance"), S(b, "currency")).Put("id", "余额 " + S(b, "currency")).Put("granted", N(b, "granted_balance")).Put("toppedUp", Num(b, "topped_up_balance"))).ToList();
        // 有钱的币种优先,空币种不显示
        var funded = all.Where(b => N(b, "amount") > 0).ToList();
        if (funded.Count > 1) foreach (JObj b in funded) b["label"] = b["id"];
        var balances = funded.Count > 0 ? funded : all.Take(1).ToList();
        if (balances.Count == 0) balances.Add(Balance("余额", 0, "CNY"));
        return O("balances", new JArr(balances), "notes", j["is_available"] is bool && !(bool)j["is_available"] ? A("余额不足,API 已停用") : A());
    }

    private static async Task<JObj> OpenRouter(string key, JObj f)
    {
        JObj k = Obj(await Get("https://openrouter.ai/api/v1/key", key), "data") ?? O();
        JArr balances = A(), windows = A();
        Reply c = await Http.Query("https://openrouter.ai/api/v1/credits", Bearer(key));
        JObj d = Obj(c.Json, "data");
        if (c.Status == 200 && d != null) balances.Add(Purse("账户余额", N(d, "total_credits") - N(d, "total_usage"), "USD"));
        double? limit = Num(k, "limit"), left = Num(k, "limit_remaining"), used = Num(k, "usage");
        if (limit != null && limit != 0 && left != null) windows.Add(O("id", "key", "label", "Key 限额", "usedPercent", ClampPct((1 - left.Value / limit.Value) * 100), "resetsAt", null));
        if (used != null) balances.Add(Balance("此 Key 累计花费", used, "USD"));
        return O("balances", balances, "windows", windows);
    }

    private static async Task<JObj> Moonshot(string key, JObj f)
    {
        bool cn = S(f, "region") != "global";
        JObj j = await Get("https://api.moonshot." + (cn ? "cn" : "ai") + "/v1/users/me/balance", key);
        return O("balances", A(Purse("可用余额", Num(Obj(j, "data") ?? j, "available_balance"), cn ? "CNY" : "USD")));
    }

    private static async Task<JObj> SiliconFlow(string key, JObj f) { return O("balances", A(Purse("总余额", Num(Kit.Get(await Get("https://api.siliconflow.cn/v1/user/info", key), "data", "totalBalance")), "CNY"))); }

    private static async Task<JObj> Zhipu(string key, JObj f)
    {
        string url = (S(f, "region") == "global" ? "https://api.z.ai" : "https://open.bigmodel.cn") + "/api/monitor/usage/quota/limit";
        Reply res = await Http.Query(url, Bearer(key));
        if (res.Status == 401 || N(res.Json, "code") == 401) res = await Http.Query(url, O("Authorization", key));
        JObj j = Http.Check(res);
        if (j["success"] is bool && !(bool)j["success"]) throw new Trouble("unavailable", Cut(S(j, "msg") != "" ? S(j, "msg") : "接口返回失败", 160));
        var windows = A();
        foreach (JObj l in Objs(Kit.Get(j, "data", "limits") ?? j["limits"]))
        {
            double? percent = Num(l, "percentage");
            if (S(l, "type") == "TIME_LIMIT") windows.Add(O("id", "web", "label", "联网搜索(月)", "usedPercent", ClampPct(N(l, "usage") == 0 ? 0 : N(l, "currentValue") / N(l, "usage") * 100), "resetsAt", Time(l["nextResetTime"])));
            else if (percent != null) windows.Add(O("id", "tok" + S(l, "unit"), "label", N(l, "unit") == 6 ? "本周" : N(l, "unit") == 3 ? "5 小时" : "额度 " + S(l, "unit"), "usedPercent", ClampPct(percent.Value), "resetsAt", Time(l["nextResetTime"])));
        }
        if (windows.Count == 0) throw new Trouble("unavailable", "没有找到套餐额度(可能未订阅 Coding Plan)");
        string level = S(j, "data", "level");
        return O("windows", windows, "plan", level != "" ? level : null);
    }

    private static async Task<JObj> MiniMax(string key, JObj f)
    {
        JObj j = await Get((S(f, "region") == "global" ? "https://www.minimax.io" : "https://api.minimaxi.com") + "/v1/token_plan/remains", key);
        if (Yes(Kit.Get(j, "base_resp", "status_code"))) throw new Trouble("bad_key", Cut(S(j, "base_resp", "status_msg"), 160));
        var windows = A();
        foreach (JObj m in Objs(j["model_remains"] ?? Kit.Get(j, "data", "model_remains")))
            foreach (string[] kind in new[] { new[] { "current_interval", "5 小时", "end_time" }, new[] { "current_weekly", "本周", "weekly_end_time" } })
            {
                string model = S(m, "model_name");
                double? pct = Num(m, kind[0] + "_remaining_percent"), total = Num(m, kind[0] + "_total_count"), left = Num(m, kind[0] + "_usage_count"); // 该接口里这个字段实际是"剩余次数"
                double? used = pct != null ? 100 - pct : total > 0 && left != null ? (1 - left / total) * 100 : null;
                if (used != null) windows.Add(O("id", model + ":" + kind[0], "group", model, "label", model + " · " + kind[1], "usedPercent", ClampPct(used.Value), "resetsAt", Time(m[kind[2]])));
            }
        if (windows.Count == 0) throw new Trouble("unavailable", "没有找到套餐额度");
        return O("windows", windows);
    }

    private static async Task<JObj> KimiCode(string key, JObj f)
    {
        JObj j = await Get("https://api.kimi.com/coding/v1/usages", key);
        var windows = A();
        Action<string, string, JObj> add = (id, label, d) =>
        {
            double? limit = Num(d, "limit"), used = Num(d, "used") ?? (Num(d, "remaining") != null ? limit - Num(d, "remaining") : null);
            if (limit > 0 && used != null) windows.Add(O("id", id, "label", label, "usedPercent", ClampPct(used.Value / limit.Value * 100), "resetsAt", Time(Or(d["resetTime"], d["resetAt"], d["reset_at"]))));
        };
        int i = 0;
        foreach (JObj l in Objs(j, "limits"))
        {
            string unit = S(l, "window", "timeUnit");
            double span = N(l, "window", "duration"), hours = Test("MINUTE", unit, true) ? span / 60 : Test("HOUR", unit, true) ? span : span * 24;
            add("limit" + i++, hours != 0 ? Round(hours) + " 小时" : "短周期", Obj(l, "detail") ?? l);
        }
        add("week", "本周", Obj(j, "usage"));
        if (windows.Count == 0) throw new Trouble("unavailable", "没有找到套餐额度");
        return O("windows", windows);
    }

    /// <summary>New API / One API 类中转站的额度;NovelAI 的中转站没有 NovelAI 接口时也用这个查</summary>
    public static async Task<JObj> NewApi(string key, JObj f)
    {
        string root = Swap("/v1$", Swap("/+$", S(f, "baseUrl"), ""), "");
        if (!Test("^https?://", root)) throw new Trouble("no_key", "请填写 http(s):// 开头的站点地址");
        JObj sub = await Get(root + "/v1/dashboard/billing/subscription", key);
        JObj use = await Get(root + "/v1/dashboard/billing/usage?start_date=" + UtcDay(Now - 99 * DAY) + "&end_date=" + UtcDay(Now + DAY), key);
        double? limit = Num(sub, "hard_limit_usd");
        double used = N(use, "total_usage") / 100;
        if (limit == null) throw new Trouble("unavailable", "这个站点不支持额度查询接口");
        double total = limit.Value;
        if (total >= 1e8) return O("balances", A(Balance("已用", used, "USD")), "notes", A("此 Key 为无限额度"));
        return O("balances", A(Purse("剩余", total - used, "USD").Put("total", total).Put("used", used)),
            "windows", total > 0 ? A(O("id", "quota", "label", "总额度", "usedPercent", ClampPct(used / total * 100), "resetsAt", null)) : A());
    }

    private static object Dig(object from, string path)
    {
        foreach (string step in path.Split(new[] { '.' }, StringSplitOptions.RemoveEmptyEntries)) { int i; from = from is JArr && int.TryParse(step, out i) ? Kit.Get(from, i) : Kit.Get(from, step); }
        return from;
    }
    private static async Task<JObj> Custom(string key, JObj f)
    {
        if (!Test("^https?://", S(f, "url"))) throw new Trouble("no_key", "请填写 http(s):// 开头的查询地址");
        string header = S(f, "header") != "" ? S(f, "header") : "Authorization: Bearer {key}";
        int colon = header.IndexOf(':');
        string name = (colon < 0 ? header : header.Substring(0, colon)).Trim(), value = colon < 0 ? "" : header.Substring(colon + 1).Trim();
        JObj j = Http.Check(await Http.Query(S(f, "url"), O(name, value.Replace("{key}", key))));
        JArr balances = A(), windows = A();
        double? amount = Num(Dig(j, S(f, "balancePath"))), pct = Num(Dig(j, S(f, "percentPath")));
        if (S(f, "balancePath") != "" && amount != null) balances.Add(Purse("余额", amount, S(f, "currency")));
        if (S(f, "percentPath") != "" && pct != null) windows.Add(O("id", "pct", "label", "额度", "usedPercent", ClampPct(pct.Value), "resetsAt", null));
        if (balances.Count == 0 && windows.Count == 0) throw new Trouble("unavailable", "按你填的字段路径没取到数字");
        return O("balances", balances, "windows", windows);
    }

    public static KeyProvider[] Every()
    {
        var newapi = A(O("key", "baseUrl", "label", "站点地址", "placeholder", "https://api.example.com"));
        newapi.AddRange(KeyField("OPENAI_API_KEY"));
        var custom = A(O("key", "url", "label", "查询地址(GET,返回 JSON)", "placeholder", "https://…/balance"));
        custom.AddRange(KeyField("MY_API_KEY", O("key", "header", "label", "认证头(默认 Authorization: Bearer {key})", "placeholder", "Authorization: Bearer {key}"),
            O("key", "balancePath", "label", "余额字段路径", "placeholder", "data.balance"), O("key", "percentPath", "label", "已用百分比字段路径(可选)", "placeholder", "data.used_percent"), O("key", "currency", "label", "单位", "placeholder", "CNY")));
        return new[] {
            // 接口只给余额;账单页能导出账单,导进来补上以前的花费
            new KeyProvider("deepseek", "DeepSeek", KeyField("DEEPSEEK_API_KEY"), DeepSeek) { BillPage = "https://platform.deepseek.com/usage" },
            new KeyProvider("zhipu", "智谱 GLM Coding Plan", KeyField("ZAI_API_KEY", Region()), Zhipu),
            new KeyProvider("moonshot", "Kimi 开放平台(Moonshot)", KeyField("MOONSHOT_API_KEY", Region()), Moonshot),
            new KeyProvider("kimicode", "Kimi Code 套餐", KeyField("KIMI_API_KEY"), KimiCode),
            new KeyProvider("minimax", "MiniMax Token Plan", KeyField("MINIMAX_API_KEY", Region()), MiniMax),
            new KeyProvider("siliconflow", "硅基流动", KeyField("SILICONFLOW_API_KEY"), SiliconFlow),
            new KeyProvider("openrouter", "OpenRouter", KeyField("OPENROUTER_API_KEY"), OpenRouter),
            new KeyProvider("newapi", "中转站(New API / One API)", newapi, NewApi),
            new KeyProvider("custom", "自定义接口", custom, Custom),
        };
    }
}
