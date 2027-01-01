// 解开 Zstandard(Codex 和 dsh 把旧记录压成这种格式,.NET 自带的库不认)。照 RFC 8878 写的,只解压,不支持字典
using System;
using System.IO;

internal static class Zstd
{
    private static InvalidDataException Bad() { return new InvalidDataException("压缩文件坏了"); }

    public static byte[] Unpack(byte[] src)
    {
        var d = new Decoder(src);
        try { return d.All(); } catch (IndexOutOfRangeException) { throw Bad(); } catch (ArgumentException) { throw Bad(); }
    }
    /// <summary>一边解一边把每一行交出去,内存里只留解压要回头看的那一段。onLine 返回 false 就不用再解了</summary>
    public static void Lines(byte[] src, Func<Piece, bool> onLine)
    {
        var d = new Decoder(src) { OnLine = onLine };
        try { d.All(); } catch (IndexOutOfRangeException) { throw Bad(); }
    }

    private static int High(uint v) { int n = -1; while (v != 0) { n++; v >>= 1; } return n; }

    /// <summary>倒着读的比特流:从最后一个字节的最高位 1 下面开始</summary>
    private struct Back
    {
        private readonly byte[] s;
        private readonly int start, end;
        public int Left; // 还剩多少比特;读过头了是负数
        public Back(byte[] src, int from, int to)
        {
            s = src; start = from; end = to;
            if (to <= from || src[to - 1] == 0) throw Bad();
            Left = (to - from) * 8 - 8 + High(src[to - 1]);
        }
        /// <summary>看接下来的 n 个比特(n ≤ 32),不够的补 0</summary>
        public uint Peek(int n)
        {
            if (n == 0) return 0;
            int at = Left - n;
            int shift = 0;
            if (at < 0) { shift = -at; if (shift >= n) return 0; at = 0; }
            int i = start + (at >> 3);
            ulong v;
            if (i + 8 <= end) v = BitConverter.ToUInt64(s, i);
            else { v = 0; for (int k = 0; i + k < end; k++) v |= (ulong)s[i + k] << (8 * k); }
            v >>= at & 7;
            return (uint)((v & ((1UL << (n - shift)) - 1)) << shift);
        }
        public uint Read(int n) { uint v = Peek(n); Left -= n; return v; }
    }

    private sealed class Fse
    {
        public int Log;
        public byte[] Symbol, Bits;
        public ushort[] Base;
        public Fse(byte only) { Symbol = new[] { only }; Bits = new byte[1]; Base = new ushort[1]; }
        public Fse(short[] counts, int used, int log)
        {
            Log = log;
            int size = 1 << log, high = size;
            Symbol = new byte[size]; Bits = new byte[size]; Base = new ushort[size];
            var next = new int[used];
            for (int s = 0; s < used; s++) if (counts[s] == -1) { Symbol[--high] = (byte)s; next[s] = 1; }
            int step = (size >> 1) + (size >> 3) + 3, mask = size - 1, at = 0;
            for (int s = 0; s < used; s++)
            {
                if (counts[s] <= 0) continue;
                next[s] = counts[s];
                for (int i = 0; i < counts[s]; i++)
                {
                    Symbol[at] = (byte)s;
                    do at = (at + step) & mask; while (at >= high);
                }
            }
            if (at != 0) throw Bad();
            for (int i = 0; i < size; i++)
            {
                int n = next[Symbol[i]]++;
                int bits = log - High((uint)n);
                Bits[i] = (byte)bits;
                Base[i] = (ushort)((n << bits) - size);
            }
        }
    }

    private static readonly short[] LlDefault = { 4, 3, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 1, 1, 1, 2, 2, 2, 2, 2, 2, 2, 2, 2, 3, 2, 1, 1, 1, 1, 1, -1, -1, -1, -1 };
    private static readonly short[] OfDefault = { 1, 1, 1, 1, 1, 1, 2, 2, 2, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, -1, -1, -1, -1, -1 };
    private static readonly short[] MlDefault = { 1, 4, 3, 2, 2, 2, 2, 2, 2, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, -1, -1, -1, -1, -1, -1, -1 };
    private static readonly int[] LlBase = { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 18, 20, 22, 24, 28, 32, 40, 48, 64, 128, 256, 512, 1024, 2048, 4096, 8192, 16384, 32768, 65536 };
    private static readonly byte[] LlBits = { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 3, 3, 4, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 };
    private static readonly int[] MlBase = { 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35, 37, 39, 41, 43, 47, 51, 59, 67, 83, 99, 131, 259, 515, 1027, 2051, 4099, 8195, 16387, 32771, 65539 };
    private static readonly byte[] MlBits = { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 3, 3, 4, 4, 5, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 };

    private sealed class Decoder
    {
        private readonly byte[] s;
        private int i; // 读到哪里
        private byte[] o = new byte[1 << 16];
        private int n; // 写了多少
        private int frame; // 这一帧从哪里开始
        private byte[] lit = new byte[1 << 17];
        private int lits;
        private byte[] hufSymbol, hufBits;
        private int hufLog;
        private Fse ll, of, ml;
        private int rep0, rep1, rep2;

        public Decoder(byte[] src) { s = src; }

        public Func<Piece, bool> OnLine;
        private int window, line, seen; // 最多回头看多远;没交出去的这一行从哪里开始;找换行找到哪里了
        private bool stop;
        /// <summary>把已经完整的行交出去,再腾掉用不着的</summary>
        private void Hand(bool end)
        {
            for (int nl; !stop && (nl = global::Lines.Next(o, 10, Math.Max(line, seen), n)) >= 0; line = nl + 1) if (!OnLine(new Piece(o, line, nl))) stop = true;
            seen = n;
            if (end) { if (!stop && line < n) OnLine(new Piece(o, line, n)); return; }
            int keep = Math.Min(line, n - window);
            if (keep < Math.Max(window, 1 << 22)) return;
            Buffer.BlockCopy(o, keep, o, 0, n - keep);
            n -= keep; line -= keep; seen -= keep; frame -= keep;
        }

        private void Room(int more)
        {
            if (n + more <= o.Length) return;
            long size = Math.Max((long)o.Length * 2, n + (long)more);
            Array.Resize(ref o, (int)Math.Min(size, 0x7FFFFFC7));
        }

        public byte[] All()
        {
            while (i < s.Length && !stop)
            {
                uint magic = BitConverter.ToUInt32(s, i);
                i += 4;
                if ((magic & 0xFFFFFFF0) == 0x184D2A50) i += 4 + BitConverter.ToInt32(s, i); // 可以跳过的一段
                else if (magic == 0xFD2FB528) Frame();
                else throw Bad();
            }
            if (OnLine != null) { Hand(true); return null; }
            Array.Resize(ref o, n);
            return o;
        }

        private void Frame()
        {
            int flags = s[i++];
            bool single = (flags & 32) != 0;
            window = int.MaxValue;
            if (!single) { int w = s[i++]; long most = (1L << 10 + (w >> 3)) * (8 + (w & 7)) >> 3; if (most < 1 << 30) window = (int)most; }
            int dict = flags & 3;
            for (int k = 0; k < (dict == 3 ? 4 : dict); k++) if (s[i++] != 0) throw new InvalidDataException("压缩时用了字典,解不开");
            int sizeBytes = new[] { single ? 1 : 0, 2, 4, 8 }[flags >> 6];
            if (sizeBytes > 0)
            {
                ulong size = 0;
                for (int k = 0; k < sizeBytes; k++) size |= (ulong)s[i++] << (8 * k);
                if (sizeBytes == 2) size += 256;
                if (size < 0x7FFFFFC7 && (OnLine == null || single)) Room((int)size);
            }
            frame = n;
            rep0 = 1; rep1 = 4; rep2 = 8;
            ll = of = ml = null; hufSymbol = null;
            for (bool last = false; !last && !stop;)
            {
                int head = s[i] | s[i + 1] << 8 | s[i + 2] << 16;
                i += 3;
                last = (head & 1) != 0;
                int type = head >> 1 & 3, size = head >> 3;
                if (type == 0) { Room(size); Buffer.BlockCopy(s, i, o, n, size); n += size; i += size; }
                else if (type == 1) { Room(size); byte b = s[i++]; for (int k = 0; k < size; k++) o[n++] = b; }
                else if (type == 2) { Block(i, i + size); i += size; }
                else throw Bad();
                if (OnLine != null) Hand(false);
            }
            if ((flags & 4) != 0) i += 4; // 校验码
        }

        private void Block(int p, int end)
        {
            p = Literals(p);
            int count = s[p++];
            if (count == 0) { Room(lits); Buffer.BlockCopy(lit, 0, o, n, lits); n += lits; return; }
            if (count == 255) { count = s[p] + (s[p + 1] << 8) + 0x7F00; p += 2; }
            else if (count >= 128) count = (count - 128 << 8) + s[p++];
            int modes = s[p++];
            ll = Table(modes >> 6, ref p, ll, LlDefault, 6, 9, 35);
            of = Table(modes >> 4 & 3, ref p, of, OfDefault, 5, 8, 31);
            ml = Table(modes >> 2 & 3, ref p, ml, MlDefault, 6, 9, 52);
            var bits = new Back(s, p, end);
            uint a = bits.Read(ll.Log), b = bits.Read(of.Log), c = bits.Read(ml.Log);
            int from = 0;
            for (int k = 0; k < count; k++)
            {
                int code = of.Symbol[b], lc = ll.Symbol[a], mc = ml.Symbol[c];
                long value = (1L << code) + bits.Read(code);
                int match = MlBase[mc] + (int)bits.Read(MlBits[mc]);
                int run = LlBase[lc] + (int)bits.Read(LlBits[lc]);
                if (k + 1 < count)
                {
                    a = ll.Base[a] + bits.Read(ll.Bits[a]);
                    c = ml.Base[c] + bits.Read(ml.Bits[c]);
                    b = of.Base[b] + bits.Read(of.Bits[b]);
                }
                int offset;
                if (value > 3) { offset = checked((int)(value - 3)); rep2 = rep1; rep1 = rep0; rep0 = offset; }
                else
                {
                    int which = (int)value - 1 + (run == 0 ? 1 : 0);
                    offset = which == 0 ? rep0 : which == 1 ? rep1 : which == 2 ? rep2 : rep0 - 1;
                    if (which > 0) { if (which > 1) rep2 = rep1; rep1 = rep0; rep0 = offset; }
                }
                if (run > lits - from) throw Bad();
                Room(run + match);
                Buffer.BlockCopy(lit, from, o, n, run);
                from += run; n += run;
                if (offset <= 0 || offset > n - frame) throw Bad();
                if (offset >= match) Buffer.BlockCopy(o, n - offset, o, n, match);
                else for (int j = 0; j < match; j++) o[n + j] = o[n + j - offset];
                n += match;
            }
            if (bits.Left != 0) throw Bad();
            Room(lits - from);
            Buffer.BlockCopy(lit, from, o, n, lits - from);
            n += lits - from;
        }

        private Fse Table(int mode, ref int p, Fse previous, short[] usual, int usualLog, int most, int top)
        {
            if (mode == 0) return new Fse(usual, usual.Length, usualLog);
            if (mode == 1) { if (s[p] > top) throw Bad(); return new Fse(s[p++]); }
            if (mode == 3) { if (previous == null) throw Bad(); return previous; }
            return ReadFse(ref p, most, top);
        }

        private Fse ReadFse(ref int p, int most, int top)
        {
            long at = (long)p * 8;
            int log = (int)Bits(ref at, 4) + 5;
            if (log > most) throw Bad();
            var counts = new short[256];
            int left = 1 << log, used = 0;
            while (left > 0 && used <= top)
            {
                int width = High((uint)left + 1) + 1;
                int v = (int)Bits(ref at, width), low = (1 << width - 1) - 1, edge = (1 << width) - 1 - (left + 1);
                if ((v & low) < edge) { at--; v &= low; }
                else if (v > low) v -= edge;
                int count = v - 1;
                left -= Math.Abs(count);
                counts[used++] = (short)count;
                if (count == 0) for (int skip = 3; skip == 3;) { skip = (int)Bits(ref at, 2); used += skip; }
            }
            if (left != 0 || used > top + 1) throw Bad();
            p = (int)(at + 7 >> 3);
            return new Fse(counts, used, log);
        }
        private uint Bits(ref long at, int width)
        {
            int k = (int)(at >> 3);
            uint v = 0;
            for (int j = 0; j < 4 && k + j < s.Length; j++) v |= (uint)s[k + j] << (8 * j);
            v = v >> (int)(at & 7) & (1u << width) - 1;
            at += width;
            return v;
        }

        /// <summary>这一块里照抄的那些字节,解到 lit 里。返回后面从哪里接着读</summary>
        private int Literals(int p)
        {
            int kind = s[p] & 3, form = s[p] >> 2 & 3;
            if (kind < 2)
            {
                if ((form & 1) == 0) { lits = s[p] >> 3; p++; }
                else if (form == 1) { lits = (s[p] | s[p + 1] << 8) >> 4; p += 2; }
                else { lits = (s[p] | s[p + 1] << 8 | s[p + 2] << 16) >> 4; p += 3; }
                if (lits > lit.Length) throw Bad();
                if (kind == 0) { Buffer.BlockCopy(s, p, lit, 0, lits); return p + lits; }
                for (int k = 0; k < lits; k++) lit[k] = s[p];
                return p + 1;
            }
            int head = form < 2 ? 3 : form + 2, width = form < 2 ? 10 : form == 2 ? 14 : 18;
            ulong bits = 0;
            for (int k = 0; k < head; k++) bits |= (ulong)s[p + k] << (8 * k);
            lits = (int)(bits >> 4 & (1UL << width) - 1);
            int size = (int)(bits >> 4 + width & (1UL << width) - 1);
            p += head;
            int end = p + size;
            if (lits > lit.Length) throw Bad();
            if (kind == 2) p = Huffman(p);
            else if (hufSymbol == null) throw Bad();
            if (form == 0) Stream(p, end, 0, lits);
            else
            {
                int each = (lits + 3) / 4, at = p + 6;
                for (int k = 0; k < 4; k++)
                {
                    int to = k == 3 ? end : at + (s[p + k * 2] | s[p + k * 2 + 1] << 8);
                    if (to > end) throw Bad();
                    Stream(at, to, each * k, k == 3 ? lits - each * 3 : each);
                    at = to;
                }
            }
            return end;
        }

        private void Stream(int from, int to, int at, int count)
        {
            if (count < 0) throw Bad();
            var bits = new Back(s, from, to);
            for (int k = 0; k < count; k++)
            {
                uint code = bits.Peek(hufLog);
                lit[at + k] = hufSymbol[code];
                bits.Left -= hufBits[code];
            }
            if (bits.Left != 0) throw Bad();
        }

        private int Huffman(int p)
        {
            var weights = new byte[256];
            int used = 0, head = s[p++];
            if (head >= 128)
            {
                used = head - 127;
                for (int k = 0; k < used; k++) weights[k] = (byte)((k & 1) == 0 ? s[p + k / 2] >> 4 : s[p + k / 2] & 15);
                p += (used + 1) / 2;
            }
            else
            {
                int end = p + head;
                Fse t = ReadFse(ref p, 6, 255);
                var bits = new Back(s, p, end);
                uint a = bits.Read(t.Log), b = bits.Read(t.Log);
                for (;;)
                {
                    if (used > 253) throw Bad();
                    weights[used++] = t.Symbol[a];
                    a = t.Base[a] + bits.Read(t.Bits[a]);
                    if (bits.Left < 0) { weights[used++] = t.Symbol[b]; break; }
                    weights[used++] = t.Symbol[b];
                    b = t.Base[b] + bits.Read(t.Bits[b]);
                    if (bits.Left < 0) { weights[used++] = t.Symbol[a]; break; }
                }
                p = end;
            }
            int sum = 0;
            for (int k = 0; k < used; k++) if (weights[k] > 0) sum += 1 << weights[k] - 1;
            if (sum == 0) throw Bad();
            hufLog = High((uint)sum) + 1;
            int rest = (1 << hufLog) - sum;
            if (hufLog > 12 || (rest & rest - 1) != 0) throw Bad();
            weights[used++] = (byte)(High((uint)rest) + 1);
            hufSymbol = new byte[1 << hufLog];
            hufBits = new byte[1 << hufLog];
            int at = 0;
            for (int w = 1; w <= hufLog; w++)
                for (int k = 0; k < used; k++)
                {
                    if (weights[k] != w) continue;
                    for (int j = 0; j < 1 << w - 1; j++) { hufSymbol[at] = (byte)k; hufBits[at++] = (byte)(hufLog + 1 - w); }
                }
            return p;
        }
    }
}
