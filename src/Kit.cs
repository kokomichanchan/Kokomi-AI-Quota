// 到处都要用的小工具。别的类继承它,就能直接写名字用
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>要告诉用户的错误。Code:signed_out | verify(登着,但平台要本人去验证账号,Link 是验证页)| rate_limited | not_installed | bad_key | no_key | unavailable</summary>
internal sealed class Trouble : Exception
{
    public string Code = "", Link = "";
    public double Wait; // 接口说要等多少秒
    public double RetryAfter; // 隔多少分钟再试
    public Trouble(string message) : base(message) { }
    public Trouble(string code, string message) : base(message) { Code = code; }
}

internal abstract class Kit
{
    protected const double SECOND = 1000, MINUTE = 60e3, HOUR = 3600e3, DAY = 86400e3;
    /// <summary>放进 O(…) 里表示这一项不写</summary>
    public static readonly object None = new object();
    protected static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
    protected static readonly CultureInfo Plain = CultureInfo.InvariantCulture;
    private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // ---------- 拼和取 ----------
    /// <summary>O("键", 值, "键", 值…)</summary>
    public static JObj O(params object[] pairs)
    {
        var o = new JObj();
        for (int i = 0; i < pairs.Length; i += 2) if (!ReferenceEquals(pairs[i + 1], None)) o[(string)pairs[i]] = pairs[i + 1];
        return o;
    }
    public static JArr A(params object[] items) { return new JArr(items); }
    public static object If(bool yes, object value) { return yes ? value : None; }

    /// <summary>一层层往里取,中间断了就是 null。数组用下标</summary>
    public static object Get(object from, params object[] path)
    {
        foreach (object step in path)
        {
            if (step is int) { var a = from as JArr; int i = (int)step; from = a != null && i >= 0 && i < a.Count ? a[i] : null; }
            else { var o = from as JObj; from = o == null ? null : o[(string)step]; }
            if (from == null) return null;
        }
        return from;
    }
    public static JObj Obj(object from, params object[] path) { return Get(from, path) as JObj; }
    public static readonly JArr Nothing = new JArr();
    /// <summary>取不到就是空的列表,可以直接 foreach</summary>
    public static JArr List(object from, params object[] path) { return Get(from, path) as JArr ?? Nothing; }
    public static IEnumerable<JObj> Objs(object from, params object[] path) { return List(from, path).OfType<JObj>(); }
    /// <summary>文字;没有就是空的</summary>
    public static string S(object from, params object[] path) { return Str(Get(from, path)); }
    public static bool Is(object from, params object[] path) { object v = Get(from, path); return v is bool && (bool)v; }

    public static string Str(object v)
    {
        if (v == null) return "";
        var s = v as string;
        if (s != null) return s;
        if (v is bool) return (bool)v ? "true" : "false";
        if (v is JObj || v is IEnumerable) return Json.Write(v);
        return Json.Number(Convert.ToDouble(v, Plain));
    }

    private static bool IsFigure(object v) { return v is double || v is long || v is int; }
    /// <summary>是数字,或者写着数字的文字;别的都是 null</summary>
    public static double? Num(object v)
    {
        var s = v as string;
        double d;
        if (s != null) return s.Trim() != "" && double.TryParse(s.Trim(), NumberStyles.Float, Plain, out d) && !double.IsNaN(d) && !double.IsInfinity(d) ? d : (double?)null;
        if (!IsFigure(v)) return null;
        d = Convert.ToDouble(v, Plain);
        return double.IsNaN(d) || double.IsInfinity(d) ? (double?)null : d;
    }
    public static double? Num(object from, string key) { return Num(Get(from, key)); }
    /// <summary>不是数字就当 0</summary>
    public static double N(object v) { return Num(v) ?? (v is bool && (bool)v ? 1 : 0); }
    public static double N(object from, params object[] path) { return N(Get(from, path)); }
    /// <summary>JSON 里真的是数字(不是写着数字的文字)</summary>
    public static bool IsNumber(object v) { return IsFigure(v); }
    /// <summary>null、空文字、0、false 都算没有</summary>
    public static bool Yes(object v) { return v != null && !(v is bool && !(bool)v) && !(v is string && (string)v == "") && !(IsFigure(v) && Convert.ToDouble(v, Plain) == 0); }
    public static object Or(params object[] values) { return values.FirstOrDefault(Yes); }

    // ---------- 文字 ----------
    private static readonly Dictionary<string, Regex> patterns = new Dictionary<string, Regex>();
    public static Regex Rx(string pattern, bool anyCase = false)
    {
        string id = (anyCase ? "i" : "c") + pattern;
        lock (patterns)
        {
            Regex r;
            if (!patterns.TryGetValue(id, out r)) patterns[id] = r = new Regex(pattern, RegexOptions.CultureInvariant | (anyCase ? RegexOptions.IgnoreCase : 0));
            return r;
        }
    }
    public static bool Test(string pattern, string text, bool anyCase = false) { return Rx(pattern, anyCase).IsMatch(text ?? ""); }
    public static Match Find(string pattern, string text, bool anyCase = false) { return Rx(pattern, anyCase).Match(text ?? ""); }
    /// <summary>匹配到的第几组;没匹配到是空的</summary>
    public static string Part(string pattern, string text, int group = 1, bool anyCase = false) { return Find(pattern, text, anyCase).Groups[group].Value; }
    public static string Swap(string pattern, string text, string with, bool anyCase = false) { return Rx(pattern, anyCase).Replace(text ?? "", with); }
    public static string Join(string with, params string[] parts) { return string.Join(with, parts.Where(p => !string.IsNullOrEmpty(p))); }
    public static string Cut(string text, int length) { return text.Length > length ? text.Substring(0, length) : text; }
    public static string Tail(string text, int length) { return text.Length > length ? text.Substring(text.Length - length) : text; }
    public static string Cap(string word) { return word.Length == 0 ? word : char.ToUpperInvariant(word[0]) + word.Substring(1); }
    public static string FirstLine(string text) { return (text ?? "").Trim().Split('\n')[0]; }

    // ---------- 数字 ----------
    public static double Round(double v) { return Math.Floor(v + 0.5); }
    /// <summary>四舍五入到一位小数的百分比,0 到 100</summary>
    public static double ClampPct(double v) { return double.IsNaN(v) ? 0 : Round(Math.Max(0, Math.Min(100, v)) * 10) / 10; }
    /// <summary>固定几位小数,按数字真正的值舍入</summary>
    public static string Fixed(double v, int digits)
    {
        if (Math.Abs(v) > 7e27) return v.ToString("F" + digits, Plain);
        decimal exact = decimal.Parse(v.ToString("G17", Plain), NumberStyles.Float, Plain);
        return Math.Round(exact, digits, MidpointRounding.AwayFromZero).ToString("F" + digits, Plain);
    }
    /// <summary>带千分号,小数最少 min 位、最多 max 位</summary>
    public static string Grouped(double v, int min = 0, int max = 3)
    {
        decimal d = decimal.Parse(Json.Number(v), NumberStyles.Float, Plain);
        string text = Math.Round(d, max, MidpointRounding.AwayFromZero).ToString("#,##0" + (max > 0 ? "." + new string('0', min) + new string('#', max - min) : ""), Plain);
        return text == "-0" ? "0" : text;
    }

    // ---------- 时间(毫秒,从 1970 年算)----------
#if STUB // 自动测试里可以把时间停在某一刻
    public static double? Frozen;
    public static double Now { get { return Frozen ?? Math.Floor((DateTime.UtcNow - Epoch).TotalMilliseconds); } }
#else
    public static double Now { get { return Math.Floor((DateTime.UtcNow - Epoch).TotalMilliseconds); } }
#endif
    public static DateTime Utc(double ms) { return Epoch.AddTicks((long)(ms * 10000)); }
    public static DateTime Local(double ms) { return Utc(ms).ToLocalTime(); }
    public static double Ms(DateTime t) { return (t.ToUniversalTime() - Epoch).TotalMilliseconds; }
    /// <summary>本地的年月日时分 → 毫秒</summary>
    public static double FromLocal(DateTime t) { return Ms(DateTime.SpecifyKind(t, DateTimeKind.Local)); }
    public static double Midnight(double ms, int daysAgo = 0) { return FromLocal(Local(ms).Date.AddDays(-daysAgo)); }
    public static string DayOf(double ms) { return Local(ms).ToString("yyyy-MM-dd", Plain); }
    public static string UtcDay(double ms) { return Utc(ms).ToString("yyyy-MM-dd", Plain); }
    public static string Stamp(double ms) { return Utc(ms).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", Plain); }
    /// <summary>读时间文字:带时区的照时区,只有日期的算 UTC,没写时区的算本地。读不出来是 null</summary>
    public static double? When(object value)
    {
        string text = value as string;
        if (string.IsNullOrEmpty(text)) return null;
        var m = Find(@"^([0-9]{4})-([0-9]{2})-([0-9]{2})(?:[T ]([0-9]{2}):([0-9]{2})(?::([0-9]{2})(?:\.([0-9]+))?)?\s*(Z|[+-][0-9]{2}:?[0-9]{2})?)?$", text.Trim(), true);
        if (!m.Success)
        {
            DateTime free;
            return DateTime.TryParse(text, Plain, DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal, out free) ? Ms(free) : (double?)null;
        }
        Func<int, int> g = i => m.Groups[i].Success ? int.Parse(m.Groups[i].Value, Plain) : 0;
        DateTime t;
        int hour = g(4);
        try { t = new DateTime(g(1), g(2), g(3), hour == 24 ? 0 : hour, g(5), g(6), DateTimeKind.Unspecified); } catch (ArgumentOutOfRangeException) { return null; }
        if (hour == 24) t = t.AddDays(1);
        double part = m.Groups[7].Success ? Math.Floor(double.Parse("0." + m.Groups[7].Value, Plain) * 1000 + 1e-6) : 0;
        if (m.Groups[4].Success && !m.Groups[8].Success) return FromLocal(t) + part;
        double at = (DateTime.SpecifyKind(t, DateTimeKind.Utc) - Epoch).TotalMilliseconds + part;
        string zone = m.Groups[8].Value;
        if (zone.Length > 1) at -= (zone[0] == '-' ? -1 : 1) * (int.Parse(zone.Substring(1, 2)) * 60 + int.Parse(zone.Substring(zone.Length - 2))) * MINUTE;
        return at;
    }

    // ---------- 文件 ----------
    /// <summary>Windows 平常只认 260 个字以内的路径,长的要加个前缀。会话记录的路径常常超过</summary>
    public static string Far(string path) { return path.Length < 240 || path.StartsWith(@"\\") ? path : @"\\?\" + path; }
    public static string ReadText(string file) { using (var r = new StreamReader(new FileStream(Far(file), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Utf8)) return r.ReadToEnd(); }
    public static string TryText(params string[] path) { try { return ReadText(Path.Combine(path)); } catch { return ""; } }
    public static byte[] ReadBytes(string file)
    {
        using (var f = new FileStream(Far(file), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            var data = new byte[f.Length];
            int at = 0;
            for (int n; at < data.Length && (n = f.Read(data, at, data.Length - at)) > 0;) at += n;
            if (at < data.Length) Array.Resize(ref data, at);
            return data;
        }
    }
    public static object TryJson(params string[] path) { return Json.TryRead(TryText(path)); }
    /// <summary>先写到旁边再改名,中途断电也不会剩半份</summary>
    public static void WriteWhole(string file, byte[] data)
    {
        string part = file + ".tmp";
        File.WriteAllBytes(part, data);
        for (int i = 0; ; i++)
        {
            try { if (File.Exists(file)) File.Replace(part, file, null, true); else File.Move(part, file); return; }
            catch (IOException) { if (i >= 20) throw; System.Threading.Thread.Sleep(15); } // 别的程序(杀毒、同步盘)正看着它
            catch (UnauthorizedAccessException) { if (i >= 20) throw; System.Threading.Thread.Sleep(15); }
        }
    }
    public static void WriteWhole(string file, string text) { WriteWhole(file, Utf8.GetBytes(text)); }
    /// <summary>修改时间,毫秒</summary>
    public static double TimeOf(FileInfo f) { return (f.LastWriteTimeUtc - Epoch).Ticks / 10000.0; }
    public static bool IsFile(string file) { return !string.IsNullOrEmpty(file) && File.Exists(file); }
    public static string FullPath(string path) { return Path.GetFullPath(path).TrimEnd('\\'); }
    public static IEnumerable<string> Names(string dir)
    {
        try { return Directory.EnumerateFileSystemEntries(Far(dir)).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToList(); } catch { return new string[0]; }
    }
    public static void DropFile(string file) { try { File.Delete(file); } catch { } }
    public static bool DropDir(string dir, int tries = 1)
    {
        for (int i = 0; i < tries; i++)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); return true; }
            catch { if (i + 1 < tries) System.Threading.Thread.Sleep(200); }
        }
        return !Directory.Exists(dir);
    }

    // ---------- 指纹 ----------
    public static string Hex(byte[] data) { return string.Concat(data.Select(b => b.ToString("x2"))); }
    public static string Sha256(byte[] data) { using (var h = SHA256.Create()) return Hex(h.ComputeHash(data)); }
    public static string ShortHash(string text) { return Cut(Sha256(Utf8.GetBytes(text ?? "")), 12); }
    public static string RandomHex(int bytes)
    {
        var data = new byte[bytes];
        using (var r = RandomNumberGenerator.Create()) r.GetBytes(data);
        return Hex(data);
    }

    // ---------- 环境 ----------
    public static string Env(string name) { return Environment.GetEnvironmentVariable(name) ?? ""; }

    /// <summary>截图用:邮箱和 Key 尾号整个打码</summary>
    public static string MaskId(string text) { return string.IsNullOrEmpty(text) ? "" : text.StartsWith("Key ") ? "Key ••••" : "••••••"; }
}
