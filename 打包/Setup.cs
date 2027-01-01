// 安装程序:单个 exe。装在当前用户的文件夹里,不需要管理员。
// 命令行(测试和批量安装用):/silent 不显示窗口,/dir=文件夹,/nostart 装完不打开
using System;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

internal static class Setup
{
    public static readonly string Version = Common.ReadInside("version");

    [STAThread]
    private static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        string dir = args.Where(a => a.StartsWith("/dir=")).Select(a => a.Substring(5).Trim('"')).FirstOrDefault() ?? DefaultDir();
        if (!args.Contains("/silent")) { Application.Run(new SetupForm(dir)); return 0; }
        try
        {
            Install(dir, true, delegate { });
            if (!args.Contains("/nostart")) Launch(dir);
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e.Message); File.WriteAllText(Path.Combine(Path.GetTempPath(), "KokomiAIQuota-setup-error.txt"), e.ToString()); return 1; }
    }

    /// <summary>装过就还装在老地方</summary>
    public static string DefaultDir()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(Common.UninstallKey))
        {
            string old = key == null ? null : key.GetValue("InstallLocation") as string;
            if (!string.IsNullOrEmpty(old) && Common.CurrentVersion(old).Length > 0) return old;
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "KokomiAIQuota");
    }

    /// <summary>选中的文件夹里已经有别的东西,就在里面新建一个自己的文件夹</summary>
    public static string OwnFolder(string dir)
    {
        dir = Path.GetFullPath(dir);
        if (!Directory.Exists(dir) || Common.CurrentVersion(dir).Length > 0) return dir;
        bool empty; try { empty = !Directory.EnumerateFileSystemEntries(dir).Any(); } catch { empty = false; }
        return empty && Path.GetPathRoot(dir) != dir ? dir : Path.Combine(dir, "KokomiAIQuota");
    }

    public static void Launch(string root) { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(root, Common.ExeName)) { UseShellExecute = false, WorkingDirectory = root }); }

    public static void Install(string root, bool desktop, Action<int, string> tell)
    {
        root = OwnFolder(root);
        string old = Common.CurrentVersion(root);
        if (old.Length > 0 && Common.ToVersion(old) > Common.ToVersion(Version)) throw new Exception("已经装了更新的 " + old + ",这个安装包是 " + Version + ",不用再装。");
        tell(2, "正在准备…");
        Directory.CreateDirectory(root);
        string fresh = Path.Combine(root, ".setup");
        if (!Common.DeleteDir(fresh)) throw new Exception("没法写入这个文件夹,换一个位置试试:\n" + root);
        // 先全部解开到旁边,齐了再停旧的、换上
        byte[] payload = Resource("payload");
        using (var hash = SHA256.Create()) if (!hash.ComputeHash(payload).SequenceEqual(Resource("sum"))) throw new Exception("安装包损坏,重新下载一次试试。");
        using (var pack = new ZipArchive(new MemoryStream(payload), ZipArchiveMode.Read))
        {
            long total = pack.Entries.Sum(e => e.Length), done = 0;
            var buffer = new byte[1 << 20];
            foreach (var entry in pack.Entries)
            {
                string file = Path.GetFullPath(Path.Combine(fresh, entry.FullName));
                if (!file.StartsWith(fresh + "\\", StringComparison.OrdinalIgnoreCase)) throw new Exception("安装包损坏,重新下载一次试试。");
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                using (var from = entry.Open())
                using (var to = File.Create(file))
                    for (int n; (n = from.Read(buffer, 0, buffer.Length)) > 0;) { to.Write(buffer, 0, n); done += n; tell((int)(5 + done * 50 / total), "正在解开文件…"); }
            }
        }
        tell(60, "正在关掉旧的…");
        if (!Common.StopService(root)) throw new Exception("旧版本关不掉。先从托盘图标右键「退出整个工具」,再装一次。");
        tell(80, "正在换上…");
        Replace(Path.Combine(fresh, "versions", Version), Path.Combine(root, "versions", Version));
        foreach (string name in new[] { Common.ExeName, "许可.txt" }) File.Copy(Path.Combine(fresh, name), Path.Combine(root, name), true);
        File.WriteAllText(Path.Combine(root, "current.txt"), Version);
        Common.DeleteDir(fresh);
        // 1.05 和以前自带一份几十 MB 的运行环境,现在用不着了,只能靠它跑的那几版也一起收走
        foreach (string one in Directory.GetDirectories(Path.Combine(root, "versions"))) if (!File.Exists(Path.Combine(one, "AIQuota.exe"))) Common.DeleteDir(one);
        Common.DeleteDir(Path.Combine(root, "runtime"));
        tell(95, "正在建快捷方式…");
        string exe = Path.Combine(root, Common.ExeName);
        Common.WriteLink(Common.MenuLink, exe);
        if (desktop) Common.WriteLink(Common.DesktopLink, exe);
        Register(root, exe);
        tell(100, "装好了");
    }

    private static byte[] Resource(string name)
    {
        using (Stream from = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)) { var all = new MemoryStream(); from.CopyTo(all); return all.ToArray(); }
    }

    private static void Replace(string from, string to)
    {
        if (!Common.DeleteDir(to)) throw new Exception("有文件正被占用,没能换上:\n" + to);
        Directory.CreateDirectory(Path.GetDirectoryName(to));
        Directory.Move(from, to);
    }

    private static void Register(string root, string exe)
    {
        long size = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
        using (var key = Registry.CurrentUser.CreateSubKey(Common.UninstallKey))
        {
            key.SetValue("DisplayName", Common.AppName);
            key.SetValue("DisplayVersion", Version);
            key.SetValue("Publisher", "kokomichanchan");
            key.SetValue("DisplayIcon", exe);
            key.SetValue("InstallLocation", root);
            key.SetValue("UninstallString", "\"" + exe + "\" --uninstall");
            key.SetValue("QuietUninstallString", "\"" + exe + "\" --uninstall --quiet");
            key.SetValue("EstimatedSize", (int)(size / 1024), RegistryValueKind.DWord);
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
    }
}

internal sealed class SetupForm : Form
{
    private readonly TextBox place = new TextBox { Location = new Point(28, 128), Size = new Size(334, 25) };
    private readonly Button browse = new Button { Text = "更改…", Location = new Point(370, 126), Size = new Size(82, 28) };
    private readonly CheckBox desktop = new CheckBox { Text = "在桌面放一个快捷方式", Checked = true, AutoSize = true, Location = new Point(28, 166) };
    private readonly Label status = new Label { Location = new Point(26, 206), Size = new Size(330, 44), ForeColor = Color.DimGray };
    private readonly ProgressBar bar = new ProgressBar { Location = new Point(28, 196), Size = new Size(424, 6), Visible = false };
    private readonly Button main = new Button { Text = "安装", Location = new Point(362, 214), Size = new Size(90, 34), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(37, 125, 224), ForeColor = Color.White };
    private bool working, finished;

    public SetupForm(string dir)
    {
        Text = Common.AppName + " " + Setup.Version + " 安装"; Font = new Font("Microsoft YaHei UI", 9F);
        AutoScaleMode = AutoScaleMode.Dpi; AutoScaleDimensions = new SizeF(96F, 96F);
        ClientSize = new Size(480, 268); FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; StartPosition = FormStartPosition.CenterScreen; BackColor = Color.White;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        var face = new PictureBox { Location = new Point(28, 22), Size = new Size(64, 64), SizeMode = PictureBoxSizeMode.Zoom, Image = Image.FromStream(Assembly.GetExecutingAssembly().GetManifestResourceStream("face")) };
        var name = new Label { Text = Common.AppName, Font = new Font("Microsoft YaHei UI", 14F, FontStyle.Bold), AutoSize = true, Location = new Point(106, 24) };
        string old = Common.CurrentVersion(dir);
        var hint = new Label { Text = old.Length > 0 ? "从 " + old + " 升级到 " + Setup.Version + ",账号和记录都会留着" : "各家 AI 的额度和 token 消耗放在一起看", AutoSize = true, ForeColor = Color.DimGray, Location = new Point(109, 58) };
        place.Text = dir;
        main.FlatAppearance.BorderSize = 0;
        Controls.AddRange(new Control[] { face, name, hint, new Label { Text = "装在哪里", AutoSize = true, Location = new Point(26, 106) }, place, browse, desktop, bar, status, main });
        AcceptButton = main;
        browse.Click += delegate
        {
            using (var pick = new FolderBrowserDialog { Description = "选一个文件夹", SelectedPath = Directory.Exists(place.Text) ? place.Text : "" })
                if (pick.ShowDialog(this) == DialogResult.OK) place.Text = Setup.OwnFolder(pick.SelectedPath);
        };
        main.Click += delegate { if (finished) { Setup.Launch(place.Text); Close(); } else Begin(); };
        FormClosing += delegate(object s, FormClosingEventArgs e) { if (working) e.Cancel = true; };
    }

    private void Begin()
    {
        string dir;
        try { if (!Path.IsPathRooted(place.Text.Trim())) throw new Exception(); dir = Setup.OwnFolder(place.Text.Trim()); }
        catch { status.Text = "这个位置不能用,换一个试试"; return; }
        place.Text = dir;
        working = true; bar.Visible = true;
        foreach (Control c in new Control[] { place, browse, desktop, main }) c.Enabled = false;
        bool link = desktop.Checked;
        new Thread(delegate()
        {
            string error = null;
            try { Setup.Install(dir, link, delegate(int percent, string text) { Tell(percent, text); }); } catch (Exception e) { error = e.Message; }
            BeginInvoke((Action)delegate
            {
                working = false; main.Enabled = true;
                if (error == null) { finished = true; main.Text = "打开"; status.Text = "装好了"; }
                else { bar.Visible = false; status.Text = error; foreach (Control c in new Control[] { place, browse, desktop }) c.Enabled = true; main.Text = "再试一次"; }
            });
        }) { IsBackground = true }.Start();
    }

    private int shown = -1;
    private void Tell(int percent, string text)
    {
        if (percent == shown) return;
        shown = percent;
        BeginInvoke((Action)delegate { bar.Value = percent; status.Text = text; });
    }
}
