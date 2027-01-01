// 额度刷新调度:缓存最后一次成功数据、失败退避、历史记录、用完时间预测
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

internal sealed class Quota : Kit
{
    private const double ManualGap = 20e3;
    private const double FlopMs = 10e3; // 悬浮窗 4 秒问一次,十秒内一定看得到;看到后它自己再显示十秒
    private static readonly string[] Logged = { "claude", "codex", "antigravity", "gemini" }; // 本机有逐条 token 记录的平台(source 同名)

    /// <summary>一个账号现在的情况</summary>
    private sealed class Standing
    {
        public JObj Snapshot, Error, Flop;
        public double FetchedAt, NextAt, LastAttempt;
        public int Failures;
        public bool Asked, Loading;
        public Task Pending;
    }
    private readonly Dictionary<string, Standing> state = new Dictionary<string, Standing>();
    private readonly Dictionary<string, Task> chains = new Dictionary<string, Task>(); // 同一条道上的一个一个查
    public readonly Rhythm Rhythm;

    public Quota()
    {
        foreach (JObj row in App.Db.All("SELECT account_id, data, fetched_at FROM snapshots"))
        {
            JObj data = Json.TryRead(S(row, "data")) as JObj;
            if (data != null) state[S(row, "account_id")] = new Standing { Snapshot = data, FetchedAt = N(row, "fetched_at") };
        }
        Rhythm = new Rhythm(state.Values.Select(s => s.FetchedAt).DefaultIfEmpty(0).Max());
        // 被限流后的冷却要跨重启记住,否则每重启一次就又去问一次
        foreach (JObj row in App.Db.All("SELECT * FROM holds WHERE until>?", Now))
        {
            Standing s = Of(S(row, "account_id"));
            s.NextAt = N(row, "until");
            s.Failures = (int)N(row, "failures");
            s.Error = O("code", "rate_limited", "message", row["message"], "at", Now);
        }
    }

    private Standing Of(string id) { Standing s; if (!state.TryGetValue(id, out s)) state[id] = s = new Standing(); return s; }
    public JObj SnapshotOf(string id) { return Of(id).Snapshot; }
    public bool Loading { get { return Store.Accounts.Any(a => Of(S(a, "id")).Loading); } }

    /// <summary>账号删了,或者配置变了:旧错误和旧数据作废</summary>
    public void Forget(string id)
    {
        state.Remove(id);
        foreach (string table in new[] { "snapshots", "history", "spent", "holds" }) App.Db.Run("DELETE FROM " + table + " WHERE account_id=?", id);
        Bill.Forget(id);
    }

    /// <summary>用户关掉了某个可选项:它带来的那一条额度连同走势一起去掉,别的照旧</summary>
    public void DropWindow(string id, string window)
    {
        JObj snap = Of(id).Snapshot;
        if (snap != null)
        {
            snap["windows"] = new JArr(Objs(snap, "windows").Where(w => S(w, "id") != window));
            snap.Remove("web");
            App.Db.Run("UPDATE snapshots SET data=? WHERE account_id=?", Json.Write(snap), id);
        }
        App.Db.Run("DELETE FROM history WHERE account_id=? AND window_id=?", id, window);
    }

    /// <summary>正被限流:批量刷新要跳过它,再问只会让等待时间翻倍</summary>
    public bool Held(string id) { Standing s = Of(id); return S(s.Error, "code") == "rate_limited" && s.NextAt > Now; }
    /// <summary>全部刷新时跳过了一个正被限流的账号:也要说一声,免得以为已经刷新了</summary>
    public void Skip(string id)
    {
        Standing s = Of(id);
        s.Flop = O("at", Now, "text", "限流中", "detail", "还在限流,这次没有去查,约 " + Math.Max(1, Math.Ceiling((s.NextAt - Now) / MINUTE)) + " 分钟后自动重试");
    }
    /// <summary>登录完要马上再查:不受“刚查过”的限制</summary>
    public void Recheck(string id) { Of(id).LastAttempt = 0; Refresh(id, true); }

    public Task Refresh(string id, bool manual = false)
    {
        JObj account = Store.Account(id);
        Provider provider = Provider.Of(S(account, "provider"));
        if (provider == null) return Task.FromResult(0);
        Standing s = Of(id);
        if (manual && s.Pending == null && s.LastAttempt != 0 && Now - s.LastAttempt < ManualGap && s.Error == null) return Task.FromResult(0);
        if (manual) { s.Asked = true; s.Flop = null; }
        if (s.Pending != null) return s.Pending;
        s.Loading = true;
        App.Changed(); // 开始查了:转圈马上转起来
        string lane = LaneOf(provider, s);
        Task before;
        chains.TryGetValue(lane, out before);
        s.Pending = chains[lane] = InTurn(before, account, provider, s, manual);
        return s.Pending;
    }
    /// <summary>
    /// 不同的账号各查各的,先查完的先更新。排队的只有两种:同一个账号配了两遍(后一个直接用前一个的结果),
    /// 和一次只能跑一个的平台(agy 会自己更新,Gemini 要开浏览器读网页)
    /// </summary>
    private static string LaneOf(Provider provider, Standing s)
    {
        string key = S(s.Snapshot, "identity", "key");
        return key == "" || provider.Type == "antigravity" || provider.Type == "gemini" ? provider.Type : key;
    }
    private async Task InTurn(Task before, JObj account, Provider provider, Standing s, bool manual)
    {
        await Task.Yield();
        if (before != null) await before;
        try { await Query(account, provider, s, manual); }
        catch (Exception e) { Log.Error("查额度", e); }
        finally { s.Loading = s.Asked = false; s.Pending = null; App.Changed(); }
    }

    private async Task Query(JObj account, Provider provider, Standing s, bool manual)
    {
        string id = S(account, "id");
        s.LastAttempt = Now;
        var ctx = new Context { Previous = s.Snapshot };
        ctx.Fresh = key =>
        {
            if (manual) return null;
            foreach (var other in state)
                if (other.Key != id && other.Value.Error == null && S(other.Value.Snapshot, "identity", "key") == key && Now - other.Value.FetchedAt < 4 * MINUTE)
                    return O("windows", other.Value.Snapshot["windows"], "balances", other.Value.Snapshot["balances"], "notes", other.Value.Snapshot["notes"]);
            return null;
        };
        Exception failure = null;
        try
        {
            JObj snapshot = await provider.Query(account, ctx);
            if (!Store.Accounts.Contains(account)) return; // 查询途中被删了
            double now = Now;
            s.Snapshot = snapshot; s.FetchedAt = now; s.Error = null; s.Failures = 0; s.NextAt = 0;
            App.Db.Run("DELETE FROM holds WHERE account_id=?", id);
            App.Db.Run("INSERT INTO snapshots VALUES(?,?,?) ON CONFLICT(account_id) DO UPDATE SET data=excluded.data, fetched_at=excluded.fetched_at", id, Json.Write(snapshot), now);
            Record(id, snapshot, now);
            double again = N(snapshot, "web", "again");
            if (again > 0) Loop.After(again, () => { if (Yes(account["web"])) Refresh(id); });
        }
        catch (Exception e) { failure = e; }
        if (failure != null) Failed(account, s, failure);
    }

    private void Failed(JObj account, Standing s, Exception e)
    {
        string id = S(account, "id");
        var trouble = e as Trouble;
        if (trouble == null) Log.Error("查 " + S(account, "provider"), e);
        string code = trouble != null && trouble.Code != "" ? trouble.Code : "unavailable";
        double now = Now;
        s.Failures++;
        s.Error = O("code", code, "message", e.Message, "at", now, "link", If(trouble != null && trouble.Link != "", trouble == null ? "" : trouble.Link));
        if (s.Asked) s.Flop = O("at", now, "text", code == "rate_limited" ? "限流中" : "刷新失败", "detail", e.Message);
        if (code == "signed_out")
        {
            var holds = App.Db.All("SELECT account_id id FROM holds");
            if (holds.Count > 0 && holds.All(h => S(h, "id") == id)) Rhythm.Forgive(now);
        }
        if (code == "rate_limited")
        {
            Rhythm.Limited(now);
            // 接口说了要等多久:到时间单独补查一次。又被拒,或者没说要等多久,就等下一轮大家一起查
            double told = trouble.Wait > 0 ? now + (Math.Min(trouble.Wait, 3600) + 30) * 1000 : 0;
            s.NextAt = told != 0 && s.Failures == 1 ? told : Math.Max(told, Math.Max(Rhythm.NextAt, now + MINUTE));
        }
        else if (new[] { "signed_out", "verify", "not_installed", "bad_key", "no_key" }.Contains(code)) s.NextAt = Math.Max(Rhythm.NextAt, now + MINUTE);
        else s.NextAt = now + Math.Min(1.5 * Math.Pow(2, s.Failures - 1), 30) * MINUTE;
        if (trouble != null && trouble.RetryAfter > 0) s.NextAt = Math.Max(s.NextAt, now + trouble.RetryAfter * MINUTE);
        if (code == "rate_limited")
            App.Db.Run("INSERT INTO holds VALUES(?,?,?,?) ON CONFLICT(account_id) DO UPDATE SET until=excluded.until, failures=excluded.failures, message=excluded.message", id, s.NextAt, s.Failures, e.Message);
        else App.Db.Run("DELETE FROM holds WHERE account_id=?", id);
        // 登录失效时不要继续展示旧账号的数字
        if (code != "signed_out" && code != "no_key") return;
        s.Snapshot = null;
        App.Db.Run("DELETE FROM snapshots WHERE account_id=?", id);
    }

    private static void Record(string id, JObj snapshot, double now)
    {
        Func<string, JObj> last = window => App.Db.One("SELECT used, ts FROM history WHERE account_id=? AND window_id=? ORDER BY ts DESC LIMIT 1", id, window);
        Action<string, double, object> keep = (window, used, resets) =>
        {
            JObj prev = last(window);
            if (prev == null || N(prev, "used") != used || now - N(prev, "ts") > 20 * MINUTE) App.Db.Run("INSERT INTO history VALUES(?,?,?,?,?)", id, window, now, used, resets);
        };
        foreach (JObj w in Objs(snapshot, "windows")) keep(S(w, "id"), N(w, "usedPercent"), Yes(w["resetsAt"]) ? w["resetsAt"] : null);
        foreach (JObj b in Objs(snapshot, "balances"))
        {
            if (!Yes(b["track"]) || !IsNumber(b["amount"])) continue;
            string window = "balance:" + S(b, "id");
            double amount = N(b, "amount");
            JObj prev = last(window);
            // 总消费:官网的累计数当起点,之后余额少多少就加多少。刚填完的那一次不加,官网的数里已经有了
            App.Db.Run("UPDATE spent SET total = total + CASE WHEN fresh THEN 0 ELSE ? END, fresh = 0 WHERE account_id=? AND balance_id=?", prev != null ? Math.Max(0, N(prev, "used") - amount) : 0, id, b["id"]);
            keep(window, amount, null);
        }
        App.Db.Run("DELETE FROM history WHERE ts < ?", now - 120 * DAY);
    }

    /// <summary>到点就全部一起查;上次没查成的,到它自己的时间补查</summary>
    public void Tick()
    {
        double now = Now;
        bool due = now >= Rhythm.NextAt;
        if (due) Rhythm.Start(now);
        foreach (JObj a in Store.Accounts.ToList())
        {
            if (!Yes(a["enabled"])) continue;
            Standing s = Of(S(a, "id"));
            if (s.Pending != null || (s.Error != null && s.NextAt > now)) continue;
            // 刚启用的账号,或者关机很久后刚打开:不等下一轮
            bool old = s.FetchedAt == 0 || now - s.FetchedAt > (Rhythm.Every + 2) * MINUTE;
            if (due || s.Error != null || old) Refresh(S(a, "id"));
        }
    }

    private static JObj PurseOf(JObj snapshot) { return Objs(snapshot, "balances").FirstOrDefault(b => Yes(b["track"])); }

    /// <summary>用户照官网填的累计消费;填空就是不要了</summary>
    public void SetSpent(string id, double? amount)
    {
        JObj b = PurseOf(Of(id).Snapshot);
        if (b == null) return;
        App.Db.Run("DELETE FROM spent WHERE account_id=?", id);
        if (amount != null) App.Db.Run("INSERT INTO spent VALUES(?,?,?,1)", id, b["id"], amount.Value);
    }

    // ---------- 余额花了多少 ----------
    private sealed class Ledger
    {
        public readonly Dictionary<string, double> Days = new Dictionary<string, double>();
        public double Start; // 从哪一刻起是连着的、没有漏的
        public Func<string, bool> Known; // 这一天有没有记录
        public double Since(string day) { return Days.Where(d => string.CompareOrdinal(d.Key, day) >= 0).Aggregate(0.0, (sum, d) => sum + d.Value); }
    }

    /// <summary>近 30 天每天花了多少:余额少了多少就是花了多少;导入过官网账单的,账单盖到的那些天用账单</summary>
    private static Ledger LedgerOf(string id, JObj b, double now)
    {
        string window = "balance:" + S(b, "id");
        var rows = App.Db.All(@"SELECT ts, used FROM history WHERE account_id=? AND window_id=?
            AND ts >= coalesce((SELECT max(ts) FROM history WHERE account_id=? AND window_id=? AND ts<?), 0) ORDER BY ts", id, window, id, window, now - 31 * DAY);
        var until = Bill.Covered(id);
        if (rows.Count == 0 && until.Count == 0) return null;
        var cost = Bill.Costs(id, S(b, "currency"));
        var book = new Ledger();
        var billed = new Dictionary<string, double>();
        foreach (var day in until)
        {
            // 下载那天账单只有前半截:余额从零点就记着的话,那天全听余额的,否则两边接起来
            if (!Bill.WholeDay(day.Key, day.Value) && rows.Count > 0 && N(rows[0], "ts") <= When(day.Key)) continue;
            billed[day.Key] = day.Value;
            double spent;
            book.Days[day.Key] = cost.TryGetValue(day.Key, out spent) ? spent : 0;
        }
        for (int i = 1; i < rows.Count; i++)
        {
            double at = N(rows[i], "ts"), covered, had;
            if (billed.TryGetValue(UtcDay(at), out covered) && covered >= at) continue; // 账单里已经有了
            string day = DayOf(at);
            book.Days.TryGetValue(day, out had);
            book.Days[day] = had + Math.Max(0, N(rows[i - 1], "used") - N(rows[i], "used"));
        }
        // 从最早一次余额往前,账单能接上多少天就算到哪天
        double start = rows.Count > 0 ? N(rows[0], "ts") : until.Values.Max();
        for (; ; )
        {
            string day = DayOf(start - 1);
            double to;
            if (!until.TryGetValue(day, out to) || (to < start && !Bill.WholeDay(day, to))) break;
            start = Midnight(start - 1);
        }
        book.Start = start;
        book.Known = day => string.CompareOrdinal(day, DayOf(start)) >= 0 || until.ContainsKey(day);
        return book;
    }

    /// <summary>按自然日算(近 7 天 = 今天和前 6 天)。只加每次减少的部分,充值不算。记录不满一天不推算还能用几天</summary>
    private static JObj Spend(string id, JObj b)
    {
        double now = Now;
        Ledger book = LedgerOf(id, b, now);
        if (book == null) return null;
        DateTime today = Local(now).Date;
        double first = FromLocal(new DateTime(today.Year, today.Month, 1)), days = Math.Min(7, Math.Max(0, (now - book.Start) / DAY));
        Func<int, double> from = ago => Midnight(now, ago), since = ago => book.Since(DayOf(from(ago)));
        double week = since(6), amount = N(b, "amount");
        return O("since", book.Start, "today", since(0), "week", week, "month", since(29), "thisMonth", book.Since(DayOf(first)),
            // full…:这一段从头到尾都有记录,数字才算准
            "fullDay", book.Start <= from(0), "fullWeek", book.Start <= from(6), "fullMonth", book.Start <= from(29), "fullThisMonth", book.Start <= first,
            "days", Round(days * 10) / 10, // 取一位小数:每次都变的话,网页会不停重画
            "total", Get(App.Db.One("SELECT total FROM spent WHERE account_id=? AND balance_id=?", id, b["id"]), "total"),
            "daysLeft", days >= 1 && week > 0 && amount > 0 ? (object)Math.Floor(amount / (week / days)) : null);
    }

    /// <summary>主页面那排柱子。没有记录的那些天是 null</summary>
    private static JArr SpentDaily(string id, JObj b)
    {
        double now = Now;
        Ledger book = LedgerOf(id, b, now);
        return book == null ? null : new JArr(Enumerable.Range(0, 30).Select(i =>
        {
            string day = DayOf(Midnight(now, 29 - i));
            double spent;
            book.Days.TryGetValue(day, out spent);
            return O("day", day, "spent", book.Known(day) ? (object)spent : null);
        }));
    }

    /// <summary>按最近几小时的消耗速度推算,若会在重置前用完则返回时间</summary>
    private static object Forecast(string id, JObj w)
    {
        double used = N(w, "usedPercent"), resets = N(w, "resetsAt"), now = Now;
        if (resets == 0 || used >= 100 || used <= 0) return null;
        bool slow = N(w, "periodMs") > DAY;
        JObj first = null;
        int count = 0;
        foreach (JObj r in App.Db.All("SELECT ts, used, resets_at FROM history WHERE account_id=? AND window_id=? AND ts>=? ORDER BY ts", id, w["id"], now - (slow ? DAY : HOUR)))
            if (Yes(r["resets_at"]) && Math.Abs(N(r, "resets_at") - resets) < 30 * MINUTE) { first = first ?? r; count++; }
        if (count < 2) return null;
        double dt = now - N(first, "ts"), du = used - N(first, "used");
        // 周额度要看够半天再外推:拿一小段猛用的时间推一整周,会报出离谱的“今天就用完”
        if (dt < (slow ? 6 * HOUR : 15 * MINUTE) || du <= 0) return null;
        double eta = now + (100 - used) / du * dt;
        return eta < resets ? (object)Round(eta) : null;
    }

    // ---------- 给页面和悬浮窗看的 ----------
    /// <summary>账号页上那一行的状态。窗口已经关了、还没读完时是空的(页面写“正在读取”)</summary>
    private static JObj WebView(JObj a, JObj web)
    {
        if (!Yes(a["web"])) return O("on", false, "state", "");
        if (Takoma.WebOpen(S(a, "id"))) return O("on", true, "state", "open");
        string state = S(web, "state");
        return O("on", true, "state", state == "open" ? "" : state, "why", S(web, "why"), "again", Yes(Get(web, "again")));
    }

    public JArr View()
    {
        var seen = new Dictionary<string, object>();
        double now = Now;
        // 反重力和 Gemini App 是同一份 Google 会员,agy 又不给档位:邮箱相同就沿用 Gemini App 查到的
        Func<JObj, string> mailOf = snap => S(snap, "identity", "email").ToLowerInvariant();
        var google = Store.Accounts.Where(a => S(a, "provider") == "gemini").Select(a => Of(S(a, "id")).Snapshot).Where(snap => S(snap, "plan") != "" && mailOf(snap) != "").ToList();
        bool mask = Is(Store.Settings, "maskEmail");
        return new JArr(Store.Accounts.Select(a =>
        {
            string id = S(a, "id"), type = S(a, "provider");
            Standing s = Of(id);
            Provider provider = Provider.Of(type);
            JObj snap = s.Snapshot, fields = Obj(a, "fields") ?? O(), shown = fields.Copy();
            JObj tier = S(snap, "plan") != "" ? snap : type == "antigravity" && mailOf(snap) != "" ? google.LastOrDefault(g => mailOf(g) == mailOf(snap)) : null;
            object twin = null;
            string key = Yes(a["enabled"]) ? S(snap, "identity", "key") : "";
            if (key != "" && !seen.TryGetValue(key, out twin)) seen[key] = a["label"];
            var list = provider == null ? new List<JObj>() : Objs(provider.Fields).ToList();
            if (provider != null) provider.Tidy(shown); // 早先存的账号没记登录方式,编辑时要认得出来
            JObj hints = O(), filled = O(), boost = Obj(snap, "boost");
            foreach (JObj f in list)
            {
                string name = S(f, "key"), value = S(fields, name);
                bool secret = Is(f, "secret") && value != "";
                if (secret) hints[name] = provider.KeyHint(value) != "" ? provider.KeyHint(value) : "…" + Tail(value, 4);
                filled[name] = secret ? "••••••" : S(shown, name);
            }
            string logo = provider == null ? "" : provider.LogoOf(fields), email = S(snap, "identity", "email");
            if (mask) email = MaskId(email);
            return O(
                "id", id, "provider", type,
                "logo", logo != "" ? logo : type, // 同一类账号里有自己 logo 的中转站(Takoma)
                "providerName", provider == null ? type : provider.Name, "label", a["label"], "enabled", a["enabled"],
                "activity", App.Activity.Of(id), // 这台电脑上有几个会话在干活、在等人
                "canLogin", provider != null && provider.Login,
                "web", provider != null && provider.HasWeb(a) ? WebView(a, Obj(snap, "web")) : null, // 可选的网页登录(Takoma)
                "keyHints", hints, "fields", filled, "billPage", provider == null ? "" : provider.BillPage,
                "plan", S(tier, "plan") != "" ? tier["plan"] : null,
                "scale", S(tier, "scale") != "" ? tier["scale"] : null, // 同名档位的倍率:Claude Max 5x、ChatGPT Pro 200、Google Ultra 20x
                "boost", boost != null && N(boost, "from") <= now && now < N(boost, "to") ? boost : null, // 官方限时加倍:{ times, from, to }
                "resets", App.Resets.View(a), // Codex 的临时重置
                "email", email != "" ? email : null,
                "windows", new JArr(Fmt.InOrder(Objs(snap, "windows")).Select(w => w.Copy().Put("exhaustAt", Forecast(id, w)))),
                "balances", new JArr(Objs(snap, "balances").Select(b => Yes(b["track"]) ? b.Copy().Put("spend", Spend(id, b)) : b)),
                "notes", List(snap, "notes"), "official", Get(snap, "official"),
                "fetchedAt", snap != null ? (object)s.FetchedAt : null, "error", s.Error, "loading", s.Loading,
                "flop", s.Flop != null && now - N(s.Flop, "at") < FlopMs ? s.Flop : null, // 手动刷新没成功
                "nextAt", s.Error != null ? s.NextAt : Rhythm.NextAt, "duplicateOf", twin);
        }));
    }

    /// <summary>
    /// 主页面卡片上的细节:本机消耗和额度走势。
    /// 日志里没写是哪个账号发的请求,同一家有几个账号时分不开,只能给合计(shared)
    /// </summary>
    public JObj Details()
    {
        var enabled = Store.Accounts.Where(a => Yes(a["enabled"])).ToList();
        var all = new JObj();
        foreach (JObj a in enabled)
        {
            string id = S(a, "id"), type = S(a, "provider");
            JObj usage = Logged.Contains(type) ? Stats.ForAccount(App.Db, type) : null, snap = Of(id).Snapshot, purse = PurseOf(snap);
            var trend = Fmt.InOrder(Objs(snap, "windows")).Select(w => O("id", w["id"], "points", Trend(id, w["id"], Now - 7 * DAY))).Where(t => List(t, "points").Count > 1);
            all[id] = O("usage", N(usage, "month", "total") != 0 ? usage : null, "shared", enabled.Count(o => S(o, "provider") == type) > 1, "trend", new JArr(trend),
                "spent", purse == null ? null : SpentDaily(id, purse), "bill", purse == null ? null : Bill.Recent(id, S(purse, "currency")), "billNote", App.Bills.NoteOf(id));
        }
        return all;
    }

    /// <summary>一项额度最近几天的已用百分比 [[时间, 已用]…];一直没变的那一段只留头尾</summary>
    private static JArr Trend(string id, object window, double since)
    {
        var rows = App.Db.All("SELECT ts, used FROM history WHERE account_id=? AND window_id=? AND ts>=? ORDER BY ts", id, window, since);
        Func<int, double> used = i => N(rows[i], "used");
        return new JArr(rows.Where((r, i) => i == 0 || i == rows.Count - 1 || used(i) != used(i - 1) || used(i) != used(i + 1)).Select(r => A(r["ts"], r["used"])));
    }

    public static JArr History(string id) { return new JArr(App.Db.All("SELECT window_id, ts, used FROM history WHERE account_id=? AND ts>=? ORDER BY ts", id, Now - 7 * DAY)); }
}
