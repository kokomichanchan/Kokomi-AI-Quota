// 接力:先把另一个后台进程叫起来候着,它准备好了这边才让位。更新(Swap)和重启(Api)都用它。
// 两头用它的标准输入输出说话:新的写一行 ready;旧的回一行 JSON { port, widget, after };新的再写一行 got 表示收到了。
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal sealed class Relay : Kit
{
    public Child Child;
    private StreamReader said;

    /// <summary>启动一个后台进程,等它说准备好了。程序坏了在这一步就会露馅,正在跑的那个不受影响</summary>
    public static Relay Launch(string exe, string dir)
    {
        var env = Environment.GetEnvironmentVariables().Cast<DictionaryEntry>().GroupBy(e => (string)e.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => (string)g.First().Value, StringComparer.OrdinalIgnoreCase);
        env["AIQ_HANDOVER"] = "1";
        var relay = new Relay { Child = Child.Start(exe, Child.Quote(exe), env, dir, hidden: true, input: true, output: true) };
        relay.said = new StreamReader(relay.Child.Out, Utf8);
        return relay;
    }
    public async Task Ready()
    {
        Task<string> line = said.ReadLineAsync();
        if (await Task.WhenAny(line, Child.Exit, Loop.Sleep(30e3)) == line && line.Result == "ready") return;
        if (await Loop.Within(Child.Exit, 1000)) throw new Trouble("一启动就退出了(" + Child.Exit.Result + ")");
        throw new Trouble("启动太慢");
    }
    /// <summary>放行:把端口和悬浮窗交给它,等它说收到</summary>
    public async Task Go(JObj given)
    {
        byte[] line = Utf8.GetBytes(Json.Write(given) + "\n");
        await Child.In.WriteAsync(line, 0, line.Length);
        await Child.In.FlushAsync();
        await Loop.Within(said.ReadLineAsync(), 3000);
    }

    /// <summary>被叫起来的这一头:候着,等对方把端口和悬浮窗交过来。不是接力启动的就返回 null</summary>
    public static JObj TakeOver()
    {
        if (Env("AIQ_HANDOVER") == "") return null;
        Environment.SetEnvironmentVariable("AIQ_HANDOVER", null);
        var hear = new StreamReader(Console.OpenStandardInput(), Utf8);
        Stream say = Console.OpenStandardOutput();
        Action<string> tell = line => { byte[] data = Encoding.ASCII.GetBytes(line + "\n"); say.Write(data, 0, data.Length); say.Flush(); };
        tell("ready");
        string told = hear.ReadLine();
        if (told == null) Environment.Exit(1); // 对方没了,别自己跑起来
        JObj given = (JObj)Json.Read(told);
        try { tell("got"); } catch (IOException) { } // 对方等不及先走了也没关系
        // 重启时对方要收到这一声才退出:等它真的走了,再去碰数据库和端口
        for (double end = Now + 10e3; N(given, "after") != 0 && Child.Alive((int)N(given, "after")) && Now < end;) Thread.Sleep(20);
        // 从用 Node 写的旧版更新过来时,牵着我们的是一个中间人。旧版觉得没换成,会把它结束掉,这时我们也得马上退出,好让旧版还原
        if (Is(given, "leash"))
            new Thread(delegate()
            {
                try { if (hear.ReadLine() == "free") return; } catch (IOException) { }
                System.Diagnostics.Process.GetCurrentProcess().Kill();
            }) { IsBackground = true }.Start();
        return given;
    }
}
