// NovelAI 官方、Takoma 和其他兼容 NovelAI 接口的中转站:都是 GET /user/subscription,只查账号,不出图、不花额度。
// 登录码的整理办法和 Takoma 多出来的字段,都对着真账号核过
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

internal sealed class NovelAi : Provider
{
    private const string Official = "https://image.novelai.net", TakomaApi = "https://api.takoma.app";
    private const double Image = 26; // Takoma:一张标准图(1024×1024、23 步)折 26 点,它自己的页面也这么换算
    private const double Full = 1730; // 官方:满格约 1,730 张,同样按标准图算(journal.novelai.net/opus-usage-limit-explained)。Takoma 的 100% 正好是它的 5 倍
    private const double Forever = 4102444800000; // 2100 年:当成长期有效
    private const string BadCode = "Takoma 登录码格式不对,应该是 XXXX-XXXX-XXXX-XXXX";

    public NovelAi()
    {
        Type = "novelai"; Name = "NovelAI"; Pick = "NovelAI(含 Takoma 等中转站)";
        Fields = A(
            // 三种登录方式,选哪个就只显示它要填的;looks:粘进来的一看就是另一家的,自动切过去
            O("key", "site", "label", "登录方式", "tabs", A(
                O("id", "official", "name", "NovelAI 官方", "hint", "只查订阅档位、V5 额度和 Anlas,不出图。", "looks", "^\\s*(?:pst-|eyJ)"),
                O("id", "takoma", "name", "Takoma 中转", "hint", "登录码可在 Takoma 网页查看。只查套餐和额度,不出图。", "looks", "^[\\s-]*(?:[A-HJ-NP-Z2-9][\\s-]*){16}$"),
                O("id", "relay", "name", "其他中转站", "hint", "先按 NovelAI 的接口查,没有就按 New API / One API 的格式查。")), "start", "takoma"),
            O("key", "baseUrl", "label", "中转站地址", "placeholder", "https://api.example.com", "only", "relay"),
            O("key", "apiKey", "label", "Key", "secret", true, "per", O(
                "official", O("label", "API Token", "placeholder", "pst- 开头,在 NovelAI 网页「设置 → 账号」里生成"),
                "takoma", O("label", "Takoma 登录码", "placeholder", "XXXX-XXXX-XXXX-XXXX,大小写、空格和横杠不影响"),
                "relay", O("label", "中转站的 Key", "placeholder", "站点给你的 Key"))));
    }

    private static string PlainKey(string v) { return Swap(@"^(?:bearer[\s:]+)+", v.Normalize(NormalizationForm.FormKC).Trim(), "", true); }

    /// <summary>Takoma 登录码整理成 XXXX-XXXX-XXXX-XXXX:大小写、空格、横杠、全角都不影响。不是登录码返回空(字母表里没有 I、O、0、1)</summary>
    public static string TakomaCode(string value)
    {
        string v = Swap("[^A-Za-z0-9]", PlainKey(value), "").ToUpperInvariant();
        return Test("^[A-HJ-NP-Z2-9]{16}$", v) ? v.Substring(0, 4) + "-" + v.Substring(4, 4) + "-" + v.Substring(8, 4) + "-" + v.Substring(12) : "";
    }

    private struct Site { public string Kind, Base, Key; }

    /// <summary>填的内容 → 查哪里、用什么密钥。认不出来就不发:免得把一家的密钥发给另一家</summary>
    private static Site SiteOf(JObj fields)
    {
        string key = PlainKey(S(fields, "apiKey")), chosen = S(fields, "site"); // 表单里选的登录方式;没有就看密钥的样子
        if (key == "") throw new Trouble("no_key", chosen == "takoma" ? "还没填 Takoma 登录码" : chosen == "official" ? "还没填 API Token" : "还没填 Key");
        string typed = chosen == "takoma" || chosen == "official" ? "" : S(fields, "baseUrl").Trim(), code = TakomaCode(key);
        bool token = Test("^(?:pst-|eyJ)", key);
        if (chosen == "takoma" && code == "") throw new Trouble("bad_key", BadCode);
        if (chosen == "official" && (code != "" || !token)) throw new Trouble("bad_key", code != "" ? "这是 Takoma 登录码,登录方式要选「Takoma 中转」" : "NovelAI 的 API Token 以 pst- 开头");
        if (chosen == "relay" && typed == "") throw new Trouble("no_key", "还没填中转站地址");
        if (typed == "")
        {
            if (code != "") return new Site { Kind = "takoma", Base = TakomaApi, Key = code };
            if (token) return new Site { Kind = "official", Base = Official, Key = key };
            throw new Trouble("bad_key", "认不出这个密钥:NovelAI 的以 pst- 开头,Takoma 登录码是 16 位(没有 I、O、0、1),别的中转站还要填地址");
        }
        Uri url;
        if (!Uri.TryCreate(Test("^https?://", typed, true) ? typed : "https://" + typed, UriKind.Absolute, out url) || url.Host == "") throw new Trouble("no_key", "中转站地址不对,应该像 https://api.example.com");
        if (Test(@"(^|\.)takoma\.app$", url.Host, true))
        {
            if (code == "") throw new Trouble("bad_key", BadCode);
            return new Site { Kind = "takoma", Base = TakomaApi, Key = code };
        }
        string root = Swap("/(?:ai/generate-image|user/subscription)$", Swap("/+$", url.GetLeftPart(UriPartial.Path), ""), "");
        return new Site { Kind = Test(@"(^|\.)novelai\.net$", url.Host, true) ? "official" : "relay", Base = root, Key = key };
    }
    private static string KindOf(JObj fields) { if (S(fields, "site") == "takoma") return "takoma"; try { return SiteOf(fields).Kind; } catch (Trouble) { return ""; } }

    private static double? When2(object v) { double? n = Num(v); return n > 0 ? (n > 1e12 ? n : n * 1000) : null; }
    private static double Count(double credits) { return Math.Floor(credits / Image); }
    private static string Images(double percent) { return "约 " + Grouped(Round(percent * Full / 100)) + " 张"; }

    /// <summary>官方的 V5 用量:percent 是还剩多少,匀速回升,每 timeUntilNextPercent 秒涨 1%</summary>
    private static JObj OfficialV5(JObj u, double now, string site)
    {
        double? left = Num(u, "percent");
        if (left == null) return null;
        double step = N(u, "timeUntilNextPercent");
        bool below = Yes(u["isNegative"]);
        JObj w = O("id", "v5", "label", "V5 额度", "usedPercent", ClampPct(below ? 100 : 100 - left.Value), "resetsAt", null,
            "fullAt", left < 100 && step > 0 ? (object)(now + (100 - left.Value) * step * 1000) : null,
            "perDay", step > 0 ? (object)(DAY / 1000 / step) : null); // 每天恢复百分之几;实测 step 是固定值,不是倒计时
        // 别的中转站也许改过总量,不替它换算
        return site != "official" ? w : w.Put("detail", Images(below ? 0 : left.Value)).Put("perDayText", step > 0 ? Images(DAY / 1000 / step) : "");
    }

    private static string Until(double? t) { return t != null && t < Forever ? DayOf(t.Value) + " 起到期" : ""; }

    /// <summary>Takoma 的 Anlas 有有效期,过期后还能用几天(宽限),到点清零。只说最早没的那一批</summary>
    private static string AnlasDue(IEnumerable<JObj> list, double whole, double now)
    {
        var left = list.Select(x => new { Amount = N(x, "amount"), Ends = When2(x["expires_at"]), Last = When2(x["grace_ends_at"]) ?? When2(x["expires_at"]) })
            .Where(x => x.Amount > 0 && x.Last > now && x.Last < Forever).OrderBy(x => x.Last).FirstOrDefault();
        if (left == null) return "";
        string part = left.Amount < whole ? "其中 " + Grouped(left.Amount) + " " : "";
        return (left.Ends ?? 0) <= now ? part + "已过有效期,宽限到 " + DayOf(left.Last.Value) + ",之后清零" : part + DayOf(left.Ends.Value) + " 到期";
    }

    /// <summary>Takoma 的 V5 能量:会恢复的是套餐,一次性的是额度包</summary>
    private static void TakomaV5(JObj n5, double now, JArr windows, JArr balances)
    {
        foreach (JObj b in Objs(n5, "buckets"))
        {
            double? credits = Num(b, "available_credits");
            if (credits == null) continue;
            double left = credits.Value, total = N(b, "total_credits");
            if (S(b, "mode") == "oneshot")
            {
                if (Count(left) > 0) balances.Add(O("id", "pack", "label", "额度包", "amount", Count(left), "currency", "张", "due", Until(When2(b["next_expires_at"]))));
                continue;
            }
            if (total <= 0) continue;
            double daily = N(b, "daily_recovery_credits"), missing = total - left - N(b, "reserved_credits");
            // 百分比的取整和 Takoma 页面一样:往下取整,还够一张图就至少 1%
            double percent = Math.Max(left >= Image ? 1 : 0, Math.Min(100, Math.Floor(left * 100 / total)));
            windows.Add(O("id", "v5", "label", "V5 额度", "usedPercent", 100 - percent, "resetsAt", null, "detail", "约 " + Grouped(Count(left)) + " 张",
                "fullAt", daily > 0 && missing > 0 ? (object)(now + missing / daily * DAY) : null, "perDay", daily > 0 ? (object)(daily * 100 / total) : null,
                "perDayText", daily > 0 ? "约 " + Grouped(Round(daily / Image)) + " 张" : ""));
        }
    }

    private static bool IsSubscription(object j) { return j is JObj && (Num(Get(j, "tier")) != null || Yes(Get(j, "trainingStepsLeft")) || Yes(Get(j, "takoma"))); }

    public static JObj ReadSubscription(JObj j, string site, double now)
    {
        if (!IsSubscription(j)) throw new Trouble("unavailable", "返回的内容不是 NovelAI 的订阅信息");
        JObj tk = Obj(j, "takoma");
        JArr windows = A(), balances = A(), notes = A();
        TakomaV5(Obj(tk, "n5_balance"), now, windows, balances);
        if (windows.Count == 0 && balances.Count == 0)
        {
            JObj w = OfficialV5(Obj(j, "usage"), now, site);
            if (w != null) windows.Add(w);
        }
        // 旧模型额度包:单独兑换的,按整张算。套餐里每天免计的张数这个接口不给
        double old = N(tk, "legacy_balance", "available_credits");
        if (old > 0) balances.Add(O("id", "legacy", "label", "旧模型额度包", "amount", old, "currency", "张", "due", Until(When2(Get(tk, "legacy_balance", "next_expires_at")))));
        double? given = Num(Get(j, "trainingStepsLeft", "fixedTrainingStepsLeft")), bought = Num(Get(j, "trainingStepsLeft", "purchasedTrainingSteps"));
        if (given != null || bought != null)
        {
            double amount = (given ?? 0) + (bought ?? 0), large = N(tk, "anlas_breakdown", "large_only");
            balances.Add(O("id", "anlas", "label", "Anlas", "amount", amount, "currency", "Anlas",
                "detail", site == "official" && bought > 0 ? "订阅送的 " + Grouped(given ?? 0) + " · 购买的 " + Grouped(bought.Value) : large > 0 ? "大图专用 " + Grouped(large) : "",
                "due", AnlasDue(Objs(tk, "anlas_expiry"), amount, now))); // 日期只在主页面显示,悬浮窗不放
        }
        object paid = Get(tk, "api_anlas_continuation");
        if (paid is bool) notes.Add((bool)paid ? "注意:额度用完会自动扣 Anlas,想关要找 Takoma 客服" : "额度用完自动扣 Anlas:关");
        double? ends = When2(j["expiresAt"]);
        bool lapsed = (j["active"] is bool && !(bool)j["active"]) || ends <= now;
        if (ends >= Forever) notes.Add("长期有效");
        else if (ends != null && (N(j, "tier") != 0 || tk != null)) notes.Add(lapsed ? DayOf(ends.Value) + " 已到期" : "本期到 " + DayOf(ends.Value));
        double level = Num(j, "tier") ?? -1;
        string tier = tk != null ? (tk["tier_name"] is string ? S(tk, "tier_name").Trim() : "") : level >= 0 && level < 4 ? new[] { "Free", "Tablet", "Scroll", "Opus" }[(int)level] : "";
        return O("plan", tier != "" ? tier : null, "windows", windows, "balances", balances, "notes", notes);
    }

    /// <summary>保存前整理:记下是哪种登录方式,用不上的地址不留</summary>
    public override void Tidy(JObj fields)
    {
        if (S(fields, "site") == "") { string kind = KindOf(fields); fields["site"] = kind != "" ? kind : S(fields, "baseUrl") != "" ? "relay" : "official"; }
        if (S(fields, "site") != "relay") fields.Remove("baseUrl");
    }
    public override string KeyHint(string key) { string code = TakomaCode(key); return code != "" ? code.Substring(0, 4) + "-…-" + Tail(code, 4) : ""; }
    public override string LogoOf(JObj fields) { return KindOf(fields) == "takoma" ? "takoma" : ""; }
    public override string NameOf(JObj fields) { string kind = KindOf(fields); return kind == "takoma" ? "Takoma" : kind == "relay" ? "NovelAI 中转站" : "NovelAI"; }
    /// <summary>可选的网页登录(看旧模型今日张数):只有 Takoma 有</summary>
    public override bool HasWeb(JObj account) { try { return SiteOf(Obj(account, "fields")).Kind == "takoma"; } catch (Trouble) { return false; } }
    public override Task OpenLogin(JObj account, Action onClose, string current) { return Takoma.OpenWeb(account, onClose, current); }

    public override async Task<JObj> Query(JObj account, Context ctx)
    {
        Site at = SiteOf(Obj(account, "fields"));
        Reply res = await Http.Query(at.Base + "/user/subscription", O("Authorization", "Bearer " + at.Key));
        string error = S(res.Json, "error_code");
        if (error == "E_AUTH_INVALID") throw new Trouble("bad_key", "登录码无效、已冻结或已吊销");
        if (error == "E_API_TIER_FORBIDDEN") throw new Trouble("bad_key", "当前套餐不含兼容 API,查不了额度");
        if (res.Status == 401) throw new Trouble("bad_key", "密钥无效或已过期(HTTP 401)");
        JObj identity = O("key", "novelai:" + ShortHash(at.Base + "|" + at.Key), "email", (at.Kind == "takoma" ? "登录码" : "Key") + " …" + Tail(at.Key, 4));
        // 别的中转站各有各的接口:没有 NovelAI 这个的(404,或者回了一张网页),按 New API / One API 的格式再查
        if (at.Kind == "relay" && (res.Status == 404 || res.Status == 405 || (res.Status == 200 && !IsSubscription(res.Json))))
        {
            Trouble why;
            try { return O("plan", null, "windows", A(), "balances", A(), "notes", A()).Put(await KeyProvider.NewApi(at.Key, O("baseUrl", at.Base))).Put("identity", identity); }
            catch (Trouble e) { why = e; }
            if (why.Code == "bad_key" || why.Code == "rate_limited") throw why;
            throw new Trouble("unavailable", "这个中转站查不到额度:NovelAI 和 New API 两种接口都没有");
        }
        JObj snapshot = ReadSubscription(Http.Check(res), at.Kind, Now).Put("identity", identity);
        if (at.Kind == "takoma" && Yes(account["web"])) await Takoma.AddLegacy(snapshot, account, S(res.Json, "takoma", "tier_benefits", "entitlement", "id"), ctx.Previous);
        return snapshot;
    }
}
