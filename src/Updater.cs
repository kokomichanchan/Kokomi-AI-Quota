// 自动更新:查新版 → 下载 → 核对校验码 → 放到旁边 → 找个不打扰人的时候换上(换的过程在 Swap.cs)。
// 只向 GitHub / Gitee 的公开发布页发一个普通的查询,不带任何用户信息。
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;

internal sealed class Updater : Kit
{
    private const string GitHub = "kokomichanchan/Kokomi-AI-Quota", Gitee = "kokomichan/Kokomi-AI-Quota";
    private const long Limit = 40 << 20;
    private static readonly string StateFile = Path.Combine(Store.DataDir, "update.json");
    public static readonly string ResultFile = Path.Combine(Store.DataDir, "update-result.json"); // Swap 写的:上一次换版本成没成

    private sealed class Source { public string Name, Api, Page, Spare; }
    // 测试用:换成本机的假发布页。只认本机地址
    private static readonly string Fake = Find(@"^http://127\.0\.0\.1:[0-9]+$", Env("AIQ_UPDATE_FROM")).Value;
    // 国内多半连不上 GitHub,按系统时区认,先问 Gitee
    private static readonly string Home = InChina ? "Gitee" : "GitHub";
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern int GetUserGeoID(int kind);
    private static bool InChina
    {
        get
        {
            string zone = TimeZoneInfo.Local.Id;
            int place = GetUserGeoID(16);
#if STUB
            if (Env("AIQ_ZONE") != "") { zone = Env("AIQ_ZONE").Split('|')[0]; place = (int)N(Env("AIQ_ZONE").Split('|')[1]); }
#endif
            return zone == "China Standard Time" && place != 104 && place != 151; // 香港、澳门用同一个时区,但连得上 GitHub
        }
    }
    private static readonly Source[] Sources = new[] {
        new Source { Name = "GitHub", Api = (Fake != "" ? Fake : "https://api.github.com") + "/repos/" + GitHub + "/releases/latest", Page = "https://github.com/" + GitHub + "/releases" },
        new Source { Name = "Gitee", Api = (Fake != "" ? Fake : "https://gitee.com") + "/api/v5/repos/" + Gitee + "/releases/latest", Page = "https://gitee.com/" + Gitee + "/releases", Spare = (Fake != "" ? Fake + "/Gitee" : "https://gitee.com/" + Gitee + "/releases") + "/latest" },
    }.OrderByDescending(s => s.Name == Home).ToArray();
    private static string FileUrl(Source s, string tag, string name) { return (Fake != "" ? Fake + "/" + s.Name : s.Page) + "/download/" + tag + "/" + name; }
    private static readonly double Hurry = Fake != "" ? N(Env("AIQ_UPDATE_EVERY")) : 0; // 测试时不等那么久
    private static readonly double Quiet = Hurry > 0 ? 1500 : MINUTE; // 页面多久没人动才算没在用
    private static bool Allowed(string url)
    {
        var u = new Uri(url);
        if (Fake != "" && u.GetLeftPart(UriPartial.Authority) == Fake) return true;
        return u.Scheme == "https" && Test(@"(^|\.)(github\.com|githubusercontent\.com|gitee\.com)$", u.Host);
    }

    // ---------- 查和下载 ----------
    private const string Code = "(?<![0-9a-f])[0-9a-f]{64}(?![0-9a-f])";
    /// <summary>发布说明里和这个文件写在同一行的校验码(Gitee 的接口不给校验码)</summary>
    private static string ShaInNotes(string notes, string name)
    {
        string line = notes.Split('\n').FirstOrDefault(l => l.Contains(name) && Test(Code, l, true));
        return line == null ? "" : Find(Code, line, true).Value.ToLowerInvariant();
    }

    private static async Task<JObj> Ask(string url, double waitMs)
    {
        Reply r = await Http.Ask(url, waitMs, O("User-Agent", "Kokomi-AI-Quota"));
        if (r.Status == 404) return null;
        if (!r.Ok) throw new Trouble("odd", "HTTP " + r.Status);
        JObj j = r.Json as JObj;
        if (j == null) throw new Trouble("odd", "返回的内容看不懂");
        return j;
    }

    /// <summary>一个来源上的最新版;还没发布过返回 null,连不上就抛错</summary>
    private static async Task<JObj> LatestFrom(Source source, double waitMs)
    {
        JObj release = null;
        bool again = false;
        try { release = await Ask(source.Api, waitMs); } catch (Trouble e) { if (source.Spare == null || e.Code != "odd") throw; again = true; }
        if (again) // Gitee 的接口按 IP 限次数,常常 403;发布页不限
        {
            release = Obj(await Ask(source.Spare, waitMs), "release");
            if (release != null) release = O("tag_name", Get(release, "tag", "name"), "body", Get(release, "release", "description"), "assets", new JArr(Objs(release, "release", "attach_files").Select(f => O("name", f["name"]))));
        }
        if (release == null) return null;
        string tag = S(release, "tag_name"), version = Part(@"^v([0-9]+\.[0-9]{2})$", tag), notes = S(release, "body"), name = "Kokomi-AI-Quota-Update-v" + version + ".zip";
        if (version == "") throw new Trouble("返回的内容看不懂");
        JObj asset = Objs(release, "assets").FirstOrDefault(a => S(a, "name") == name);
        string sha = Part("^sha256:([0-9a-f]{64})$", S(asset, "digest"), 1, true).ToLowerInvariant();
        if (sha == "") sha = ShaInNotes(notes, name);
        return O("version", version, "source", source.Name, "page", source.Page + "/tag/" + tag, "notes", Cut(notes, 4000), "sha", sha,
            "urls", asset != null && sha != "" ? new JArr(new[] { source }.Concat(Sources.Where(s => s != source)).Select(s => FileUrl(s, tag, name))) : A());
    }

    private static async Task<JObj> FindLatest()
    {
        var failures = new List<string>();
        JObj best = null;
        foreach (Source source in Sources)
        {
            try
            {
                JObj found = await LatestFrom(source, best != null ? 5000 : 12000);
                if (found != null && (best == null || Place.Compare(S(found, "version"), S(best, "version")) > 0)) best = found;
            }
            catch (Trouble e) { failures.Add(source.Name + " " + e.Message); }
            // GitHub 最先发布,它说了算;Gitee 可能还没传过去,没有更新的就再看一眼 GitHub
            if (best != null && (source.Name == "GitHub" || Place.Compare(S(best, "version"), Place.Version) > 0)) break;
        }
        if (best != null || failures.Count == 0) return best;
        throw new Trouble("查不到新版本:" + string.Join(",", failures));
    }

    private static async Task<byte[]> Download(JObj latest)
    {
        var failures = new List<string>();
        foreach (string url in List(latest, "urls").Select(Str))
        {
            try
            {
                if (!Allowed(url)) throw new Trouble("地址不对");
                Reply r = await Http.Ask(url, 180e3, O("User-Agent", "Kokomi-AI-Quota", "Accept", "*/*"), Limit);
                if (!r.Ok) throw new Trouble("HTTP " + r.Status);
                if (!Allowed(r.Url)) throw new Trouble("被转到了别的网站");
                if (Sha256(r.Data) != S(latest, "sha")) throw new Trouble("校验码对不上");
                return r.Data;
            }
            catch (Trouble e) { failures.Add(e.Message); }
        }
        throw new Trouble("新版下载失败:" + string.Join(",", failures));
    }

    /// <summary>解开到 versions\版本号。先放在临时名字下,齐了再改名,中途断电也不会留下半份。这一版只能重新装的返回 false</summary>
    private static bool Unpack(byte[] data, string version)
    {
        string target = Path.Combine(Place.Versions, version), part = Path.Combine(Place.Versions, ".new-" + version);
        foreach (string dir in new[] { part, target }) if (!DropDir(dir, 5)) throw new Trouble("有文件正被占用,等一会儿再试");
        using (var zip = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read, false, Utf8))
            foreach (ZipArchiveEntry entry in zip.Entries.Where(e => !e.FullName.EndsWith("/")))
            {
                string file = Path.GetFullPath(Path.Combine(part, entry.FullName));
                if (!file.StartsWith(part + "\\")) throw new Trouble("更新包里有不该有的路径");
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                using (Stream from = entry.Open()) using (FileStream to = File.Create(file)) from.CopyTo(to);
            }
        JObj inside = TryJson(part, "release.json") as JObj;
        if (S(inside, "version") != version || TryText(part, "version.txt").Trim() != version || !File.Exists(Path.Combine(part, Place.Program))) throw new Trouble("更新包的内容不对");
        if (Is(inside, "reinstall")) { DropDir(part, 5); return false; }
        for (int i = 0; ; i++) { try { Directory.Move(part, target); return true; } catch (IOException) { if (i >= 20) throw; System.Threading.Thread.Sleep(100); } } // 杀毒软件可能正在看刚写好的文件
    }

    // ---------- 状态 ----------
    private JObj latest;
    private object checkedAt;
    private string manual, error = "", busy = ""; // manual:这一版只能重新下载安装包。busy:check | download | swap
    private double retryAt;
    public Updater()
    {
        object saved = TryJson(StateFile);
        latest = Obj(saved, "latest");
        checkedAt = Get(saved, "checkedAt");
        manual = S(saved, "manual");
    }

    public bool Swapping { get { return busy == "swap"; } }
    private static string Mode { get { return S(Store.Settings, "update"); } }
    private string Next { get { return S(latest, "version"); } }
    private bool Newer { get { return latest != null && Place.Compare(Next, Place.Version) > 0; } }
    private bool IsReady { get { return Place.Install != null && Newer && File.Exists(Path.Combine(Place.Versions, Next, "release.json")); } }
    private bool ByHand { get { return manual == Next || List(latest, "urls").Count == 0; } }
    /// <summary>这一版试过、没换成功:不再自己去试</summary>
    private JObj Failed { get { JObj last = TryJson(ResultFile) as JObj; return last != null && !Is(last, "ok") && S(last, "version") == Next ? last : null; } }
    private void Save() { WriteWhole(StateFile, Json.Write(O("latest", latest, "checkedAt", checkedAt, "manual", manual))); }

    public JObj View()
    {
        JObj last = TryJson(ResultFile) as JObj, failed = Failed;
        return O("version", Place.Version, "mode", Mode, "installed", Place.Install != null, "busy", busy, "error", error, "checkedAt", checkedAt,
            "latest", Newer ? O("version", Next, "page", latest["page"], "notes", latest["notes"]) : null,
            "ready", IsReady, "manual", Newer && ByHand, "failed", failed == null ? null : O("version", failed["version"], "reason", failed["reason"], "at", failed["at"]),
            "updatedAt", Is(last, "ok") && S(last, "version") == Place.Version ? last["at"] : null, "page", Sources[0].Page);
    }

    /// <summary>选了“只提醒”:托盘说一声,同一版只说一次</summary>
    public IEnumerable<JObj> Alerts()
    {
        if (Mode == "ask" && Newer) yield return O("key", "u|" + Next, "title", "有新版 " + Next, "body", "打开主页面,在「帮助」→「关于」里更新");
    }

    // ---------- 动作 ----------
    public async Task Check()
    {
        if (busy != "") return;
        busy = "check";
        try { latest = await FindLatest(); checkedAt = Now; error = ""; Save(); }
        catch (Exception e) { error = e.Message; retryAt = Now + 30 * MINUTE; } // 多半是刚开机还没连上网
        finally { busy = ""; }
    }

    private async Task Fetch()
    {
        if (busy != "" || Place.Install == null || !Newer || IsReady || List(latest, "urls").Count == 0) return;
        busy = "download";
        try
        {
            byte[] data = await Download(latest);
            string version = Next;
            if (!await Task.Run(() => Unpack(data, version))) manual = version;
            error = "";
            Save();
        }
        catch (Exception e) { error = e.Message; retryAt = Now + HOUR; }
        finally { busy = ""; }
    }

    /// <summary>现在换会不会打断什么</summary>
    private static string Occupied(bool byHand = false)
    {
        if (Browser.AnySigning) return "登录窗口还开着";
        if (App.Proxying > 0) return "本地代理正在转发";
        if (App.Scanner.Running || App.Quota.Loading) return "正在查询";
        return !byHand && Now - App.Touched < Quiet ? "页面正在用" : "";
    }
    /// <summary>悬浮窗也有改动的话,换的时候它要重开一下:等人离开几分钟再换</summary>
    private bool Seen { get { return Widget.Running && Place.WidgetPrint(Place.Root) != Place.WidgetPrint(Path.Combine(Place.Versions, Next)) && Desk.IdleSeconds < 180; } }

    private async Task Tick()
    {
        if (Mode == "off" || Place.Install == null) return;
        if (Now >= retryAt && Now - N(checkedAt) >= 6 * HOUR) await Check();
        if (Mode != "silent" || !Newer || Failed != null || manual == Next) return;
        if (!IsReady && Now >= retryAt) await Fetch();
        if (IsReady && Occupied() == "" && !Seen) Loop.Forget(Swap(), "换新版");
    }

    /// <summary>换上已经下载好的新版。旧的(就是现在这个)等新的能跑了才退出;换不成时返回 false,这边照常运行</summary>
    private async Task<bool> Swap()
    {
        if (busy != "" || !IsReady) return false;
        busy = "swap";
        try
        {
            JObj job = O("root", Place.Install, "from", Place.Version, "to", Next, "port", App.Port, "pid", System.Diagnostics.Process.GetCurrentProcess().Id);
            await Child.Start(Place.Exe, Child.Quote(Place.Exe) + " --swap " + Child.Quote(Json.Write(job)), null, Place.Install, true).Exit;
        }
        catch (Exception e) { Log.Error("换新版", e); }
        busy = "";
        return false;
    }

    /// <summary>页面上点「现在更新」</summary>
    public async Task Install()
    {
        if (Place.Install == null) throw new Trouble("这是直接用源码运行的,不能自动更新,去发布页下载");
        await Check();
        if (!Newer) throw new Trouble(error != "" ? error : "已经是最新版了");
        if (Failed != null) DropFile(ResultFile);
        await Fetch();
        if (ByHand) throw new Trouble("这一版要重新下载安装包,去发布页");
        if (!IsReady) throw new Trouble(error != "" ? error : "新版还没下载好");
        string why = Occupied(true);
        if (why == "正在查询") await Loop.Sleep(8000);
        else if (why != "") throw new Trouble(why + ",过一会儿再更新");
        Loop.Forget(Swap(), "换新版");
    }

    /// <summary>刚启动、悬浮窗还没出来的时候最适合换:这时候换没人看得见</summary>
    public async Task<bool> AtStart() { return Mode == "silent" && IsReady && Failed == null && manual != Next && await Swap(); }

    public void Start()
    {
        Action go = () => Loop.Forget(Tick(), "自动更新");
        Loop.After(Hurry > 0 ? Hurry : 30e3, go);
        Loop.Every(Hurry > 0 ? Hurry : MINUTE, go);
    }
}
