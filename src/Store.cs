// 数据目录、设置、账号、数据库
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

/// <summary>运行记录:数据目录里的 service.log</summary>
internal static class Log
{
    private static readonly object gate = new object();
    public static void Write(string text)
    {
        lock (gate)
        {
            try
            {
                string file = Path.Combine(Store.DataDir, "service.log");
                var info = new FileInfo(file);
                if (info.Exists && info.Length > 2 << 20) { File.Copy(file, file + ".old", true); File.Delete(file); }
                File.AppendAllText(file, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + text + "\r\n");
            }
            catch { }
        }
    }
    public static void Error(string what, Exception e) { Write(what + " " + (e is Trouble ? e.Message : e.ToString())); }
}

internal sealed class Store : Kit
{
    public static readonly string Home = Env("USERPROFILE") != "" ? Env("USERPROFILE") : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public static readonly string LocalData = Env("LOCALAPPDATA") != "" ? Env("LOCALAPPDATA") : Path.Combine(Home, "AppData", "Local");
    public static readonly string Roaming = Env("APPDATA") != "" ? Env("APPDATA") : Path.Combine(Home, "AppData", "Roaming");
    public static readonly string DataDir = Env("AIQ_HOME") != "" ? Env("AIQ_HOME") : Path.Combine(Home, ".ai-quota");
    public static readonly string AccountsDir = Path.Combine(DataDir, "accounts");
    public static readonly string ProbeDir = Path.Combine(DataDir, "probe");
    public static readonly string DbPath = Path.Combine(DataDir, "data.db");
    public static readonly string ConfigPath = Path.Combine(DataDir, "config.json");
    public static readonly string NoHooksPath = Path.Combine(ProbeDir, "no-hooks.json");

    public static JObj Settings;
    public static List<JObj> Accounts;
    public static bool FirstRun;

    public static JObj Defaults()
    {
        return O(
            "port", 47831,
            "refreshEvery", 15, // 所有账号一起自动刷新的间隔(分钟)
            "display", "remaining", // remaining | used
            "notify", true,
            "maskEmail", false, // 截图分享时可以打开
            "autoPrices", true, // 每天从 GitHub 下载一次公开价目表
            "codexResets", true, // 加了 Codex 账号时,从 tibosay.com 看有没有临时重置的消息
            "notifyAt", 90,
            "theme", "auto",
            "barColors", Skins.Brand(), // 额度条颜色 { 平台: '#rrggbb' };没写的就是默认蓝。快用完时的黄和红不受影响
            // 桌面悬浮窗、托盘图标和任务栏额度
            "widget", O("window", true, "tray", true, "topmost", false, "skin", "solid", "clear", O(), "opacity", 90, "zoom", 100, "recall", 0, "title", "", "strip", true, "stripSide", "right", "stripSkip", A()),
            "autostart", true, // 开机自动启动
            "update", "silent", // 有新版时:silent 自己悄悄换上 | ask 只提醒 | off 不查
            "welcome", false, // 第一次启动后显示“在这台电脑上找到了什么”,看过就关
            "autostartFor", "", // 启动项是给哪个目录建的:用来发现它被手动删了,或者文件夹挪了位置
            "binaries", O("claude", "", "codex", "", "agy", ""),
            "machineId", "", // 第一次启动时生成,同步时用来区分电脑
            "sync", O("dir", "", "name", ""),
            "billDir", "", // 官网账单还会下载到哪里;系统的「下载」文件夹总是看着的
            "proxy", O("enabled", false, "upstreams", A(
                O("name", "deepseek", "url", "https://api.deepseek.com"),
                O("name", "openai", "url", "https://api.openai.com"),
                O("name", "anthropic", "url", "https://api.anthropic.com"))));
    }

    public static void EnsureDirs()
    {
        foreach (string dir in new[] { DataDir, AccountsDir, ProbeDir }) Directory.CreateDirectory(dir);
        if (!File.Exists(NoHooksPath)) File.WriteAllText(NoHooksPath, "{\"disableAllHooks\":true}");
    }

    public static void Load()
    {
        JObj raw = null;
        if (File.Exists(ConfigPath))
        {
            raw = Json.TryRead(ReadText(ConfigPath)) as JObj;
            // 配置损坏时留一份备份,避免直接覆盖
            if (raw == null) try { File.Copy(ConfigPath, ConfigPath + ".broken-" + Json.Number(Now)); } catch { }
        }
        FirstRun = raw == null;
        JObj usual = Defaults(), saved = Obj(raw, "settings") ?? O();
        Settings = Defaults().Put(saved);
        Settings.Remove("refreshMinutes"); // 旧版各家分开的间隔,不再使用
        foreach (string part in new[] { "binaries", "sync", "proxy", "widget" }) Settings[part] = ((JObj)usual[part]).Put(Obj(saved, part));
        Accounts = Objs(raw, "accounts").ToList();
    }

    public static void Save() { WriteWhole(ConfigPath, Json.Write(O("settings", Settings, "accounts", Accounts), 2)); }

    public static JObj Widget { get { return (JObj)Settings["widget"]; } }
    public static JObj Account(string id) { return Accounts.FirstOrDefault(a => S(a, "id") == id); }

    private const string Schema = @"
CREATE TABLE IF NOT EXISTS snapshots(account_id TEXT PRIMARY KEY, data TEXT, fetched_at INTEGER);
CREATE TABLE IF NOT EXISTS holds(account_id TEXT PRIMARY KEY, until INTEGER, failures INTEGER, message TEXT);
CREATE TABLE IF NOT EXISTS spent(account_id TEXT, balance_id TEXT, total REAL, fresh INTEGER, PRIMARY KEY(account_id, balance_id));
CREATE TABLE IF NOT EXISTS pace(account_id TEXT PRIMARY KEY, slow INTEGER, calm INTEGER);
CREATE TABLE IF NOT EXISTS history(account_id TEXT, window_id TEXT, ts INTEGER, used REAL, resets_at INTEGER);
CREATE INDEX IF NOT EXISTS history_idx ON history(account_id, window_id, ts);
CREATE TABLE IF NOT EXISTS usage(
  key TEXT PRIMARY KEY, source TEXT, account_id TEXT, ts INTEGER, model TEXT, project TEXT, session TEXT,
  input INTEGER, cache_write INTEGER, cache_write_1h INTEGER, cache_read INTEGER, output INTEGER,
  reasoning INTEGER, fast INTEGER);
CREATE INDEX IF NOT EXISTS usage_ts ON usage(ts);
CREATE TABLE IF NOT EXISTS bill(account_id TEXT, day TEXT, model TEXT, currency TEXT, cost REAL, hit INTEGER, miss INTEGER, output INTEGER, requests INTEGER);
CREATE INDEX IF NOT EXISTS bill_idx ON bill(account_id, day);
CREATE TABLE IF NOT EXISTS bill_days(account_id TEXT, day TEXT, until INTEGER, taken INTEGER, PRIMARY KEY(account_id, day));
CREATE TABLE IF NOT EXISTS files(path TEXT PRIMARY KEY, size INTEGER, mtime INTEGER, offset INTEGER, state TEXT);
";

    // 扫描、同步、代理三处都用它写用量。同一个请求(同一个 key)再次写入时取较大的值;
    // 先被代理记下、后来又在日志里读到的,归属信息以日志为准
    public const string UsageUpsert = @"
INSERT INTO usage(key,source,account_id,ts,model,project,session,input,cache_write,cache_write_1h,cache_read,output,reasoning,fast,ms,ttft,machine)
VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)
ON CONFLICT(key) DO UPDATE SET
  input=max(input,excluded.input), cache_write=max(cache_write,excluded.cache_write),
  cache_write_1h=max(cache_write_1h,excluded.cache_write_1h), cache_read=max(cache_read,excluded.cache_read),
  output=max(output,excluded.output), reasoning=max(reasoning,excluded.reasoning), fast=max(fast,excluded.fast),
  ms=CASE WHEN source='proxy' AND ms>0 THEN ms ELSE max(ms,excluded.ms) END, ttft=max(ttft,excluded.ttft),
  source=CASE WHEN source='proxy' THEN excluded.source ELSE source END,
  account_id=CASE WHEN source='proxy' THEN excluded.account_id ELSE account_id END,
  project=CASE WHEN source='proxy' THEN excluded.project ELSE project END,
  session=CASE WHEN source='proxy' THEN excluded.session ELSE session END,
  model=CASE WHEN source='proxy' THEN excluded.model ELSE model END,
  ts=CASE WHEN source='proxy' THEN excluded.ts ELSE ts END,
  machine=CASE WHEN machine='' OR excluded.machine='' THEN '' ELSE excluded.machine END";

    // 表结构和统计口径的升级。口径变了就丢掉那个来源的旧记录,下次扫描从日志重建
    private static void Migrate(Db db)
    {
        Func<double> version = () => N(db.One("PRAGMA user_version"), "user_version");
        if (version() >= 3) return;
        db.Exec("BEGIN IMMEDIATE");
        try
        {
            if (version() < 2) db.Exec("DELETE FROM usage WHERE source='codex'; DELETE FROM files WHERE path LIKE '%rollout-%.jsonl%'");
            // ms:整次请求耗时;ttft:首字延迟;machine:从别的电脑同步来的记录填那台的名字,本机的为空
            if (version() < 3) db.Exec(@"ALTER TABLE usage ADD COLUMN ms INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE usage ADD COLUMN ttft INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE usage ADD COLUMN machine TEXT NOT NULL DEFAULT ''");
            db.Exec("PRAGMA user_version=3; COMMIT");
        }
        catch { db.Exec("ROLLBACK"); throw; }
    }

    public static Db OpenDb()
    {
        var db = new Db(DbPath);
        db.Exec("PRAGMA busy_timeout=8000; PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;");
        db.Exec(Schema);
        Migrate(db);
        return db;
    }
}
