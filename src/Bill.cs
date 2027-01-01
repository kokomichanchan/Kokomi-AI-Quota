// DeepSeek 官网「用量」页导出的账单:一个 ZIP,里面是 cost-起_止.csv(每天每个模型花了多少)
// 和 amount-起_止.csv(每天每个模型的 token 和请求次数)。只留按天按模型的合计,用户编号和 Key 不保存。
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32;

internal sealed class Bill : Kit
{
    /// <summary>CSV → 每行一个对象,列名取第一行</summary>
    private static IEnumerable<JObj> ReadCsv(string s)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i <= s.Length; i++)
        {
            bool end = i == s.Length;
            char c = end ? '\n' : s[i];
            if (quoted)
            {
                if (!end && c == '"' && i + 1 < s.Length && s[i + 1] == '"') { cell.Append('"'); i++; }
                else if (end || c == '"') quoted = false;
                else cell.Append(c);
                if (!end) continue;
            }
            if (c == '"') quoted = true;
            else if (c == ',' || c == '\n')
            {
                row.Add(cell.ToString().Trim());
                cell.Clear();
                if (c == '\n') { if (row.Any(x => x != "")) rows.Add(row); row = new List<string>(); }
            }
            else cell.Append(c);
        }
        if (rows.Count == 0) yield break;
        string[] head = rows[0].Select(h => h.ToLowerInvariant()).ToArray();
        foreach (var r in rows.Skip(1)) { var o = new JObj(); for (int i = 0; i < head.Length; i++) o[head[i]] = i < r.Count ? r[i] : ""; yield return o; }
    }

    private static readonly JObj Kinds = O("input_cache_hit_tokens", "hit", "input_cache_miss_tokens", "miss", "output_tokens", "output", "request_count", "requests");
    private static double At(string day) { return When(day) ?? 0; }

    private sealed class Piece
    {
        public string From, To;
        public readonly HashSet<string> Seen = new HashSet<string>();
        public readonly Dictionary<string, List<JObj>> ByKey = new Dictionary<string, List<JObj>>();
        public IEnumerable<JObj> Rows { get { return ByKey.Values.SelectMany(r => r); } }
    }

    /// <summary>一份导出文件 → 几段账单。tails:里面出现过的 Key 的尾号(官网自己打过码),只用来认是哪个账号的,不保存</summary>
    private static List<Piece> Read(byte[] data, HashSet<string> tails)
    {
        if (data.Length < 4) throw new Trouble("文件是空的");
        if (BitConverter.ToUInt32(data, 0) != 0x04034b50) throw new Trouble("要选官网下载的那个 ZIP,不用解压");
        var pieces = new List<Piece>();
        try
        {
            using (var zip = new ZipArchive(new MemoryStream(data)))
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    // 文件名里写着是哪几天:cost-2026-11-28_2026-12-27.csv;早先一个月一份,是 cost-2026-12.csv
                    var m = Find(@"(?:^|/)(cost|amount)-([0-9]{4})-([0-9]{1,2})(?:-([0-9]{2})(?:_([0-9]{4}-[0-9]{2}-[0-9]{2}))?)?[^/]*\.csv$", entry.FullName, true);
                    if (!m.Success || entry.Length > 64 << 20) continue;
                    string kind = m.Groups[1].Value.ToLowerInvariant(), month = m.Groups[2].Value + "-" + m.Groups[3].Value.PadLeft(2, '0');
                    string from = month + "-" + (m.Groups[4].Success ? m.Groups[4].Value : "01");
                    string to = m.Groups[5].Success ? m.Groups[5].Value : m.Groups[4].Success ? from : month + "-" + DateTime.DaysInMonth((int)N(m.Groups[2].Value), (int)N(m.Groups[3].Value));
                    Piece piece = pieces.FirstOrDefault(p => p.From == from && p.To == to);
                    if (piece == null) pieces.Add(piece = new Piece { From = from, To = to });
                    piece.Seen.Add(kind);
                    string text;
                    using (var reader = new StreamReader(entry.Open(), Utf8)) text = reader.ReadToEnd();
                    foreach (JObj r in ReadCsv(text)) AddRow(piece, kind, r, tails);
                }
        }
        catch (InvalidDataException) { throw new Trouble("这个 ZIP 打不开,重新下载一次试试"); }
        var whole = pieces.Where(p => p.Seen.Count == 2).ToList();
        if (whole.Count == 0) throw new Trouble("里面没有 DeepSeek 的账单。要用量页「导出」下载的那个 ZIP");
        return whole;
    }

    private static void AddRow(Piece piece, string kind, JObj r, HashSet<string> tails)
    {
        string tail = Part(@"\*([^*]{4})$", S(r, "api_key"));
        if (tail != "") tails.Add(tail);
        bool cost = kind == "cost";
        string type = S(Kinds, S(r, "type"));
        if (!cost && type == "") return; // 联网搜索次数之类,没有 token
        var date = Find("^([0-9]{4})-?([0-9]{2})-?([0-9]{2})", S(r, "utc_date"));
        string day = date.Success ? date.Groups[1].Value + "-" + date.Groups[2].Value + "-" + date.Groups[3].Value : "";
        object raw = r[cost ? "cost" : "amount"];
        double? value = raw is string && (string)raw == "" ? 0 : Num(raw);
        if (string.CompareOrdinal(day, piece.From) < 0 || string.CompareOrdinal(day, piece.To) > 0 || value == null) throw new Trouble("账单的格式变了,这一版还读不了");
        string model = S(r, "model") != "" ? S(r, "model") : S(r, "name") != "" ? S(r, "name") : "其他"; // 联网搜索这类收费项没有模型,只有名字
        List<JObj> same;
        if (!piece.ByKey.TryGetValue(day + "|" + model, out same)) piece.ByKey[day + "|" + model] = same = new List<JObj>();
        // token 和次数不分币种,记在同一天同一模型的头一行里
        JObj row = cost ? same.FirstOrDefault(x => S(x, "currency") == "" || S(x, "currency") == S(r, "currency")) : same.FirstOrDefault();
        if (row == null) same.Add(row = O("day", day, "model", model, "currency", "", "cost", 0, "hit", 0, "miss", 0, "output", 0, "requests", 0));
        if (cost) { row["currency"] = S(r, "currency"); type = "cost"; }
        row[type] = N(row, type) + value.Value;
    }

    /// <summary>存一份账单。at:文件是什么时候下载的,账单只算到那一刻。同一天有好几份时听最后下载的。返回导了哪几天 [{ from, to }]</summary>
    public static JArr Save(string account, byte[] data, object at)
    {
        double now = Now, taken0 = Math.Min(N(at) != 0 ? N(at) : now, now);
        List<Piece> pieces = Read(data, new HashSet<string>());
        var saved = new JArr();
        App.Db.Together(delegate
        {
            foreach (Piece p in pieces)
            {
                double taken = taken0 <= At(p.From) ? now : taken0; // 文件时间不对(比如复制时丢了)
                string last = UtcDay(Math.Min(At(p.To), taken - 1));
                for (double start = At(p.From); start <= At(last); start += DAY)
                {
                    string day = UtcDay(start);
                    if (N(App.Db.One("SELECT taken FROM bill_days WHERE account_id=? AND day=?", account, day), "taken") > taken) continue;
                    App.Db.Run("DELETE FROM bill WHERE account_id=? AND day=?", account, day);
                    App.Db.Run("INSERT OR REPLACE INTO bill_days VALUES(?,?,?,?)", account, day, Math.Min(taken, start + DAY), taken);
                    foreach (JObj r in p.Rows.Where(r => S(r, "day") == day))
                        App.Db.Run("INSERT INTO bill VALUES(?,?,?,?,?,?,?,?,?)", account, day, r["model"], r["currency"], r["cost"], r["hit"], r["miss"], r["output"], r["requests"]);
                }
                saved.Add(O("from", p.From, "to", last));
            }
        });
        return saved;
    }

    public static void Forget(string account) { foreach (string table in new[] { "bill", "bill_days" }) App.Db.Run("DELETE FROM " + table + " WHERE account_id=?", account); }

    /// <summary>导入过的每一天:天 → 账单算到哪一刻。从早到晚</summary>
    public static Dictionary<string, double> Covered(string account) { return App.Db.All("SELECT day, until FROM bill_days WHERE account_id=? ORDER BY day", account).ToDictionary(r => S(r, "day"), r => N(r, "until")); }
    /// <summary>每天的花费</summary>
    public static Dictionary<string, double> Costs(string account, string currency) { return App.Db.All("SELECT day, sum(cost) cost FROM bill WHERE account_id=? AND currency=? GROUP BY day", account, currency).ToDictionary(r => S(r, "day"), r => N(r, "cost")); }
    /// <summary>这一天有没有盖满:只有下载那天不满</summary>
    public static bool WholeDay(string day, double until) { return until >= At(day) + DAY; }

    /// <summary>账单里最近连着的那些天(最多 30 天)的明细,主页面卡片用</summary>
    public static JObj Recent(string account, string currency)
    {
        var until = Covered(account);
        if (until.Count == 0) return null;
        string to = until.Keys.Last(), from = to;
        for (int n = 1; n < 30; n++)
        {
            string day = UtcDay(At(from) - DAY);
            if (!until.ContainsKey(day)) break;
            from = day;
        }
        var models = App.Db.All(@"SELECT model, sum(CASE WHEN currency=? THEN cost ELSE 0 END) cost, sum(hit) hit, sum(miss) miss, sum(output) output, sum(requests) requests
            FROM bill WHERE account_id=? AND day>=? AND day<=? GROUP BY model ORDER BY cost DESC, requests DESC", currency, account, from, to);
        Func<string, double> sum = key => models.Aggregate(0.0, (total, m) => total + N(m, key));
        double hit = sum("hit"), miss = sum("miss"), output = sum("output");
        return O("from", from, "to", to, "until", until[to], "currency", currency, "cost", sum("cost"), "requests", sum("requests"), "tokens", hit + miss + output, "output", output,
            "hit", hit + miss > 0 ? (object)(hit / (hit + miss) * 100) : null,
            "models", new JArr(models.Take(3).Select(m => O("model", m["model"], "cost", m["cost"], "requests", m["requests"]))));
    }
    internal static HashSet<string> TailsIn(byte[] data) { var tails = new HashSet<string>(); Read(data, tails); return tails; }
}

/// <summary>
/// DeepSeek 官网不让后台浏览器打开用量页,所以没法替用户定时去取账单。能省的是“选文件”这一步:
/// 看着下载文件夹,官网导出的 usage_data_*.zip 一出现就导进来。只认这个名字,别的文件不打开,也不改动、不删除任何文件。
/// </summary>
internal sealed class Inbox : Kit
{
    private readonly Dictionary<string, string> seen = new Dictionary<string, string>(); // 看过的文件 → 大小和时间,变了才再看
    private readonly Dictionary<string, string> notes = new Dictionary<string, string>(); // 账号 → 没导成时要说的话
    public int Rev; // 每导一次加一,页面靠它知道该重新取卡片明细
    private string downloads = "";
    private bool busy;

    /// <summary>系统的「下载」文件夹,用户可能挪过位置</summary>
    private static string DownloadsDir()
    {
        if (Env("AIQ_DOWNLOADS") != "") return Env("AIQ_DOWNLOADS");
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders"))
        {
            string found = key == null ? null : key.GetValue("{374DE290-123F-4565-9164-39C4925E467B}") as string;
            return !string.IsNullOrEmpty(found) && Path.IsPathRooted(found) ? found : Path.Combine(Store.Home, "Downloads");
        }
    }
    public void Start() { downloads = DownloadsDir(); Check(); Loop.Every(5000, Check); }

    private static List<JObj> Wanted() { return Store.Accounts.Where(a => Yes(a["enabled"]) && Provider.Of(S(a, "provider")) != null && Provider.Of(S(a, "provider")).BillPage != "").ToList(); }
    public string NoteOf(string id) { string note; return notes.TryGetValue(id, out note) ? note : ""; }
    /// <summary>导进来了(手动或自动):以前没成的话不用再说</summary>
    public void Done(string id) { notes.Remove(id); Rev++; App.Changed(); }

    public async void Check()
    {
        if (busy || Wanted().Count == 0) return;
        busy = true;
        try
        {
            string[] dirs = new[] { downloads, S(Store.Settings, "billDir") }.Where(d => d != "").Distinct().ToArray();
            var files = await Task.Run(() => dirs.SelectMany(dir => Names(dir).Where(n => Test(@"^usage_data_[0-9]{4}[-_][0-9]{1,2}.*\.zip$", n, true)).Select(n => new FileInfo(Path.Combine(dir, n)))).Where(f => f.Exists).ToList());
            foreach (FileInfo f in files.OrderBy(f => f.LastWriteTimeUtc))
            {
                if (f.Length == 0 || f.Length > 8 << 20 || Now - TimeOf(f) < 1500) continue; // 可能还没写完
                string mark = f.Length + "|" + TimeOf(f), had;
                if (seen.TryGetValue(f.FullName, out had) && had == mark) continue;
                seen[f.FullName] = mark;
                Take(f);
            }
        }
        catch (Exception e) { Log.Error("看下载文件夹", e); }
        finally { busy = false; }
    }

    /// <summary>账单里的 Key 是打了码的,只剩尾号;和账号的 Key 尾号对得上才自动导,免得把别的号的账单算进来</summary>
    private void Take(FileInfo file)
    {
        List<JObj> accounts = Wanted();
        Action<string> fail = why => { foreach (JObj a in accounts) notes[S(a, "id")] = "「" + file.Name + "」没有自动导入:" + why; Rev++; };
        try
        {
            byte[] data = ReadBytes(file.FullName);
            HashSet<string> tails = Bill.TailsIn(data);
            var own = accounts.Where(a => tails.Contains(Part("^Key …(.{4})$", S(App.Quota.SnapshotOf(S(a, "id")), "identity", "email")))).ToList();
            if (own.Count == 0) { fail("里面没有这个 Key 的记录,看不出是不是这个账号的。确定是的话,把它拖到这里"); return; }
            foreach (JObj a in own) { Bill.Save(S(a, "id"), data, TimeOf(file)); Done(S(a, "id")); }
        }
        catch (Exception e) { fail(e.Message); }
    }
}
