// 本地代理:把请求原样转给上游,顺手记下模型、token 数和耗时。
// 不保存对话内容和密钥;默认关闭,只转发到设置里写好的地址。
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal sealed class Proxy : Kit
{
    private const long MaxRequest = 64 << 20, MaxParse = 16 << 20;
    private static readonly HashSet<string> dropRequest = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "host", "connection", "keep-alive", "proxy-authorization", "te", "trailer", "transfer-encoding", "upgrade", "content-length", "accept-encoding", "origin", "referer", "cookie", "expect" };
    private static readonly HashSet<string> dropResponse = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "connection", "keep-alive", "transfer-encoding", "upgrade", "content-length" }; // 长度在开头那一行另外写
    private readonly HttpClient client = Http.Make(false, false);

    /// <summary>边转发边认出几种常见接口返回的用量</summary>
    private sealed class Meter
    {
        public string Kind = "", Id = "", Model = "";
        public bool First;
        private readonly Dictionary<string, double> usage = new Dictionary<string, double>();
        public double this[string key] { get { double v; return usage.TryGetValue(key, out v) ? v : 0; } }
        private void Merge(params object[] pairs)
        {
            for (int i = 0; i < pairs.Length; i += 2) usage[(string)pairs[i]] = Math.Max(this[(string)pairs[i]], N(pairs[i + 1]));
        }
        private void Seen(string kind, string id, string model) { Kind = kind; if (id != "") Id = id; if (model != "") Model = model; }

        private void Anthropic(JObj u)
        {
            if (u != null) Merge("input", u["input_tokens"], "output", u["output_tokens"], "cacheRead", u["cache_read_input_tokens"], "cacheWrite", u["cache_creation_input_tokens"],
                "cacheWrite1h", Get(u, "cache_creation", "ephemeral_1h_input_tokens"), "reasoning", Get(u, "output_tokens_details", "thinking_tokens"), "fast", S(u, "speed") == "fast" ? 1 : 0);
        }
        private void Responses(JObj u)
        {
            if (u == null) return;
            double cached = N(u, "input_tokens_details", "cached_tokens"), written = N(u, "input_tokens_details", "cache_write_tokens");
            Merge("input", N(u, "input_tokens") - cached - written, "cacheRead", cached, "cacheWrite", written, "output", u["output_tokens"], "reasoning", Get(u, "output_tokens_details", "reasoning_tokens"));
        }
        private void Chat(JObj u)
        {
            if (u == null) return;
            double cached = N(u, "prompt_tokens_details", "cached_tokens");
            if (cached == 0) cached = N(u, "prompt_cache_hit_tokens");
            Merge("input", N(u, "prompt_tokens") - cached, "cacheRead", cached, "output", u["completion_tokens"], "reasoning", Get(u, "completion_tokens_details", "reasoning_tokens"));
        }

        /// <summary>喂一段 JSON(一个事件,或整个非流式回复)</summary>
        public void Eat(object value)
        {
            var many = value as JArr;
            if (many != null) { foreach (object one in many) Eat(one); return; }
            var j = value as JObj;
            if (j == null) return;
            string type = S(j, "type"), whole = S(j, "object");
            if (type == "message_start" || type == "message")
            {
                JObj m = Obj(j, "message") ?? j;
                Seen("anthropic", S(m, "id"), S(m, "model"));
                Anthropic(Obj(m, "usage"));
            }
            else if (type == "message_delta") Anthropic(Obj(j, "usage"));
            else if (type == "content_block_delta") First = true;
            else if (type.StartsWith("response.") || whole == "response")
            {
                JObj r = Obj(j, "response") ?? (whole == "response" ? j : null);
                if (type.EndsWith(".delta")) First = true;
                if (r == null) return;
                Seen("responses", S(r, "id"), S(r, "model"));
                Responses(Obj(r, "usage"));
            }
            else if (Yes(j["usageMetadata"]) || Yes(j["candidates"]))
            {
                JObj u = Obj(j, "usageMetadata");
                Seen("gemini", S(j, "responseId"), S(j, "modelVersion"));
                if (Yes(j["candidates"])) First = true;
                double cached = N(u, "cachedContentTokenCount");
                Merge("input", N(u, "promptTokenCount") - cached, "cacheRead", cached, "output", N(u, "candidatesTokenCount") + N(u, "thoughtsTokenCount"), "reasoning", Get(u, "thoughtsTokenCount"));
            }
            else if (Yes(j["choices"]) || Yes(j["usage"]))
            {
                Seen("chat", S(j, "id"), S(j, "model"));
                JObj d = Obj(j, "choices", 0, "delta");
                if (d != null && (Yes(d["content"]) || Yes(d["reasoning_content"]) || Yes(d["reasoning"]) || Yes(d["tool_calls"]))) First = true;
                Chat(Obj(j, "usage"));
            }
        }
    }

    // ---------- 记账 ----------
    private Db db;
    private Stmt upsert;
    private readonly Queue<object[]> queue = new Queue<object[]>();
    /// <summary>扫描线程正在写库时不能在这里干等(会卡住正在转发的请求),记不进去就过一会儿再记</summary>
    private void Flush()
    {
        if (db == null)
        {
            db = Store.OpenDb();
            db.Timeout = 50;
            upsert = db.Prepare(Store.UsageUpsert);
        }
        while (queue.Count > 0)
        {
            try { upsert.Run(queue.Peek()); }
            catch (SqlError e)
            {
                if (e.Busy) { Loop.After(1000, Flush); return; }
                Log.Error("代理记录失败", e);
            }
            queue.Dequeue();
        }
    }

    private static async Task Fail(Answer res, int status, string message)
    {
        res.Header("Content-Type", "application/json; charset=utf-8");
        await res.Send(status, Utf8.GetBytes(Json.Write(O("error", O("message", message, "type", "aiq_proxy")))));
    }

    /// <summary>网页里的脚本不能借这个代理发请求;命令行工具和桌面应用不带 http 来源</summary>
    private static bool FromWebPage(string origin) { return origin == "null" || (Test("^https?:", origin, true) && !Test(@"^https?://(127\.0\.0\.1|localhost)(:[0-9]+)?$", origin, true)); }

    public async Task Handle(Ask req, Answer res)
    {
        JObj cfg = Obj(Store.Settings, "proxy");
        var match = Find(@"^/proxy/([\w.-]+)(/.*)?$", req.Path);
        JObj upstream = Is(cfg, "enabled") && match.Success ? Objs(cfg, "upstreams").FirstOrDefault(u => S(u, "name") == match.Groups[1].Value) : null;
        if (upstream == null) { await Fail(res, 404, Is(cfg, "enabled") ? "没有这个上游名字,去设置里添加" : "本地代理没有开启"); return; }
        if (FromWebPage(req.Header("origin"))) { await Fail(res, 403, "不接受网页发来的请求"); return; }
        byte[] body = null;
        try { body = await req.Body(MaxRequest); } catch (Trouble) { }
        if (body == null) { await Fail(res, 413, "请求太大"); return; }
        JObj asked = Json.TryRead(Utf8.GetString(body)) as JObj ?? O();
        // 这类接口流式返回时默认不带用量,要开口要
        if (Yes(asked["stream"]) && !Yes(asked["stream_options"]) && req.Path.EndsWith("/chat/completions")) body = Utf8.GetBytes(Json.Write(asked.Copy().Put("stream_options", O("include_usage", true))));

        var target = new Uri(S(upstream, "url").TrimEnd('/') + match.Groups[2].Value + req.Query);
        double started = Now;
        string trouble = null;
        using (var stop = new CancellationTokenSource())
        using (var ask = new HttpRequestMessage(new HttpMethod(req.Method), target))
        {
            if (body.Length > 0 || (req.Method != "GET" && req.Method != "HEAD")) ask.Content = new ByteArrayContent(body);
            foreach (var h in req.Raw) if (!dropRequest.Contains(h.Key) && !ask.Headers.TryAddWithoutValidation(h.Key, h.Value) && ask.Content != null) ask.Content.Headers.TryAddWithoutValidation(h.Key, h.Value);
            ask.Headers.TryAddWithoutValidation("accept-encoding", "identity");
            stop.CancelAfter((int)(10 * MINUTE));
            Timer watch = Loop.Every(1000, () => { if (res.Gone) stop.Cancel(); }); // 要的人走了,上游也不用再回
            try
            {
                using (HttpResponseMessage got = await client.SendAsync(ask, HttpCompletionOption.ResponseHeadersRead, stop.Token)) await Pass(got, req, res, stop, asked, S(upstream, "name"), started);
            }
            catch (Exception e)
            {
                if (res.Sent) throw new IOException("断开", e);
                trouble = Http.Explain(e).Message;
            }
            finally { Loop.Clear(watch); }
        }
        if (trouble != null) await Fail(res, 502, "连不上上游:" + trouble);
    }

    private async Task Pass(HttpResponseMessage got, Ask req, Answer res, CancellationTokenSource stop, JObj asked, string name, double started)
    {
        int status = (int)got.StatusCode;
        foreach (var h in got.Headers.Concat(got.Content.Headers)) if (!dropResponse.Contains(h.Key)) foreach (string v in h.Value) res.Header(h.Key, v);
        bool ok = status == 200;
        string encoding = string.Join(",", got.Content.Headers.ContentEncoding), type = got.Content.Headers.ContentType == null ? "" : got.Content.Headers.ContentType.MediaType ?? "";
        bool sse = ok && encoding == "" && type.Contains("event-stream");
        var meter = new Meter();
        double firstAt = 0;
        var whole = new MemoryStream();
        var rest = new List<byte>(); // 还没凑成一整行的
        Action<string> line = text =>
        {
            if (!text.StartsWith("data:")) return;
            meter.Eat(Json.TryRead(text.Substring(5)));
            if (meter.First && firstAt == 0) firstAt = Now;
        };
        await res.Begin(status, got.Content.Headers.ContentLength ?? -1);
        try
        {
            using (Stream from = await got.Content.ReadAsStreamAsync())
            using (stop.Token.Register(from.Dispose))
            {
                var part = new byte[1 << 16];
                for (int n; (n = await from.ReadAsync(part, 0, part.Length)) > 0;)
                {
                    stop.CancelAfter((int)(10 * MINUTE));
                    if (sse)
                        for (int at = 0; at < n;)
                        {
                            int nl = Array.IndexOf(part, (byte)10, at, n - at), to = nl < 0 ? n : nl;
                            rest.AddRange(new ArraySegment<byte>(part, at, to - at));
                            if (nl >= 0) { line(Utf8.GetString(rest.ToArray())); rest.Clear(); }
                            at = to + 1;
                        }
                    else if (ok && whole.Length <= MaxParse) whole.Write(part, 0, n);
                    await res.Write(part, n);
                }
            }
            await res.End();
        }
        finally // 中途断开也按已经拿到的用量记下,上游照样计费
        {
            if (ok)
            {
                if (sse) line(Utf8.GetString(rest.ToArray()));
                else if (whole.Length <= MaxParse) try { meter.Eat(Json.TryRead(Utf8.GetString(Opened(whole.ToArray(), encoding)))); } catch (InvalidDataException) { }
                Note(meter, got, asked, name, started, firstAt);
            }
        }
    }
    private static byte[] Opened(byte[] data, string encoding)
    {
        if (encoding != "gzip") return data;
        var all = new MemoryStream();
        using (var z = new GZipStream(new MemoryStream(data), CompressionMode.Decompress)) z.CopyTo(all);
        return all.ToArray();
    }

    private void Note(Meter u, HttpResponseMessage got, JObj asked, string name, double started, double firstAt)
    {
        if (u["input"] == 0 && u["output"] == 0 && u["cacheRead"] == 0 && u["cacheWrite"] == 0) return;
        IEnumerable<string> id;
        // 和日志用同样的编号规则,同一个请求不会记两遍
        string key = u.Kind == "anthropic" && u.Id != "" ? "claude:" + u.Id + ":" + (got.Headers.TryGetValues("request-id", out id) ? id.First() : "")
            : u.Kind == "responses" && u.Id != "" ? "codex:resp:" + u.Id
            : "proxy:" + (u.Id != "" ? u.Id : Guid.NewGuid().ToString());
        double now = Now;
        queue.Enqueue(new object[] { key, "proxy", "", now, u.Model != "" ? u.Model : S(asked, "model") != "" ? S(asked, "model") : "unknown", name, "",
            Math.Max(0, u["input"]), u["cacheWrite"], u["cacheWrite1h"], u["cacheRead"], u["output"], u["reasoning"],
            Math.Max(u["fast"], Prices.Speed(S(asked, "service_tier"))), now - started, firstAt != 0 ? firstAt - started : 0, "" });
        Flush();
    }

    /// <summary>设置页填的上游列表:名字 + 地址,不合规的直接报错</summary>
    public static JArr CheckUpstreams(object list, int port)
    {
        var items = list as JArr;
        if (items == null || items.Count > 30) throw new Trouble("上游列表格式不对");
        var seen = new HashSet<string>();
        return new JArr(items.Select(item =>
        {
            string id = S(item, "name").Trim(), url = S(item, "url").Trim();
            if (!Test(@"^[A-Za-z0-9_.-]{1,40}$", id) || !seen.Add(id)) throw new Trouble("上游名字要用字母数字且不能重复:" + (id != "" ? id : "(空)"));
            Uri target;
            if (!Uri.TryCreate(url, UriKind.Absolute, out target)) throw new Trouble("地址不对:" + url);
            if (target.Scheme != "http" && target.Scheme != "https") throw new Trouble("地址要以 http:// 或 https:// 开头");
            if (new[] { "127.0.0.1", "localhost", "[::1]" }.Contains(target.Host) && target.Port == port) throw new Trouble("上游不能是本工具自己");
            string address = target.AbsoluteUri;
            if (target.Host.Any(c => c > 127)) address = new UriBuilder(target) { Host = new System.Globalization.IdnMapping().GetAscii(target.Host) }.Uri.AbsoluteUri; // 中文域名
            return O("name", id, "url", address.TrimEnd('/'));
        }));
    }
}
