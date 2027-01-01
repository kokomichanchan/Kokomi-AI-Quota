// 哪个账号的 AI 正在这台电脑上干活。只看会话状态、文件名和修改时间,不看对话内容,也不碰登录凭据。
// Claude 会话状态文件和 Codex 记录结尾的判断办法参考 OpenTokenUsage(MIT)
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

internal sealed class Activity : Kit
{
    private const double Ttl = 3000;
    private const double CodexBusy = 10 * MINUTE; // 一轮里这么久没写过一行,当成卡住或被关掉了(跑长命令时什么都不写)
    private const int CodexDays = 7; // 接着聊旧对话时写的是当天开的那个文件,所以往前多看几天
    private const double AntigravityBusy = MINUTE;
    [DllImport("kernel32")] private static extern ulong GetTickCount64();

    private double at;
    private Dictionary<string, JObj> found = new Dictionary<string, JObj>();
    private readonly Dictionary<string, string> owners = new Dictionary<string, string>(); // 桌面版会话 → 账号编号
    private readonly Dictionary<string, KeyValuePair<double, string>> logins = new Dictionary<string, KeyValuePair<double, string>>(); // 配置目录 → 账号编号
    private readonly Dictionary<string, KeyValuePair<string, bool>> ends = new Dictionary<string, KeyValuePair<string, bool>>(); // Codex 记录 → 这一轮结束了没有

    /// <summary>{ busy, waiting }:各有几个会话;都没有就是 null</summary>
    public JObj Of(string id)
    {
        double now = Now;
        if (now - at >= Ttl || now < at)
        {
            at = now;
            try { found = Read(now); } catch (Exception e) { found = new Dictionary<string, JObj>(); Log.Error("看运行状态出错", e); }
        }
        JObj o;
        return found.TryGetValue(id, out o) ? o : null;
    }

    private static string DirOf(JObj account, string usual) { string dir = S(account, "fields", "configDir"); return dir != "" ? dir : usual; }

    private Dictionary<string, JObj> Read(double now)
    {
        var result = new Dictionary<string, JObj>();
        Action<string, string, int> add = (id, what, count) =>
        {
            if (id == "" || count == 0) return;
            JObj o;
            if (!result.TryGetValue(id, out o)) result[id] = o = O("busy", 0, "waiting", 0);
            o[what] = N(o, what) + count;
        };
        Func<string, List<JObj>> of = type => Store.Accounts.Where(a => Yes(a["enabled"]) && S(a, "provider") == type).ToList();
        ReadClaude(of("claude"), now, add);
        foreach (JObj a in of("codex")) add(S(a, "id"), "busy", ReadCodex(DirOf(a, Path.Combine(Store.Home, ".codex")), now));
        foreach (JObj a in of("antigravity")) add(S(a, "id"), "busy", ReadAntigravity(Path.Combine(DirOf(a, Store.Home), ".gemini"), now));
        return result;
    }

    private void ReadClaude(List<JObj> accounts, double now, Action<string, string, int> add)
    {
        string main = Path.Combine(Store.Home, ".claude");
        double booted = now - GetTickCount64();
        foreach (string dir in accounts.Select(a => DirOf(a, main)).Distinct())
            foreach (string name in Names(Path.Combine(dir, "sessions")))
            {
                if (!Test(@"^[0-9]+\.json$", name)) continue; // 旁边的 .key 是密钥,不读
                object s = TryJson(dir, "sessions", name);
                string status = S(s, "status"), what = status == "waiting" ? "waiting" : status == "busy" || status == "shell" ? "busy" : "";
                if (what == "" || !(N(s, "startedAt") > booted) || !Child.Alive((int)N(s, "pid"))) continue; // 崩溃后留下的文件不算
                string uuid = S(s, "entrypoint") == "claude-desktop" ? OwnerOf(S(s, "hostSessionId")) : "";
                // 桌面版登录的账号可能和这个目录的不一样;对得上编号就算在那个账号头上,是没加进来的账号就不标
                add(S(accounts.FirstOrDefault(a => uuid != "" ? UuidOf(a, now) == uuid : DirOf(a, main) == dir), "id"), what, 1);
            }
    }

    /// <summary>桌面版 Claude 按账号编号分文件夹存会话:claude-code-sessions/账号/组织/local_….json</summary>
    private static IEnumerable<string> DesktopRoots()
    {
        string data = Path.Combine(Store.LocalData, "Claude-Data"), packages = Path.Combine(Store.LocalData, "Packages");
        return Names(data).Select(d => Path.Combine(data, d)).Concat(new[] { Path.Combine(Store.Roaming, "Claude") })
            .Concat(Names(packages).Where(d => Test("^claude_", d, true)).Select(d => Path.Combine(packages, d, "LocalCache", "Roaming", "Claude")))
            .Select(d => Path.Combine(d, "claude-code-sessions")).Where(Directory.Exists);
    }
    private string OwnerOf(string session)
    {
        string owner = "";
        if (!Test(@"^local_[\w-]+$", session) || owners.TryGetValue(session, out owner)) return owner ?? "";
        double best = 0;
        owner = "";
        foreach (string root in DesktopRoots())
            foreach (string account in Names(root))
                foreach (string org in Names(Path.Combine(root, account)))
                {
                    var f = new FileInfo(Far(Path.Combine(root, account, org, session + ".json")));
                    if (f.Exists && TimeOf(f) > best) { best = TimeOf(f); owner = account; }
                }
        if (owner != "") owners[session] = owner; // 刚开的会话可能还没写出来,下次再找
        return owner;
    }
    private string UuidOf(JObj account, double now)
    {
        string own = S(account, "fields", "configDir"), dir = own != "" ? own : Store.Home;
        KeyValuePair<double, string> kept;
        if (logins.TryGetValue(dir, out kept) && now - kept.Key < MINUTE) return kept.Value;
        string uuid = S(TryJson(dir, ".claude.json"), "oauthAccount", "accountUuid");
        if (uuid == "") uuid = kept.Value ?? "";
        logins[dir] = new KeyValuePair<double, string>(now, uuid);
        return uuid;
    }

    /// <summary>记录最后几行:这一轮结束了没有</summary>
    private static bool CodexFinished(FileInfo file)
    {
        int length = (int)Math.Min(file.Length, 128 * 1024);
        var data = new byte[length];
        using (var f = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            f.Seek(-length, SeekOrigin.End);
            for (int n, done = 0; done < length && (n = f.Read(data, done, length - done)) > 0;) done += n;
        }
        foreach (string line in Utf8.GetString(data).Split('\n').Reverse())
        {
            if (line.Length < 2) continue;
            JObj p = Obj(Json.TryRead(line), "payload");
            if (p == null) continue;
            string type = S(p, "type");
            if (type == "task_complete" || type == "turn_aborted" || S(p, "phase") == "final_answer") return true;
            if (new[] { "task_started", "user_message", "agent_reasoning", "reasoning", "function_call", "custom_tool_call" }.Contains(type)) return false;
        }
        return false;
    }

    private int ReadCodex(string home, double now)
    {
        Func<string, IEnumerable<string>> newest = dir => Names(dir).Where(n => Test("^[0-9]+$", n)).Reverse().Select(n => Path.Combine(dir, n));
        int busy = 0;
        foreach (string dir in newest(Path.Combine(home, "sessions")).SelectMany(newest).SelectMany(newest).Take(CodexDays))
            foreach (string name in Names(dir))
            {
                if (!name.EndsWith(".jsonl")) continue;
                var f = new FileInfo(Far(Path.Combine(dir, name)));
                if (!f.Exists || now - TimeOf(f) > CodexBusy) continue;
                string sign = TimeOf(f) + "|" + f.Length;
                KeyValuePair<string, bool> end;
                if (!ends.TryGetValue(f.FullName, out end) || end.Key != sign) ends[f.FullName] = end = new KeyValuePair<string, bool>(sign, CodexFinished(f));
                if (!end.Value) busy++;
            }
        return busy;
    }

    private static int ReadAntigravity(string root, double now)
    {
        var busy = new HashSet<string>();
        foreach (string kind in new[] { "antigravity", "antigravity-cli", "antigravity-ide" })
        {
            string dir = Path.Combine(root, kind, "conversations");
            foreach (string name in Names(dir))
            {
                if (!Test(@"\.db(-wal)?$", name)) continue;
                var f = new FileInfo(Far(Path.Combine(dir, name)));
                // 空的 -wal 只说明会话被打开过(它会一下子打开全部旧会话),在干活的才往里写
                if (f.Exists && f.Length > 0 && now - TimeOf(f) < AntigravityBusy) busy.Add(Swap("-wal$", name, ""));
            }
        }
        return busy.Count;
    }
}
