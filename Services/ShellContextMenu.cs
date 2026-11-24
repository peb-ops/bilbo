using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace Bilbo.Services;

/// <summary>Shows the real Explorer right-click menu (Open with, Send to, 7-Zip, Git, etc.) for one or more items.</summary>
public static class ShellContextMenu
{
    #region Interop

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214E6-0000-0000-C000-000000000046")]
    interface IShellFolder
    {
        [PreserveSig] int ParseDisplayName(IntPtr hwnd, IntPtr pbc, [MarshalAs(UnmanagedType.LPWStr)] string pszDisplayName, IntPtr pchEaten, out IntPtr ppidl, IntPtr pdwAttributes);
        [PreserveSig] int EnumObjects(IntPtr hwnd, int grfFlags, out IntPtr ppenumIDList);
        [PreserveSig] int BindToObject(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int BindToStorage(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int CompareIDs(IntPtr lParam, IntPtr pidl1, IntPtr pidl2);
        [PreserveSig] int CreateViewObject(IntPtr hwndOwner, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetAttributesOf(uint cidl, [MarshalAs(UnmanagedType.LPArray)] IntPtr[] apidl, ref uint rgfInOut);
        [PreserveSig] int GetUIObjectOf(IntPtr hwndOwner, uint cidl, [MarshalAs(UnmanagedType.LPArray)] IntPtr[] apidl, ref Guid riid, IntPtr rgfReserved, out IntPtr ppv);
        [PreserveSig] int GetDisplayNameOf(IntPtr pidl, uint uFlags, IntPtr pName);
        [PreserveSig] int SetNameOf(IntPtr hwnd, IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string pszName, uint uFlags, out IntPtr ppidlOut);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214E4-0000-0000-C000-000000000046")]
    interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
        [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX pici);
        [PreserveSig] int GetCommandString(UIntPtr idCmd, uint uType, IntPtr pReserved, IntPtr pszName, uint cchMax);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F4-0000-0000-C000-000000000046")]
    interface IContextMenu2
    {
        [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
        [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX pici);
        [PreserveSig] int GetCommandString(UIntPtr idCmd, uint uType, IntPtr pReserved, IntPtr pszName, uint cchMax);
        [PreserveSig] int HandleMenuMsg(uint uMsg, IntPtr wParam, IntPtr lParam);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("BCFCE0A0-EC17-11D0-8D10-00A0C90F2719")]
    interface IContextMenu3
    {
        [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
        [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX pici);
        [PreserveSig] int GetCommandString(UIntPtr idCmd, uint uType, IntPtr pReserved, IntPtr pszName, uint cchMax);
        [PreserveSig] int HandleMenuMsg(uint uMsg, IntPtr wParam, IntPtr lParam);
        [PreserveSig] int HandleMenuMsg2(uint uMsg, IntPtr wParam, IntPtr lParam, out IntPtr plResult);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct CMINVOKECOMMANDINFOEX
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        public IntPtr lpVerb;
        [MarshalAs(UnmanagedType.LPStr)] public string? lpParameters;
        [MarshalAs(UnmanagedType.LPStr)] public string? lpDirectory;
        public int nShow;
        public uint dwHotKey;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.LPStr)] public string? lpTitle;
        public IntPtr lpVerbW;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpParametersW;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpDirectoryW;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpTitleW;
        public POINT ptInvoke;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHParseDisplayName(string pszName, IntPtr pbc, out IntPtr ppidl, uint sfgaoIn, out uint psfgaoOut);

    [DllImport("shell32.dll")]
    static extern int SHBindToParent(IntPtr pidl, ref Guid riid, out IntPtr ppv, out IntPtr ppidlLast);

    [DllImport("shell32.dll")]
    static extern IntPtr ILFindLastID(IntPtr pidl);

    [DllImport("user32.dll")] static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll")] static extern bool DestroyMenu(IntPtr hMenu);
    [DllImport("user32.dll")] static extern int TrackPopupMenuEx(IntPtr hMenu, uint flags, int x, int y, IntPtr hwnd, IntPtr lptpm);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT pt);

    const uint CMF_NORMAL = 0, CMF_EXPLORE = 0x4, CMF_CANRENAME = 0x10, CMF_EXTENDEDVERBS = 0x100;
    const uint TPM_RIGHTBUTTON = 0x2, TPM_RETURNCMD = 0x100;
    const uint CMIC_MASK_UNICODE = 0x4000, CMIC_MASK_SHIFT_DOWN = 0x10000000,
               CMIC_MASK_PTINVOKE = 0x20000000, CMIC_MASK_CONTROL_DOWN = 0x40000000;
    const uint GCS_VERBW = 4;
    const int WM_DRAWITEM = 0x2B, WM_MEASUREITEM = 0x2C, WM_INITMENUPOPUP = 0x117, WM_MENUCHAR = 0x120;
    const int FirstId = 1, LastId = 0x7FFF;

    static readonly Guid IID_IShellFolder = new("000214E6-0000-0000-C000-000000000046");
    static readonly Guid IID_IContextMenu = new("000214E4-0000-0000-C000-000000000046");

    #endregion

    /// <summary>
    /// Shows the menu at the mouse cursor. All paths must share one parent folder.
    /// Returns the chosen verb (e.g. "rename" is not invoked, so the caller can rename itself), or null.
    /// </summary>
    public static string? Show(Window owner, IReadOnlyList<string> paths, bool extendedVerbs)
    {
        if (paths.Count == 0) return null;
        IntPtr hwnd = new WindowInteropHelper(owner).Handle;
        var pidls = new List<IntPtr>();
        IntPtr hMenu = IntPtr.Zero;
        object? parentObj = null;
        IContextMenu? menu = null;
        HwndSource? source = null;
        HwndSourceHook? hook = null;

        try
        {
            foreach (var p in paths)
            {
                Marshal.ThrowExceptionForHR(SHParseDisplayName(p, IntPtr.Zero, out var pidl, 0, out _));
                pidls.Add(pidl);
            }

            var iidFolder = IID_IShellFolder;
            Marshal.ThrowExceptionForHR(SHBindToParent(pidls[0], ref iidFolder, out var pParent, out _));
            parentObj = Marshal.GetObjectForIUnknown(pParent);
            Marshal.Release(pParent);
            var parent = (IShellFolder)parentObj;

            var children = pidls.Select(ILFindLastID).ToArray();
            var iidMenu = IID_IContextMenu;
            Marshal.ThrowExceptionForHR(parent.GetUIObjectOf(hwnd, (uint)children.Length, children, ref iidMenu, IntPtr.Zero, out var pMenu));
            menu = (IContextMenu)Marshal.GetObjectForIUnknown(pMenu);
            Marshal.Release(pMenu);

            var menu2 = menu as IContextMenu2;
            var menu3 = menu as IContextMenu3;

            hMenu = CreatePopupMenu();
            uint flags = CMF_NORMAL | CMF_EXPLORE | CMF_CANRENAME | (extendedVerbs ? CMF_EXTENDEDVERBS : 0);
            Marshal.ThrowExceptionForHR(menu.QueryContextMenu(hMenu, 0, FirstId, LastId, flags));

            // Owner-drawn submenus ("Send to", "Open with", icons) need these messages forwarded.
            source = HwndSource.FromHwnd(hwnd);
            hook = (IntPtr _, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (msg is WM_INITMENUPOPUP or WM_DRAWITEM or WM_MEASUREITEM or WM_MENUCHAR)
                {
                    if (menu3 != null)
                    {
                        if (menu3.HandleMenuMsg2((uint)msg, wParam, lParam, out var result) == 0)
                        {
                            handled = true;
                            return result;
                        }
                    }
                    else if (menu2 != null && msg != WM_MENUCHAR && menu2.HandleMenuMsg((uint)msg, wParam, lParam) == 0)
                    {
                        handled = true;
                    }
                }
                return IntPtr.Zero;
            };
            source?.AddHook(hook);

            GetCursorPos(out var pt);
            int cmd = TrackPopupMenuEx(hMenu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.X, pt.Y, hwnd, IntPtr.Zero);
            if (cmd < FirstId) return null;

            uint offset = (uint)(cmd - FirstId);
            string? verb = GetVerb(menu, offset);
            if (string.Equals(verb, "rename", StringComparison.OrdinalIgnoreCase)) return "rename";

            var mods = Keyboard.Modifiers;
            var info = new CMINVOKECOMMANDINFOEX
            {
                cbSize = Marshal.SizeOf<CMINVOKECOMMANDINFOEX>(),
                fMask = CMIC_MASK_UNICODE | CMIC_MASK_PTINVOKE
                        | (mods.HasFlag(ModifierKeys.Control) ? CMIC_MASK_CONTROL_DOWN : 0)
                        | (mods.HasFlag(ModifierKeys.Shift) ? CMIC_MASK_SHIFT_DOWN : 0),
                hwnd = hwnd,
                lpVerb = (IntPtr)offset,
                lpVerbW = (IntPtr)offset,
                lpDirectoryW = Path.GetDirectoryName(paths[0]),
                nShow = 1, // SW_SHOWNORMAL
                ptInvoke = pt,
            };
            menu.InvokeCommand(ref info);
            return verb;
        }
        finally
        {
            if (source != null && hook != null) source.RemoveHook(hook);
            if (hMenu != IntPtr.Zero) DestroyMenu(hMenu);
            if (menu != null) Marshal.ReleaseComObject(menu);
            if (parentObj != null) Marshal.ReleaseComObject(parentObj);
            foreach (var p in pidls) Marshal.FreeCoTaskMem(p);
        }
    }

    static string? GetVerb(IContextMenu menu, uint offset)
    {
        IntPtr buffer = Marshal.AllocHGlobal(1024);
        try
        {
            Marshal.WriteInt16(buffer, 0);
            return menu.GetCommandString((UIntPtr)offset, GCS_VERBW, IntPtr.Zero, buffer, 512) == 0
                ? Marshal.PtrToStringUni(buffer)
                : null;
        }
        catch { return null; }
        finally { Marshal.FreeHGlobal(buffer); }
    }
}
