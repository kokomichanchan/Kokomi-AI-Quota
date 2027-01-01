// 从外面看着一个登录窗口:页面上出现只有登录后才有的按钮,就替用户把窗口关掉。
// 只看有没有那个按钮(Windows 的无障碍接口,和读屏软件一样),浏览器没有开任何自动化
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;

internal static class SignedIn
{
    private delegate bool EnumProc(IntPtr window, IntPtr state);
    [DllImport("user32")] private static extern bool EnumWindows(EnumProc callback, IntPtr state);
    [DllImport("user32")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr w, IntPtr l);

    // 顶栏那个 Anlas 按钮的名字(网站的五种语言),登录后才有
    private static readonly string[] Names = { "Anlas 余额", "Anlas 餘額", "Anlas balance", "Anlas 残高", "Anlas 잔액" };

    private static List<IntPtr> WindowsOf(int process)
    {
        var found = new List<IntPtr>();
        EnumWindows(delegate(IntPtr window, IntPtr state)
        {
            uint owner;
            GetWindowThreadProcessId(window, out owner);
            if (owner == process && IsWindowVisible(window)) found.Add(window);
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>switching:本来就登着,是来换账号的,先等那个按钮消失</summary>
    public static void Watch(int process, bool switching)
    {
        var wanted = new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new OrCondition(Names.Select(n => (Condition)new PropertyCondition(AutomationElement.NameProperty, n)).ToArray()));
        bool ready = !switching;
        for (int seen = 0, missing = 0; Child.Alive(process);)
        {
            Thread.Sleep(1000);
            List<IntPtr> windows = WindowsOf(process);
            bool found = windows.Any(w => { try { return AutomationElement.FromHandle(w).FindFirst(TreeScope.Descendants, wanted) != null; } catch { return false; } });
            seen = found ? seen + 1 : 0;
            missing = found ? 0 : missing + 1;
            if (missing >= 4) ready = true;
            if (!ready || seen < 3) continue; // 留了一会儿才算:这时页面已经把登录存好了
            foreach (IntPtr w in windows) PostMessage(w, 0x10, IntPtr.Zero, IntPtr.Zero); // 和点右上角的叉一样
            return;
        }
    }
}
