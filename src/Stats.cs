// token 消耗统计
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

internal sealed class Stats : Kit
{
    /// <summary>一堆请求加起来</summary>
    private sealed class Sum
    {
        public readonly JObj Head;
        public double Requests, Input, CacheWrite, CacheRead, Output, Reasoning, Total, Money, MoneyInput, MoneyRead, MoneyWrite, MoneyOutput, Saved, Unpriced;
        public Sum(JObj head = null) { Head = head ?? new JObj(); }
        public Sum Add(Row r)
        {
            Requests += r.Requests; Input += r.Input; CacheWrite += r.CacheWrite; CacheRead += r.CacheRead; Output += r.Output; Reasoning += r.Reasoning; Total += r.Total;
            if (r.Cost == null) { Unpriced += r.Total; return this; }
            Cost c = r.Cost.Value;
            Money += c.Sum; MoneyInput += c.Input; MoneyRead += c.CacheRead; MoneyWrite += c.CacheWrite; MoneyOutput += c.Output; Saved += r.Saved;
            return this;
        }
        public JObj Out()
        {
            return Head.Put("requests", Requests).Put("input", Input).Put("cacheWrite", CacheWrite).Put("cacheRead", CacheRead).Put("output", Output).Put("reasoning", Reasoning).Put("total", Total)
                .Put("cost", Money).Put("costInput", MoneyInput).Put("costCacheRead", MoneyRead).Put("costCacheWrite", MoneyWrite).Put("costOutput", MoneyOutput).Put("saved", Saved).Put("unpriced", Unpriced);
        }
        public JObj Brief() { return O("total", Total, "cost", Money, "requests", Requests); }
    }

    /// <summary>数据库里合计好的一行。labels 是前面几列的文字</summary>
    private sealed class Row
    {
        public string[] Labels;
        public string Model;
        public double Requests, Input, CacheWrite, CacheWrite1h, CacheRead, Output, Reasoning, Saved;
        public Cost? Cost;
        public double Total { get { return Input + CacheWrite + CacheRead + Output; } }
    }

    private const string Sums = @"count(*) requests, sum(input) input, sum(cache_write) cache_write, sum(cache_write_1h) cache_write_1h,
  sum(cache_read) cache_read, sum(output) output, sum(reasoning) reasoning";

    private readonly Db db;
    private readonly Prices prices = new Prices();
    private readonly string tier;
    public Stats(Db d)
    {
        db = d;
        // 有的模型提示词超过某个长度就换价,统计时按超过了哪个分界点分组
        tier = prices.Cuts.Count == 0 ? "0" : "CASE " + string.Join(" ", prices.Cuts.Select(c => "WHEN input+cache_write+cache_read > " + c + " THEN " + c)) + " ELSE 0 END";
    }

    /// <summary>labels:分组的几列(写法 列 或 表达式 名字);影响单价的模型、fast、tier、hours 总是分开的</summary>
    private List<Row> Rows(string labels, string group, string where, params object[] args)
    {
        var rows = new List<Row>();
        int n = group == "" ? 0 : group.Split(',').Length;
        db.Prepare("SELECT " + labels + "model, fast, " + tier + " tier, " + Prices.Hours + " hours, " + Sums + " FROM usage " + where + " GROUP BY " + (group == "" ? "" : group + ", ") + "model, fast, tier, hours").Scan(s =>
        {
            var r = new Row { Labels = Enumerable.Range(0, n).Select(s.T).ToArray(), Model = s.T(n) };
            double fast = s.D(n + 1), cut = s.D(n + 2), hours = s.D(n + 3);
            r.Requests = s.D(n + 4); r.Input = s.D(n + 5); r.CacheWrite = s.D(n + 6); r.CacheWrite1h = s.D(n + 7); r.CacheRead = s.D(n + 8); r.Output = s.D(n + 9); r.Reasoning = s.D(n + 10);
            r.Cost = prices.Of(r.Model, r.Input, r.CacheWrite, r.CacheWrite1h, r.CacheRead, r.Output, fast, cut, hours);
            // 缓存省下的:假如提示词全部按普通输入价算要多花多少(写缓存比输入贵,已经扣掉)
            if (r.Cost != null) r.Saved = prices.Of(r.Model, r.Input + r.CacheWrite + r.CacheRead, 0, 0, 0, r.Output, fast, cut, hours).Value.Sum - r.Cost.Value.Sum;
            rows.Add(r);
        }, args);
        return rows;
    }
    // Windows 自带的 SQLite 不认本地时间('localtime' 读出来是空的),时差在这里算好写进语句。夏令时前后差一小时,分段写
    private static string local;
    private static double localFrom, localTo;
    private static string LocalTs(Db db)
    {
        double now = Now, first = N(db.One("SELECT min(ts) t FROM usage"), "t");
        if (local != null && first >= localFrom && now < localTo) return local;
        Func<double, double> offset = ms => TimeZoneInfo.Local.GetUtcOffset(Utc(ms)).TotalMilliseconds;
        double from = Math.Max(first, now - 20 * 366 * DAY), to = now + DAY;
        if (first == 0) from = now;
        var text = new System.Text.StringBuilder();
        int pieces = 0;
        for (double at = from; at < to; at += DAY)
        {
            double next = Math.Min(to, at + DAY), low = at, high = next;
            if (offset(at) == offset(next)) continue;
            while (high - low > 1000) { double mid = Math.Floor((low + high) / 2); if (offset(mid) == offset(at)) low = mid; else high = mid; }
            text.Append(" WHEN ts < " + Json.Number(Round(high / MINUTE) * MINUTE) + " THEN " + Json.Number(offset(at)));
            pieces++;
        }
        localFrom = from; localTo = now + HOUR;
        return local = pieces == 0 ? "(ts + " + Json.Number(offset(to)) + ")/1000" : "(ts + CASE" + text + " ELSE " + Json.Number(offset(to)) + " END)/1000";
    }
    private static string Day(Db db) { return "date(" + LocalTs(db) + ",'unixepoch') day, "; }

    private sealed class Groups
    {
        private readonly Dictionary<string, Sum> at = new Dictionary<string, Sum>();
        public readonly List<Sum> All = new List<Sum>();
        public Sum Get(string key, Func<JObj> head) { Sum s; if (!at.TryGetValue(key, out s)) { at[key] = s = new Sum(head()); All.Add(s); } return s; }
        public Sum Find(string key) { Sum s; return at.TryGetValue(key, out s) ? s : null; }
        public IEnumerable<Sum> Biggest { get { return All.OrderByDescending(s => s.Total); } }
    }

    private static double? Median(List<double> list)
    {
        if (list.Count == 0) return null;
        list.Sort();
        return list.Count % 2 == 1 ? list[(list.Count - 1) / 2] : (list[list.Count / 2 - 1] + list[list.Count / 2]) / 2;
    }
    /// <summary>从小到大排在 q(0–1)那个位置的数;样本不到十个时说“最慢的一成”没意义</summary>
    private static double? Quantile(List<double> list, double q) { return list.Count < 10 ? (double?)null : list.OrderBy(v => v).ElementAt((int)Round((list.Count - 1) * q)); }

    private sealed class Speed
    {
        public string Source, Model;
        public readonly List<double> First = new List<double>(), Whole = new List<double>(), Rate = new List<double>();
        public readonly Dictionary<string, List<double>> Days = new Dictionary<string, List<double>>();
    }
    /// <summary>
    /// 响应速度,每个模型分开记:平时(中位数,个别卡住重试的请求不会把它带偏)、慢时(最慢的一成)、
    /// 每天的中位数(看是不是变慢了,那天不到三次的不算)。太短的回复算不准速度,不计
    /// </summary>
    private List<JObj> Speeds(string where, params object[] args)
    {
        var groups = new Dictionary<string, Speed>();
        var order = new List<Speed>();
        db.Prepare("SELECT source, model, output, ms, ttft, " + Day(db).TrimEnd(',', ' ') + " FROM usage " + where + " AND (ms > 0 OR ttft > 0)").Scan(r =>
        {
            string source = r.T(0), model = r.T(1), key = source + "|" + model;
            double output = r.D(2), ms = r.D(3), ttft = r.D(4);
            Speed g;
            if (!groups.TryGetValue(key, out g)) { groups[key] = g = new Speed { Source = source, Model = model }; order.Add(g); }
            if (ttft > 0) g.First.Add(ttft);
            if (ms <= 0) return;
            g.Whole.Add(ms);
            if (output < 100) return;
            double rate = output * 1000 / ms;
            g.Rate.Add(rate);
            string day = r.T(5);
            List<double> list;
            if (!g.Days.TryGetValue(day, out list)) g.Days[day] = list = new List<double>();
            list.Add(rate);
        }, args);
        string today = DayOf(Now);
        return order.Where(g => g.Whole.Count >= 5 || g.First.Count >= 5).OrderByDescending(g => g.Whole.Count).Select(g =>
        {
            var daily = g.Days.Where(d => d.Value.Count >= 3).OrderBy(d => d.Key, StringComparer.Ordinal).Select(d => new { Day = d.Key, Rate = Median(d.Value), Count = d.Value.Count }).ToList();
            var last = daily.LastOrDefault();
            return O("source", g.Source, "model", g.Model, "samples", g.Whole.Count, "ttftSamples", g.First.Count, "ttft", Median(g.First), "ms", Median(g.Whole), "rate", Median(g.Rate),
                "slow", Quantile(g.Rate, 0.1), "msSlow", Quantile(g.Whole, 0.9), "ttftSlow", Quantile(g.First, 0.9),
                "today", last != null && last.Day == today && last.Count >= 5 ? last.Rate : null, "daily", new JArr(daily.Select(d => O("day", d.Day, "rate", d.Rate))));
        }).ToList();
    }

    private static readonly Dictionary<string, KeyValuePair<double, JObj>> kept = new Dictionary<string, KeyValuePair<double, JObj>>();
    /// <summary>一张账号卡片上的本机消耗:今天、近 7 天、近 30 天,每天的量,用得最多的模型,缓存命中率。算一次用一分钟</summary>
    public static JObj ForAccount(Db db, string source)
    {
        double now = Now;
        KeyValuePair<double, JObj> had;
        if (kept.TryGetValue(source, out had) && now - had.Key < MINUTE && now >= had.Key) return had.Value;
        var s = new Stats(db);
        string today = DayOf(now), week = DayOf(Midnight(now, 6));
        Sum inToday = new Sum(), inWeek = new Sum(), month = new Sum();
        Groups days = new Groups(), models = new Groups();
        foreach (Row r in s.Rows(Day(db), "day", "WHERE ts>=? AND source=?", Midnight(now, 29), source))
        {
            string day = r.Labels[0], model = r.Model;
            if (string.CompareOrdinal(day, today) >= 0) inToday.Add(r);
            if (string.CompareOrdinal(day, week) >= 0) inWeek.Add(r);
            month.Add(r);
            days.Get(day, () => null).Add(r);
            models.Get(model, () => O("model", model)).Add(r);
        }
        double prompt = month.Input + month.CacheWrite + month.CacheRead;
        JObj value = O("today", inToday.Brief(), "week", inWeek.Brief(), "month", month.Brief(),
            // 近 7 天用得最多的三个模型平时多快;次数太少的不给
            "speeds", new JArr(s.Speeds("WHERE ts>=? AND source=? AND machine=''", now - 7 * DAY, source).Where(x => x["rate"] != null).Take(3)),
            "hit", prompt > 0 ? (object)(month.CacheRead / prompt * 100) : null,
            "models", new JArr(models.Biggest.Take(3).Select(m => O("model", m.Head["model"], "share", month.Total != 0 ? m.Total / month.Total * 100 : 0))),
            "daily", new JArr(Enumerable.Range(0, 30).Select(i => { string day = DayOf(Midnight(now, 29 - i)); return O("day", day).Put((days.Find(day) ?? new Sum()).Brief()); })));
        kept[source] = new KeyValuePair<double, JObj>(now, value);
        return value;
    }

    /// <summary>machine:空 = 全部电脑,local = 本机,其他 = 同步来的那台。days 为 0 是全部</summary>
    public static JObj Compute(Db db, double days, string source, string machine)
    {
        var s = new Stats(db);
        double now = Now, since = days > 0 ? Midnight(now, (int)days - 1) : 0;
        const string where = "WHERE ts >= ? AND (? = '' OR source = ?) AND (? = '' OR (? = 'local' AND machine = '') OR machine = ?)";
        Func<double, object[]> args = from => new object[] { from, source, source, machine, machine, machine };

        var totals = new Sum();
        Groups byDay = new Groups(), byModel = new Groups(), bySource = new Groups(), byProject = new Groups();
        Func<string, JObj> emptyDay = day => O("day", day, "sources", O(), "sourcesNoCache", O(), "sourcesCost", O(), "sourcesRequests", O());
        foreach (Row r in s.Rows(Day(db) + "source, ", "day, source", where, args(since)))
        {
            string day = r.Labels[0], from = r.Labels[1], model = r.Model;
            totals.Add(r);
            bySource.Get(from, () => O("source", from)).Add(r);
            byModel.Get(from + "|" + model, () => O("source", from, "model", model)).Add(r);
            JObj head = byDay.Get(day, () => emptyDay(day)).Add(r).Head;
            Action<string, double> plus = (name, v) => { JObj o = (JObj)head[name]; o[from] = N(o, from) + v; };
            plus("sources", r.Total);
            plus("sourcesNoCache", r.Input + r.CacheWrite + r.Output);
            plus("sourcesCost", r.Cost == null ? 0 : r.Cost.Value.Sum);
            plus("sourcesRequests", r.Requests);
        }

        // 补齐没有数据的日期,时间轴才是连续的
        var daily = new JArr();
        double first = days > 0 ? since : N(db.One("SELECT min(ts) t FROM usage " + where, args(since)), "t");
        for (DateTime d = Local(first != 0 ? first : Midnight(now)); FromLocal(d) <= now; d = d.AddDays(1))
        {
            string day = d.ToString("yyyy-MM-dd", Plain);
            daily.Add((byDay.Find(day) ?? new Sum(emptyDay(day))).Out());
        }

        foreach (Row r in s.Rows("project, ", "project", where + " AND project <> ''", args(since))) byProject.Get(r.Labels[0], () => O("project", r.Labels[0])).Add(r);

        var heat = Enumerable.Range(0, 7).Select(i => new JArr(Enumerable.Repeat((object)0, 24))).ToList();
        db.Prepare("SELECT CAST(strftime('%w'," + LocalTs(db) + ",'unixepoch') AS INTEGER) wd, CAST(strftime('%H'," + LocalTs(db) + ",'unixepoch') AS INTEGER) hr, sum(input+cache_write+output) v FROM usage " + where + " GROUP BY wd, hr")
            .Scan(r => heat[(int)r.D(0)][(int)r.D(1)] = r.D(2), args(since));

        Func<int, JObj> period = daysAgo => { var sum = new Sum(); foreach (Row r in s.Rows("", "", where, args(Midnight(now, daysAgo)))) sum.Add(r); return sum.Out(); };
        object sessions = db.One("SELECT count(DISTINCT source||session) c FROM usage " + where, args(since))["c"];
        return O("totals", totals.Out().Put("sessions", sessions), "priceTableAt", s.prices.FetchedAt, "today", period(0), "week", period(6), "month", period(29), "daily", daily,
            "bySource", new JArr(bySource.Biggest.Select(x => x.Out())), "byModel", new JArr(byModel.Biggest.Select(x => x.Out())), "byProject", new JArr(byProject.Biggest.Take(15).Select(x => x.Out())),
            "heat", heat, "speed", s.Speeds(where, args(since)),
            "sources", new JArr(db.All("SELECT DISTINCT source FROM usage ORDER BY source").Select(r => r["source"])),
            "machines", new JArr(db.All("SELECT DISTINCT machine FROM usage WHERE machine <> '' ORDER BY machine").Select(r => r["machine"])));
    }

    public static string Csv(Db db)
    {
        var groups = new Groups();
        foreach (Row r in new Stats(db).Rows(Day(db) + "source, ", "day, source", "").OrderBy(r => r.Labels[0], StringComparer.Ordinal).ThenBy(r => r.Labels[1], StringComparer.Ordinal).ThenBy(r => r.Model, StringComparer.Ordinal))
            groups.Get(r.Labels[0] + "|" + r.Labels[1] + "|" + r.Model, () => O("day", r.Labels[0], "source", r.Labels[1], "model", r.Model)).Add(r);
        Func<string, string> safe = v => Test("[\",\n]", v) ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
        var text = new StringBuilder("\ufeff日期,来源,模型,请求数,输入,缓存写入,缓存读取,输出,合计,估算美元,普通输入美元,缓存读取美元,缓存写入美元,输出美元");
        foreach (Sum m in groups.All)
        {
            var cells = new[] { S(m.Head, "day"), S(m.Head, "source"), S(m.Head, "model") }.Concat(new[] { m.Requests, m.Input, m.CacheWrite, m.CacheRead, m.Output, m.Total }.Select(Json.Number))
                .Concat(new[] { m.Money, m.MoneyInput, m.MoneyRead, m.MoneyWrite, m.MoneyOutput }.Select(v => m.Unpriced != 0 ? "" : Fixed(v, 4)));
            text.Append("\r\n").Append(string.Join(",", cells.Select(safe)));
        }
        return text.ToString();
    }
}
