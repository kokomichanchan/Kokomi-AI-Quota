# Finds the main page window that is already open and brings it to the front. ASCII only.
# widget.ps1 dot-sources this; the service runs it with -FocusTitle (exit 0: a window was brought forward).
param([string]$FocusTitle = '')

Add-Type -ReferencedAssemblies System.Windows.Forms, System.Drawing -TypeDefinition @'
using System;
using System.Text;
using System.Threading;
using System.Runtime.InteropServices;
namespace Koukoumi {
  // A window that only blurs what is behind it. The widget lies right on top, so its own edge
  // (smooth, any corner radius) covers the edge of the blurred part. Windows 11 blurs the whole window
  // whatever its region says, so there the system rounds the corners, always by 8, and the window is
  // made a little smaller than the widget until those corners stay inside the widget's rounder ones.
  public class VeilForm : System.Windows.Forms.Form {
    public VeilForm() {
      Text = "KoukoumiAiVeil";
      FormBorderStyle = System.Windows.Forms.FormBorderStyle.None;
      StartPosition = System.Windows.Forms.FormStartPosition.Manual;
      ShowInTaskbar = false;
      BackColor = System.Drawing.Color.Black; // black is see-through where the blur is drawn
      Size = new System.Drawing.Size(1, 1);
      Location = new System.Drawing.Point(-32000, -32000);
    }
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override System.Windows.Forms.CreateParams CreateParams {
      get { // ALT+TAB does not list it, it never becomes the active window
        System.Windows.Forms.CreateParams p = base.CreateParams;
        p.ExStyle |= 0x80 | 0x08000000;
        return p;
      }
    }
  }

  public static class Veil {
    struct Accent { public int State, Flags; public uint Color; public int Animation; }
    struct Data { public int Attribute; public IntPtr Value; public int Size; }
    struct Box { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern int SetWindowCompositionAttribute(IntPtr window, ref Data data);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    [DllImport("user32.dll")] static extern int SetWindowRgn(IntPtr window, IntPtr region, bool redraw);
    [DllImport("gdi32.dll")] static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out Box box);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

    public static void Blur(IntPtr window, int state) {
      Accent accent = new Accent();
      accent.State = state;
      accent.Flags = 0;
      accent.Animation = 0;
      accent.Color = 0x01000000;
      int size = Marshal.SizeOf(accent);
      IntPtr memory = Marshal.AllocHGlobal(size);
      try {
        Marshal.StructureToPtr(accent, memory, false);
        Data data = new Data();
        data.Attribute = 19;
        data.Value = memory;
        data.Size = size;
        SetWindowCompositionAttribute(window, ref data);
      } finally { Marshal.FreeHGlobal(memory); }
    }

    static bool rounded;
    public static void Prepare(IntPtr window) {
      int round = 2, none = unchecked((int)0xFFFFFFFE);
      rounded = DwmSetWindowAttribute(window, 33, ref round, 4) == 0; // fails before Windows 11
      DwmSetWindowAttribute(window, 34, ref none, 4); // no border line of its own
    }

    static int lastWidth, lastHeight, lastRadius;
    // edge: from the widget's window to the card's border; radius: of the card. In pixels
    public static void Follow(IntPtr window, IntPtr widget, double edge, double radius, double scale) {
      Box box;
      if (!GetWindowRect(widget, out box)) return;
      double inside = rounded ? Math.Max(scale, (radius - 8 * scale) * 0.293) : scale;
      int margin = (int)Math.Ceiling(edge + inside);
      int width = box.Right - box.Left - margin * 2, height = box.Bottom - box.Top - margin * 2;
      if (width <= 0 || height <= 0) return;
      int corner = (int)Math.Max(1, radius - inside);
      if (!rounded && (width != lastWidth || height != lastHeight || corner != lastRadius)) {
        SetWindowRgn(window, CreateRoundRectRgn(0, 0, width + 1, height + 1, corner * 2, corner * 2), true);
        lastWidth = width; lastHeight = height; lastRadius = corner;
      }
      bool top = (GetWindowLong(widget, -20) & 8) != 0;
      if (top != ((GetWindowLong(window, -20) & 8) != 0)) SetWindowPos(window, new IntPtr(top ? -1 : -2), 0, 0, 0, 0, 0x213);
      SetWindowPos(window, widget, box.Left + margin, box.Top + margin, width, height, 0x210);
    }
  }

  // Edges and corners of every screen pull the widget in while it is dragged. Where it would be without
  // the pull is worked out from the mouse each time, so dragging a little further away lets go again.
  public static class Magnet {
    struct Spot { public int X, Y; }
    struct Box { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern bool GetCursorPos(out Spot spot);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out Box box);
    public const int Reach = 18;
    public static double Gap = 4; // how far the window's empty margin goes past the edge
    static int startX, startY, offsetX, offsetY;
    static double dots = 1;
    public static bool Moved; // the mouse was really moved, even if the widget stayed where it was

    // the mouse button went down on it
    public static void Grab(IntPtr window, double scale) {
      Spot spot; Box box;
      Moved = false;
      dots = scale;
      if (!GetCursorPos(out spot) || !GetWindowRect(window, out box)) return;
      startX = spot.X; startY = spot.Y;
      offsetX = spot.X - box.Left; offsetY = spot.Y - box.Top;
    }

    public static IntPtr Hook(IntPtr window, int message, IntPtr wide, IntPtr rect, ref bool handled) {
      if (message != 0x216) return IntPtr.Zero; // WM_MOVING
      Spot spot;
      if (!GetCursorPos(out spot)) return IntPtr.Zero;
      if (Math.Abs(spot.X - startX) > 3 || Math.Abs(spot.Y - startY) > 3) Moved = true;
      Box box = (Box)Marshal.PtrToStructure(rect, typeof(Box));
      int width = box.Right - box.Left, height = box.Bottom - box.Top;
      System.Windows.Forms.Screen[] screens = System.Windows.Forms.Screen.AllScreens;
      System.Drawing.Rectangle[] areas = new System.Drawing.Rectangle[screens.Length], bounds = new System.Drawing.Rectangle[screens.Length];
      for (int i = 0; i < screens.Length; i++) { areas[i] = screens[i].WorkingArea; bounds[i] = screens[i].Bounds; }
      System.Drawing.Point at = Pull(spot.X - offsetX, spot.Y - offsetY, width, height, areas, bounds, (int)(Reach * dots), (int)(Gap * dots));
      box.Left = at.X; box.Top = at.Y; box.Right = at.X + width; box.Bottom = at.Y + height;
      Marshal.StructureToPtr(box, rect, false);
      handled = true;
      return new IntPtr(1);
    }

    public static System.Drawing.Point Pull(int x, int y, int width, int height, System.Drawing.Rectangle[] areas, System.Drawing.Rectangle[] bounds, int reach, int gap) {
      int toX = x, toY = y, nearX = reach + 1, nearY = reach + 1, on = 0;
      long closest = long.MaxValue;
      int midX = x + width / 2, midY = y + Math.Min(40, height / 2);
      for (int i = 0; i < areas.Length; i++) {
        System.Drawing.Rectangle a = areas[i];
        if (y < a.Bottom && y + height > a.Top) foreach (int edge in new int[] { a.Left - gap, a.Right - width + gap })
          if (Math.Abs(edge - x) < nearX) { nearX = Math.Abs(edge - x); toX = edge; }
        if (x < a.Right && x + width > a.Left) foreach (int edge in new int[] { a.Bottom - height + gap, a.Top - gap })
          if (Math.Abs(edge - y) < nearY) { nearY = Math.Abs(edge - y); toY = edge; }
        long dx = Math.Max(0, Math.Max(bounds[i].Left - midX, midX - bounds[i].Right + 1)), dy = Math.Max(0, Math.Max(bounds[i].Top - midY, midY - bounds[i].Bottom + 1));
        if (dx * dx + dy * dy < closest) { closest = dx * dx + dy * dy; on = i; }
      }
      if (areas.Length == 0) return new System.Drawing.Point(toX, toY);
      // an outer edge holds it: with no screen beyond, pushing further would only take it out of sight
      System.Drawing.Rectangle area = areas[on], whole = bounds[on];
      int sideX = Math.Min(Math.Max(midX, whole.Left), whole.Right - 1), sideY = Math.Min(Math.Max(midY, whole.Top), whole.Bottom - 1);
      if (toX > area.Right - width + gap && !Beyond(bounds, whole.Right, sideY)) toX = area.Right - width + gap;
      if (toX < area.Left - gap && !Beyond(bounds, whole.Left - 1, sideY)) toX = area.Left - gap;
      if (toY > area.Bottom - height + gap && !Beyond(bounds, sideX, whole.Bottom)) toY = area.Bottom - height + gap;
      if (toY < area.Top - gap && !Beyond(bounds, sideX, whole.Top - 1)) toY = area.Top - gap;
      return new System.Drawing.Point(toX, toY);
    }
    static bool Beyond(System.Drawing.Rectangle[] bounds, int x, int y) {
      foreach (System.Drawing.Rectangle b in bounds) if (b.Contains(x, y)) return true;
      return false;
    }
  }

  public static class MainWindow {
    delegate bool EnumProc(IntPtr window, IntPtr state);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc callback, IntPtr state);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr window, StringBuilder text, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr window, StringBuilder text, int max);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] public static extern bool AllowSetForegroundWindow(int process);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr window, uint message, IntPtr w, IntPtr l);

    struct Spot { public int X, Y; }
    struct Box { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Spot spot);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr window, uint kind);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out Box box);

    // Can the user see most of it right now, or is it minimized or behind something else?
    // The taskbar and its overflow panel do not count: a click on the tray opens them.
    public static bool InView(IntPtr window) {
      Box box;
      if (!IsWindowVisible(window) || IsIconic(window) || !GetWindowRect(window, out box)) return false;
      int mine = 0, others = 0;
      for (int i = 1; i <= 5; i++) for (int j = 1; j <= 5; j++) {
        Spot spot = new Spot();
        spot.X = box.Left + (box.Right - box.Left) * i / 6;
        spot.Y = box.Top + (box.Bottom - box.Top) * j / 6;
        IntPtr hit = GetAncestor(WindowFromPoint(spot), 2);
        if (hit == window) { mine++; continue; }
        if (hit == IntPtr.Zero) continue;
        StringBuilder kind = new StringBuilder(64);
        GetClassName(hit, kind, 64);
        string name = kind.ToString();
        if (!name.StartsWith("Shell_") && !name.StartsWith("TopLevelWindowForOverflow") && !name.StartsWith("NotifyIconOverflow") && !name.StartsWith("Xaml_Windowed")) others++;
      }
      return mine > others;
    }

    // a browser window whose title is the page title, topmost in the window order first
    public static IntPtr Find(string title) {
      IntPtr found = IntPtr.Zero;
      if (String.IsNullOrEmpty(title)) return found;
      EnumWindows(delegate(IntPtr window, IntPtr state) {
        if (!IsWindowVisible(window)) return true;
        StringBuilder kind = new StringBuilder(64);
        GetClassName(window, kind, 64);
        if (!kind.ToString().StartsWith("Chrome_WidgetWin") && kind.ToString() != "MozillaWindowClass") return true;
        StringBuilder text = new StringBuilder(512);
        GetWindowText(window, text, 512);
        string name = text.ToString();
        if (name != title && !name.StartsWith(title + " ")) return true;
        found = window;
        return false;
      }, IntPtr.Zero);
      return found;
    }

    // Closes the page's own windows. Only an exact title: a browser with tabs adds its name
    // to the title, and closing that window would take the other tabs with it.
    public static int Close(string title) {
      int closed = 0;
      if (String.IsNullOrEmpty(title)) return closed;
      EnumWindows(delegate(IntPtr window, IntPtr state) {
        if (!IsWindowVisible(window)) return true;
        StringBuilder kind = new StringBuilder(64);
        GetClassName(window, kind, 64);
        if (!kind.ToString().StartsWith("Chrome_WidgetWin")) return true;
        StringBuilder text = new StringBuilder(512);
        GetWindowText(window, text, 512);
        if (text.ToString() == title && PostMessage(window, 0x10, IntPtr.Zero, IntPtr.Zero)) closed++;
        return true;
      }, IntPtr.Zero);
      return closed;
    }

    public static bool Focus(IntPtr window) { return SetForegroundWindow(window); }

    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr window, int index);

    // The window in use can still be behind another one, and activating it again changes nothing:
    // on top of everything for a moment, then an ordinary window again.
    static void Raise(IntPtr window) {
      if ((GetWindowLong(window, -20) & 8) != 0 || InView(window)) return; // it already stays on top, or is
      SetWindowPos(window, new IntPtr(-1), 0, 0, 0, 0, 0x13);
      SetWindowPos(window, new IntPtr(-2), 0, 0, 0, 0, 0x13);
    }

    public static bool Activate(IntPtr window) {
      if (IsIconic(window)) {
        ShowWindowAsync(window, 9); // restore, and wait for it before asking for the front
        for (int i = 0; i < 50 && IsIconic(window); i++) Thread.Sleep(20);
      }
      for (int attempt = 0; attempt < 3; attempt++) {
        if (attempt > 0) { // Windows refuses a process that is not in front; a tap on ALT lifts that
          keybd_event(0x12, 0, 0, UIntPtr.Zero);
          keybd_event(0x12, 0, 2, UIntPtr.Zero);
        }
        SetForegroundWindow(window);
        for (int i = 0; i < 10; i++) {
          if (GetForegroundWindow() == window) { Raise(window); return true; }
          Thread.Sleep(20);
        }
      }
      Raise(window);
      return false;
    }
  }
}
'@

function Find-MainWindow($title) { [Koukoumi.MainWindow]::Find([string]$title) }
function Close-MainWindow($title) { [void][Koukoumi.MainWindow]::Close([string]$title) }
function Show-Foreground($window) { [void][Koukoumi.MainWindow]::Activate($window) }

if ($FocusTitle) {
  $window = Find-MainWindow $FocusTitle
  if ($window -eq [IntPtr]::Zero) { exit 1 }
  Show-Foreground $window
  exit 0
}
