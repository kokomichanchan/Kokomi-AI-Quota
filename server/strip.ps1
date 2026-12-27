# Quota on the taskbar itself: a small see-through window inside the main taskbar, in a free stretch
# between its buttons. widget.ps1 dot-sources this. ASCII only.
# How it is attached and which free stretch it takes follow OpenTokenUsage's taskbar strip
# (https://github.com/poweruserz/OpenTokenUsage, MIT License, Copyright (c) 2026 Robin Ebers, PowerUserZ).

$stripCode = @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;
namespace Koukoumi {
  // A window inside the taskbar shares Explorer's input queue: whatever blocks its thread blocks the
  // taskbar too. So it has a thread of its own that only moves and draws; measuring the taskbar's
  // buttons waits on Explorer and has another; clicks are handed to the widget's thread, not waited for.
  public static class Strip {
    [StructLayout(LayoutKind.Sequential)] struct Box { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct Spot { public int X, Y; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] struct Blend { public byte Op, Flags, Alpha, Format; }
    [StructLayout(LayoutKind.Sequential)] struct Track { public int Size; public uint Flags; public IntPtr Window; public uint Time; }
    [StructLayout(LayoutKind.Sequential)] struct Header {
      public int Size, Width, Height; public short Planes, Bits; public int Compression, ImageSize, XPerMeter, YPerMeter, Used, Important, Colors;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string name, string title);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out Box box);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr window, uint which);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr window, int how);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] static extern bool TrackMouseEvent(ref Track track);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll", SetLastError = true)] static extern bool UpdateLayeredWindow(IntPtr window, IntPtr screen, IntPtr place, ref Spot size, IntPtr source, ref Spot from, uint key, ref Blend blend, uint flags);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr window, IntPtr canvas);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr canvas);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr canvas);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr thing);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr canvas, IntPtr thing);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr canvas, ref Header header, uint usage, out IntPtr bits, IntPtr section, uint offset);

    // ----- shared between the threads, under this lock -----
    static readonly object gate = new object();
    static byte[] pixels;
    static int width, height, version;
    static bool wanted, onLeft, iconsLeft;
    static int[] spans = new int[0];
    static bool measured;

    // off, wait (not measured yet), shown, full (no stretch is wide enough) or error
    public static volatile string State = "off";
    public static string Error = "";
    public static IntPtr Host = IntPtr.Zero; // tests put it in a window of their own instead of the taskbar

    static System.Windows.Threading.Dispatcher owner;
    static Action<string, int> handler;
    static Thread drawing, measuring;
    static Control pump;
    static Child child;
    static int drawn = -1;

    static IntPtr Bar() { return Host != IntPtr.Zero ? Host : FindWindowEx(IntPtr.Zero, IntPtr.Zero, "Shell_TrayWnd", null); }

    public static double Scale() {
      try { IntPtr bar = Bar(); uint dpi = bar == IntPtr.Zero ? 0 : GetDpiForWindow(bar); return dpi >= 96 ? dpi / 96.0 : 1; }
      catch (EntryPointNotFoundException) { return 1; } // before Windows 10 1607
    }

    static void MatchExplorer() { try { SetThreadDpiAwarenessContext(new IntPtr(-4)); } catch (EntryPointNotFoundException) { } }

    // Where a strip this wide starts, or -1 when no free stretch is wide enough. used: left and right ends of
    // what is taken. On the right: the last stretch that fits, at its right end. On the left: the first one
    // that fits, at its left end; with the icons aligned left that end moves with every app, so there it
    // stays in the middle until the apps reach it.
    public static int Find(int barWidth, int trayLeft, int[] used, int stripWidth, bool left, bool alignedLeft, int inset) {
      List<int[]> taken = new List<int[]>();
      for (int i = 0; i + 1 < used.Length; i += 2) taken.Add(new int[] { used[i], used[i + 1] });
      taken.Add(new int[] { trayLeft, barWidth });
      taken.Sort(delegate(int[] a, int[] b) { return a[0] != b[0] ? a[0].CompareTo(b[0]) : a[1].CompareTo(b[1]); });
      List<int[]> free = new List<int[]>();
      int start = 0;
      foreach (int[] t in taken) {
        int end = Math.Min(t[0], barWidth);
        if (end > start) free.Add(new int[] { start, end });
        start = Math.Max(start, t[1]);
      }
      if (stripWidth <= 0) return -1;
      if (!left) {
        for (int i = free.Count - 1; i >= 0; i--)
          if (free[i][1] - free[i][0] >= stripWidth) return Math.Max(free[i][0], free[i][1] - inset - stripWidth);
        return -1;
      }
      foreach (int[] f in free) {
        if (alignedLeft) {
          int x = Math.Max((barWidth - stripWidth) / 2, f[0] + inset);
          if (x + stripWidth <= f[1]) return x;
        } else if (f[1] - f[0] >= stripWidth) return Math.Min(f[0] + inset, f[1] - stripWidth);
      }
      return -1;
    }

    // ----- called by the widget's thread -----
    public static void Show(byte[] image, int w, int h, bool left, bool alignedLeft, System.Windows.Threading.Dispatcher dispatcher, Action<string, int> tell) {
      lock (gate) {
        pixels = image; width = w; height = h; onLeft = left; iconsLeft = alignedLeft; version++;
        owner = dispatcher; handler = tell;
        if (!wanted) { wanted = true; State = "wait"; }
      }
      if (drawing == null) {
        drawing = new Thread(Draw);
        drawing.SetApartmentState(ApartmentState.STA);
        drawing.IsBackground = true;
        drawing.Start();
        measuring = new Thread(Measure);
        measuring.SetApartmentState(ApartmentState.MTA);
        measuring.IsBackground = true;
        measuring.Start();
      }
      Wake();
    }

    public static void Hide() { lock (gate) wanted = false; State = "off"; Wake(); }

    // its place on the screen, in pixels: left, top, right, bottom; null while it is not shown
    public static int[] Bounds() {
      Child c = child; Box box;
      if (c == null || State != "shown" || !GetWindowRect(c.Handle, out box)) return null;
      return new int[] { box.Left, box.Top, box.Right, box.Bottom };
    }

    public static IntPtr Window() { Child c = child; return c == null ? IntPtr.Zero : c.Handle; }

    static void Wake() {
      Control p = pump;
      if (p == null) return;
      try { p.BeginInvoke(new MethodInvoker(Place)); } catch (InvalidOperationException) { }
    }

    static void Tell(string what, int x) {
      System.Windows.Threading.Dispatcher d = owner; Action<string, int> h = handler;
      if (d != null && h != null) d.BeginInvoke(h, new object[] { what, x });
    }

    // ----- the drawing thread -----
    static void Draw() {
      MatchExplorer();
      Control p = new Control();
      IntPtr made = p.Handle;
      pump = p;
      System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer(); // Explorer restarts without telling us
      timer.Interval = 2000;
      timer.Tick += delegate { Place(); };
      timer.Start();
      Place();
      Application.Run();
    }

    static uint OwnerOf(IntPtr window) { uint process; GetWindowThreadProcessId(window, out process); return process; }

    static void Place() {
      try {
        byte[] image; int w, h, v; bool left, aligned, known; int[] used;
        lock (gate) {
          if (!wanted) { image = null; } else image = pixels;
          w = width; h = height; v = version; left = onLeft; aligned = iconsLeft; used = spans; known = measured;
        }
        if (child != null && !IsWindow(child.Handle)) { child = null; drawn = -1; }
        if (image == null) { if (child != null) { child.DestroyHandle(); child = null; drawn = -1; } return; }
        IntPtr bar = Bar(); Box box;
        if (bar == IntPtr.Zero || !GetWindowRect(bar, out box)) return;
        if (!known) { if (child != null) ShowWindow(child.Handle, 0); if (State == "shown") State = "wait"; return; }
        int barWidth = box.Right - box.Left, barHeight = box.Bottom - box.Top;
        IntPtr tray = FindWindowEx(bar, IntPtr.Zero, "TrayNotifyWnd", null); Box trayBox;
        int trayLeft = tray != IntPtr.Zero && GetWindowRect(tray, out trayBox) && trayBox.Right > trayBox.Left ? trayBox.Left - box.Left : barWidth;
        int[] local = new int[used.Length];
        for (int i = 0; i < used.Length; i++) local[i] = used[i] - box.Left;
        int inset = (int)Math.Round(8 * Scale());
        int x = barWidth > barHeight ? Find(barWidth, trayLeft, local, w, left, aligned, inset) : -1;
        if (x < 0) { if (child != null) ShowWindow(child.Handle, 0); State = "full"; return; }
        if (child == null) { child = new Child(bar); drawn = -1; }
        if (drawn != v) { Paint(child.Handle, image, w, h); drawn = v; }
        Box now; GetWindowRect(child.Handle, out now);
        int y = (barHeight - h) / 2;
        // above the taskbar's own content; other programs' strips may stay above it, they never overlap
        bool covered = OwnerOf(GetWindow(child.Handle, 0)) == OwnerOf(bar) && GetWindow(child.Handle, 0) != child.Handle;
        if (covered || !IsWindowVisible(child.Handle) || now.Left - box.Left != x || now.Top - box.Top != y || now.Right - now.Left != w || now.Bottom - now.Top != h)
          SetWindowPos(child.Handle, IntPtr.Zero, x, y, w, h, 0x50); // no activation, show
        State = "shown";
        Error = "";
      } catch (Exception e) { State = "error"; Error = e.Message; }
    }

    static void Paint(IntPtr window, byte[] image, int w, int h) {
      IntPtr screen = GetDC(IntPtr.Zero), memory = CreateCompatibleDC(screen), bits, bitmap = IntPtr.Zero;
      try {
        Header header = new Header();
        header.Size = 40; header.Width = w; header.Height = -h; header.Planes = 1; header.Bits = 32;
        bitmap = CreateDIBSection(screen, ref header, 0, out bits, IntPtr.Zero, 0);
        if (bitmap == IntPtr.Zero) throw new InvalidOperationException("no bitmap");
        Marshal.Copy(image, 0, bits, w * h * 4);
        IntPtr before = SelectObject(memory, bitmap);
        Spot size = new Spot(); size.X = w; size.Y = h;
        Spot from = new Spot();
        Blend blend = new Blend(); blend.Alpha = 255; blend.Format = 1;
        bool done = UpdateLayeredWindow(window, screen, IntPtr.Zero, ref size, memory, ref from, 0, ref blend, 2);
        int code = Marshal.GetLastWin32Error();
        SelectObject(memory, before);
        if (!done) throw new System.ComponentModel.Win32Exception(code);
      } finally {
        if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
        DeleteDC(memory);
        ReleaseDC(IntPtr.Zero, screen);
      }
    }

    class Child : NativeWindow {
      bool inside, told;
      int last;
      public Child(IntPtr bar) {
        CreateParams p = new CreateParams();
        p.Caption = "KoukoumiTaskbarStrip";
        p.ClassStyle = 8; // double clicks
        p.Style = 0x44000000; // child, clips its siblings
        p.ExStyle = 0x08080000; // layered, never activated
        p.Parent = bar;
        p.Width = 1; p.Height = 1;
        CreateHandle(p);
      }
      protected override void WndProc(ref Message m) {
        int x = (short)((long)m.LParam & 0xFFFF);
        switch (m.Msg) {
          case 0x21: m.Result = new IntPtr(3); return; // a click must not take the focus from anything
          case 0x202: Tell("click", x); return;
          case 0x203: Tell("double", x); return;
          case 0x205: Tell("menu", x); return;
          case 0x200:
            if (!inside) {
              inside = true; told = false;
              Track track = new Track();
              track.Size = Marshal.SizeOf(track); track.Flags = 3; track.Window = Handle; track.Time = 350; // leaving and resting
              TrackMouseEvent(ref track);
            } else if (told && Math.Abs(x - last) > 3) { last = x; Tell("hover", x); }
            return;
          case 0x2A1: told = true; last = x; Tell("hover", x); return;
          case 0x2A3: inside = false; told = false; Tell("leave", 0); return;
        }
        base.WndProc(ref m);
      }
    }

    // ----- the measuring thread -----
    static CacheRequest cache;
    static Condition buttons;
    static List<int> Buttons(IntPtr window) {
      List<int> found = new List<int>();
      AutomationElement root = AutomationElement.FromHandle(window); // before the cache is on: with it on, only a copy without children comes back
      using (cache.Activate())
        foreach (AutomationElement button in root.FindAll(TreeScope.Descendants, buttons)) {
          System.Windows.Rect r = button.Cached.BoundingRectangle;
          if (!r.IsEmpty && r.Width > 0 && r.Height > 0) { found.Add((int)Math.Floor(r.Left)); found.Add((int)Math.Ceiling(r.Right)); }
        }
      return found;
    }

    static void Measure() {
      MatchExplorer();
      cache = new CacheRequest();
      cache.Add(AutomationElement.BoundingRectangleProperty);
      cache.AutomationElementMode = AutomationElementMode.None;
      buttons = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);
      IntPtr inner = IntPtr.Zero; int round = 0;
      List<int> kept = null; // null: never measured. It stays hidden until then rather than cover a button
      IntPtr keptFor = IntPtr.Zero;
      int fails = 0;
      while (true) {
        bool on; lock (gate) on = wanted;
        IntPtr bar = on ? Bar() : IntPtr.Zero;
        if (bar != IntPtr.Zero) {
          try {
            // Windows 11 keeps every button in one inner window, and asking only that one costs a sixth.
            // The whole bar is still asked every 20th time, and always when the inner one has fewer
            List<int> found;
            if (keptFor != bar || round++ % 20 == 0 || inner == IntPtr.Zero || !IsWindow(inner)) {
              found = Buttons(bar);
              inner = FindWindowEx(bar, IntPtr.Zero, "Windows.UI.Composition.DesktopWindowContentBridge", null);
              if (inner != IntPtr.Zero && Buttons(inner).Count < found.Count) inner = IntPtr.Zero;
            } else found = Buttons(inner);
            if (found.Count == 0) throw new InvalidOperationException("no buttons found on the taskbar"); // there is always Start
            kept = found; keptFor = bar; fails = 0;
          } catch (Exception e) { // Explorer is restarting: keep what was known of this taskbar for a while
            if (keptFor != bar || ++fails > 10) kept = null;
            if (kept == null) {
              lock (gate) measured = false;
              if (++fails > 5) { State = "error"; Error = e.Message; }
              Wake();
              Thread.Sleep(1000);
              continue;
            }
          }
          List<int> all = new List<int>(kept);
          // strips other programs put into the taskbar
          uint explorer = OwnerOf(bar); IntPtr mine = Window(), next = IntPtr.Zero; Box box;
          while ((next = FindWindowEx(bar, next, null, null)) != IntPtr.Zero)
            if (next != mine && IsWindowVisible(next) && OwnerOf(next) != explorer && GetWindowRect(next, out box) && box.Right > box.Left) { all.Add(box.Left); all.Add(box.Right); }
          int[] now = all.ToArray(); bool changed;
          lock (gate) {
            changed = !measured || now.Length != spans.Length;
            for (int i = 0; !changed && i < now.Length; i++) changed = now[i] != spans[i];
            spans = now; measured = true;
          }
          if (changed) Wake();
        }
        Thread.Sleep(1000);
      }
    }
  }
}
'@

$script:stripReady = $false
function Initialize-Strip {
  if ($script:stripReady) { return }
  Add-Type -ReferencedAssemblies System.Windows.Forms, WindowsBase, UIAutomationClient, UIAutomationTypes -TypeDefinition $stripCode
  $script:stripReady = $true
}

function Get-StripLook($theme) {
  $light = $theme -eq 'light' # the taskbar's theme is separate from the apps'
  if (-not $theme) { try { $light = (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize').SystemUsesLightTheme -eq 1 } catch {} }
  if ($light) { return @{ name = 'light'; ink = '#191919'; warn = '#8A4B00'; crit = '#B3261E'; halo = '#FFFFFF'; busy = '#1E9E3A'; waiting = '#C56A00' } }
  @{ name = 'dark'; ink = '#FFFFFF'; warn = '#FFD04D'; crit = '#FF8A80'; halo = '#000000'; busy = '#5CD666'; waiting = '#FFA726' }
}

# one account: its logo and one or two numbers above each other
function New-StripCell($item, $look) {
  $cell = New-Object System.Windows.Controls.StackPanel
  $cell.Orientation = 'Horizontal'
  $cell.Margin = '6,0'
  $cell.VerticalAlignment = 'Center'
  if ($item.dim) { $cell.Opacity = 0.55 }
  $shape = Get-Shape ([string]$item.logoPath)
  $source = $null
  if (-not $shape) { $source = Get-Logo ([string]$item.logo) }
  $mark = $null
  if ($shape) {
    $mark = New-Object System.Windows.Shapes.Path
    $mark.Data = $shape
    $color = $look.ink
    if ($item.logoColor) { $color = [string]$item.logoColor }
    $mark.Fill = Get-Brush $color
    $mark.Stretch = 'Uniform'
  } elseif ($source) {
    $mark = New-Object System.Windows.Controls.Image
    $mark.Source = $source
    [System.Windows.Media.RenderOptions]::SetBitmapScalingMode($mark, 'HighQuality')
  } else {
    $mark = New-Object System.Windows.Shapes.Ellipse
    $mark.Fill = Get-Brush ([string]$item.color)
  }
  $mark.Width = 18
  $mark.Height = 18
  $mark.Margin = '0,0,6,0'
  $mark.VerticalAlignment = 'Center'
  $spot = New-Object System.Windows.Controls.Grid
  $spot.VerticalAlignment = 'Center'
  $null = $spot.Children.Add($mark)
  if ($item.dot) { # green: working, orange: waiting for an answer
    $dot = New-Object System.Windows.Shapes.Ellipse
    $dot.Width = 7
    $dot.Height = 7
    $dot.HorizontalAlignment = 'Right'
    $dot.VerticalAlignment = 'Bottom'
    $dot.Margin = '0,0,3,-1'
    $dot.Fill = Get-Brush $look[[string]$item.dot]
    $null = $spot.Children.Add($dot)
  }
  $null = $cell.Children.Add($spot)
  $lines = New-Object System.Windows.Controls.StackPanel
  $lines.VerticalAlignment = 'Center'
  foreach ($line in @($item.lines)) {
    $text = New-Object System.Windows.Controls.TextBlock
    $text.Text = [string]$line.text
    $text.FontSize = 12
    $text.FontWeight = 'Bold'
    $text.LineHeight = 14
    $text.LineStackingStrategy = 'BlockLineHeight'
    $color = $look.ink
    if ($line.level -ne 'ok') { $color = $look[[string]$line.level] }
    $text.Foreground = Get-Brush $color
    $null = $lines.Children.Add($text)
  }
  $null = $cell.Children.Add($lines)
  $cell
}

# the whole strip as a picture: its pixels, its size, and where each account ends
function New-StripImage($items, $look, $scale) {
  $row = New-Object System.Windows.Controls.StackPanel
  $row.Orientation = 'Horizontal'
  $row.Height = 36
  $row.SetValue([System.Windows.Documents.TextElement]::FontFamilyProperty, (New-Object System.Windows.Media.FontFamily('Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI')))
  [System.Windows.Media.TextOptions]::SetTextFormattingMode($row, 'Display')
  [System.Windows.Media.TextOptions]::SetTextRenderingMode($row, 'Grayscale')
  $row.UseLayoutRounding = $true
  # keeps it readable on a see-through taskbar over a bright wallpaper
  $halo = New-Object System.Windows.Media.Effects.DropShadowEffect
  $halo.Color = [System.Windows.Media.ColorConverter]::ConvertFromString($look.halo)
  $halo.ShadowDepth = 0
  $halo.BlurRadius = 5
  $halo.Opacity = 0.55
  $row.Effect = $halo
  foreach ($item in @($items)) { $null = $row.Children.Add((New-StripCell $item $look)) }
  $back = New-Object System.Windows.Controls.Border
  $back.Background = Get-Brush '#01808080' # fully clear pixels would let the clicks through
  $back.Child = $row
  $back.Measure((New-Object System.Windows.Size([double]::PositiveInfinity, 36)))
  $size = $back.DesiredSize
  $back.Arrange((New-Object System.Windows.Rect(0, 0, $size.Width, 36)))
  $back.UpdateLayout()
  $ends = @()
  $x = 0
  foreach ($cell in $row.Children) { $x += $cell.DesiredSize.Width; $ends += [int][math]::Round($x * $scale) }
  $wide = [int][math]::Ceiling($size.Width * $scale)
  $high = [int][math]::Round(36 * $scale)
  $bitmap = New-Object System.Windows.Media.Imaging.RenderTargetBitmap($wide, $high, (96 * $scale), (96 * $scale), [System.Windows.Media.PixelFormats]::Pbgra32)
  $bitmap.Render($back)
  $pixels = New-Object byte[] ($wide * $high * 4)
  $bitmap.CopyPixels($pixels, $wide * 4, 0)
  @{ pixels = $pixels; width = $wide; height = $high; ends = $ends; bitmap = $bitmap }
}

$script:stripSign = ''
$script:stripEnds = @()
function Sync-Strip {
  $strip = $script:model.strip
  if (-not $strip -or -not $strip.show -or -not @($strip.items).Count) {
    if ($script:stripSign) { $script:stripSign = ''; Hide-StripTip; [Koukoumi.Strip]::Hide() }
    return
  }
  Initialize-Strip
  $look = Get-StripLook
  $scale = [Koukoumi.Strip]::Scale()
  $aligned = $false
  try { $aligned = (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced').TaskbarAl -eq 0 } catch {}
  $drawn = @($strip.items | ForEach-Object { $_ | Select-Object id, logo, logoPath, logoColor, color, dim, dot, lines })
  $sign = (ConvertTo-Json -InputObject $drawn -Compress -Depth 5) + "|$($look.name)|$scale|$aligned|$($strip.side)"
  if ($sign -eq $script:stripSign) { return }
  $image = New-StripImage $strip.items $look $scale
  $script:stripEnds = $image.ends
  [Koukoumi.Strip]::Show($image.pixels, $image.width, $image.height, ($strip.side -eq 'left'), $aligned, [System.Windows.Threading.Dispatcher]::CurrentDispatcher, $onStrip)
  $script:stripSign = $sign
}

function Get-StripState {
  if (-not $script:stripReady) { return 'off' }
  [Koukoumi.Strip]::State
}

# ----- pointing at an account: what its two numbers are, above the taskbar, drawn like the widget -----
$stripTip = New-Object System.Windows.Controls.Primitives.Popup
$stripTip.AllowsTransparency = $true
$stripTip.Placement = 'AbsolutePoint'
$stripTip.StaysOpen = $true
$stripTip.Focusable = $false
$stripTip.IsHitTestVisible = $false
$script:stripTipFor = ''

function Hide-StripTip { $stripTip.IsOpen = $false; $script:stripTipFor = '' }

function New-StripTip($item) {
  $list = New-Object System.Windows.Controls.StackPanel
  $first = $true
  foreach ($line in @($item.tip)) {
    $text = New-Object System.Windows.Controls.TextBlock
    $text.Text = [string]$line
    $text.FontSize = 12
    $text.Margin = '0,2,0,0'
    $text.Foreground = Get-Brush $pal.ink2
    if ($first) { $text.FontWeight = 'SemiBold'; $text.Foreground = Get-Brush $pal.ink; $text.Margin = '0'; $first = $false }
    $null = $list.Children.Add($text)
  }
  $box = New-Object System.Windows.Controls.Border
  $box.Child = $list
  $box.Padding = '10,7'
  $box.CornerRadius = 8
  $box.BorderThickness = 1
  $box.BorderBrush = Get-Brush $pal.line
  $box.Background = Get-Brush $pal.card
  $box.SetValue([System.Windows.Documents.TextElement]::FontFamilyProperty, (New-Object System.Windows.Media.FontFamily('Segoe UI, Microsoft YaHei UI')))
  [System.Windows.Media.TextOptions]::SetTextFormattingMode($box, 'Display')
  $box
}

function Show-StripTip($x) {
  $items = @($script:model.strip.items)
  $at = 0
  while ($at -lt $script:stripEnds.Count - 1 -and $x -ge $script:stripEnds[$at]) { $at++ }
  $bounds = [Koukoumi.Strip]::Bounds()
  if (-not $bounds -or $at -ge $items.Count) { Hide-StripTip; return }
  $item = $items[$at]
  if ($stripTip.IsOpen -and $script:stripTipFor -eq [string]$item.id) { return }
  $box = New-StripTip $item
  $box.Measure((New-Object System.Windows.Size(400, 400)))
  $start = 0
  if ($at -gt 0) { $start = $script:stripEnds[$at - 1] }
  $middle = $bounds[0] + ($start + $script:stripEnds[$at]) / 2
  $stripTip.IsOpen = $false
  $stripTip.Child = $box
  $stripTip.HorizontalOffset = [math]::Max(4, $middle / $systemScale - $box.DesiredSize.Width / 2)
  $stripTip.VerticalOffset = $bounds[1] / $systemScale - $box.DesiredSize.Height - 12
  $stripTip.IsOpen = $true
  $script:stripTipFor = [string]$item.id
}

# the same clicks as on the tray icon
$onStrip = [Action[string, int]]{
  param($what, $x)
  try {
    switch ($what) {
      'hover' { if (-not ($script:menu -and $script:menu.IsOpen)) { Show-StripTip $x } }
      'leave' { Hide-StripTip }
      'click' { Hide-StripTip; Invoke-TrayClick }
      'double' { Hide-StripTip; Invoke-TrayDouble }
      'menu' { Hide-StripTip; Show-Menu '' }
    }
  } catch { Write-Log $_ }
}
