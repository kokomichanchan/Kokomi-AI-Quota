// 联网查询。先直接连;直接连不上、而系统里设了代理的,再走一次系统代理
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

internal sealed class Reply
{
    public int Status;
    public string Text = "", Url = "";
    public byte[] Data;
    public double Wait; // retry-after,秒
    private bool read;
    private object json;
    public object Json { get { if (!read) { read = true; json = global::Json.TryRead(Text.TrimStart('\ufeff')); } return json; } }
    public bool Ok { get { return Status >= 200 && Status < 300; } }
}

internal sealed class Http : Kit
{
    private static HttpClient direct, proxied;

    public static void Start()
    {
        try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)(3072 | 12288); } // TLS 1.2 和 1.3
        catch (NotSupportedException) { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; }
        ServicePointManager.DefaultConnectionLimit = 64;
        ServicePointManager.Expect100Continue = false;
        direct = Make(false, true);
        proxied = Make(true, true);
    }

    public static HttpClient Make(bool viaProxy, bool follow)
    {
        var how = new HttpClientHandler { UseProxy = viaProxy, AllowAutoRedirect = follow, UseCookies = false };
        if (viaProxy) { how.Proxy = WebRequest.GetSystemWebProxy(); how.Proxy.Credentials = CredentialCache.DefaultCredentials; }
        if (follow) how.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
        return new HttpClient(how) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static bool HasProxy(Uri url)
    {
        if (url.IsLoopback) return false;
        try { Uri via = WebRequest.GetSystemWebProxy().GetProxy(url); return via != null && via != url; } catch { return false; }
    }

    /// <summary>GET。连不上抛 Trouble("unavailable"),Message 是原因</summary>
    public static async Task<Reply> Ask(string url, double timeoutMs, JObj headers = null, long limit = 64 << 20)
    {
        Uri at = new Uri(url);
#if STUB // 只在自动测试里编译:外面的请求全部改发给本机的假接口
        if (!at.IsLoopback) at = new Uri(Env("AIQ_STUB") + "/" + at.Host + at.PathAndQuery);
#endif
        string why;
        try { return await Once(direct, at, timeoutMs, headers, limit); }
        catch (Exception e) { if (e is Trouble || !HasProxy(at)) throw Explain(e); why = null; }
        if (why == null) try { return await Once(proxied, at, timeoutMs, headers, limit); } catch (Exception e) { throw Explain(e); }
        return null;
    }

    private static async Task<Reply> Once(HttpClient client, Uri url, double timeoutMs, JObj headers, long limit)
    {
        using (var stop = new CancellationTokenSource())
        using (var ask = new HttpRequestMessage(HttpMethod.Get, url))
        {
            ask.Headers.TryAddWithoutValidation("Accept", "application/json");
            if (headers != null) foreach (var h in headers) { ask.Headers.Remove(h.Key); ask.Headers.TryAddWithoutValidation(h.Key, Str(h.Value)); }
            stop.CancelAfter((int)timeoutMs);
            using (var got = await client.SendAsync(ask, HttpCompletionOption.ResponseHeadersRead, stop.Token))
            using (var body = await got.Content.ReadAsStreamAsync())
            using (stop.Token.Register(body.Dispose)) // 读到一半卡住了也要能停
            {
                var all = new MemoryStream();
                var part = new byte[1 << 16];
                try
                {
                    for (int n; (n = await body.ReadAsync(part, 0, part.Length)) > 0;)
                    {
                        all.Write(part, 0, n);
                        if (all.Length > limit) throw new Trouble("文件太大");
                    }
                }
                catch (Exception e) { if (stop.IsCancellationRequested && !(e is Trouble)) throw new OperationCanceledException(); throw; }
                IEnumerable<string> wait;
                double? seconds = got.Headers.TryGetValues("retry-after", out wait) ? Num(wait.First()) : null;
                byte[] data = all.ToArray();
                return new Reply { Status = (int)got.StatusCode, Data = data, Text = Utf8.GetString(data), Url = got.RequestMessage.RequestUri.AbsoluteUri, Wait = seconds ?? 0 };
            }
        }
    }

    /// <summary>为什么没连上,写成一句话</summary>
    public static Trouble Explain(Exception e)
    {
        for (Exception at = e; at != null; at = at.InnerException)
        {
            if (at is Trouble) return (Trouble)at;
            if (at is OperationCanceledException) return new Trouble("timeout", "超时");
            var web = at as WebException;
            if (web != null && web.Status == WebExceptionStatus.NameResolutionFailure) return new Trouble("unavailable", "找不到这个网址");
            var socket = at as SocketException;
            if (socket != null) return new Trouble("unavailable", socket.SocketErrorCode == SocketError.ConnectionRefused ? "对方没有开着" : socket.SocketErrorCode == SocketError.TimedOut ? "超时" : socket.SocketErrorCode == SocketError.ConnectionReset ? "连接被断开" : socket.SocketErrorCode.ToString());
            if (web != null && (web.Status == WebExceptionStatus.SecureChannelFailure || web.Status == WebExceptionStatus.TrustFailure)) return new Trouble("unavailable", "安全连接没建起来");
            if (at.InnerException == null) return new Trouble("unavailable", web != null ? web.Status.ToString() : at.Message);
        }
        return new Trouble("unavailable", e.Message);
    }

    /// <summary>查各家的接口:回来什么状态都交给调用的人看</summary>
    public static async Task<Reply> Query(string url, JObj headers = null, double timeoutMs = 15000)
    {
        try { return await Ask(url, timeoutMs, headers); }
        catch (Trouble e) { throw new Trouble("unavailable", "网络请求失败:" + e.Message); }
    }

    /// <summary>不是正常的 JSON 回复就报错</summary>
    public static JObj Check(Reply r)
    {
        if (r.Status == 401 || r.Status == 403) throw new Trouble("bad_key", "API Key 无效或没有权限(HTTP " + r.Status + ")");
        if (r.Status == 429) throw new Trouble("rate_limited", "接口限流(HTTP 429),稍后自动重试") { Wait = r.Wait };
        if (!r.Ok) throw new Trouble("unavailable", "接口返回 HTTP " + r.Status);
        if (!Yes(r.Json)) throw new Trouble("unavailable", "接口返回的不是 JSON");
        return r.Json as JObj ?? new JObj();
    }
}
