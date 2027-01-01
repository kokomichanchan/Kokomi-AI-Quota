// 会话记录有几 GB,多数行用不上:按字节找标记、只取要的那几项,不整行解析
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

/// <summary>一段字节里的一截</summary>
internal struct Piece
{
    public byte[] Data;
    public int From, To;
    public Piece(byte[] data, int from, int to) { Data = data; From = from; To = to; }
    public int Length { get { return To - From; } }
    public string Text { get { return Encoding.UTF8.GetString(Data, From, To - From); } }
    public object Json { get { return global::Json.TryRead(Text); } }
}

/// <summary>要找的一串字节(Horspool:从尾巴比起,对不上就跳一大步)</summary>
internal sealed class Mark
{
    private readonly byte[] word;
    private readonly int[] skip = new int[256];
    public Mark(string text)
    {
        word = Encoding.UTF8.GetBytes(text);
        for (int i = 0; i < 256; i++) skip[i] = word.Length;
        for (int i = 0; i < word.Length - 1; i++) skip[word[i]] = word.Length - 1 - i;
    }
    public int Length { get { return word.Length; } }
    public unsafe bool In(byte[] data, int from, int to)
    {
        int last = word.Length - 1;
        fixed (byte* d = data, w = word) fixed (int* s = skip)
            for (int at = from + last; at < to;)
            {
                byte c = d[at];
                if (c == w[last])
                {
                    int i = last - 1, j = at - 1;
                    while (i >= 0 && d[j] == w[i]) { i--; j--; }
                    if (i < 0) return true;
                }
                at += s[c];
            }
        return false;
    }
    public bool In(Piece p) { return In(p.Data, p.From, p.To); }
    public bool Starts(Piece p)
    {
        if (p.Length < word.Length) return false;
        for (int i = 0; i < word.Length; i++) if (p.Data[p.From + i] != word[i]) return false;
        return true;
    }
}

internal static class Lines
{
    [DllImport("msvcrt", CallingConvention = CallingConvention.Cdecl)] private static extern unsafe byte* memchr(byte* from, int what, IntPtr length);
    /// <summary>下一个某字节在哪;没有返回 -1</summary>
    public static unsafe int Next(byte[] data, byte what, int from, int to)
    {
        if (from >= to) return -1;
        fixed (byte* d = data) { byte* at = memchr(d + from, what, (IntPtr)(to - from)); return at == null ? -1 : (int)(at - d); }
    }

    /// <summary>跳过一个字符串。at 在开头的引号上;返回结尾引号的后面,没写完返回 -1</summary>
    private static unsafe int SkipString(byte* d, int at, int to)
    {
        for (at++; at < to; at++)
        {
            byte c = d[at];
            if (c == '"') return at + 1;
            if (c == '\\') at++;
        }
        return -1;
    }

    /// <summary>取一个 JSON 对象最外层的几项,放进 found(没有的 Data 是 null)。这一行不完整返回 false</summary>
    public static unsafe bool Top(Piece p, byte[][] keys, Piece[] found)
    {
        for (int i = 0; i < found.Length; i++) found[i] = new Piece();
        fixed (byte* d = p.Data)
        {
            int at = p.From, to = p.To;
            while (at < to && d[at] <= 32) at++;
            if (at >= to || d[at] != '{') return false;
            at++;
            for (; ; )
            {
                while (at < to && (d[at] <= 32 || d[at] == ',')) at++;
                if (at >= to) return false;
                if (d[at] == '}') return true;
                if (d[at] != '"') return false;
                int name = at + 1;
                at = SkipString(d, at, to);
                if (at < 0) return false;
                int nameEnd = at - 1, which = -1;
                for (int k = 0; k < keys.Length && which < 0; k++)
                {
                    byte[] key = keys[k];
                    if (key.Length != nameEnd - name) continue;
                    int i = 0;
                    while (i < key.Length && d[name + i] == key[i]) i++;
                    if (i == key.Length) which = k;
                }
                while (at < to && (d[at] <= 32 || d[at] == ':')) at++;
                int start = at;
                if (at >= to) return false;
                if (d[at] == '"') { at = SkipString(d, at, to); if (at < 0) return false; }
                else if (d[at] == '{' || d[at] == '[')
                {
                    int depth = 0;
                    for (; ; )
                    {
                        if (at >= to) return false;
                        byte c = d[at];
                        if (c == '"') { at = SkipString(d, at, to); if (at < 0) return false; continue; }
                        at++;
                        if (c == '{' || c == '[') depth++;
                        else if ((c == '}' || c == ']') && --depth == 0) break;
                    }
                }
                else while (at < to && d[at] != ',' && d[at] != '}' && d[at] > 32) at++;
                if (which >= 0) found[which] = new Piece(p.Data, start, at);
            }
        }
    }

    private static FileStream Open(string file) { return new FileStream(Kit.Far(file), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan); }

    /// <summary>从 offset 起逐行读,返回最后一个完整行之后的字节位置</summary>
    public static long Read(string file, long offset, Action<Piece> onLine)
    {
        using (FileStream f = Open(file))
        {
            f.Seek(offset, SeekOrigin.Begin);
            var data = new byte[1 << 20];
            int have = 0, seen = 0; // 缓冲里有多少;其中多少已经找过换行
            long consumed = offset;
            for (; ; )
            {
                if (have == data.Length) Array.Resize(ref data, data.Length * 2); // 一行比缓冲还长
                int got = f.Read(data, have, data.Length - have);
                if (got <= 0) return consumed;
                have += got;
                int start = 0;
                for (int nl; (nl = Next(data, 10, Math.Max(start, seen), have)) >= 0; start = nl + 1)
                {
                    onLine(new Piece(data, start, nl));
                    consumed += nl + 1 - start;
                    seen = 0;
                }
                if (start > 0) Buffer.BlockCopy(data, start, data, 0, have - start);
                have -= start;
                seen = have;
            }
        }
    }

    public static IEnumerable<Piece> Of(byte[] data)
    {
        for (int start = 0, nl; start < data.Length; start = nl + 1)
        {
            nl = Next(data, 10, start, data.Length);
            if (nl < 0) nl = data.Length;
            yield return new Piece(data, start, nl);
        }
    }
}
