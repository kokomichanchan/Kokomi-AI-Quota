// 自动刷新的节奏:所有账号共用一个时间,到点一起查。
// 有哪家被限流,就全部一起放慢几分钟;之后连着几轮都顺利,再一点点缩回设置的间隔。重启也记得。
using System;
using System.Collections.Generic;

internal sealed class Rhythm : Kit
{
    private const double Most = 60, Recent = 3 * HOUR, CalmRounds = 3 /* 连着顺利几轮才缩短一次 */, Shrink = 3 /* 每次缩短几分钟 */;
    private double extra, calm; // 比设置多等几分钟;连着顺利了几轮
    private bool hit, started; // 这一轮里有没有谁被限流
    private List<double> hits = new List<double>(); // 最近几次限流的时间
    public double NextAt;

    public Rhythm(double lastAt)
    {
        App.Db.Run("DELETE FROM pace WHERE account_id<>'*'");
        JObj row = App.Db.One("SELECT slow, calm FROM pace WHERE account_id='*'");
        extra = N(row, "slow");
        calm = N(row, "calm");
        NextAt = lastAt != 0 ? lastAt + Every * MINUTE : 0;
    }

    private static double Base { get { double set = N(Store.Settings, "refreshEvery"); return Math.Max(5, set == 0 ? 15 : set); } }
    public double Every { get { return Math.Max(Base, Math.Min(Base + extra, Most)); } }

    /// <summary>到点了,开始新的一轮</summary>
    public void Start(double now)
    {
        if (started && !hit && extra > 0 && ++calm >= CalmRounds) { extra = Math.Max(0, extra - Shrink); calm = 0; }
        started = true;
        hit = false;
        Restart(now);
    }
    /// <summary>刚手动全部刷新过,或者改了设置:从现在重新计时</summary>
    public void Restart(double now) { NextAt = now + Every * MINUTE; Save(); }

    /// <summary>
    /// 有账号被限流。一轮里不管几家、被拒几次,只放慢一次,加 5 分钟;三小时内第三次起加 10 分钟。
    /// 接口要求等多久只管被限流的那个号(它自己的补查时间),不拖累别家
    /// </summary>
    public void Limited(double now)
    {
        if (hit) return;
        hit = true;
        calm = 0;
        hits.RemoveAll(t => now - t >= Recent);
        hits.Add(now);
        double before = Every;
        extra = Math.Max(0, Math.Min(extra + (hits.Count > 2 ? 10 : 5), Most - Base));
        NextAt += (Every - before) * MINUTE;
        Save();
    }
    /// <summary>先前当成限流的,其实是登录失效:白放慢的还回来</summary>
    public void Forgive(double now)
    {
        extra = calm = 0;
        hit = false;
        hits.Clear();
        NextAt = Math.Min(NextAt, now + Every * MINUTE);
        Save();
    }
    public JObj View() { return O("base", Base, "every", Every, "nextAt", NextAt); }
    private void Save() { App.Db.Run("INSERT INTO pace VALUES('*',?,?) ON CONFLICT(account_id) DO UPDATE SET slow=excluded.slow, calm=excluded.calm", extra, calm); }
}
