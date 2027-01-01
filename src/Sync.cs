// 多台电脑合并:每台把自己的用量(只有数字、模型名、项目名,没有对话内容)写进同一个文件夹,再读别的电脑写的
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

internal sealed class Sync : Kit
{
    private const string Suffix = ".aiq-usage.jsonl.gz", AppName = "koukoumi-ai-quota";
    private static readonly string[] Columns = { "key", "source", "ts", "model", "project", "session", "input", "cache_write", "cache_write_1h", "cache_read", "output", "reasoning", "fast", "ms", "ttft" };

    public static void Run(Db db, string dir, string id, string name)
    {
        const string setFile = "INSERT INTO files VALUES(?,?,?,0,?) ON CONFLICT(path) DO UPDATE SET size=excluded.size, mtime=excluded.mtime, state=excluded.state", getFile = "SELECT size, mtime, state FROM files WHERE path=?";
        string failed = "";
        // 读别人的
        foreach (string entry in Names(dir))
        {
            if (!entry.EndsWith(Suffix) || entry == id + Suffix) continue;
            string file = Path.Combine(dir, entry);
            try
            {
                var info = new FileInfo(file);
                double size = info.Length, mtime = Round(TimeOf(info));
                JObj prev = db.One(getFile, "sync:in:" + file);
                if (prev != null && N(prev, "size") == size && N(prev, "mtime") == mtime) continue;
                using (var reader = new StreamReader(new GZipStream(new MemoryStream(ReadBytes(file)), CompressionMode.Decompress), Utf8))
                {
                    JObj head = Json.Read(reader.ReadLine() ?? "") as JObj;
                    if (S(head, "app") != AppName || N(head, "format") != 1 || S(head, "id") == id) continue;
                    string machine = Cut(S(head, "name") != "" ? S(head, "name") : S(head, "id"), 60);
                    db.Together(delegate
                    {
                        for (string line; (line = reader.ReadLine()) != null;)
                        {
                            if (line == "") continue;
                            JArr r = (JArr)Json.Read(line);
                            db.Run(Store.UsageUpsert, new object[] { S(r, 0), S(r, 1), "", N(r, 2), S(r, 3), S(r, 4), S(r, 5) }.Concat(Enumerable.Range(6, 9).Select(i => (object)N(r, i))).Concat(new object[] { machine }).ToArray());
                        }
                        db.Run(setFile, "sync:in:" + file, size, mtime, machine);
                    });
                }
            }
            catch (Exception e) { if (failed == "") failed = entry + ": " + e.Message; }
        }

        // 写自己的,内容没变就不重写
        string mine = Path.Combine(dir, id + Suffix);
        JObj s = db.One("SELECT count(*) c, coalesce(max(ts),0) t, total(input+cache_write+cache_read+output) v, total(ms+ttft) m FROM usage WHERE machine=''");
        string signature = string.Join("|", name, S(s, "c"), S(s, "t"), S(s, "v"), S(s, "m"));
        if (S(db.One(getFile, "sync:out:" + mine), "state") != signature || !File.Exists(mine))
        {
            var packed = new MemoryStream();
            using (var writer = new StreamWriter(new GZipStream(packed, CompressionMode.Compress), Utf8))
            {
                writer.Write(Json.Write(O("app", AppName, "format", 1, "id", id, "name", name)));
                db.Prepare("SELECT " + string.Join(",", Columns) + " FROM usage WHERE machine='' ORDER BY ts").Scan(row => writer.Write("\n" + Json.Write(new JArr(Columns.Select((c, i) => i == 2 || i > 5 ? (object)row.D(i) : row.T(i))))));
            }
            WriteWhole(mine, packed.ToArray());
            db.Run(setFile, "sync:out:" + mine, 0, 0, signature);
        }
        if (failed != "") throw new Trouble("有同步文件读不了:" + failed);
    }

    /// <summary>换了或清空同步文件夹:去掉从旧文件夹读来的记录</summary>
    public static void Forget(Db db) { db.Exec("DELETE FROM usage WHERE machine<>''; DELETE FROM files WHERE path LIKE 'sync:%'"); }
}
