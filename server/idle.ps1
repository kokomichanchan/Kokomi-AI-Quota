# Prints how many seconds ago the mouse or keyboard was last used.
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class IdleClock {
  [StructLayout(LayoutKind.Sequential)] struct Info { public uint size; public uint tick; }
  [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref Info info);
  public static uint Seconds() {
    var info = new Info(); info.size = (uint)Marshal.SizeOf(typeof(Info));
    if (!GetLastInputInfo(ref info)) return 0;
    return unchecked((uint)Environment.TickCount - info.tick) / 1000;
  }
}
'@
[IdleClock]::Seconds()
