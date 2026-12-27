// 扣扣米AI额度表.exe:不带黑框地启动后台。--background 不打开主页面(开机自启用),--uninstall 卸载
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

internal static class Launcher
{
    [STAThread]
    private static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        string self = Application.ExecutablePath, root = Path.GetDirectoryName(self);
        try
        {
            if (args.Contains("--uninstall")) return Uninstaller.Leave(self, root, args);
            int from = Array.IndexOf(args, "--uninstall-from");
            if (from >= 0 && from + 1 < args.Length) return Uninstaller.Run(args[from + 1], args.Contains("--quiet"), args.Contains("--delete-data"));
            if (args.Length > 2 && args[0] == "--widget") return Widget(args);
            return Start(root, args.Contains("--background"));
        }
        catch (Exception e)
        {
            MessageBox.Show(e.Message, Common.AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    /// <summary>后台用它来开悬浮窗:--widget 日志 脚本 参数…。由这里开的窗口,更新时后台退出不会把它带走。返回进程号</summary>
    private static int Widget(string[] args)
    {
        string shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        string line = "\"" + shell + "\" -NoProfile -NoLogo -STA -ExecutionPolicy RemoteSigned -File " + string.Join(" ", args.Skip(2).Select(a => "\"" + a + "\""));
        int pid;
        Native.RunHidden(line, Path.GetDirectoryName(args[1]), args[1], 0, out pid);
        return pid;
    }

    private static int Start(string root, bool quiet)
    {
        string version = Common.CurrentVersion(root), node = Path.Combine(root, "runtime", "node.exe");
        if (version.Length == 0 || !File.Exists(node)) throw new Exception("程序文件不全,重新运行一次安装包就好。账号和记录不受影响。");
        Directory.CreateDirectory(Common.DataDir);
        string log = Path.Combine(Common.DataDir, "service.log");
        try { if (File.Exists(log) && new FileInfo(log).Length > 1 << 20) File.Delete(log); } catch { }
        string main = Path.Combine(root, "versions", version, "server", "main.js");
        int pid, code = Native.RunHidden("\"" + node + "\" --disable-warning=ExperimentalWarning \"" + main + "\"" + (quiet ? "" : " --open"), root, log, 4000, out pid);
        if (code == 0) return 0; // 还在跑,或者本来就开着、把窗口叫到前台后正常退出
        if (!quiet) MessageBox.Show("没能启动。原因记在这里:\n" + log, Common.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return 1;
    }
}

internal static class Native
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb; public string reserved, desktop, title; public int x, y, xSize, ySize, xChars, yChars, fill, flags; public short show, reserved2; public IntPtr reserved3, input, output, error;
    }
    [StructLayout(LayoutKind.Sequential)] private struct ProcessInfo { public IntPtr process, thread; public int pid, tid; }
    [StructLayout(LayoutKind.Sequential)] private struct Security { public int size; public IntPtr descriptor; public bool inherit; }
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string app, StringBuilder line, IntPtr a, IntPtr b, bool inherit, uint flags, IntPtr env, string dir, ref StartupInfo si, out ProcessInfo pi);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string name, uint access, uint share, ref Security security, uint how, uint flags, IntPtr template);
    [DllImport("kernel32")] private static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32")] private static extern bool GetExitCodeProcess(IntPtr h, out int code);
    [DllImport("kernel32")] private static extern bool CloseHandle(IntPtr h);

    /// <summary>启动一个没有窗口的程序,输出接到日志。等一小会儿:已经退出就返回退出码,还在跑返回 0</summary>
    public static int RunHidden(string line, string dir, string log, uint wait, out int pid)
    {
        var sec = new Security { inherit = true }; sec.size = Marshal.SizeOf(typeof(Security));
        IntPtr file = CreateFileW(log, 0x4 /* 追加 */, 7, ref sec, 4 /* 没有就新建 */, 0x80, IntPtr.Zero);
        var si = new StartupInfo { flags = 0x100 | 0x1, show = 0, input = IntPtr.Zero, output = file, error = file }; si.cb = Marshal.SizeOf(typeof(StartupInfo));
        ProcessInfo pi;
        bool ok = CreateProcessW(null, new StringBuilder(line), IntPtr.Zero, IntPtr.Zero, true, 0x08000000 /* 不要控制台窗口 */, IntPtr.Zero, dir, ref si, out pi);
        int error = Marshal.GetLastWin32Error();
        CloseHandle(file);
        if (!ok) throw new System.ComponentModel.Win32Exception(error);
        int code = 0;
        pid = pi.pid;
        if (WaitForSingleObject(pi.process, wait) == 0) GetExitCodeProcess(pi.process, out code);
        CloseHandle(pi.process); CloseHandle(pi.thread);
        return code;
    }
}

internal static class Uninstaller
{
    /// <summary>程序删不掉正在运行的自己:先复制到临时文件夹,从那里卸载</summary>
    public static int Leave(string self, string root, string[] args)
    {
        string dir = Path.Combine(Path.GetTempPath(), "KokomiAIQuota-uninstall-" + Process.GetCurrentProcess().Id);
        Directory.CreateDirectory(dir);
        string copy = Path.Combine(dir, "uninstall.exe");
        File.Copy(self, copy, true);
        string more = string.Join(" ", args.Where(a => a == "--quiet" || a == "--delete-data"));
        Process.Start(new ProcessStartInfo(copy, "--uninstall-from \"" + root + "\" " + more) { UseShellExecute = false, WorkingDirectory = dir });
        return 0; // 马上让开,不然那边删不掉这个 exe
    }

    public static int Run(string root, bool quiet, bool deleteData)
    {
        if (Common.CurrentVersion(root).Length == 0) throw new Exception("这里没有装" + Common.AppName + ":\n" + root);
        if (!quiet)
        {
            using (var form = new AskForm())
            {
                if (form.ShowDialog() != DialogResult.OK) return 2;
                deleteData = form.DeleteData;
            }
        }
        string data = Common.DataDir;
        bool stopped = Common.StopService(root);
        foreach (string link in new[] { Common.DesktopLink, Common.MenuLink, Common.StartupLink }) Common.DropLink(link, root);
        bool gone = stopped & Common.DeleteDir(Path.Combine(root, "versions")) & Common.DeleteDir(Path.Combine(root, "runtime"));
        foreach (string name in new[] { "current.txt", "current.txt.tmp", "许可.txt", Common.ExeName })
            for (int i = 0; i < 20; i++) { try { File.Delete(Path.Combine(root, name)); break; } catch { Thread.Sleep(150); } }
        try { if (!Directory.EnumerateFileSystemEntries(root).Any()) Directory.Delete(root); } catch { } // 里面还有别的文件就留着
        try { Registry.CurrentUser.DeleteSubKeyTree(Common.UninstallKey, false); } catch { }
        if (deleteData) gone &= Common.DeleteDir(data);
        if (!quiet) MessageBox.Show(gone ? "已经卸载。" + (deleteData ? "" : "\n账号配置和统计记录还留在:\n" + data) : "卸载了,但有几个文件正被占用,重启电脑后可以手动删掉:\n" + root, Common.AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        return gone ? 0 : 1;
    }

    private sealed class AskForm : Form
    {
        private readonly CheckBox data = new CheckBox { Text = "同时删除账号配置和统计记录(删了找不回来)", AutoSize = true, Location = new Point(24, 62) };
        public bool DeleteData { get { return data.Checked; } }
        public AskForm()
        {
            Text = "卸载" + Common.AppName; Font = new Font("Microsoft YaHei UI", 9F); AutoScaleMode = AutoScaleMode.Dpi; AutoScaleDimensions = new SizeF(96F, 96F);
            ClientSize = new Size(420, 150); FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = false; StartPosition = FormStartPosition.CenterScreen; BackColor = Color.White;
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            var yes = new Button { Text = "卸载", DialogResult = DialogResult.OK, Location = new Point(220, 104), Size = new Size(84, 30) };
            var no = new Button { Text = "取消", DialogResult = DialogResult.Cancel, Location = new Point(312, 104), Size = new Size(84, 30) };
            Controls.AddRange(new Control[] { new Label { Text = "要卸载" + Common.AppName + "吗?后台和悬浮窗会先关掉。", AutoSize = true, Location = new Point(22, 24) }, data, yes, no });
            AcceptButton = yes; CancelButton = no;
        }
    }
}
