// JSON:读、写,和两种容器。对象保持写进去的先后,配置和接口的样子才不会变
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

/// <summary>JSON 对象。没有的键读出来是 null</summary>
internal sealed class JObj : IEnumerable<KeyValuePair<string, object>>
{
    private readonly Dictionary<string, int> at = new Dictionary<string, int>(StringComparer.Ordinal);
    private readonly List<KeyValuePair<string, object>> list = new List<KeyValuePair<string, object>>();
    public int Count { get { return list.Count; } }
    public IEnumerable<string> Keys { get { return list.Select(p => p.Key); } }
    public IEnumerable<object> Values { get { return list.Select(p => p.Value); } }
    public bool Has(string key) { return at.ContainsKey(key); }
    public object this[string key]
    {
        get { int i; return at.TryGetValue(key, out i) ? list[i].Value : null; }
        set
        {
            int i;
            if (at.TryGetValue(key, out i)) list[i] = new KeyValuePair<string, object>(key, value);
            else { at[key] = list.Count; list.Add(new KeyValuePair<string, object>(key, value)); }
        }
    }
    public void Remove(string key)
    {
        int i;
        if (!at.TryGetValue(key, out i)) return;
        list.RemoveAt(i);
        at.Remove(key);
        for (; i < list.Count; i++) at[list[i].Key] = i;
    }
    /// <summary>把另一个对象的内容盖上来</summary>
    public JObj Put(JObj other)
    {
        if (other != null) foreach (var p in other) this[p.Key] = p.Value;
        return this;
    }
    public JObj Put(string key, object value) { this[key] = value; return this; }
    /// <summary>浅拷贝</summary>
    public JObj Copy() { return new JObj().Put(this); }
    public IEnumerator<KeyValuePair<string, object>> GetEnumerator() { return list.ToList().GetEnumerator(); }
    IEnumerator IEnumerable.GetEnumerator() { return GetEnumerator(); }
}

internal sealed class JArr : List<object>
{
    public JArr() { }
    public JArr(IEnumerable items) { foreach (object o in items) Add(o); }
}

internal static class Json
{
    // ---------- 写 ----------
    public static string Write(object value, int indent = 0)
    {
        var sb = new StringBuilder();
        Put(sb, value, indent, 0);
        return sb.ToString();
    }

    private static void Line(StringBuilder sb, int indent, int depth) { if (indent > 0) sb.Append('\n').Append(' ', indent * depth); }

    private static void Put(StringBuilder sb, object v, int indent, int depth)
    {
        if (v == null) { sb.Append("null"); return; }
        var s = v as string;
        if (s != null) { Quote(sb, s); return; }
        if (v is bool) { sb.Append((bool)v ? "true" : "false"); return; }
        var o = v as JObj;
        if (o != null)
        {
            if (o.Count == 0) { sb.Append("{}"); return; }
            sb.Append('{');
            bool first = true;
            foreach (var p in o)
            {
                if (!first) sb.Append(',');
                first = false;
                Line(sb, indent, depth + 1);
                Quote(sb, p.Key);
                sb.Append(indent > 0 ? ": " : ":");
                Put(sb, p.Value, indent, depth + 1);
            }
            Line(sb, indent, depth);
            sb.Append('}');
            return;
        }
        var list = v as IEnumerable;
        if (list != null)
        {
            sb.Append('[');
            bool first = true;
            foreach (object item in list)
            {
                if (!first) sb.Append(',');
                first = false;
                Line(sb, indent, depth + 1);
                Put(sb, item, indent, depth + 1);
            }
            if (!first) Line(sb, indent, depth);
            sb.Append(']');
            return;
        }
        sb.Append(Number(Convert.ToDouble(v, CultureInfo.InvariantCulture)));
    }

    /// <summary>数字写成最短的、读回来一样的样子</summary>
    public static string Number(double d)
    {
        if (double.IsNaN(d) || double.IsInfinity(d)) return "null";
        if (d == Math.Floor(d) && Math.Abs(d) < 9e18) return ((long)d).ToString(CultureInfo.InvariantCulture);
        foreach (string format in new[] { "G15", "G16" })
        {
            string text = d.ToString(format, CultureInfo.InvariantCulture);
            if (double.Parse(text, CultureInfo.InvariantCulture) == d) return text;
        }
        return d.ToString("G17", CultureInfo.InvariantCulture);
    }

    private static void Quote(StringBuilder sb, string s)
    {
        sb.Append('"');
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    bool alone = char.IsHighSurrogate(c) ? i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1]) : char.IsLowSurrogate(c) && (i == 0 || !char.IsHighSurrogate(s[i - 1]));
                    if (c < ' ' || alone) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    // ---------- 读 ----------
    /// <summary>读不了就抛 FormatException</summary>
    public static object Read(string text) { return new Reader(text).All(); }
    public static object TryRead(string text) { try { return text == null ? null : Read(text); } catch (FormatException) { return null; } }

    private struct Reader
    {
        private readonly string s;
        private int i;
        public Reader(string text) { s = text; i = 0; }
        private FormatException Bad() { return new FormatException("不是 JSON(第 " + i + " 个字)"); }
        private void Space() { while (i < s.Length && (s[i] == ' ' || s[i] == '\n' || s[i] == '\r' || s[i] == '\t')) i++; }

        public object All()
        {
            Space();
            object v = Value(0);
            Space();
            if (i < s.Length) throw Bad();
            return v;
        }

        private object Value(int depth)
        {
            if (i >= s.Length || depth > 400) throw Bad();
            switch (s[i])
            {
                case '{':
                    {
                        var o = new JObj();
                        i++; Space();
                        if (i < s.Length && s[i] == '}') { i++; return o; }
                        for (;;)
                        {
                            Space();
                            if (i >= s.Length || s[i] != '"') throw Bad();
                            string key = Text();
                            Space();
                            if (i >= s.Length || s[i++] != ':') throw Bad();
                            Space();
                            o[key] = Value(depth + 1);
                            Space();
                            if (i >= s.Length) throw Bad();
                            char c = s[i++];
                            if (c == '}') return o;
                            if (c != ',') throw Bad();
                        }
                    }
                case '[':
                    {
                        var a = new JArr();
                        i++; Space();
                        if (i < s.Length && s[i] == ']') { i++; return a; }
                        for (;;)
                        {
                            Space();
                            a.Add(Value(depth + 1));
                            Space();
                            if (i >= s.Length) throw Bad();
                            char c = s[i++];
                            if (c == ']') return a;
                            if (c != ',') throw Bad();
                        }
                    }
                case '"': return Text();
                case 't': Word("true"); return true;
                case 'f': Word("false"); return false;
                case 'n': Word("null"); return null;
                default: return Figure();
            }
        }

        private void Word(string word)
        {
            if (string.CompareOrdinal(s, i, word, 0, word.Length) != 0) throw Bad();
            i += word.Length;
        }

        private object Figure()
        {
            int from = i;
            if (s[i] == '-') i++;
            int digits = i;
            while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++;
            if (i == digits || (s[digits] == '0' && i > digits + 1)) throw Bad();
            bool whole = true;
            if (i < s.Length && s[i] == '.')
            {
                whole = false;
                int dot = ++i;
                while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++;
                if (i == dot) throw Bad();
            }
            if (i < s.Length && (s[i] == 'e' || s[i] == 'E'))
            {
                whole = false;
                i++;
                if (i < s.Length && (s[i] == '+' || s[i] == '-')) i++;
                int e = i;
                while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++;
                if (i == e) throw Bad();
            }
            if (whole && i - digits <= 15)
            {
                long n = 0;
                for (int k = digits; k < i; k++) n = n * 10 + (s[k] - '0');
                return (double)(digits > from ? -n : n);
            }
            try { return double.Parse(s.Substring(from, i - from), NumberStyles.Float, CultureInfo.InvariantCulture); }
            catch (OverflowException) { return s[from] == '-' ? double.NegativeInfinity : double.PositiveInfinity; }
        }

        private string Text()
        {
            int from = ++i;
            while (i < s.Length && s[i] != '"' && s[i] != '\\' && s[i] >= ' ') i++;
            if (i >= s.Length) throw Bad();
            if (s[i] == '"') return s.Substring(from, i++ - from);
            var sb = new StringBuilder(s, from, i - from, Math.Max(16, (i - from) * 2));
            for (;;)
            {
                if (i >= s.Length) throw Bad();
                char c = s[i++];
                if (c == '"') return sb.ToString();
                if (c < ' ') throw Bad();
                if (c != '\\')
                {
                    int run = i - 1;
                    while (i < s.Length && s[i] != '"' && s[i] != '\\' && s[i] >= ' ') i++;
                    sb.Append(s, run, i - run);
                    continue;
                }
                if (i >= s.Length) throw Bad();
                c = s[i++];
                switch (c)
                {
                    case 'n': sb.Append('\n'); break;
                    case 't': sb.Append('\t'); break;
                    case 'r': sb.Append('\r'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case '"': case '\\': case '/': sb.Append(c); break;
                    case 'u':
                        int code;
                        if (i + 4 > s.Length || !int.TryParse(s.Substring(i, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out code)) throw Bad();
                        sb.Append((char)code);
                        i += 4;
                        break;
                    default: throw Bad();
                }
            }
        }
    }
}
