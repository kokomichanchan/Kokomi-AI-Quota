# Watches one sign-in window from the outside and closes it once the page shows a button that only
# signed-in users get. Reads nothing but whether that button exists (Windows accessibility, as a
# screen reader does); the browser runs without any automation switched on. ASCII only.
# -Switch: it was signed in already (changing the account), so first wait until that button is gone.
param([int]$ProcessId, [string]$Names, [switch]$Switch)
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
public static class SignInWindow {
  delegate bool EnumProc(IntPtr window, IntPtr state);
  [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc callback, IntPtr state);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
  [DllImport("user32.dll")] static extern bool PostMessage(IntPtr window, uint message, IntPtr w, IntPtr l);
  public static IntPtr[] Of(int process) {
    List<IntPtr> found = new List<IntPtr>();
    EnumWindows(delegate(IntPtr window, IntPtr state) {
      uint owner;
      GetWindowThreadProcessId(window, out owner);
      if (owner == process && IsWindowVisible(window)) found.Add(window);
      return true;
    }, IntPtr.Zero);
    return found.ToArray();
  }
  public static void Close(IntPtr window) { PostMessage(window, 0x10, IntPtr.Zero, IntPtr.Zero); } // WM_CLOSE, like the X
}
'@
$element = [System.Windows.Automation.AutomationElement]
$named = @($Names -split '\|' | ForEach-Object { New-Object System.Windows.Automation.PropertyCondition($element::NameProperty, $_) })
$wanted = New-Object System.Windows.Automation.AndCondition(
  (New-Object System.Windows.Automation.PropertyCondition($element::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)),
  (New-Object System.Windows.Automation.OrCondition([System.Windows.Automation.Condition[]]$named)))
$ready = -not $Switch
$seen = 0
$missing = 0
while (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue) {
  Start-Sleep -Milliseconds 1000
  $found = $false
  $windows = [SignInWindow]::Of($ProcessId)
  foreach ($window in $windows) {
    try { if ($element::FromHandle($window).FindFirst([System.Windows.Automation.TreeScope]::Descendants, $wanted)) { $found = $true; break } } catch { }
  }
  if ($found) { $seen++; $missing = 0 } else { $seen = 0; $missing++ }
  if ($missing -ge 4) { $ready = $true }
  if ($ready -and $seen -ge 3) { # it stayed for a moment: the page has saved the sign-in by now
    foreach ($window in $windows) { [SignInWindow]::Close($window) }
    exit 0
  }
}
