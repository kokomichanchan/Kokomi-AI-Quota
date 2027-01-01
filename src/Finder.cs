// 在这台电脑上找一找:装了哪些 agent、登着哪些订阅、别的工具里配过哪些 API。
// 订阅直接加上(走各家官方命令行查,不读它们的登录令牌);API Key 只列出来,用户点了才加。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

internal sealed class Finder : Kit
{
    // ---------- 订阅 ----------
    /// <summary>本机登着的订阅:[{ provider, dir, own }]。只看登录文件在不在,不打开它</summary>
    private static async Task<List<JObj>> Subscriptions()
    {
        var found = new List<JObj>();
        Action<string, string, string, string> both = (type, home, file, env) =>
        {
            if (Tools.FindBinary(type) == null) return;
            string usual = Path.Combine(Store.Home, home), other = Env(env);
            if (File.Exists(Path.Combine(usual, file))) found.Add(O("provider", type, "useDefault", true));
            if (other != "" && Path.GetFullPath(other) != usual && File.Exists(Path.Combine(other, file))) found.Add(O("provider", type, "fields", O("configDir", Path.GetFullPath(other))));
        };
        both("claude", ".claude", ".credentials.json", "CLAUDE_CONFIG_DIR");
        both("codex", ".codex", "auth.json", "CODEX_HOME");
        string agy = Tools.FindBinary("agy");
        if (agy != null)
        {
            Ran status = await Tools.Run(agy, new[] { "login", "--status" }, Tools.CleanEnv(), Store.ProbeDir, 30000);
            if (Test(@"[\w.+-]+@[\w-]+\.[\w.-]+", status.Out)) found.Add(O("provider", "antigravity", "useDefault", true));
        }
        return found;
    }

    private static string DirOf(JObj fields) { string dir = S(fields, "configDir"); return dir == "" ? "" : Path.GetFullPath(dir).ToLowerInvariant(); }
    private static bool Already(JObj s) { return Store.Accounts.Any(a => S(a, "provider") == S(s, "provider") && DirOf(Obj(a, "fields")) == DirOf(Obj(s, "fields"))); }
    private static string LoginId(JObj s) { string dir = DirOf(Obj(s, "fields")); return "login:" + S(s, "provider") + ":" + (dir != "" ? ShortHash(dir) : "main"); }
    private static string AddLogin(JObj s) { return S(Accounts.Add(S(s, "provider"), "", Obj(s, "fields"), Is(s, "useDefault")), "id"); }

    /// <summary>第一次启动:把登着的订阅加进来</summary>
    public static async Task Discover()
    {
        foreach (JObj s in await Subscriptions())
        {
            if (Already(s)) continue;
            Loop.Forget(App.Quota.Refresh(AddLogin(s)), "查询");
            App.Changed();
        }
        App.Scanner.Run();
    }

    // ---------- API ----------
    private static readonly JObj Variables = O("DEEPSEEK_API_KEY", "deepseek", "OPENROUTER_API_KEY", "openrouter", "MOONSHOT_API_KEY", "moonshot", "KIMI_API_KEY", "kimicode", "SILICONFLOW_API_KEY", "siliconflow",
        "ZAI_API_KEY", "zhipu", "ZHIPUAI_API_KEY", "zhipu", "BIGMODEL_API_KEY", "zhipu", "MINIMAX_API_KEY", "minimax");
    private static readonly string[][] Hosts = {
        new[] { @"deepseek\.com", "deepseek" }, new[] { @"openrouter\.ai", "openrouter" }, new[] { @"siliconflow\.(cn|com)", "siliconflow" }, new[] { @"kimi\.com", "kimicode" },
        new[] { @"moonshot\.cn", "moonshot", "cn" }, new[] { @"moonshot\.ai", "moonshot", "global" }, new[] { @"bigmodel\.cn", "zhipu", "cn" }, new[] { @"z\.ai", "zhipu", "global" },
        new[] { @"minimaxi\.com", "minimax", "cn" }, new[] { @"minimax\.io", "minimax", "global" },
    };

    /// <summary>一个地址该用哪种平台查;查不了的(官方的、本机的)返回 null</summary>
    private static JObj ByAddress(string url)
    {
        Uri u;
        if (!Uri.TryCreate(url, UriKind.Absolute, out u) || (u.Scheme != "http" && u.Scheme != "https")) return null;
        string host = u.Host;
        if (Test(@"(^|\.)(openai\.com|anthropic\.com|googleapis\.com|chatgpt\.com|azure\.com|amazonaws\.com)$", host) || Test(@"^(localhost|127\.|0\.0\.0\.0|\[|10\.|192\.168\.)", host)) return null;
        string[] known = Hosts.FirstOrDefault(h => Test(@"(^|\.)" + h[0] + "$", host));
        return known != null ? O("provider", known[1], "fields", known.Length > 2 ? O("region", known[2]) : O()) : O("provider", "newapi", "fields", O("baseUrl", u.GetLeftPart(UriPartial.Authority)), "host", host);
    }

    /// <summary>Codex 配置(TOML)里的 [model_providers.xx]:地址和 Key 所在的环境变量</summary>
    private static List<JObj> TomlProviders(string text)
    {
        var list = new List<JObj>();
        JObj current = null;
        foreach (string line in text.Replace("\r", "").Split('\n'))
        {
            var section = Find(@"^\s*\[(.+?)\]\s*(#.*)?$", line);
            if (section.Success) { current = section.Groups[1].Value.StartsWith("model_providers.") ? O() : null; if (current != null) list.Add(current); continue; }
            var pair = Find("^\\s*(base_url|env_key|name)\\s*=\\s*[\"'](.*?)[\"']", line);
            if (current != null && pair.Success) current[pair.Groups[1].Value] = pair.Groups[2].Value;
        }
        return list;
    }

    /// <summary>别的工具里配过的 API:[{ provider, fields, from, name }],fields 里带着 Key,只在内存里用</summary>
    private static List<JObj> ApiKeys()
    {
        var found = new List<JObj>();
        // key:Key 本身,或者 env:放 Key 的环境变量名
        Action<string, string, string, string, string> put = (url, key, env, from, name) =>
        {
            JObj kind = url == "" ? null : ByAddress(url);
            if (kind == null || (env != "" ? Env(env) : key) == "") return;
            found.Add(O("provider", kind["provider"], "fields", ((JObj)kind["fields"]).Put(env != "" ? "envKey" : "apiKey", env != "" ? env : key), "from", from, "name", name != "" ? name : S(kind, "host")));
        };
        Action<object, string, string> claude = (settings, from, name) =>
        {
            string key = S(settings, "env", "ANTHROPIC_AUTH_TOKEN");
            put(S(settings, "env", "ANTHROPIC_BASE_URL"), key != "" ? key : S(settings, "env", "ANTHROPIC_API_KEY"), "", from, name);
        };
        foreach (var v in Variables) if (Env(v.Key) != "") found.Add(O("provider", v.Value, "fields", O("envKey", v.Key), "from", "环境变量 " + v.Key, "name", ""));
        claude(TryJson(Store.Home, ".claude", "settings.json"), "Claude Code 的设置", "");
        foreach (JObj p in TomlProviders(TryText(Store.Home, ".codex", "config.toml"))) if (S(p, "env_key") != "") put(S(p, "base_url"), "", S(p, "env_key"), "Codex 的设置", S(p, "name"));
        // CC Switch 存的各套配置
        string store = Path.Combine(Store.Home, ".cc-switch", "cc-switch.db");
        if (File.Exists(store))
        {
            try
            {
                using (var db = new Db(store, true))
                    foreach (JObj row in db.All("SELECT app_type, name, settings_config FROM providers WHERE app_type IN ('claude','codex')"))
                    {
                        object settings = Json.TryRead(S(row, "settings_config"));
                        if (S(row, "app_type") == "claude") claude(settings, "CC Switch", S(row, "name"));
                        else foreach (JObj p in TomlProviders(S(settings, "config"))) put(S(p, "base_url"), S(settings, "auth", "OPENAI_API_KEY"), "", "CC Switch", S(row, "name"));
                    }
            }
            catch (SqlError e) { Log.Error("读 CC Switch 的配置", e); }
        }
        // OpenCode 登记的 API(登录类的不看)
        JObj names = O("deepseek", "https://api.deepseek.com", "openrouter", "https://openrouter.ai", "moonshotai", "https://api.moonshot.ai", "moonshotai-cn", "https://api.moonshot.cn", "zhipuai", "https://open.bigmodel.cn",
            "zai", "https://api.z.ai", "siliconflow", "https://api.siliconflow.cn", "minimax", "https://api.minimax.io");
        foreach (var entry in TryJson(Store.Home, ".local", "share", "opencode", "auth.json") as JObj ?? O()) if (S(entry.Value, "type") == "api") put(S(names, entry.Key), S(entry.Value, "key"), "", "OpenCode", "");
        return found;
    }

    private static string ValueOf(JObj fields) { string key = S(fields, "apiKey"), env = S(fields, "envKey"); return (key != "" ? key : env != "" ? Env(env) : "").Trim(); }
    /// <summary>去掉重复的和已经加过的。id 是 Key 的指纹,页面上只见得到它</summary>
    private static List<JObj> NewKeys()
    {
        var known = new HashSet<string>(Store.Accounts.Select(a => ValueOf(Obj(a, "fields"))).Where(v => v != "").Select(ShortHash));
        return ApiKeys().Where(k => ValueOf(Obj(k, "fields")) != "").Select(k => k.Put("id", ShortHash(ValueOf(Obj(k, "fields"))))).Where(k => known.Add(S(k, "id"))).ToList();
    }

    /// <summary>给页面看的清单,不含 Key</summary>
    public static async Task<JObj> OnThisPc()
    {
        var records = App.Db.All("SELECT source, count(*) n FROM usage WHERE machine='' GROUP BY source").ToDictionary(r => S(r, "source"), r => r["n"]);
        var agents = Scanner.Sources(new JObj[0]).Select(s => s.Name).Distinct().Select(s => O("source", s, "records", records.ContainsKey(s) ? records[s] : 0)).ToList();
        var logins = (await Subscriptions()).Where(s => !Already(s)).Select(s => O("id", LoginId(s), "provider", s["provider"], "from", S(s, "fields", "configDir") != "" ? S(s, "fields", "configDir") : "本机登着的账号"));
        return O("agents", new JArr(agents), "logins", new JArr(logins), "keys", new JArr(NewKeys().Select(k => O("id", k["id"], "provider", k["provider"], "from", k["from"], "name", k["name"]))));
    }

    /// <summary>加上用户勾选的,返回账号编号</summary>
    public static async Task<List<string>> Add(JArr ids)
    {
        var wanted = new HashSet<string>(ids.Select(Str));
        var logins = wanted.Any(id => id.StartsWith("login:")) ? (await Subscriptions()).Where(s => wanted.Contains(LoginId(s)) && !Already(s)).ToList() : new List<JObj>();
        var keys = NewKeys().Where(k => wanted.Contains(S(k, "id"))).ToList();
        return logins.Select(AddLogin).Concat(keys.Select(k => S(Accounts.Add(S(k, "provider"), S(k, "provider") == "newapi" ? S(k, "name") : "", Obj(k, "fields")), "id"))).ToList();
    }
}
