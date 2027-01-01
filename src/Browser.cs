// 单独一份 Edge 配置,和用户平时用的浏览器分开。
// 登录:开一个普通窗口,账号密码由用户自己输,本工具不接管这个窗口。
// 读数:用同一份配置无界面打开页面,经调试管道接住页面自己收到的数据;不读 Cookie,也不开调试端口。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

/// <summary>页面看到的样子。Value 为 null 表示没给出认得的数据</summary>
internal sealed class Page
{
    public JObj Value;
    public string Host = "", Text = "", Account = "";
    public bool SignIn, Nudged;
    public List<string> Requests = new List<string>();
}

/// <summary>怎么读一个页面</summary>
internal sealed class Reading
{
    public Func<Uri, bool> Wanted; // 挑出要看的请求
    public Func<string, JObj> Parse; // 从正文里认出想要的数据
    public Func<Page, bool> Stop = delegate { return false; }; // 为真就不用再等了(比如看得出没登录)
    public string Nudge; // 数据要点一下页面才有时,在页面里执行的一段脚本,返回 true 表示点到了
    public string SignIn = "a[href^=\"https://accounts.google.com/ServiceLogin\"]"; // “登录”按钮的选择器
    public double SettleMs = 6000, WaitMs = 25000; // 数据到了以后至少等到第几毫秒;一共等多久
    public string[] Args = new string[0];
}

internal sealed class Browser : Kit
{
    // 别让新配置自动登录 Edge、同步收藏和密码,也别在关掉窗口后赖在后台
    private static readonly string[] Quiet = { "--no-first-run", "--no-default-browser-check", "--disable-sync", "--disable-features=msImplicitSignin", "--disable-background-mode" };

    public static string FindEdge()
    {
        if (Env("AIQ_BROWSER") != "") return Env("AIQ_BROWSER");
        return new[] { Env("ProgramFiles(x86)"), Env("ProgramFiles") }.Where(p => p != "").Select(p => Path.Combine(p, @"Microsoft\Edge\Application\msedge.exe")).FirstOrDefault(File.Exists);
    }

    /// <summary>这份配置是不是正被一个浏览器开着(Chromium 运行时独占 lockfile)</summary>
    public static bool Busy(string dir)
    {
        try { new FileStream(Path.Combine(dir, "lockfile"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete).Dispose(); return false; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch { return true; }
    }

    private static Child Open(string dir, string url)
    {
        string edge = FindEdge();
        if (edge == null) throw new Trouble("没找到 Edge 浏览器");
        Directory.CreateDirectory(dir);
#if STUB // 只在自动测试里编译:不弹窗口,假装开了两秒半就关了
        return Child.Start(Path.Combine(Environment.SystemDirectory, "ping.exe"), "ping -n 3 127.0.0.1", hidden: true);
#else
        return Child.Start(edge, Line(edge, new[] { "--user-data-dir=" + dir }.Concat(Quiet).Concat(new[] { "--new-window", url })));
#endif
    }
    private static string Line(string exe, IEnumerable<string> args) { return string.Join(" ", new[] { "\"" + exe + "\"" }.Concat(args.Select(Child.Quote))); }

    private static readonly HashSet<string> signing = new HashSet<string>(); // 登录窗口开着(或正要开)的配置:这时后台不能碰它
    public static bool Signing(string dir) { return signing.Contains(dir); }
    public static bool AnySigning { get { return signing.Count > 0; } }

    /// <summary>登录窗口还开着时后台重启过:接着等它关掉,再回调</summary>
    public static async Task AwaitSignIn(string dir, Action onClose)
    {
        signing.Add(dir);
        while (Busy(dir)) await Loop.Sleep(1500);
        signing.Remove(dir);
        onClose();
    }

    /// <summary>开登录窗口,关掉后回调。opened(进程):窗口开出来以后要做的事</summary>
    public static async Task SignInAt(string dir, string url, Action onClose, Action<Child> opened = null)
    {
        bool already = !signing.Add(dir);
        try
        {
            // 后台可能正在读这份配置:等它读完再开窗口,否则窗口会并进那个看不见的进程里
            for (int i = 0; !already && i < 90 && Busy(dir); i++) await Loop.Sleep(500);
            Child child = Open(dir, url);
            Loop.Forget(Closed(child, dir, onClose), "登录窗口");
            if (!already && opened != null) opened(child);
        }
        catch { if (!already) signing.Remove(dir); throw; }
    }
    private static async Task Closed(Child child, string dir, Action onClose) { await child.Exit; signing.Remove(dir); onClose(); }

    /// <summary>调试管道:一条消息一个 JSON,用 \0 分隔</summary>
    private sealed class Cdp
    {
        private readonly Child child;
        private readonly Dictionary<int, TaskCompletionSource<JObj>> pending = new Dictionary<int, TaskCompletionSource<JObj>>();
        private int seq;
        private bool closed;
        public Action<JObj> Heard = delegate { };
        public Cdp(Child c) { child = c; new Thread(Listen) { IsBackground = true }.Start(); }

        private void Listen()
        {
            var part = new byte[1 << 16];
            var all = new MemoryStream();
            try
            {
                for (int n; (n = child.FromExtra.Read(part, 0, part.Length)) > 0;)
                {
                    int from = 0;
                    for (int i = 0; i < n; i++)
                    {
                        if (part[i] != 0) continue;
                        all.Write(part, from, i - from);
                        from = i + 1;
                        JObj message = Json.TryRead(Utf8.GetString(all.ToArray())) as JObj;
                        all.SetLength(0);
                        if (message != null) Loop.Do(delegate { Take(message); });
                    }
                    all.Write(part, from, n - from);
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            Loop.Do(Fail);
        }
        private void Take(JObj message)
        {
            int id = (int)N(message, "id");
            if (id == 0) { Heard(message); return; }
            TaskCompletionSource<JObj> p;
            if (!pending.TryGetValue(id, out p)) return;
            pending.Remove(id);
            if (message["error"] != null) p.TrySetException(new Trouble(S(message, "error", "message")));
            else p.TrySetResult(Obj(message, "result") ?? O());
        }
        private void Fail()
        {
            closed = true;
            var left = pending.Values.ToList();
            pending.Clear();
            foreach (var p in left) p.TrySetException(new Trouble("浏览器提前退出了"));
        }
        public Task<JObj> Send(string method, JObj args = null, string session = null)
        {
            var p = new TaskCompletionSource<JObj>();
            if (!closed)
            {
                int id = ++seq;
                pending[id] = p;
                byte[] data = Utf8.GetBytes(Json.Write(O("id", id, "method", method, "params", args ?? O(), "sessionId", session ?? None)) + "\0");
                try { child.ToExtra.Write(data, 0, data.Length); child.ToExtra.Flush(); return p.Task; } catch (IOException) { pending.Remove(id); }
            }
            p.SetException(new Trouble("浏览器提前退出了"));
            return p.Task;
        }
    }

    public static string QueryOf(Uri url, string name)
    {
        foreach (string pair in url.Query.TrimStart('?').Split('&')) if (pair.StartsWith(name + "=")) return Uri.UnescapeDataString(pair.Substring(name.Length + 1));
        return "";
    }

    /// <summary>无界面打开 url,看页面自己收到了什么</summary>
    public static async Task<Page> Read(string dir, string url, Reading how)
    {
        string edge = FindEdge();
        var page = new Page { Nudged = how.Nudge == null };
        Dictionary<string, string> env = null;
#if STUB // 测试时用户文件夹是假的,Edge 认不得,给它真的
        env = Tools.CleanEnv();
        foreach (var v in (JObj)Json.Read(Env("REAL_ENV"))) env[v.Key] = S(v.Value);
#endif
        Child child = Child.Start(edge, Line(edge, new[] { "--headless=new", "--user-data-dir=" + dir }.Concat(Quiet).Concat(how.Args).Concat(new[] { "--mute-audio", "--remote-debugging-pipe", "about:blank" })), env, hidden: true, extra: true);
        Timer guard = Loop.After(how.WaitMs + 30000, child.KillTree);
        var cdp = new Cdp(child);
        try
        {
            string target = S(await cdp.Send("Target.createTarget", O("url", "about:blank")), "targetId");
            string session = S(await cdp.Send("Target.attachToTarget", O("targetId", target, "flatten", true)), "sessionId");
            var matched = new HashSet<string>();
            cdp.Heard = m =>
            {
                if (S(m, "sessionId") != session) return;
                JObj p = Obj(m, "params");
                string id = S(p, "requestId");
                if (S(m, "method") == "Network.responseReceived")
                {
                    Uri at;
                    if (!Uri.TryCreate(S(p, "response", "url"), UriKind.Absolute, out at)) return;
                    if (S(p, "type") == "XHR" || S(p, "type") == "Fetch") page.Requests.Add((S(p, "response", "status") + " " + at.Authority + at.AbsolutePath + " " + QueryOf(at, "rpcids")).Trim());
                    if (how.Wanted(at)) matched.Add(id);
                }
                if (S(m, "method") == "Network.loadingFinished" && matched.Contains(id)) Loop.Forget(Body(cdp, id, session, how, page), "读页面");
            };
            await cdp.Send("Network.enable", null, session);
            await cdp.Send("Page.navigate", O("url", url), session);
            string look = "JSON.stringify({ host: location.host, text: (document.body?.innerText || \"\").slice(0, 6000), account: document.querySelector('[aria-label*=\"@\"]')?.getAttribute(\"aria-label\") || \"\", signIn: !!document.querySelector(" + Json.Write(how.SignIn) + ") })";
            for (double start = Now; Now - start < how.WaitMs;)
            {
                await Loop.Sleep(1000);
                JObj seen = await Evaluate(cdp, look, session);
                JObj now = Json.TryRead(S(seen, "value")) as JObj; // 正在跳转时读不到,用上一次的
                if (now != null) { page.Host = S(now, "host"); page.Text = S(now, "text"); page.Account = S(now, "account"); page.SignIn = Is(now, "signIn"); }
                if (!page.Nudged && page.Value == null) page.Nudged = Is(await Evaluate(cdp, how.Nudge, session), "value");
                // 头几秒页面可能还没画完:数据到了也再等等账号名,看着像没登录也别太早下结论
                if (page.Value != null ? page.Account != "" || Now - start > how.SettleMs : Now - start > 4000 && how.Stop(page)) break;
            }
            cdp.Heard = delegate { };
            Loop.Forget(Swallow(cdp.Send("Browser.close")), "关浏览器");
            await Loop.Within(child.Exit, 5000);
            return page;
        }
        finally { child.KillTree(); child.CloseStreams(); Loop.Clear(guard); }
    }
    private static async Task Swallow(Task<JObj> task) { try { await task; } catch (Trouble) { } }
    private static async Task<JObj> Evaluate(Cdp cdp, string script, string session)
    {
        try { return Obj(await cdp.Send("Runtime.evaluate", O("returnByValue", true, "expression", script), session), "result"); } catch (Trouble) { return null; }
    }
    private static async Task Body(Cdp cdp, string id, string session, Reading how, Page page)
    {
        try
        {
            JObj res = await cdp.Send("Network.getResponseBody", O("requestId", id), session);
            string body = S(res, "body");
            JObj value = how.Parse(Is(res, "base64Encoded") ? Utf8.GetString(Convert.FromBase64String(body)) : body);
            if (value != null) page.Value = value;
        }
        catch (Trouble) { } // 页面跳走了,这条读不到
        catch (FormatException) { }
    }
}
