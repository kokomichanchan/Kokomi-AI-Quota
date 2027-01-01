// 后台线程:增量扫描各家工具写在本机的会话记录,提取 token 数(只读,不保存任何对话内容)
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

/// <summary>决定扫哪些目录,并把扫描丢到后台线程</summary>
internal sealed class Scanner : Kit
{
    [DllImport("psapi")] private static extern bool EmptyWorkingSet(IntPtr process);
    [DllImport("kernel32")] private static extern IntPtr GetCurrentProcess();
    internal struct Source { public string Name, Dir, Account; }
    private volatile bool running;
    private volatile int done, total;
    private volatile string warning;
    private double lastAt;

    public bool Running { get { return running; } }
    public JObj State() { return O("running", running, "done", done, "total", total, "lastAt", lastAt == 0 ? null : (object)lastAt, "warning", warning); }
    internal void Progress(int d, int t) { done = d; total = t; }
    internal void Warn(string text) { warning = text; }

    internal static List<Source> Sources(IEnumerable<JObj> accounts)
    {
        var list = new List<Source>();
        var seen = new HashSet<string>();
        Action<string, string, string> add = (name, dir, account) =>
        {
            if (!Directory.Exists(dir) && !File.Exists(dir) || !seen.Add(name + "|" + FullPath(dir).ToLowerInvariant())) return;
            list.Add(new Source { Name = name, Dir = dir, Account = account });
        };
        Func<string, string> at = name => Path.Combine(Store.Home, name);
        foreach (JObj a in accounts)
        {
            string dir = S(a, "fields", "configDir"), id = S(a, "id"), type = S(a, "provider");
            if (type == "claude" || type == "codex") add(type, dir != "" ? dir : at("." + type), id);
            if (type == "antigravity") add(type, Path.Combine(dir != "" ? dir : Store.Home, ".gemini"), id);
        }
        // 没配成账号的默认目录也统计,工具自己的环境变量改过位置的跟着走
        Func<string, IEnumerable<string>> moved = name => Env(name).Split(',').Select(d => d.Trim()).Where(d => d != "");
        Func<string, IEnumerable<string>> inside = dir => Directory.Exists(dir) ? Directory.GetDirectories(dir) : new string[0];
        foreach (string dir in new[] { at(".claude"), at(@".config\claude") }.Concat(moved("CLAUDE_CONFIG_DIR"))) add("claude", dir, "");
        foreach (string dir in new[] { at(".codex") }.Concat(moved("CODEX_HOME"))) add("codex", dir, "");
        // 反重力的会话也可能由 T3 Code、Orca 存在它们自己的目录里
        string orca = Path.Combine(Store.Roaming, @"orca\agy-sessions");
        foreach (string dir in new[] { at(".gemini"), at(".config") }.Concat(new[] { at(@".t3\userdata\providers\antigravity"), at(@".t3\dev\providers\antigravity"), at(@".gemini\sessions"), orca }.SelectMany(inside))) add("antigravity", dir, "");
        foreach (string dir in new[] { at(".dsh") }.Concat(moved("DSH_HOME"))) add("dsh", Path.Combine(dir, "sessions"), "");
        add("workbuddy", at(@".workbuddy\projects"), "");
        add("gemini", at(@".gemini\tmp"), "");
        add("zcode", at(@".zcode\cli\db\db.sqlite"), "");
        add("minimax", at(@".minimax\v2\sqlite\runtime-state.sqlite"), "");
        return list;
    }

    public void Run()
    {
        if (running) return;
        running = true;
        done = total = 0;
        warning = null;
        List<Source> sources = Sources(Store.Accounts);
        string dir = S(Store.Settings, "sync", "dir"), name = S(Store.Settings, "sync", "name"), machine = S(Store.Settings, "machineId");
        if (dir != "" && !Directory.Exists(dir)) { warning = "同步文件夹不存在:" + dir; dir = ""; }
        new Thread(delegate()
        {
            try { using (Db db = Store.OpenDb()) new Reader(db, this).Run(sources, dir, machine, name != "" ? name : Dns.GetHostName()); }
            catch (Exception e) { warning = e.Message; Log.Error("扫描", e); }
            // 大文件用过的内存立刻还给系统,不然要过很久才还
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect();
            EmptyWorkingSet(GetCurrentProcess());
            Loop.Do(delegate { lastAt = Now; running = false; });
        }) { IsBackground = true, Priority = ThreadPriority.BelowNormal }.Start();
    }
}

internal sealed class Reader : Kit
{
    private readonly Db db;
    private readonly Scanner report;
    private readonly Stmt upsert, getFile, setFile, setFirst, sameReply, dropOld;
    public Reader(Db d, Scanner scanner)
    {
        db = d;
        report = scanner;
        upsert = db.Prepare(Store.UsageUpsert);
        getFile = db.Prepare("SELECT size, mtime, offset, state FROM files WHERE path=?");
        setFile = db.Prepare("INSERT INTO files VALUES(?,?,?,?,?) ON CONFLICT(path) DO UPDATE SET size=excluded.size, mtime=excluded.mtime, offset=excluded.offset, state=excluded.state");
        setFirst = db.Prepare("UPDATE usage SET ttft=? WHERE key=?");
        sameReply = db.Prepare("SELECT key FROM usage WHERE key>=? AND key<? AND input=? AND cache_write=? AND cache_read=? AND key NOT LIKE '%:advisor:%' LIMIT 1");
        dropOld = db.Prepare("DELETE FROM usage WHERE key>=? AND key<?");
    }

    private struct Used { public double Input, CacheWrite, CacheWrite1h, CacheRead, Output, Reasoning, Ms, First; public int Fast; }

    private void Record(Scanner.Source src, string key, double ts, string model, string project, string session, Used u)
    {
        if (ts == 0 || (u.Input == 0 && u.CacheWrite == 0 && u.CacheRead == 0 && u.Output == 0)) return;
        upsert.Run(key, src.Name, src.Account, Round(ts), model != "" ? model : "unknown", project, session, u.Input, u.CacheWrite, u.CacheWrite1h, u.CacheRead, u.Output, u.Reasoning, u.Fast, Round(u.Ms), Round(u.First), "");
    }
    /// <summary>不到 0.2 秒或超过半小时的多半是时间戳对错了行,不算</summary>
    private static double Elapsed(double from, double to, double min = 200) { return from != 0 && to - from >= min && to - from <= 30 * MINUTE ? Round(to - from) : 0; }

    private static void Walk(string dir, Func<string, bool> wanted, List<string> into)
    {
        try
        {
            foreach (FileSystemInfo e in new DirectoryInfo(Far(dir)).EnumerateFileSystemInfos())
            {
                string path = dir + "\\" + e.Name;
                if ((e.Attributes & FileAttributes.Directory) != 0) { if ((e.Attributes & FileAttributes.ReparsePoint) == 0) Walk(path, wanted, into); }
                else if (wanted(e.Name)) into.Add(path);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
    private static List<string> Walk(string dir, Func<string, bool> wanted) { var found = new List<string>(); if (Directory.Exists(dir)) Walk(dir, wanted, found); return found; }

    private readonly Dictionary<string, string> projects = new Dictionary<string, string>();
    private string ProjectName(string cwd)
    {
        string name;
        if (cwd == "") return "";
        if (projects.TryGetValue(cwd, out name)) return name;
        if (Test(@"[\\/]scratch-workspaces[\\/]|[\\/]scratch-[0-9]{4}-[0-9]{2}-[0-9]{2}", cwd, true)) name = "临时会话";
        else name = Swap(@"[\\/]\.claude[\\/]worktrees[\\/].*$", Swap(@"[\\/]+$", cwd, ""), "").Split('\\', '/').Last();
        return projects[cwd] = name;
    }

    // ---------- 逐行追加的记录 ----------
    private delegate void Handler(Scanner.Source src, Piece line, JObj state);

    private void ScanLines(Scanner.Source src, string file, Handler handle, double version)
    {
        var info = new FileInfo(Far(file));
        long size = info.Length;
        double mtime = Round(TimeOf(info));
        JObj prev = getFile.One(file), saved = prev == null ? null : Json.TryRead(S(prev, "state")) as JObj;
        bool current = saved != null && N(saved, "v") == version;
        if (current && N(prev, "size") == size && N(prev, "mtime") == mtime) return;
        bool packed = file.EndsWith(".zst");
        long offset = 0;
        var state = new JObj();
        if (current && !packed && size >= N(prev, "offset")) { offset = (long)N(prev, "offset"); state = saved; }
        state["v"] = version;
        db.Together(delegate
        {
            long end = size;
            if (packed) Zstd.Lines(ReadBytes(file), line => { handle(src, line, state); return true; });
            else end = Lines.Read(file, offset, line => handle(src, line, state));
            setFile.Run(file, size, mtime, end, Json.Write(state));
        });
    }

    private static byte[][] Keys(params string[] names) { return names.Select(n => Utf8.GetBytes(n)).ToArray(); }
    /// <summary>取出来的那一截是文字就给文字,不是就给空的</summary>
    private static string Words(Piece p) { return p.Data == null || p.Length < 2 || p.Data[p.From] != '"' ? "" : Lines.Next(p.Data, (byte)'\\', p.From, p.To) < 0 ? Encoding.UTF8.GetString(p.Data, p.From + 1, p.Length - 2) : Str(p.Json); }
    /// <summary>JS 里缺了的东西拼进文字会写成 undefined;编号要和旧版记下的一样,不然会重复</summary>
    private static string OrUndefined(string v) { return v != "" ? v : "undefined"; }

    // ---------- Claude Code ----------
    private static readonly Mark IsReply = new Mark("\"type\":\"assistant\""), HasUsage = new Mark("\"usage\""), IsUser = new Mark("\"type\":\"user\""), IsAttachment = new Mark("\"type\":\"attachment\"");
    private const double ClaudeVersion = 3; // 解析规则变了就加一,旧文件会重读一遍
    private static readonly byte[][] TopKeys = Keys("type", "timestamp", "message", "requestId", "uuid", "cwd", "sessionId"), MessageKeys = Keys("id", "model", "usage");
    private readonly Piece[] top = new Piece[7], inner = new Piece[3];

    private void ClaudeLine(Scanner.Source src, Piece line, JObj state)
    {
        bool reply = IsReply.In(line);
        // 触发一次请求的行:用户输入、工具结果、附件。记下它们的时间,用来算耗时
        if (reply ? !HasUsage.In(line) : !IsUser.In(line) && !IsAttachment.In(line)) return;
        if (!Lines.Top(line, TopKeys, top)) return;
        string type = Words(top[0]);
        double ts = When(Words(top[1])) ?? 0;
        if (type == "user" || type == "attachment") { if (ts != 0) state["input"] = ts; return; }
        if (type != "assistant" || top[2].Data == null || !Lines.Top(top[2], MessageKeys, inner) || inner[2].Data == null) return;
        string id = Words(inner[0]), model = Words(inner[1]);
        JObj u = inner[2].Json as JObj;
        if (u == null || model == "<synthetic>") return;
        var used = new Used { Input = N(u, "input_tokens"), Output = N(u, "output_tokens"), CacheRead = N(u, "cache_read_input_tokens"), CacheWrite = N(u, "cache_creation_input_tokens"), CacheWrite1h = N(u, "cache_creation", "ephemeral_1h_input_tokens") };
        List<JObj> steps = Objs(u, "iterations").ToList();
        if (used.Input == 0 && used.Output == 0 && used.CacheRead == 0 && used.CacheWrite == 0 && steps.Count > 0)
        {
            foreach (JObj it in steps.Where(it => S(it, "type") != "advisor_message"))
            {
                used.Input += N(it, "input_tokens"); used.Output += N(it, "output_tokens");
                used.CacheRead += N(it, "cache_read_input_tokens"); used.CacheWrite += N(it, "cache_creation_input_tokens");
            }
            used.CacheWrite1h = Math.Min(used.CacheWrite, used.CacheWrite1h);
        }
        string key = id != "" ? "claude:" + id + ":" + Words(top[3]) : "claude:" + OrUndefined(Words(top[4]));
        // 一个回复分好几行写,中间可能夹着工具结果:起点按这个回复第一次出现时算
        if (S(state, "req") != key) { state["req"] = key; state["from"] = N(state, "input"); }
        used.Reasoning = N(u, "output_tokens_details", "thinking_tokens");
        used.Fast = S(u, "speed") == "fast" ? 1 : 0;
        used.Ms = Elapsed(N(state, "from"), ts);
        // 旁支会话会把主会话的回复抄一份,回复编号和提示词用量都一样,只有请求编号不同:算同一条
        if (id != "" && used.CacheRead + used.CacheWrite > 0) key = S(sameReply.One("claude:" + id + ":", "claude:" + id + ";", used.Input, used.CacheWrite, used.CacheRead) ?? O("key", key), "key");
        string project = ProjectName(Words(top[5])), session = Words(top[6]);
        Record(src, key, ts, model, project, session, used);
        // 顾问模型的用量不在这条回复的合计里,按它自己的模型另记
        for (int i = 0; i < steps.Count; i++)
        {
            JObj it = steps[i];
            string advisor = S(it, "type") == "advisor_message" ? S(it, "model") : "";
            if (advisor != "" && advisor != "<synthetic>") Record(src, key + ":advisor:" + i, ts, advisor, project, session, new Used
            {
                Input = N(it, "input_tokens"), Output = N(it, "output_tokens"), CacheRead = N(it, "cache_read_input_tokens"), CacheWrite = N(it, "cache_creation_input_tokens"),
                CacheWrite1h = N(it, "cache_creation", "ephemeral_1h_input_tokens"), Reasoning = N(it, "output_tokens_details", "thinking_tokens"), Fast = used.Fast,
            });
        }
    }

    // ---------- Codex ----------
    private static readonly Mark CodexRecord = new Mark("\"type\":\"token_usage_record\""), CodexStamp = new Mark("{\"timestamp\":\"");
    private const double CodexVersion = 4; // 解析规则变了就加一,旧文件会重读一遍
    private static readonly Mark[] CodexMarks = new[] { CodexRecord }.Concat(new[] { "\"token_count\"", "\"turn_context\"", "\"session_meta\"", "\"thread_settings_applied\"", "\"task_complete\"" }.Select(s => new Mark(s))).ToArray();
    // 这些行出现说明下一个请求可以发出了;每行开头就是时间,不必整行解析(工具输出可能很大)
    private static readonly Mark[] CodexInputs = new[] { "_call_output\"", "\"role\":\"user\"", "\"type\":\"task_started\"" }.Select(s => new Mark(s)).ToArray();

    /// <summary>Codex 的 input 含缓存,拆开后和其他来源口径一致</summary>
    private static Used CodexUsage(JObj u, JObj state, double ts)
    {
        double cached = N(u, "cached_input_tokens"), written = N(u, "cache_write_input_tokens");
        return new Used { Input = Math.Max(0, N(u, "input_tokens") - cached - written), CacheRead = cached, CacheWrite = written, Output = N(u, "output_tokens"), Reasoning = N(u, "reasoning_output_tokens"), Fast = (int)N(state, "fast"), Ms = Elapsed(N(state, "sent"), ts) };
    }

    private void CodexLine(Scanner.Source src, Piece line, JObj state)
    {
        if (CodexStamp.Starts(line) && CodexInputs.Any(m => m.In(line)))
        {
            int from = line.From + CodexStamp.Length, to = Lines.Next(line.Data, (byte)'"', from, line.To);
            state["sent"] = to < 0 ? 0 : When(new Piece(line.Data, from, to).Text) ?? 0;
        }
        if (!CodexMarks.Any(m => m.In(line))) return;
        JObj j = line.Json as JObj, p = Obj(j, "payload") ?? O();
        if (j == null) return;
        string type = S(j, "type"), kind = S(p, "type");
        double ts = When(j["timestamp"]) ?? 0;
        if (type == "session_meta")
        {
            if (!Yes(state["session"]) && p["id"] != null)
            {
                state["session"] = p["id"];
                // 分叉出来的会话和子会话开头是抄来的历史,原会话里已经算过
                if (S(p, "forked_from_id") != "" || S(p, "parent_thread_id") != "" || Get(p, "source", "subagent") != null) state["copied"] = ts;
                // 从头重读:先去掉上次按旧格式记的,免得规则变了留下多余的
                dropOld.Run("codex:" + S(p, "id") + ":", "codex:" + S(p, "id") + ";");
            }
            if (!Yes(state["cwd"]) && p["cwd"] != null) state["cwd"] = p["cwd"];
        }
        else if (type == "turn_context")
        {
            if (Yes(p["model"])) state["model"] = p["model"];
            if (Yes(p["cwd"])) state["cwd"] = p["cwd"];
        }
        else if (type == "event_msg" && kind == "thread_settings_applied")
        {
            state["fast"] = Prices.Speed(S(p, "thread_settings", "service_tier"));
        }
        else if (type == "token_usage_record" && p["usage"] is JObj)
        {
            // 新版日志:每个请求一条、带编号,压缩上下文这类 token_count 里没有的请求也在;复制出来的历史按编号自然去重
            state["records"] = true;
            string key = "codex:resp:" + (S(p, "response_id") != "" ? S(p, "response_id") : OrUndefined(S(state, "session")) + ":" + OrUndefined(S(j, "timestamp")));
            Record(src, key, ts, S(state, "model"), ProjectName(S(state, "cwd")), S(state, "session"), CodexUsage(Obj(p, "usage"), state, ts));
            state["sent"] = 0;
            // 首字延迟按轮记,算到这一轮的第一个请求上
            if (S(p, "turn_id") != "" && S(state, "turn") != S(p, "turn_id")) { state["turn"] = p["turn_id"]; state["turnKey"] = key; }
        }
        else if (type == "event_msg" && kind == "task_complete")
        {
            if (N(p, "time_to_first_token_ms") > 0 && S(state, "turnKey") != "" && S(state, "turn") == S(p, "turn_id")) setFirst.Run(Round(N(p, "time_to_first_token_ms")), state["turnKey"]);
        }
        else if (!Yes(state["records"]) && type == "event_msg" && kind == "token_count")
        {
            // 只有旧格式记录的日志才用它
            JObj all = Obj(p, "info", "total_token_usage"), last = Obj(p, "info", "last_token_usage");
            if (all == null || last == null || (state["total"] != null && N(all, "total_tokens") == N(state, "total"))) return;
            state["total"] = all["total_tokens"];
            // 抄来的历史是一口气写完的,中间隔不到一秒;真正的请求至少要等几秒
            if (N(state, "copied") != 0 && ts - N(state, "copied") < 1000) { state["copied"] = ts; return; }
            state["copied"] = 0;
            Record(src, "codex:" + OrUndefined(S(state, "session")) + ":" + OrUndefined(S(all, "total_tokens")) + ":" + OrUndefined(S(last, "total_tokens")), ts, S(state, "model"), ProjectName(S(state, "cwd")), S(state, "session"), CodexUsage(last, state, ts));
            state["sent"] = 0;
        }
    }

    // ---------- Antigravity(protobuf) ----------
    private sealed class Proto
    {
        private struct Item { public int Field; public bool Bytes; public double Number; public Piece Value; }
        private readonly List<Item> items = new List<Item>();
        public Proto(Piece p)
        {
            int at = p.From;
            Func<double> varint = () =>
            {
                double r = 0, mul = 1;
                for (; ; mul *= 128)
                {
                    if (at >= p.To) throw new InvalidDataException();
                    byte b = p.Data[at++];
                    r += (b & 0x7f) * mul;
                    if ((b & 0x80) == 0) return r;
                }
            };
            while (at < p.To)
            {
                double key = varint();
                var item = new Item { Field = (int)Math.Min(int.MaxValue, Math.Floor(key / 8)) };
                int wire = (int)(key % 8);
                if (wire == 0) item.Number = varint();
                else if (wire == 2)
                {
                    double length = varint();
                    int end = (int)Math.Min(p.To, at + length);
                    item.Bytes = true;
                    item.Value = new Piece(p.Data, at, end);
                    at = at + length > int.MaxValue ? int.MaxValue : (int)(at + length);
                }
                else if (wire == 1) at += 8;
                else if (wire == 5) at += 4;
                else throw new InvalidDataException();
                items.Add(item);
            }
        }
        public static Proto Of(object blob) { var data = blob as byte[]; if (data == null) throw new InvalidDataException(); return new Proto(new Piece(data, 0, data.Length)); }
        public double Number(int field) { foreach (Item i in items) if (i.Field == field) return i.Number; return 0; }
        public bool HasBytes(int field) { foreach (Item i in items) if (i.Field == field) return i.Bytes; return false; }
        public string Text(int field) { foreach (Item i in items) if (i.Field == field) return i.Bytes ? i.Value.Text : ""; return ""; }
        public Proto Sub(int field) { foreach (Item i in items) if (i.Field == field) return i.Bytes ? new Proto(i.Value) : null; return null; }
        public List<Proto> Subs(int field)
        {
            var list = new List<Proto>();
            foreach (Item i in items) if (i.Field == field && i.Bytes) try { list.Add(new Proto(i.Value)); } catch (InvalidDataException) { }
            return list;
        }
    }

    // 一个请求的用量可能记在 gen_metadata、步骤、以及它们的重试列表里,靠用量块自带的编号认出是同一个
    private const string AntigravityVersion = "3";
    private static readonly int[] IdFields = { 11, 12, 7 };
    private static readonly string[] IdRank = { "11", "12", "7", "0" };
    private sealed class Block { public List<string> Ids; public double ModelId, Ts; public string Model; public bool Main; public Used Use; }

    private static IEnumerable<Block> Merge(List<Block> blocks)
    {
        var parent = new Dictionary<string, string>();
        Func<string, string> find = x => { string up; while (parent.TryGetValue(x, out up)) x = up; return x; };
        foreach (Block b in blocks) foreach (string id in b.Ids.Skip(1)) { string a = find(b.Ids[0]), c = find(id); if (a != c) parent[c] = a; }
        var groups = new Dictionary<string, Block>();
        var order = new List<Block>();
        foreach (Block b in blocks)
        {
            string root = find(b.Ids[0]);
            Block g;
            if (!groups.TryGetValue(root, out g)) { groups[root] = b; order.Add(b); continue; }
            g.Use.Input = Math.Max(g.Use.Input, b.Use.Input); g.Use.Output = Math.Max(g.Use.Output, b.Use.Output); g.Use.CacheWrite = Math.Max(g.Use.CacheWrite, b.Use.CacheWrite);
            g.Use.CacheRead = Math.Max(g.Use.CacheRead, b.Use.CacheRead); g.Use.Reasoning = Math.Max(g.Use.Reasoning, b.Use.Reasoning); g.Use.Ms = Math.Max(g.Use.Ms, b.Use.Ms);
            g.Ids.AddRange(b.Ids);
            if (b.Main && !g.Main) { g.Main = true; g.Ts = b.Ts; g.Model = b.Model; }
        }
        return order;
    }
    /// <summary>旧版按文字顺序挑编号(标点、数字、字母不分大小写),照它的来,记下的编号才对得上</summary>
    private static int CompareIds(string a, string b)
    {
        int rank = Array.IndexOf(IdRank, a.Substring(0, a.IndexOf(':'))) - Array.IndexOf(IdRank, b.Substring(0, b.IndexOf(':')));
        if (rank != 0) return rank;
        Func<char, int> weight = c => c == '_' ? 1 : c == '-' ? 2 : char.IsLetterOrDigit(c) ? 1000 + char.ToLowerInvariant(c) : 10 + c;
        for (int i = 0; i < Math.Min(a.Length, b.Length); i++) { int d = weight(a[i]) - weight(b[i]); if (d != 0) return d; }
        return a.Length != b.Length ? a.Length - b.Length : -string.CompareOrdinal(a, b); // 小写排在大写前
    }

    private void ScanAntigravity(Scanner.Source src, string file)
    {
        FileInfo info = new FileInfo(Far(file)), wal = new FileInfo(file + "-wal");
        if (!info.Exists) return;
        double size = info.Length, mtime = TimeOf(info), own = mtime;
        if (wal.Exists) { size += wal.Length; mtime = Math.Max(mtime, TimeOf(wal)); }
        mtime = Round(mtime);
        JObj prev = getFile.One(file);
        if (prev != null && N(prev, "size") == size && N(prev, "mtime") == mtime && S(prev, "state") == AntigravityVersion) return;
        string project = "", session = Path.GetFileNameWithoutExtension(file), lastModel = "";
        var blocks = new List<Block>();
        var models = new Dictionary<double, string>(); // 模型编号 → 名字(步骤里只记编号)
        using (var conv = new Db(file, true))
        {
            conv.Timeout = 3000;
            try
            {
                byte[] blob = Get(conv.One("SELECT data FROM trajectory_metadata_blob LIMIT 1"), "data") as byte[];
                string uri = blob == null ? "" : Find("file:///[^\\x00-\\x1f\"]+", Utf8.GetString(blob)).Value;
                if (uri != "") project = ProjectName(Uri.UnescapeDataString(uri.Substring(8)));
            }
            catch (SqlError) { }
            Func<Proto, int, double> stamp = (meta, field) => { Proto t = meta.Sub(field); return t != null && t.Number(1) > 1.6e9 ? t.Number(1) * 1000 : 0; };
            Stmt before = conv.Prepare("SELECT metadata FROM steps WHERE idx<=? ORDER BY idx DESC LIMIT 4");
            Func<double, double> timeOf = idx =>
            {
                foreach (JObj r in before.All(idx)) try { double ts = stamp(Proto.Of(r["metadata"]), 1); if (ts != 0) return ts; } catch (InvalidDataException) { }
                return own;
            };
            Action<Proto, double, string, bool, double> add = (u, ts, model, main, ms) =>
            {
                if (u == null) return;
                var use = new Used { Input = u.Number(2), Output = Math.Max(u.Number(3), u.Number(9) + u.Number(10)), CacheWrite = u.Number(4), CacheRead = u.Number(5), Reasoning = u.Number(9), Ms = ms };
                if (use.Input == 0 && use.Output == 0 && use.CacheWrite == 0 && use.CacheRead == 0) return;
                var ids = IdFields.Where(u.HasBytes).Select(f => f + ":" + u.Text(f)).ToList();
                if (ids.Count == 0) ids.Add("0:" + session + ":" + blocks.Count);
                blocks.Add(new Block { Ids = ids, ModelId = u.Number(1), Ts = ts, Model = model, Main = main, Use = use });
            };
            foreach (JObj r in conv.All("SELECT idx, data FROM gen_metadata ORDER BY idx"))
                try
                {
                    Proto gen = Proto.Of(r["data"]).Sub(1);
                    if (gen == null) continue;
                    double step = 1e9;
                    foreach (Proto kv in gen.Subs(20)) if (kv.Text(1) == "last_step_index") step = N(kv.Text(2));
                    Proto usage = gen.Sub(4);
                    string model = gen.Text(19);
                    if (model != "") { lastModel = model; if (usage != null) models[usage.Number(1)] = model; }
                    double ts = timeOf(step);
                    add(usage, ts, model, true, 0);
                    foreach (Proto retry in gen.Subs(17)) foreach (Proto u in retry.Subs(2)) add(u, ts, model, false, 0);
                }
                catch (InvalidDataException) { }
            foreach (JObj r in conv.All("SELECT idx, metadata FROM steps WHERE metadata IS NOT NULL ORDER BY idx"))
                try
                {
                    Proto meta = Proto.Of(r["metadata"]);
                    double ts = stamp(meta, 1);
                    if (ts == 0) ts = timeOf(N(r, "idx"));
                    // 步骤的创建时间(1)到完成时间(8)
                    Func<int, double> at = f => { double t = stamp(meta, f); return t == 0 ? 0 : t + meta.Sub(f).Number(2) / 1e6; };
                    add(meta.Sub(9), ts, "", false, Elapsed(at(1), at(8)));
                    foreach (Proto retry in meta.Subs(28)) foreach (Proto u in retry.Subs(2)) add(u, ts, "", false, 0);
                }
                catch (InvalidDataException) { }
        }
        db.Together(delegate
        {
            // 旧版按行号记的记录换成按请求编号记
            db.Run("DELETE FROM usage WHERE source='antigravity' AND session=? AND key NOT LIKE 'ag:id:%'", session);
            foreach (Block g in Merge(blocks))
            {
                g.Ids.Sort(CompareIds);
                string model = g.Model;
                if (model == "" && !models.TryGetValue(g.ModelId, out model)) model = lastModel;
                Record(src, "ag:id:" + g.Ids[0], g.Ts, model, project, session, g.Use);
            }
            setFile.Run(file, size, mtime, 0, AntigravityVersion);
        });
    }

    // ---------- 整个文件重读的格式(压缩过,或会原地改写) ----------
    private void ScanWhole(string file, Action<byte[]> read)
    {
        const string version = "1";
        var info = new FileInfo(Far(file));
        double size = info.Length, mtime = Round(TimeOf(info));
        JObj prev = getFile.One(file);
        if (prev != null && N(prev, "size") == size && N(prev, "mtime") == mtime && S(prev, "state") == version) return;
        db.Together(delegate { read(ReadBytes(file)); setFile.Run(file, size, mtime, 0, version); });
    }
    private static IEnumerable<JObj> JsonLines(byte[] data) { return Lines.Of(data).Where(l => l.Length > 0).Select(l => l.Json as JObj).Where(j => j != null); }

    /// <summary>DeepSeek Harness(dsh)</summary>
    private void ScanDsh(Scanner.Source src, string file)
    {
        ScanWhole(file, raw =>
        {
            string session = "", project = "";
            double started = 0;
            foreach (JObj e in JsonLines(file.EndsWith(".zstd") ? Zstd.Unpack(raw) : raw))
            {
                JObj d = Obj(e, "data");
                string type = S(e, "type");
                double time = N(e, "time");
                if (type == "session") { session = S(e, "id"); project = ProjectName(S(e, "cwd")); }
                else if (type == "step/start") started = time;
                else if ((type == "assistant/message" || type == "compaction/summary") && Get(d, "usage") is JObj)
                {
                    JObj u = Obj(d, "usage");
                    bool reply = type == "assistant/message";
                    string model = S(d, "message", "source", "model") != "" ? S(d, "message", "source", "model") : S(d, "model"), id = S(d, "message", "id");
                    if (Test("ollama", S(d, "message", "source", "provider"), true)) model = "ollama/" + model; // 本机模型,不算钱
                    object first = Get(d, "stream", 0);
                    // 消息编号在分叉出来的会话里不变,按它去重
                    Record(src, reply && id != "" ? "dsh:" + id : "dsh:" + OrUndefined(S(e, "time")) + ":" + OrUndefined(S(u, "inputTokens")) + ":" + OrUndefined(S(u, "outputTokens")), time, model, project, session, new Used
                    {
                        Input = N(u, "inputTokens"), Output = N(u, "outputTokens"), CacheRead = N(u, "cacheReadTokens"), CacheWrite = N(u, "cacheWriteTokens"),
                        Ms = reply ? Elapsed(started, time) : 0, First = reply && first != null ? Elapsed(started, N(Get(first, "time") ?? Get(first, "time0")), 1) : 0,
                    });
                    if (reply) started = 0;
                }
            }
        });
    }

    private void ScanWorkBuddy(Scanner.Source src, string file)
    {
        ScanWhole(file, raw =>
        {
            foreach (JObj e in JsonLines(raw))
            {
                JObj p = Obj(e, "providerData"), u = Obj(p, "rawUsage");
                if (u == null) continue;
                double read = N(Or(Num(Get(u, "prompt_tokens_details", "cached_tokens")), Num(u, "prompt_cache_hit_tokens"), Num(u, "cache_read_input_tokens"))), written = N(Or(Num(u, "cache_creation_input_tokens"), Num(u, "prompt_cache_write_tokens")));
                Record(src, "wb:" + OrUndefined(S(p, "messageId") != "" ? S(p, "messageId") : S(e, "id")), N(e, "timestamp"), S(p, "model") != "" ? S(p, "model") : S(p, "requestModelId"), ProjectName(S(e, "cwd")), S(e, "sessionId"), new Used
                {
                    Input = Math.Max(0, N(u, "prompt_tokens") - read - written), CacheRead = read, CacheWrite = written, Output = N(u, "completion_tokens"), Reasoning = N(u, "completion_tokens_details", "reasoning_tokens"),
                });
            }
        });
    }

    /// <summary>Gemini CLI(按它源码里的记录格式写的)</summary>
    private void ScanGemini(Scanner.Source src, string file)
    {
        ScanWhole(file, raw =>
        {
            var items = file.EndsWith(".json") ? Objs(Json.Read(Utf8.GetString(raw)), "messages") : JsonLines(raw).SelectMany(l => Get(l, "$set", "messages") is JArr ? Objs(l, "$set", "messages") : new[] { l });
            string session = Swap(@"\.jsonl?$", Path.GetFileName(file), ""), project = ProjectName(TryText(Path.GetDirectoryName(file), "..", ".project_root").Trim());
            foreach (JObj m in items)
            {
                if (S(m, "sessionId") != "") session = S(m, "sessionId");
                JObj t = Obj(m, "tokens");
                if (S(m, "type") != "gemini" || t == null) continue;
                Record(src, "gcli:" + OrUndefined(S(m, "id")), When(m["timestamp"]) ?? 0, S(m, "model"), project, session, new Used
                {
                    Input = Math.Max(0, N(t, "input") - N(t, "cached")) + N(t, "tool"), CacheRead = N(t, "cached"), Output = N(t, "output") + N(t, "thoughts"), Reasoning = N(t, "thoughts"),
                });
            }
        });
    }

    /// <summary>自带 sqlite 用量表的工具(ZCode / MiniMax)</summary>
    private void ScanSqlite(Scanner.Source src)
    {
        if (!File.Exists(src.Dir)) return;
        string sql = src.Name == "zcode"
            ? "SELECT id, session_id AS session, model_id AS model, started_at AS ts, input_tokens AS input, output_tokens AS output, reasoning_tokens AS reasoning, cache_creation_input_tokens AS written, cache_read_input_tokens AS cached FROM model_usage WHERE started_at>=?"
            : "SELECT id, session_id AS session, model, ts, input_tokens AS input, output_tokens AS output, reasoning_tokens AS reasoning, cache_write_tokens AS written, cache_read_tokens AS cached FROM local_runtime_token_usage WHERE ts>=?";
        using (var other = new Db(src.Dir, true))
        {
            other.Timeout = 3000;
            double from = N(db.One("SELECT max(ts) t FROM usage WHERE source=?", src.Name), "t");
            foreach (JObj r in other.All(sql, Math.Max(0, from - DAY)))
            {
                double ts = N(r, "ts");
                Record(src, src.Name + ":" + S(r, "id"), ts < 1e12 ? ts * 1000 : ts, S(r, "model"), "", S(r, "session"), new Used { Input = N(r, "input"), Output = N(r, "output"), Reasoning = N(r, "reasoning"), CacheWrite = N(r, "written"), CacheRead = N(r, "cached") });
            }
        }
    }

    // ---------- 代理记录和本地日志对账 ----------
    // 走代理的工具如果自己也写日志,同一个请求会有两条:token 数完全一样、时间挨着的算同一个,
    // 保留日志那条,把代理量到的耗时补上去
    private void MergeProxyRows()
    {
        foreach (JObj r in db.All("SELECT key, ts, input+cache_write+cache_read prompt, output, ms, ttft FROM usage WHERE source='proxy' AND machine='' AND ts > ?", Now - 7 * DAY))
        {
            if (N(r, "prompt") == 0 || N(r, "output") == 0) continue;
            JObj twin = db.One("SELECT key FROM usage WHERE ts BETWEEN ? AND ? AND source<>'proxy' AND machine='' AND output=? AND input+cache_write+cache_read=? LIMIT 1", N(r, "ts") - 5 * MINUTE, N(r, "ts") + 5 * MINUTE, r["output"], r["prompt"]);
            if (twin == null) continue;
            db.Run("UPDATE usage SET ttft=max(ttft,?), ms=CASE WHEN ?>0 THEN ? ELSE ms END WHERE key=?", r["ttft"], r["ms"], r["ms"], twin["key"]);
            db.Run("DELETE FROM usage WHERE key=?", r["key"]);
        }
    }

    // ---------- 主流程 ----------
    private IEnumerable<Action> Jobs(Scanner.Source src)
    {
        // 先读主会话再读旁支:旁支抄来的回复要归到主会话那条上
        Func<string, Func<string, bool>, Action<Scanner.Source, string>, IEnumerable<Action>> each = (dir, wanted, work) => Walk(dir, wanted).OrderBy(f => f.Contains(@"\subagents\")).Select(file => (Action)(() => work(src, file)));
        switch (src.Name)
        {
            case "claude": return each(Path.Combine(src.Dir, "projects"), f => f.EndsWith(".jsonl"), (s, file) => ScanLines(s, file, ClaudeLine, ClaudeVersion));
            case "codex":
                return new[] { "sessions", "archived_sessions" }.SelectMany(d => each(Path.Combine(src.Dir, d), f => f.EndsWith(".jsonl") || f.EndsWith(".jsonl.zst"), (s, file) => ScanLines(s, file, CodexLine, CodexVersion)));
            // antigravity、antigravity-cli、antigravity-ide、antigravity-backup、antigravity-acp
            case "antigravity": return new[] { src.Dir }.Concat(Directory.GetDirectories(src.Dir, "antigravity*")).SelectMany(d => each(Path.Combine(d, "conversations"), f => f.EndsWith(".db"), ScanAntigravity));
            case "dsh": return each(src.Dir, f => Test(@"^session(\.v[0-9]+)?\.jsonl(\.zstd)?$", f), ScanDsh);
            case "workbuddy": return each(src.Dir, f => f.EndsWith(".jsonl"), ScanWorkBuddy);
            case "gemini": return each(src.Dir, f => Test(@"^session-.*\.jsonl?$", f), ScanGemini);
            default: return new Action[] { () => ScanSqlite(src) };
        }
    }

    public void Run(List<Scanner.Source> sources, string syncDir, string machine, string name)
    {
        List<Action> jobs = sources.SelectMany(Jobs).ToList();
        int failed = 0;
        for (int i = 0; i < jobs.Count; i++)
        {
            try { jobs[i](); } catch (Exception e) { if (++failed <= 3) report.Warn(e.Message); }
            if (GC.GetTotalMemory(false) > 256 << 20) GC.Collect(); // 大文件用完就收,不攒着
            report.Progress(i + 1, jobs.Count);
        }
        report.Progress(jobs.Count, jobs.Count);
        try { MergeProxyRows(); } catch (Exception e) { report.Warn(e.Message); }
        if (syncDir != "") try { Sync.Run(db, syncDir, machine, name); } catch (Exception e) { report.Warn(e.Message); }
    }
}
