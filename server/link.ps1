# Writes a shortcut. WScript.Shell only accepts characters of the system's own code page (a Chinese name fails on an
# English Windows), so this talks to IShellLinkW directly. All values come from the environment: AIQ_LNK, AIQ_TARGET, AIQ_ARGS, AIQ_ROOT, AIQ_SHOW.
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
[ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IShellLinkW {
    void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int size, IntPtr data, uint flags);
    void GetIDList(out IntPtr list);
    void SetIDList(IntPtr list);
    void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder text, int size);
    void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
    void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int size);
    void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
    void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int size);
    void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
    void GetHotkey(out short key);
    void SetHotkey(short key);
    void GetShowCmd(out int show);
    void SetShowCmd(int show);
    void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int size, out int index);
    void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string file, int index);
    void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string file, uint reserved);
    void Resolve(IntPtr window, uint flags);
    void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
}
public static class Shortcut {
    public static void Write(string file, string target, string args, string dir, int show) {
        var link = (IShellLinkW)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046")));
        link.SetPath(target); link.SetArguments(args); link.SetWorkingDirectory(dir); link.SetShowCmd(show);
        ((IPersistFile)link).Save(file, true);
    }
}
'@
[Shortcut]::Write($env:AIQ_LNK, $env:AIQ_TARGET, "$env:AIQ_ARGS", $env:AIQ_ROOT, [int]$env:AIQ_SHOW)
