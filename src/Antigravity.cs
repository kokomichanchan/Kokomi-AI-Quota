// 反重力:只运行官方 `agy usage --json` 和 `agy login --status`(Google 条款不允许第三方直接使用它的登录令牌)
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

internal sealed class Antigravity : Provider
{
    public Antigravity()
    {
        Type = "antigravity"; Name = "Antigravity"; Login = true;
        Fields = A(O("key", "configDir", "label", "独立账号目录(主账号留空)", "placeholder", "留空=当前 agy 登录的账号"));
    }

    // 独立目录账号:把 HOME 指过去,并让 agy 把登录信息存成文件,这样不会和主账号互相顶掉
    private static Dictionary<string, string> EnvFor(string dir) { return dir == "" ? Tools.CleanEnv() : Tools.CleanEnv("USERPROFILE", dir, "HOME", dir, "AGY_CLI_FORCE_FILE_TOKEN_STORAGE", "1"); }

    /// <summary>agy 没给出额度时,它的话是什么意思</summary>
    public static Trouble TroubleOf(string said, bool timedOut)
    {
        string text = Swap(@"https?://\S+", said, ""); // 网址里也有 signin 之类的字,不能拿来判断
        if (Test("verify your account", text, true))
            return new Trouble("verify", "登录没掉,但 Google 要你先验证这个账号,验证完就能查了") { Link = Find(@"https://accounts\.google\.com/[A-Za-z0-9_\-.~:/?#[\]@!$&'()*+,;=%]+", said).Value }; // 只认 Google 自己的登录网站
        if (Test("not eligible", text, true)) return new Trouble("unavailable", "这个 Google 账号现在用不了 Antigravity");
        if (Test("sign ?in|log ?in|unauthenticated|expired", text, true)) return new Trouble("signed_out", "未登录或登录已过期");
        if (Test("429|quota exceeded|too many", text, true)) return new Trouble("rate_limited", "查询被限流,稍后自动重试");
        string first = FirstLine(text);
        return new Trouble("unavailable", timedOut ? "agy 响应超时(可能正在自动更新)" : Cut(first != "" ? first : "agy 没有返回数据", 160));
    }

    public override async Task<JObj> Query(JObj account, Context ctx)
    {
        string bin = Tools.FindBinary("agy"), dir = DirOf(account);
        if (bin == null) throw Missing("没找到 agy 命令(请安装 Antigravity CLI)");
        if (dir != "") Directory.CreateDirectory(dir);
        var env = EnvFor(dir);
        string[] own = dir != "" ? new[] { "--no-server" } : new string[0];
        Ran res = await Tools.Run(bin, own.Concat(new[] { "usage", "--json" }).ToArray(), env, Store.ProbeDir, 90000);
        int start = res.Out.IndexOf('{');
        JArr groups = Get(start < 0 ? null : Json.TryRead(res.Out.Substring(start)), "command", "data", "groups") as JArr;
        if (groups == null) throw TroubleOf(res.Out + " " + res.Err, res.TimedOut);
        var windows = new JArr();
        foreach (JObj group in groups.OfType<JObj>())
        {
            string name = S(group, "name");
            name = Test("claude|gpt", name, true) ? "Claude/GPT" : Test("^gemini models$", name, true) ? "Gemini" : name;
            foreach (JObj b in Objs(group, "buckets"))
            {
                double? left = Num(b, "remaining_fraction");
                if (Yes(b["disabled"]) || left == null) continue;
                string span = S(b, "window");
                windows.Add(O("id", b["id"], "label", name + " · " + (span == "5h" ? "5 小时" : span == "weekly" ? "本周" : span), "usedPercent", ClampPct((1 - left.Value) * 100),
                    "resetsAt", When(b["reset_time"]), "periodMs", span == "5h" ? 5 * HOUR : 7 * DAY, "aux", name == "Claude/GPT")); // 附带额度:缩略显示和提醒不看它,展开账号才看
            }
        }
        if (windows.Count == 0) throw new Trouble("unavailable", "agy 返回里没有额度项");
        // 额度数据里没有账号,邮箱要从登录状态那句话里取(不提问、不花额度)
        Ran status = await Tools.Run(bin, own.Concat(new[] { "login", "--status" }).ToArray(), env, Store.ProbeDir, 30000);
        string email = Mail(status.Out);
        return O("plan", null, "identity", email != "" ? O("key", "antigravity:" + email, "email", email) : null, "windows", windows, "balances", A(), "notes", A());
    }

    public override JObj LoginCommand(JObj account)
    {
        string bin = Tools.FindBinary("agy"), dir = DirOf(account), label = S(account, "label");
        if (bin == null) throw Missing("没找到 agy 命令");
        if (dir != "") Directory.CreateDirectory(dir);
        return O("title", "登录 " + label, "bin", bin, "args", dir != "" ? A("--no-server") : A(),
            "env", dir != "" ? O("USERPROFILE", dir, "HOME", dir, "AGY_CLI_FORCE_FILE_TOKEN_STORAGE", "1") : O(),
            "tips", A("正在为「" + label + "」登录 Google 账号。", "按界面提示登录,看到聊天界面就说明成功了,然后输入 /exit 退出。"));
    }
}
