// 所有业务代码都在同一个线程上轮流跑:await 之后也回到这里。这样账号、设置这些数据不用到处加锁
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

internal sealed class Loop : SynchronizationContext
{
    public static Loop Main;
    private readonly BlockingCollection<Action> queue = new BlockingCollection<Action>();
    private static readonly HashSet<Timer> timers = new HashSet<Timer>(); // 留着引用,别被当垃圾收走

    public override void Post(SendOrPostCallback work, object state) { queue.Add(delegate { work(state); }); }
    public override void Send(SendOrPostCallback work, object state)
    {
        if (Current == this) { work(state); return; }
        using (var done = new ManualResetEventSlim()) { queue.Add(delegate { try { work(state); } finally { done.Set(); } }); done.Wait(); }
    }
    public override SynchronizationContext CreateCopy() { return this; }

    /// <summary>从别的线程把一件事交给主线程做</summary>
    public static void Do(Action work) { Main.queue.Add(work); }

    /// <summary>开始轮流干活,不会返回</summary>
    public static void Run(Func<Task> start)
    {
        Main = new Loop();
        SetSynchronizationContext(Main);
        Main.queue.Add(delegate { Forget(start(), "启动", true); });
        foreach (Action work in Main.queue.GetConsumingEnumerable())
        {
            try { work(); } catch (Exception e) { Log.Error("出错", e); }
        }
    }

    /// <summary>不等结果的任务:出了错记一笔</summary>
    public static async void Forget(Task task, string what, bool fatal = false)
    {
        try { await task; }
        catch (Exception e) { Log.Error(what, e); if (fatal) Environment.Exit(1); }
    }

    private static Timer Set(double ms, double every, Action work)
    {
        Timer timer = null;
        timer = new Timer(delegate { Do(delegate { lock (timers) if (!timers.Contains(timer)) return; if (every <= 0) Clear(timer); work(); }); }, null, Timeout.Infinite, Timeout.Infinite);
        lock (timers) timers.Add(timer);
        timer.Change((long)Math.Max(0, ms), every > 0 ? (long)every : Timeout.Infinite);
        return timer;
    }
    /// <summary>过一会儿做一次</summary>
    public static Timer After(double ms, Action work) { return Set(ms, 0, work); }
    /// <summary>每隔一会儿做一次</summary>
    public static Timer Every(double ms, Action work) { return Set(ms, ms, work); }
    public static void Clear(Timer timer) { if (timer == null) return; lock (timers) timers.Remove(timer); timer.Dispose(); }

    public static Task Sleep(double ms) { return Task.Delay((int)Math.Max(0, ms)); }
    /// <summary>等到 test 成立;到时间了还不成立返回 false</summary>
    public static async Task<bool> Until(double ms, Func<bool> test, int step = 40)
    {
        for (double end = Kit.Now + ms; ; await Sleep(step)) { if (test()) return true; if (Kit.Now >= end) return false; }
    }
    /// <summary>限时等一个任务,超时返回 false</summary>
    public static async Task<bool> Within(Task task, double ms) { return await Task.WhenAny(task, Sleep(ms)) == task; }
}
