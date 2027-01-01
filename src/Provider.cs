// 各家平台的共同样子。加一家就是写一个 Provider,再放进 All
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

/// <summary>查询时能用到的:上一次的结果,和同一个账号刚查过的结果</summary>
internal sealed class Context
{
    public JObj Previous;
    public Func<string, JObj> Fresh = delegate { return null; };
}

internal abstract class Provider : Kit
{
    public string Type, Name, Pick = "", BillPage = "";
    public bool Login; // 要登录(不是填 Key)
    public bool Isolated; // 只能在本工具自己的浏览器配置里登录,没有“本机当前账号”可用
    public JArr Fields = new JArr();

    /// <summary>保存前整理填的内容</summary>
    public virtual void Tidy(JObj fields) { }
    /// <summary>没起名字时用哪个</summary>
    public virtual string NameOf(JObj fields) { return Name; }
    /// <summary>有自己 logo 的中转站;没有返回空</summary>
    public virtual string LogoOf(JObj fields) { return ""; }
    /// <summary>已保存的密钥给人看的样子;没有特别的返回空</summary>
    public virtual string KeyHint(string key) { return ""; }
    /// <summary>有没有可选的网页登录</summary>
    public virtual bool HasWeb(JObj account) { return false; }
    /// <summary>返回 { plan, scale, identity, windows, balances, notes… };查不成抛 Trouble</summary>
    public abstract Task<JObj> Query(JObj account, Context ctx);
    /// <summary>在终端里登录的:{ title, bin, args, env, tips }</summary>
    public virtual JObj LoginCommand(JObj account) { return null; }
    /// <summary>在浏览器窗口里登录的:开窗口,关掉后回调。不是这种的返回 null</summary>
    public virtual Task OpenLogin(JObj account, Action onClose, string current) { return null; }

    public static readonly Provider[] All = new Provider[] { new Claude(), new Codex(), new Antigravity(), new Gemini(), new NovelAi() }.Concat(KeyProvider.Every()).ToArray();
    public static Provider Of(string type) { return All.FirstOrDefault(p => p.Type == type); }
    /// <summary>给网页的平台清单</summary>
    public static JArr Meta() { return new JArr(All.Select(p => O("type", p.Type, "name", p.Pick != "" ? p.Pick : p.Name, "login", p.Login, "isolated", p.Isolated, "fields", p.Fields))); }

    protected static string Mail(string text) { return Find(@"[A-Za-z0-9_.+-]+@[A-Za-z0-9_-]+(?:\.[A-Za-z0-9_-]+)+", text).Value; }
    protected static string DirOf(JObj account) { return S(account, "fields", "configDir"); }
    protected static Trouble Missing(string what) { return new Trouble("not_installed", what); }
}
