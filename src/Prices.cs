// 按 API 单价折算(美元 / 百万 token)。订阅用户并不按这个付钱,只用来衡量"用掉了多少价值"。
// 优先级:用户改过的价(prices.json,设置页可改)> 公开价目表(LiteLLM,每天更新)
// > 内置的 Claude 官方价(价目表里没有或还没下载到时兜底;价目表缺的 fast 倍率也从这里补)
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

/// <summary>一组请求按四项分开算的钱:普通输入和缓存写入是缓存外,缓存读取是缓存内,再加输出</summary>
internal struct Cost
{
    public double Input, CacheRead, CacheWrite, Output;
    public double Sum { get { return Input + CacheRead + CacheWrite + Output; } }
}

internal sealed class Prices : Kit
{
    private static readonly string UserFile = Path.Combine(Store.DataDir, "prices.json"), TableFile = Path.Combine(Store.DataDir, "price-table.json");
    private const string TableUrl = "https://raw.githubusercontent.com/BerriAI/litellm/main/model_prices_and_context_window.json";
    private const double TableVersion = 3; // 筛选规则变了就加一,下次启动重新下载
    // 只认模型原厂,不认转售商的价;顺序就是优先级(dashscope 也转售别家模型,所以靠后)
    private static readonly string[] Makers = { "openai", "anthropic", "gemini", "deepseek", "moonshot", "minimax", "zai", "xai", "dashscope" };
    private static readonly string[] Fields = { "input", "output", "cacheRead", "write5m", "write1h" };

    private static JObj P(double input, double output, double cacheRead, double write5m, double write1h, double fast = 0, double longOver100k = 0)
    {
        return O("input", input, "output", output, "cacheRead", cacheRead, "write5m", write5m, "write1h", write1h, "fast", If(fast > 0, fast), "longOver100k", If(longOver100k > 0, longOver100k));
    }
    // Claude:platform.claude.com/docs/en/about-claude/pricing(2026-12-26 查询)
    private static readonly JObj BuiltIn = O(
        "claude-fable-5-2", P(8, 40, 0.2, 10, 16, 2),
        "claude-fable-5-1", P(10, 50, 0.25, 12.5, 20),
        "claude-fable-5", P(10, 50, 1, 12.5, 20),
        "claude-opus-5-6", P(4, 20, 0.2, 5, 8, 2),
        "claude-opus-5-5", P(4, 20, 0.2, 5, 8, 2),
        "claude-opus-5", P(5, 25, 0.5, 6.25, 10, 2),
        "claude-opus-4", P(5, 25, 0.5, 6.25, 10),
        "claude-sonnet-5-6", P(2, 10, 0.1, 2.5, 4),
        "claude-sonnet-5-5", P(2, 10, 0.1, 2.5, 4),
        "claude-sonnet-5", P(2, 10, 0.2, 2.5, 4),
        "claude-sonnet-4", P(3, 15, 0.3, 3.75, 6),
        "claude-haiku-5-5", P(0.1, 0.5, 0.01, 0.125, 0.2, 0, 5),
        "claude-haiku-4-5", P(1, 5, 0.1, 1.25, 2));

    // ---------- 公开价目表 ----------
    /// <summary>取某一档(长上下文 tier、优先档 pr)写明了的那几项。每 token 的价 → 每百万</summary>
    private static JObj Pick(JObj e, string tier, string pr)
    {
        var found = new JObj();
        string[] names = { "input_cost_per_token", "output_cost_per_token", "cache_read_input_token_cost", "cache_creation_input_token_cost", "cache_creation_input_token_cost_above_1hr" };
        for (int i = 0; i < names.Length; i++)
        {
            object v = e[names[i] + tier + pr];
            if (IsNumber(v) && N(v) >= 0) found[Fields[i]] = Round(N(v) * 1e12) / 1e6;
        }
        return found;
    }
    /// <summary>缓存价没写的按输入价算</summary>
    private static JObj Complete(JObj r)
    {
        object write5m = r["write5m"] ?? r["input"];
        return r.Copy().Put("cacheRead", r["cacheRead"] ?? r["input"]).Put("write5m", write5m).Put("write1h", r["write1h"] ?? write5m);
    }
    public static JObj FromTable(JObj e)
    {
        JObj b = Pick(e, "", ""), priority = Pick(e, "", "_priority");
        if (!b.Has("input") || !b.Has("output")) return null;
        JObj result = Complete(b), ultra = Pick(e, "", "_ultrafast");
        if (priority.Has("input")) result["priority"] = Complete(b.Copy().Put(priority));
        if (ultra.Has("input")) result["ultrafast"] = Complete(b.Copy().Put(ultra));
        var cuts = e.Keys.Select(k => Part("^input_cost_per_token_above_([0-9]+)k_tokens$", k)).Where(k => k != "").Select(k => N(k)).OrderBy(k => k).ToList();
        if (cuts.Count > 0) result["tiers"] = new JArr(cuts.Select(k =>
        {
            string t = "_above_" + k + "k_tokens";
            JObj tier = O("above", k * 1000).Put(Complete(b.Copy().Put(Pick(e, t, "")))), more = Pick(e, t, "_priority");
            if (more.Has("input")) tier["priority"] = Complete(b.Copy().Put(more));
            more = Pick(e, t, "_ultrafast");
            if (more.Has("input")) tier["ultrafast"] = Complete(b.Copy().Put(more));
            return tier;
        }));
        double fast = N(e, "provider_specific_entry", "fast");
        if (fast > 0) result["fast"] = fast;
        return result;
    }

    private static double tableTime;
    private static JObj tableKept = O();
    private static JObj Table()
    {
        var info = new FileInfo(TableFile);
        if (info.Exists && TimeOf(info) != tableTime) { tableTime = TimeOf(info); tableKept = TryJson(TableFile) as JObj ?? tableKept; }
        return tableKept;
    }

    /// <summary>一天最多下载一次;下载失败就继续用上一份。请求里不带任何本机信息</summary>
    private static async Task Refresh()
    {
        JObj current = Table();
        if (N(current, "version") == TableVersion && Now - N(current, "fetchedAt") < DAY) return;
        Reply res = await Http.Ask(TableUrl, 30000);
        if (!res.Ok) throw new Trouble("HTTP " + res.Status);
        string text = await Task.Run(() =>
        {
            var prices = new JObj();
            string key = "^(?:(?:" + string.Join("|", Makers) + ")/)?[^/]+$";
            foreach (var p in Json.Read(res.Text) as JObj ?? O())
            {
                string name = p.Key.ToLowerInvariant();
                JObj e = p.Value as JObj;
                if (e == null || prices.Has(name) || !Test(key, name)) continue;
                JObj found = FromTable(e);
                if (found != null) prices[name] = found;
                else if (e["alias_of"] is string) prices[name] = O("alias", S(e, "alias_of").ToLowerInvariant());
            }
            if (prices.Count < 100) throw new Trouble("价目表内容异常");
            return Json.Write(O("version", TableVersion, "fetchedAt", Now, "prices", prices));
        });
        WriteWhole(TableFile, text);
    }
    public static async void Update()
    {
        if (!Yes(Store.Settings["autoPrices"])) return;
        try { await Refresh(); } catch (Exception e) { Log.Write("价目表更新失败:" + Http.Explain(e).Message); }
    }

    // ---------- 用户自己改的价 ----------
    private static JObj Overrides() { return TryJson(UserFile) as JObj ?? O(); }
    // 早期版本第一次运行时把内置价整份写进了 prices.json,会挡住内置价的更新:和内置一样的条目去掉
    public static void Start()
    {
        if (!File.Exists(UserFile)) { WriteWhole(UserFile, "{}"); return; }
        JObj user = Overrides(), kept = new JObj();
        foreach (var p in user) if (Json.Write(p.Value) != Json.Write(BuiltIn[p.Key]) || BuiltIn[p.Key] == null) kept[p.Key] = p.Value;
        if (kept.Count < user.Count) WriteWhole(UserFile, Json.Write(kept, 2));
    }
    /// <summary>price 为 null 时去掉自定义,回到默认</summary>
    public static void Set(string model, JObj price)
    {
        string key = (model ?? "").Trim().ToLowerInvariant();
        if (key == "" || key.Length > 200) throw new Trouble("模型名不对");
        JObj user = Overrides();
        foreach (string k in user.Keys.ToList()) if (k.ToLowerInvariant() == key) user.Remove(k);
        if (price != null)
        {
            Func<string, double?> read = f =>
            {
                object v = price[f];
                if (v == null || v is string && ((string)v).Trim() == "") return null;
                double? n = Num(v);
                if (n == null || n < 0) throw new Trouble("单价要是不小于 0 的数字");
                return n;
            };
            double? input = read("input"), output = read("output"), write5m = read("write5m") ?? input;
            if (input == null || output == null) throw new Trouble("输入价和输出价都要填");
            user[key] = O("input", input, "output", output, "cacheRead", read("cacheRead") ?? input, "write5m", write5m, "write1h", read("write1h") ?? write5m);
        }
        WriteWhole(UserFile, Json.Write(user, 2));
    }

    // ---------- 查价与计算 ----------
    private sealed class Rate
    {
        public double Input, Output, CacheRead, Write5m, Write1h, Fast, Above;
        public Rate Priority, Ultrafast;
        public Rate[] Tiers = new Rate[0];
        public Rate(JObj p)
        {
            Input = N(p, "input"); Output = N(p, "output"); CacheRead = N(p, "cacheRead"); Write5m = N(p, "write5m"); Write1h = N(p, "write1h"); Fast = N(p, "fast"); Above = N(p, "above");
            if (p["priority"] != null) Priority = new Rate((JObj)p["priority"]);
            if (p["ultrafast"] != null) Ultrafast = new Rate((JObj)p["ultrafast"]);
            Tiers = Objs(p, "tiers").Select(t => new Rate(t)).ToArray();
        }
    }
    private sealed class Found { public JObj Price; public string Source, As; public Rate Rate; public double Peak = 1, Calm = 1; }

    /// <summary>Codex 的服务档:0 普通,1 优先,2 极速</summary>
    public static int Speed(string tier) { return tier == "ultrafast" ? 2 : tier == "priority" || tier == "fast" ? 1 : 0; }

    // DeepSeek 分峰谷:北京时间周一至周五 9–12 点、14–18 点是高峰,其余时间和中国法定节假日半价(api-docs.deepseek.com/quick_start/pricing)。
    // 下面是落在周一到周五的放假日,国务院每年 11 月公布下一年的;没列出的年份只看星期几
    private static readonly string[] Holidays =
    {
        "2026-09-25", "2026-10-01", "2026-10-02", "2026-10-05", "2026-10-06", "2026-10-07",
        "2027-01-01", "2027-02-05", "2027-02-08", "2027-02-09", "2027-02-10", "2027-02-11", "2027-02-12", "2027-04-05", "2027-05-03", "2027-05-04", "2027-05-05",
        "2027-06-09", "2027-09-15", "2027-10-01", "2027-10-04", "2027-10-05", "2027-10-06", "2027-10-07",
    };
    /// <summary>SQL:这个请求发出时是哪一档。0 不分时段,1 空闲,2 高峰。峰谷从北京时间 2026-08-17 起</summary>
    public static readonly string Hours = Swap("@", "CASE WHEN model NOT LIKE '%deepseek%' OR ts-ms < 1786896000000 THEN 0 WHEN strftime('%w',@) BETWEEN '1' AND '5' AND strftime('%H',@) IN ('01','02','03','06','07','08','09') AND date(@) NOT IN ('"
        + string.Join("','", Holidays) + "') THEN 2 ELSE 1 END", "(ts-ms)/1000,'unixepoch'");
    private static readonly Dictionary<string, double> CalmInput = new Dictionary<string, double> { { "flash", 0.15 }, { "pro", 0.66 } };

    private readonly JObj own = new JObj(), table;
    private readonly List<string> custom;
    private readonly Dictionary<string, Found> known = new Dictionary<string, Found>();
    public readonly object FetchedAt;
    /// <summary>长上下文的分界点,从大到小。统计时要按它们给请求分组</summary>
    public readonly List<double> Cuts;

    public Prices()
    {
        JObj user = new JObj();
        foreach (var p in Overrides()) user[p.Key.ToLowerInvariant()] = p.Value;
        custom = user.Keys.ToList();
        foreach (var p in BuiltIn.Copy().Put(user))
        {
            JObj v = p.Value as JObj ?? O();
            double k = N(v, "longOver100k");
            own[p.Key] = k == 0 ? v : v.Copy().Put("tiers", A(O("above", 100000).Put(new JObj().Put("input", N(v, "input") * k).Put("output", N(v, "output") * k).Put("cacheRead", N(v, "cacheRead") * k).Put("write5m", N(v, "write5m") * k).Put("write1h", N(v, "write1h") * k))));
        }
        JObj got = Table();
        table = Obj(got, "prices") ?? O();
        FetchedAt = got["fetchedAt"];
        Cuts = own.Values.Concat(table.Values).SelectMany(p => Objs(p, "tiers")).Select(t => N(t, "above")).Where(a => a == Math.Floor(a)).Distinct().OrderByDescending(a => a).ToList();
    }

    private JObj Listed(string name)
    {
        foreach (string prefix in new[] { "" }.Concat(Makers.Select(m => m + "/")))
        {
            JObj p = table[prefix + name] as JObj;
            string alias = S(p, "alias");
            if (alias != "") p = (table[alias] ?? table[prefix + alias]) as JObj;
            if (p != null && S(p, "alias") == "") return p;
        }
        return null;
    }
    private Found Look(string model)
    {
        Found f;
        if (known.TryGetValue(model, out f)) return f;
        string exact = Swap(@"\[[^\]]*\]$", model.ToLowerInvariant(), "");
        // 去掉日期、思考档位这类后缀:claude-opus-5-5-high → claude-opus-5-5,gemini-4-hydrogen-tiered-high → gemini-4-hydrogen
        string plain = Swap("-tiered$", Swap("-(thinking|minimal|low|medium|high|xhigh|max)$", Swap("-[0-9]{8}$", exact, ""), ""), "");
        // Codex 自动审查的真实型号日志里没有,按 OpenAI 公布的 gpt-5.6-luna 估
        string stand = exact == "codex-auto-review" ? "gpt-5.6-luna" : "";
        string[] names = stand == "" ? new[] { exact, plain } : new[] { exact, stand };
        f = new Found { Source = "none" };
        string mine = names.FirstOrDefault(n => custom.Contains(n));
        if (mine != null) f = new Found { Price = (JObj)own[mine], Source = "custom" };
        else if (exact.StartsWith("ollama/")) f = new Found { Price = P(0, 0, 0, 0, 0), Source = "local" }; // 本机跑的模型
        else foreach (string name in names)
            {
                JObj found = Listed(name), builtin = own[name] as JObj;
                if (found != null) { f = new Found { Price = Yes(Get(builtin, "fast")) && !Yes(found["fast"]) ? found.Copy().Put("fast", builtin["fast"]) : found, Source = "table" }; break; }
                if (builtin != null) { f = new Found { Price = builtin, Source = "builtin" }; break; }
            }
        if (f.Price != null) f.Rate = new Rate(f.Price);
        if (stand != "" && f.Source == "table" && Listed(exact) == null) f.As = stand;
        // 价目表写的是高峰价,空闲时段减半;哪天改写空闲价了,就反过来高峰翻倍
        string kind = f.Source == "table" ? Part(@"deepseek-(?:v4(?:[.p-]1)?-)?(flash|pro)(?:$|[-:@])", exact) : "";
        if (kind != "") { bool calm = f.Rate.Input == CalmInput[kind]; f.Peak = calm ? 2 : 1; f.Calm = calm ? 1 : 0.5; }
        return known[model] = f;
    }

    /// <summary>查不到单价返回 null。fast 是服务档,tier 是这组请求超过的最大分界点,hours 是 DeepSeek 的时段</summary>
    public Cost? Of(string model, double input, double cacheWrite, double cacheWrite1h, double cacheRead, double output, double fast, double tier, double hours)
    {
        Found found = Look(model);
        Rate p = found.Rate;
        if (p == null) return null;
        Rate r = p;
        foreach (Rate t in p.Tiers) if (tier >= t.Above) r = t;
        double multiplier = hours == 2 ? found.Peak : hours == 1 ? found.Calm : 1;
        if (fast != 0)
        {
            if (p.Fast != 0) multiplier = p.Fast; // Claude fast:整体乘倍数
            else if (fast == 2 && r.Ultrafast != null) r = r.Ultrafast; // Codex 极速档、优先档:单独的价
            else if (r.Priority != null) r = r.Priority;
        }
        double write1h = Math.Min(cacheWrite1h, cacheWrite);
        return new Cost
        {
            Input = multiplier * (input * r.Input) / 1e6, CacheRead = multiplier * (cacheRead * r.CacheRead) / 1e6,
            CacheWrite = multiplier * ((cacheWrite - write1h) * r.Write5m + write1h * r.Write1h) / 1e6, Output = multiplier * (output * r.Output) / 1e6,
        };
    }

    /// <summary>设置页用:出现过的模型现在按什么价算</summary>
    public JArr Listing(List<JObj> models)
    {
        var seen = new HashSet<string>(models.Select(m => S(m, "model").ToLowerInvariant()));
        return new JArr(models.Concat(custom.Where(k => !seen.Contains(k)).Select(k => O("model", k, "tokens", 0))).Select(m =>
        {
            Found f = Look(S(m, "model"));
            return O("model", m["model"], "tokens", m["tokens"], "source", f.Source, "tiered", List(f.Price, "tiers").Count > 0, "halfOff", f.Calm < 1, "as", f.As,
                "price", f.Price == null ? null : O(Fields.SelectMany(k => new[] { k, f.Price.Has(k) ? f.Price[k] : None }).ToArray()));
        }));
    }
}
