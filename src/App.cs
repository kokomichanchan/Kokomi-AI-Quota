// 各个部分都从这里互相找到
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

internal static class App
{
    public static Db Db;
    public static Quota Quota;
    public static Activity Activity;
    public static Resets Resets;
    public static Inbox Bills;
    public static Scanner Scanner;
    public static Updater Updater;
    public static int Port;
    public static double Touched;  // 用户最后一次在操作是什么时候:更新先等等
    public static int Proxying;    // 正在中转几个请求

    // ---------- 悬浮窗和主页面等着的变化 ----------
    // 它们平时几秒来问一次,带着上次的版本号来,没变化就先扣着不回,一有变化(改了设置、查到新额度)立刻回
    private const double HoldMs = 4000;
    public static double Revision = 1;
    private static readonly HashSet<TaskCompletionSource<bool>> waiting = new HashSet<TaskCompletionSource<bool>>();

    public static void Changed()
    {
        Revision++;
        var all = new List<TaskCompletionSource<bool>>(waiting);
        waiting.Clear();
        foreach (var one in all) { var wake = one; Loop.Do(delegate { wake.TrySetResult(true); }); } // 排到后面再醒,不在别人干到一半时插进来
    }
    /// <summary>等下一次变化,最多等几秒</summary>
    public static async Task NextChange(Answer res)
    {
        var wake = new TaskCompletionSource<bool>();
        waiting.Add(wake);
        for (double end = Kit.Now + HoldMs; Kit.Now < end && !wake.Task.IsCompleted && !res.Gone;) await Task.WhenAny(wake.Task, Loop.Sleep(Math.Min(500, end - Kit.Now)));
        waiting.Remove(wake);
    }

    public static void UpdatePrices() { if (Kit.Yes(Store.Settings["autoPrices"])) Prices.Update(); }

    /// <summary>收好数据库再退出</summary>
    public static void Leave()
    {
        try { if (Db != null) Db.Dispose(); } catch (SqlError) { }
        Environment.Exit(0);
    }
}
