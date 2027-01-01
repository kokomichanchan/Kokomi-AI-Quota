// Takoma 网页上的「旧模型今日张数」(今日 X / Y 张不耗能量):登录码能查的接口里没有,网站登录后才看得到。
// 可选。用户在单独一份浏览器配置里自己登录一次(人机验证也由他自己过),之后随刷新打开工作台,看页面自己拿到了什么。
// 不读登录令牌;这个数是点开顶栏 Anlas 面板时才请求的,所以只点那一个按钮,页面上别的都不碰。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

internal sealed class Takoma : Kit
{
    private static string PageUrl { get { return Env("AIQ_TAKOMA_URL") != "" ? Env("AIQ_TAKOMA_URL") : "https://staging.takoma.app/image/"; } }
    private static string HomeOf(string id) { return Path.Combine(Store.AccountsDir, id); }
    private static string ProfileOf(string id) { return Path.Combine(HomeOf(id), "edge"); }

    // 生成按钮上也写着 Anlas,所以两个条件都要:会弹面板,而且文字是“Anlas:数字”
    private const string OpenPanel = @"(() => {
  const chip = [...document.querySelectorAll('button[aria-haspopup=""dialog""]')].find((b) => /^Anlas\s*[:：]?\s*[\d,]+$/.test(b.textContent.trim()));
  if (!chip) return false;
  if (chip.getAttribute('aria-expanded') !== 'true') chip.click();
  return true;
})()";

    /// <summary>从页面收到的回复里挑今日张数</summary>
    private static JObj Parse(JObj j)
    {
        if (Num(j, "my_fanout_quota") == null && Num(j, "legacy_quota") == null) return null;
        // 和网站自己的算法一样:新规则下旧模型单独计数,老规则下和 V5 合在一起计
        bool own = Is(j, "legacy_ladder_enabled");
        double quota = (own ? Num(j, "legacy_quota") : null) ?? N(j, "my_fanout_quota"), used = (own ? Num(j, "legacy_used_today") : null) ?? N(j, "my_fanout_used_today");
        return O("used", used, "quota", quota, "shared", !own);
    }

    private static JObj Window(JObj v, double now)
    {
        double quota = N(v, "quota"), used = N(v, "used");
        return quota <= 0 ? null : O("id", "legacy", "label", Is(v, "shared") ? "今日免费张数" : "旧模型 · 今日", "periodMs", DAY,
            "resetsAt", (Math.Floor((now + 8 * HOUR) / DAY) + 1) * DAY - 8 * HOUR, // 北京时间零点换日
            "usedPercent", ClampPct(used * 100 / quota), "detail", "已用 " + Grouped(used) + " / " + Grouped(quota) + " 张",
            "aux", true); // 用完了也还能出图,只是变慢:不进折叠显示,也不提醒
    }

    /// <summary>
    /// 读一次。返回 { state, window, why }:ok 读到了 / open 登录窗口开着 / signed_out 没登录 / other 登的是另一个账号 /
    /// fail 没读到(why 说明卡在哪一步)
    /// </summary>
    private static async Task<JObj> ReadLegacy(string id, string entitlement, double now)
    {
        string dir = ProfileOf(id);
        if (Browser.Signing(dir)) return O("state", "open");
        if (Browser.FindEdge() == null || !Directory.Exists(dir)) return O("state", "signed_out");
        for (int i = 0; i < 10 && Browser.Busy(dir); i++) await Loop.Sleep(500); // 刚关掉的窗口要一会儿才退干净
        if (Browser.Busy(dir)) return O("state", "fail", "why", "浏览器还没退干净");
        string theirs = ""; // 套餐编号:核对网页登的是不是同一个账号
        int idle = 0;
        Page page;
        try
        {
            page = await Browser.Read(dir, PageUrl, new Reading
            {
                Wanted = url => Test("/(?:pool/status|auth/me)$", url.AbsolutePath),
                Parse = body =>
                {
                    object j = Json.TryRead(body);
                    string found = S(j, "tier_benefits", "entitlement", "id");
                    if (found != "") theirs = found;
                    return Parse(j as JObj);
                },
                Nudge = OpenPanel, SettleMs = 0, Args = new[] { "--window-size=1280,900" }, SignIn = "a[href=\"#login\"]",
                Stop = p => p.SignIn && ++idle > 4, // 首页会先闪一下再进工作台,多看几眼
            });
        }
        catch (Exception e) { Log.Error("读 Takoma 网页", e); return O("state", "fail", "why", "后台浏览器没开起来"); }
        if (page.Value != null)
        {
            if (entitlement != "" && theirs != "" && theirs != entitlement) return O("state", "other");
            return O("state", "ok", "window", Window(page.Value, now));
        }
        if (page.SignIn) return O("state", "signed_out");
        string why = page.Host == "" ? "打不开 Takoma 网页" : page.Nudged ? "网页没回今日张数" : "工作台没加载出来,或者页面改版了";
        try { File.AppendAllText(Path.Combine(Store.DataDir, "takoma.log"), Stamp(Now) + " " + why + " host=" + page.Host + "\n  " + string.Join("\n  ", page.Requests.Take(30)) + "\n"); } catch { }
        return O("state", "fail", "why", why);
    }

    private static readonly double[] Again = { 20e3, 60e3, 180e3 }; // 没读到就自己再试三次,还不行就等下一轮刷新

    /// <summary>把读到的并进这次的额度;没读到时,今天早些时候的数还能用就先留着</summary>
    public static async Task AddLegacy(JObj snapshot, JObj account, string entitlement, JObj previous)
    {
        double now = Now;
        JObj got = await ReadLegacy(S(account, "id"), entitlement, now);
        if (!Yes(account["web"])) return; // 读的途中被关掉了
        string state = S(got, "state"), why = S(got, "why");
        JObj kept = state == "open" || state == "fail" ? Objs(previous, "windows").FirstOrDefault(w => S(w, "id") == "legacy" && N(w, "resetsAt") > now) : null;
        JObj window = Obj(got, "window") ?? kept;
        if (window != null) List(snapshot, "windows").Add(window);
        bool before = Is(previous, "web", "ok");
        int tries = state == "fail" ? (int)N(previous, "web", "tries") + 1 : 0;
        snapshot["web"] = O("state", state, "ok", state == "ok" || (before && state != "other"), "tries", tries, "why", If(why != "", why), "again", If(tries > 0 && tries <= Again.Length, tries > 0 && tries <= Again.Length ? Again[tries - 1] : 0));
        // 登录窗口开了又关、根本没登的不算,那就当没开这个选项,只在「账号」页里说
        if (state == "signed_out" && before) List(snapshot, "notes").Add("旧模型张数:网页登录过期了,到「账号」页点编辑重新登录");
        if (state == "other") List(snapshot, "notes").Add("旧模型张数没显示:网页登录的是另一个 Takoma 账号");
    }

    /// <summary>
    /// 开登录窗口。登录窗口不接调试接口(人机验证要认真人),另开一个小程序从外面看着,
    /// 出现只有登录后才有的按钮就替用户关窗。没认出来也不要紧,用户自己关掉一样会去读。
    /// current 里已经登着的,这次是来换账号的:等退出再登上才关
    /// </summary>
    public static Task OpenWeb(JObj account, Action onClose, string current)
    {
        return Browser.SignInAt(ProfileOf(S(account, "id")), PageUrl, onClose, child =>
            Child.Start(Place.Exe, Child.Quote(Place.Exe) + " --watch-signin " + child.Id + (new[] { "ok", "other", "fail" }.Contains(current) ? " --switch" : ""), hidden: true));
    }
    public static Task ResumeWeb(JObj account, Action onClose) { return Browser.AwaitSignIn(ProfileOf(S(account, "id")), onClose); }
    public static bool WebOpen(string id) { return Browser.Signing(ProfileOf(id)); }

    /// <summary>不再显示:删掉这份浏览器配置(里面只有这次网页登录)</summary>
    public static async Task ForgetWeb(string id)
    {
        if (WebOpen(id)) throw new Trouble("登录窗口还开着,先关掉它");
        for (int i = 0; i < 70 && Browser.Busy(ProfileOf(id)); i++) await Loop.Sleep(500); // 后台正在读:等它读完
        for (int i = 0; i < 6 && !DropDir(HomeOf(id)); i++) await Loop.Sleep(200);
    }
}
