// 只听 127.0.0.1 的小网页服务
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

internal sealed class Ask
{
    public string Method, Target, Path, Query;
    public readonly Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    public readonly List<KeyValuePair<string, string>> Raw = new List<KeyValuePair<string, string>>();
    private readonly Dictionary<string, string> query = new Dictionary<string, string>();
    internal Wire Wire;
    internal long Length; // 正文还有多少;-1 是分块的
    internal bool Read;
    public string Header(string name) { string v; return Headers.TryGetValue(name, out v) ? v : ""; }
    /// <summary>网址里 ? 后面的;没写返回 null</summary>
    public string Q(string name) { string v; return query.TryGetValue(name, out v) ? v : null; }
    internal void Split()
    {
        int q = Target.IndexOf('?');
        Path = q < 0 ? Target : Target.Substring(0, q);
        Query = q < 0 ? "" : Target.Substring(q);
        foreach (string pair in Query.TrimStart('?').Split('&'))
        {
            int eq = pair.IndexOf('=');
            if (pair == "") continue;
            query[Uri.UnescapeDataString((eq < 0 ? pair : pair.Substring(0, eq)).Replace('+', ' '))] = eq < 0 ? "" : Uri.UnescapeDataString(pair.Substring(eq + 1).Replace('+', ' '));
        }
    }
    /// <summary>读正文;超过 limit 抛错</summary>
    public async Task<byte[]> Body(long limit)
    {
        Read = true;
        if (string.Equals(Header("expect"), "100-continue", StringComparison.OrdinalIgnoreCase)) await Wire.Write(Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n"));
        var all = new MemoryStream();
        if (Length >= 0)
        {
            if (Length > limit) throw new Trouble("请求过大");
            await Wire.Take(Length, all);
            return all.ToArray();
        }
        for (;;)
        {
            string line = await Wire.Line();
            int cut = line.IndexOf(';');
            long size = Convert.ToInt64((cut < 0 ? line : line.Substring(0, cut)).Trim(), 16);
            if (size < 0 || all.Length + size > limit) throw new Trouble("请求过大");
            if (size == 0) { while (await Wire.Line() != "") { } return all.ToArray(); }
            await Wire.Take(size, all);
            await Wire.Line();
        }
    }
}

/// <summary>一条连接:带缓冲地读,直接写</summary>
internal sealed class Wire
{
    private readonly Socket socket;
    private readonly NetworkStream stream;
    private readonly byte[] buffer = new byte[16384];
    private int at, end;
    public Wire(Socket s) { socket = s; stream = new NetworkStream(s, true); }
    public void Close() { stream.Dispose(); }
    /// <summary>对方是不是已经走了</summary>
    public bool Gone { get { try { return socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0; } catch { return true; } } }

    private async Task Fill()
    {
        at = 0;
        end = await stream.ReadAsync(buffer, 0, buffer.Length);
        if (end <= 0) { end = 0; throw new EndOfStreamException(); }
    }
    /// <summary>读一行,不含换行</summary>
    public async Task<string> Line()
    {
        var sb = new StringBuilder();
        for (;;)
        {
            if (at >= end) await Fill();
            int nl = Array.IndexOf(buffer, (byte)10, at, end - at);
            int stop = nl < 0 ? end : nl;
            sb.Append(Encoding.GetEncoding(28591).GetString(buffer, at, stop - at));
            at = nl < 0 ? end : nl + 1;
            if (sb.Length > 65536) throw new InvalidDataException();
            if (nl >= 0) { if (sb.Length > 0 && sb[sb.Length - 1] == '\r') sb.Length--; return sb.ToString(); }
        }
    }
    public async Task Take(long size, Stream to)
    {
        while (size > 0)
        {
            if (at >= end) await Fill();
            int n = (int)Math.Min(size, end - at);
            to.Write(buffer, at, n);
            at += n; size -= n;
        }
    }
    public Task Write(byte[] data) { return Write(data, data.Length); }
    public Task Write(byte[] data, int length) { return stream.WriteAsync(data, 0, length); }
}

internal sealed class Answer
{
    private readonly Wire wire;
    private readonly bool head, keep;
    private readonly List<KeyValuePair<string, string>> extra = new List<KeyValuePair<string, string>>();
    private bool chunked;
    public bool Sent, Finished;
    internal bool Keep { get { return keep && Finished; } }
    internal Answer(Wire w, bool headOnly, bool keepAlive) { wire = w; head = headOnly; keep = keepAlive; }
    /// <summary>页面那头已经断开了</summary>
    public bool Gone { get { return wire.Gone; } }
    public void Header(string name, string value) { extra.Add(new KeyValuePair<string, string>(name, value)); }

    private Task Head(int status, string length)
    {
        Sent = true;
        var sb = new StringBuilder("HTTP/1.1 ").Append(status).Append(' ').Append(Words(status)).Append("\r\n");
        foreach (var h in extra) sb.Append(h.Key).Append(": ").Append(h.Value.Replace("\r", " ").Replace("\n", " ")).Append("\r\n");
        sb.Append(length).Append("\r\n").Append(keep ? "Connection: keep-alive\r\n\r\n" : "Connection: close\r\n\r\n");
        return wire.Write(Encoding.GetEncoding(28591).GetBytes(sb.ToString()));
    }
    private static string Words(int status)
    {
        switch (status) { case 200: return "OK"; case 400: return "Bad Request"; case 403: return "Forbidden"; case 404: return "Not Found"; case 413: return "Payload Too Large"; case 502: return "Bad Gateway"; default: return ((HttpStatusCode)status).ToString(); }
    }
    public async Task Send(int status, byte[] body)
    {
        await Head(status, "Content-Length: " + body.Length);
        if (!head) await wire.Write(body);
        Finished = true;
    }
    /// <summary>一边来一边转发:先开头,再一段段写,最后 End</summary>
    public Task Begin(int status, long length)
    {
        chunked = length < 0 && status != 204 && status != 304;
        return Head(status, chunked ? "Transfer-Encoding: chunked" : "Content-Length: " + Math.Max(0, length));
    }
    public async Task Write(byte[] data, int length)
    {
        if (length == 0 || head) return;
        if (chunked) await wire.Write(Encoding.ASCII.GetBytes(length.ToString("x") + "\r\n"));
        await wire.Write(data, length);
        if (chunked) await wire.Write(new byte[] { 13, 10 });
    }
    public async Task End()
    {
        if (chunked && !head) await wire.Write(Encoding.ASCII.GetBytes("0\r\n\r\n"));
        Finished = true;
    }
}

internal sealed class Server
{
    [DllImport("kernel32", SetLastError = true)] private static extern bool SetHandleInformation(IntPtr h, uint mask, uint flags);
    private readonly Func<Ask, Answer, Task> handle;
    private readonly HashSet<Wire> open = new HashSet<Wire>();
    private Socket listener;
    private bool closed;
    public Server(Func<Ask, Answer, Task> work) { handle = work; }

    /// <summary>别让我们开的程序把连接也带走:不然后台退出了,端口还被占着</summary>
    private static Socket Own(Socket s) { SetHandleInformation(s.Handle, 1, 0); return s; }

    /// <summary>端口被占着返回 false</summary>
    public bool Listen(int port)
    {
        var s = Own(new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp));
        try { s.Bind(new IPEndPoint(IPAddress.Loopback, port)); s.Listen(200); }
        catch (SocketException e)
        {
            s.Close();
            if (e.SocketErrorCode == SocketError.AddressAlreadyInUse || e.SocketErrorCode == SocketError.AccessDenied) return false;
            throw;
        }
        listener = s;
        Loop.Forget(Accept(), "网页服务");
        return true;
    }

    private async Task Accept()
    {
        while (!closed)
        {
            Socket s = null;
            try { s = await Task.Factory.FromAsync<Socket>(listener.BeginAccept, listener.EndAccept, null); }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { if (closed) return; }
            if (s == null) { await Loop.Sleep(50); continue; }
            s.NoDelay = true;
            Loop.Forget(Serve(new Wire(Own(s))), "连接");
        }
    }

    private async Task Serve(Wire wire)
    {
        open.Add(wire);
        try
        {
            for (bool keep = true; keep && !closed;)
            {
                string first = await wire.Line();
                if (first == "") continue;
                string[] parts = first.Split(' ');
                if (parts.Length != 3) return;
                var ask = new Ask { Method = parts[0], Target = parts[1], Wire = wire };
                for (string line; (line = await wire.Line()) != "";)
                {
                    int colon = line.IndexOf(':');
                    if (colon <= 0) return;
                    string name = line.Substring(0, colon).Trim(), value = line.Substring(colon + 1).Trim(), had;
                    ask.Headers[name] = ask.Headers.TryGetValue(name, out had) ? had + ", " + value : value;
                    ask.Raw.Add(new KeyValuePair<string, string>(name, value));
                }
                if (ask.Header("transfer-encoding").IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0) ask.Length = -1;
                else long.TryParse(ask.Header("content-length"), out ask.Length);
                ask.Split();
                string how = ask.Header("connection");
                keep = parts[2] == "HTTP/1.1" ? how.IndexOf("close", StringComparison.OrdinalIgnoreCase) < 0 : how.IndexOf("keep-alive", StringComparison.OrdinalIgnoreCase) >= 0;
                var answer = new Answer(wire, ask.Method == "HEAD", keep);
                await handle(ask, answer);
                if (ask.Length != 0 && !ask.Read) return; // 正文没读,后面的没法接着认
                keep = answer.Keep;
            }
        }
        catch (EndOfStreamException) { }
        catch (IOException) { }
        catch (InvalidDataException) { }
        catch (ObjectDisposedException) { }
        catch (FormatException) { }
        finally { open.Remove(wire); wire.Close(); }
    }

    public void Close()
    {
        closed = true;
        if (listener != null) listener.Close();
        foreach (Wire w in new List<Wire>(open)) w.Close();
    }
}
