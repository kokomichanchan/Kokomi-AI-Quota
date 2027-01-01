// 账号的增删改,和「检查」按钮
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

internal sealed class Accounts : Kit
{
    private const string Dots = "••••••";

    public static JObj CleanFields(Provider provider, JObj fields, JObj previous = null)
    {
        var result = new JObj();
        foreach (JObj f in Objs(provider.Fields))
        {
            string key = S(f, "key"), v = Str(Get(fields, key) ?? Get(previous, key)).Trim();
            if (Is(f, "secret") && v == Dots) v = S(previous, key);
            if (v != "") result[key] = v;
            else if (f["options"] != null) result[key] = List(f, "options")[0];
            if (f["tabs"] != null && !Objs(f, "tabs").Any(t => S(t, "id") == S(result, key))) result.Remove(key);
        }
        provider.Tidy(result);
        return result;
    }

    public static JObj Add(string type, string label, JObj fields = null, bool useDefault = false)
    {
        Provider provider = Provider.Of(type);
        if (provider == null) throw new Trouble("未知的平台");
        string id = type + "-" + RandomHex(3);
        JObj clean = CleanFields(provider, fields);
        if (provider.Login && !useDefault && S(clean, "configDir") == "")
        {
            clean["configDir"] = Path.Combine(Store.AccountsDir, id);
            Directory.CreateDirectory(S(clean, "configDir"));
        }
        if (useDefault) clean.Remove("configDir");
        string name = provider.NameOf(clean);
        int count = Store.Accounts.Count(a => S(a, "provider") == type && provider.NameOf(Obj(a, "fields")) == name);
        string title = (label ?? "").Trim();
        JObj account = O("id", id, "provider", type, "label", title != "" ? title : name + (count > 0 ? " " + (count + 1) : ""), "enabled", true, "fields", clean);
        Store.Accounts.Add(account);
        Store.Save();
        return account;
    }

    /// <summary>返回查询要用的内容有没有变</summary>
    public static bool Update(string id, JObj patch)
    {
        int i = Store.Accounts.FindIndex(a => S(a, "id") == id);
        if (i < 0) throw new Trouble("账号不存在");
        JObj account = Store.Accounts[i];
        bool changed = false;
        string label = patch["label"] as string;
        if (label != null && label.Trim() != "") account["label"] = label.Trim();
        if (patch["enabled"] is bool) account["enabled"] = patch["enabled"];
        if (patch["fields"] != null)
        {
            JObj next = CleanFields(Provider.Of(S(account, "provider")), Obj(patch, "fields"), Obj(account, "fields"));
            changed = Json.Write(next) != Json.Write(account["fields"]);
            account["fields"] = next;
        }
        string move = S(patch, "move");
        if (move == "up" || move == "down")
        {
            int j = move == "up" ? i - 1 : i + 1;
            if (j >= 0 && j < Store.Accounts.Count) { Store.Accounts[i] = Store.Accounts[j]; Store.Accounts[j] = account; }
        }
        // 拖到另一个账号上:占它的位置
        if (patch["moveTo"] is string)
        {
            int j = Store.Accounts.FindIndex(a => S(a, "id") == S(patch, "moveTo"));
            i = Store.Accounts.IndexOf(account);
            if (j >= 0 && j != i) { Store.Accounts.RemoveAt(i); Store.Accounts.Insert(j, account); }
        }
        Store.Save();
        return changed;
    }

    public static void Remove(string id)
    {
        JObj account = Store.Account(id);
        if (account == null) return;
        Store.Accounts.Remove(account);
        Store.Save();
        // 只删本工具自己创建的账号目录(里面是这个账号的登录信息),用户自己的目录绝不动
        string own = Path.Combine(Store.AccountsDir, id), dir = S(account, "fields", "configDir");
        if (dir == "" && Yes(account["web"])) dir = own;
        if (dir != "" && id != "" && FullPath(dir).Equals(FullPath(own), StringComparison.OrdinalIgnoreCase)) DropDir(dir);
    }

    /// <summary>照表单里填的查一次,不保存,只把查到的写成一行话</summary>
    public static async Task<JObj> Check(string type, string id, JObj fields)
    {
        JObj saved = Store.Accounts.FirstOrDefault(a => S(a, "id") == id && S(a, "provider") == type);
        Provider provider = Provider.Of(type);
        if (provider == null || provider.Login) throw new Trouble("这个平台不能这样检查");
        JObj clean = CleanFields(provider, fields, Obj(saved, "fields"));
        try
        {
            JObj s = await provider.Query(O("id", "", "provider", type, "fields", clean), new Context());
            var parts = new List<string> { S(s, "plan") != "" ? provider.NameOf(clean) + " " + S(s, "plan") : "" };
            parts.AddRange(Fmt.InOrder(Objs(s, "windows")).Select(w => Join(",", S(w, "label") + "剩 " + Round(100 - N(w, "usedPercent")) + "%", S(w, "detail"), Fmt.Rate(w))));
            parts.AddRange(Objs(s, "balances").Select(b => S(b, "label") + " " + Fmt.Amount(b)));
            parts.AddRange(List(s, "notes").Select(Str));
            string text = Join(" · ", parts.ToArray());
            return O("ok", true, "text", text != "" ? text : "可以用");
        }
        catch (Exception e)
        {
            var trouble = e as Trouble;
            if (trouble == null) Log.Error("检查账号", e);
            return O("ok", false, "text", trouble != null && trouble.Code != "" ? e.Message : "没查成,稍后再试");
        }
    }
}
