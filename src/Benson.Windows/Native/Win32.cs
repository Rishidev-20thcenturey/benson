using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;

namespace Benson.Windows.Native;

/// <summary>
/// Centralized Win32 P/Invoke declarations, constants, and native structs used across
/// input injection, UI automation, window management, screen vision, clipboard inspection,
/// credential storage, and display brightness/affinity helpers.
/// </summary>
internal static class Win32
{
    internal const string User32 = "user32.dll";
    internal const string Kernel32 = "kernel32.dll";
    internal const string Gdi32 = "gdi32.dll";
    internal const string Advapi32 = "advapi32.dll";
    internal const string Dwmapi = "dwmapi.dll";
    internal const string Shcore = "shcore.dll";
    internal const string Winmm = "winmm.dll";
    internal const string Dxva2 = "dxva2.dll";

    // Hooks & messages
    internal const int WH_KEYBOARD_LL = 13;
    internal const int WH_MOUSE_LL = 14;
    internal const uint WM_QUIT = 0x0012;
    internal const uint WM_SETTINGCHANGE = 0x001A;
    internal const uint WM_NCHITTEST = 0x0084;
    internal const int HTCAPTION = 2;
    internal const int HTSYSMENU = 3;
    internal const int HTMINBUTTON = 8;
    internal const int HTMAXBUTTON = 9;
    internal const int HTCLOSE = 20;
    internal const uint WM_KEYDOWN = 0x0100;
    internal const uint WM_KEYUP = 0x0101;
    internal const uint WM_SYSKEYDOWN = 0x0104;
    internal const uint WM_SYSKEYUP = 0x0105;
    internal const uint WM_MOUSEMOVE = 0x0200;
    internal const uint WM_LBUTTONDOWN = 0x0201;
    internal const uint WM_LBUTTONUP = 0x0202;
    internal const uint WM_RBUTTONDOWN = 0x0204;
    internal const uint WM_RBUTTONUP = 0x0205;

    internal const uint LLKHF_EXTENDED = 0x01;
    internal const uint LLKHF_INJECTED = 0x10;
    internal const uint LLKHF_ALTDOWN = 0x20;
    internal const uint LLKHF_UP = 0x80;
    internal const uint LLMHF_INJECTED = 0x01;
    internal const uint PM_NOREMOVE = 0x0000;

    // Per-process random non-zero tag stamped onto dwExtraInfo of all synthetic SendInput events.
    internal static readonly IntPtr ProcessSyntheticEventTag = GenerateSyntheticEventTag();

    // SendInput
    internal const uint INPUT_MOUSE = 0;
    internal const uint INPUT_KEYBOARD = 1;
    internal const uint INPUT_HARDWARE = 2;

    internal const uint MOUSEEVENTF_MOVE = 0x0001;
    internal const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    internal const uint MOUSEEVENTF_LEFTUP = 0x0004;
    internal const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    internal const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    internal const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    internal const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    internal const uint MOUSEEVENTF_WHEEL = 0x0800;
    internal const uint MOUSEEVENTF_HWHEEL = 0x1000;
    internal const uint MOUSEEVENTF_MOVE_NOCOALESCE = 0x2000;
    internal const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    internal const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    internal const int WHEEL_DELTA = 120;

    internal const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    internal const uint KEYEVENTF_KEYUP = 0x0002;
    internal const uint KEYEVENTF_UNICODE = 0x0004;
    internal const uint KEYEVENTF_SCANCODE = 0x0008;
    internal const uint MAPVK_VK_TO_VSC = 0;

    // Virtual keys
    internal const ushort VK_BACK = 0x08;
    internal const ushort VK_TAB = 0x09;
    internal const ushort VK_RETURN = 0x0D;
    internal const ushort VK_SHIFT = 0x10;
    internal const ushort VK_CONTROL = 0x11;
    internal const ushort VK_MENU = 0x12;
    internal const ushort VK_PAUSE = 0x13;
    internal const ushort VK_CAPITAL = 0x14;
    internal const ushort VK_ESCAPE = 0x1B;
    internal const ushort VK_SPACE = 0x20;
    internal const ushort VK_PRIOR = 0x21;
    internal const ushort VK_NEXT = 0x22;
    internal const ushort VK_END = 0x23;
    internal const ushort VK_HOME = 0x24;
    internal const ushort VK_LEFT = 0x25;
    internal const ushort VK_UP = 0x26;
    internal const ushort VK_RIGHT = 0x27;
    internal const ushort VK_DOWN = 0x28;
    internal const ushort VK_SNAPSHOT = 0x2C;
    internal const ushort VK_INSERT = 0x2D;
    internal const ushort VK_DELETE = 0x2E;
    internal const ushort VK_LWIN = 0x5B;
    internal const ushort VK_RWIN = 0x5C;
    internal const ushort VK_APPS = 0x5D;
    internal const ushort VK_F1 = 0x70;
    internal const ushort VK_F13 = 0x7C;
    internal const ushort VK_F24 = 0x87;
    internal const ushort VK_NUMLOCK = 0x90;
    internal const ushort VK_SCROLL = 0x91;
    internal const ushort VK_LSHIFT = 0xA0;
    internal const ushort VK_RSHIFT = 0xA1;
    internal const ushort VK_LCONTROL = 0xA2;
    internal const ushort VK_RCONTROL = 0xA3;
    internal const ushort VK_LMENU = 0xA4;
    internal const ushort VK_RMENU = 0xA5;
    internal const ushort VK_VOLUME_MUTE = 0xAD;
    internal const ushort VK_VOLUME_DOWN = 0xAE;
    internal const ushort VK_VOLUME_UP = 0xAF;
    internal const ushort VK_MEDIA_NEXT_TRACK = 0xB0;
    internal const ushort VK_MEDIA_PREV_TRACK = 0xB1;
    internal const ushort VK_MEDIA_STOP = 0xB2;
    internal const ushort VK_MEDIA_PLAY_PAUSE = 0xB3;
    internal const ushort VK_OEM_1 = 0xBA;      // ;:
    internal const ushort VK_OEM_PLUS = 0xBB;   // =+
    internal const ushort VK_OEM_COMMA = 0xBC;  // ,<
    internal const ushort VK_OEM_MINUS = 0xBD;  // -_
    internal const ushort VK_OEM_PERIOD = 0xBE; // .>
    internal const ushort VK_OEM_2 = 0xBF;      // /?
    internal const ushort VK_OEM_3 = 0xC0;      // `~
    internal const ushort VK_OEM_4 = 0xDB;      // [{
    internal const ushort VK_OEM_5 = 0xDC;      // \|
    internal const ushort VK_OEM_6 = 0xDD;      // ]}
    internal const ushort VK_OEM_7 = 0xDE;      // '"

    // Window management
    internal const int SW_HIDE = 0;
    internal const int SW_SHOWNORMAL = 1;
    internal const int SW_SHOWMINIMIZED = 2;
    internal const int SW_SHOWMAXIMIZED = 3;
    internal const int SW_MAXIMIZE = 3;
    internal const int SW_SHOWNOACTIVATE = 4;
    internal const int SW_SHOW = 5;
    internal const int SW_MINIMIZE = 6;
    internal const int SW_RESTORE = 9;

    internal const uint SWP_NOSIZE = 0x0001;
    internal const uint SWP_NOMOVE = 0x0002;
    internal const uint SWP_NOZORDER = 0x0004;
    internal const uint SWP_NOACTIVATE = 0x0010;
    internal const uint SWP_FRAMECHANGED = 0x0020;
    internal const uint SWP_SHOWWINDOW = 0x0040;
    internal const uint SWP_ASYNCWINDOWPOS = 0x4000;

    internal const int GWL_EXSTYLE = -20;
    internal const int GWL_STYLE = -16;
    internal const uint WS_EX_TOOLWINDOW = 0x00000080;
    internal const uint WS_EX_NOACTIVATE = 0x08000000;
    internal const uint WS_EX_TRANSPARENT = 0x00000020;
    internal const uint WS_EX_LAYERED = 0x00080000;
    internal const uint WS_CHILD = 0x40000000;
    internal const uint WS_DISABLED = 0x08000000;

    internal const uint GA_ROOT = 2;
    internal const uint ASFW_ANY = 0xFFFFFFFF;
    internal const uint WDA_NONE = 0x00000000;
    internal const uint WDA_MONITOR = 0x00000001;
    internal const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    internal const uint SMTO_ABORTIFHUNG = 0x0002;
    internal static readonly IntPtr HWND_BROADCAST = new(0xFFFF);

    // System metrics
    internal const int SM_CXSCREEN = 0;
    internal const int SM_CYSCREEN = 1;
    internal const int SM_XVIRTUALSCREEN = 76;
    internal const int SM_YVIRTUALSCREEN = 77;
    internal const int SM_CXVIRTUALSCREEN = 78;
    internal const int SM_CYVIRTUALSCREEN = 79;

    // DWM
    internal const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    internal const int DWMWA_CLOAKED = 14;
    internal const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    // Monitor / DPI
    internal const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    internal const int MDT_EFFECTIVE_DPI = 0;

    // GDI
    internal const int SRCCOPY = 0x00CC0020;
    internal const int CAPTUREBLT = 0x40000000;

    // Credentials
    internal const uint CRED_TYPE_GENERIC = 1;
    internal const uint CRED_PERSIST_SESSION = 1;
    internal const uint CRED_PERSIST_LOCAL_MACHINE = 2;
    internal const uint CRED_PERSIST_ENTERPRISE = 3;
    internal const int ERROR_NOT_FOUND = 1168;

    // Clipboard
    internal const uint CF_UNICODETEXT = 13;

    // Toolhelp
    internal const uint TH32CS_SNAPPROCESS = 0x00000002;
    internal const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    // Delegates
    internal delegate IntPtr LowLevelProc(int nCode, IntPtr wParam, IntPtr lParam);
    internal delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    // Structs
    [StructLayout(LayoutKind.Sequential)]
    internal struct POINT
    {
        public int X;
        public int Y;

        public POINT(int x, int y)
        {
            X = x;
            Y = y;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public UIntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
        public uint lPrivate;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct INPUT
    {
        public uint type;
        public INPUTUNION u;
    }

    [StructLayout(LayoutKind.Explicit)]
    internal struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct CREDENTIAL
    {
        public uint Flags;
        public uint Type;
        [MarshalAs(UnmanagedType.LPWStr)] public string TargetName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Comment;
        public FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        [MarshalAs(UnmanagedType.LPWStr)] public string? TargetAlias;
        [MarshalAs(UnmanagedType.LPWStr)] public string? UserName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct PHYSICAL_MONITOR
    {
        public IntPtr hPhysicalMonitor;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szPhysicalMonitorDescription;
    }

    // user32.dll — Input & hooks
    [DllImport(User32, SetLastError = true)]
    internal static extern uint SendInput(uint nInputs, [In] INPUT[] pInputs, int cbSize);

    [DllImport(User32, EntryPoint = "SetWindowsHookExW", SetLastError = true)]
    internal static extern IntPtr SetWindowsHookEx(int idHook, LowLevelProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport(User32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport(User32)]
    internal static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport(User32, EntryPoint = "GetMessageW", SetLastError = true)]
    internal static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport(User32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool PeekMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport(User32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport(User32, EntryPoint = "DispatchMessageW")]
    internal static extern IntPtr DispatchMessage(ref MSG lpMsg);

    [DllImport(User32, EntryPoint = "PostThreadMessageW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool PostThreadMessage(uint idThread, uint msg, UIntPtr wParam, IntPtr lParam);

    [DllImport(User32)]
    internal static extern short GetAsyncKeyState(int vKey);

    [DllImport(User32)]
    internal static extern short GetKeyState(int nVirtKey);

    [DllImport(User32, CharSet = CharSet.Unicode)]
    internal static extern short VkKeyScanExW(char ch, IntPtr dwhkl);

    [DllImport(User32)]
    internal static extern IntPtr GetKeyboardLayout(uint idThread);

    [DllImport(User32)]
    internal static extern uint MapVirtualKeyW(uint uCode, uint uMapType);

    // user32.dll — Windows & cursor
    [DllImport(User32)]
    internal static extern IntPtr GetForegroundWindow();

    [DllImport(User32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport(User32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport(User32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport(User32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsIconic(IntPtr hWnd);

    [DllImport(User32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsZoomed(IntPtr hWnd);

    [DllImport(User32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsWindow(IntPtr hWnd);

    [DllImport(User32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport(User32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport(User32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport(User32)]
    internal static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport(User32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport(User32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport(User32, CharSet = CharSet.Unicode)]
    internal static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport(User32, CharSet = CharSet.Unicode)]
    internal static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport(User32, CharSet = CharSet.Unicode)]
    internal static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport(User32, EntryPoint = "GetWindowLongW", SetLastError = true)]
    internal static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport(User32, SetLastError = true)]
    internal static extern int GetWindowLongW(IntPtr hWnd, int nIndex);

    [DllImport(User32)]
    internal static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    [DllImport(User32)]
    internal static extern IntPtr WindowFromPoint(POINT point);

    [DllImport(User32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport(User32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetCursorPos(int x, int y);

    [DllImport(User32)]
    internal static extern int GetSystemMetrics(int nIndex);

    [DllImport(User32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);

    [DllImport(User32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool AllowSetForegroundWindow(uint dwProcessId);

    [DllImport(User32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetWindowDisplayAffinity(IntPtr hWnd, out uint dwAffinity);

    [DllImport(User32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    [DllImport(User32)]
    internal static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport(User32)]
    internal static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport(User32, CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern IntPtr SendMessageTimeoutW(
        IntPtr hWnd,
        uint msg,
        UIntPtr wParam,
        string lParam,
        uint fuFlags,
        uint uTimeout,
        out UIntPtr lpdwResult);

    [DllImport(User32, CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern IntPtr SendMessageTimeoutW(
        IntPtr hWnd,
        uint msg,
        UIntPtr wParam,
        IntPtr lParam,
        uint fuFlags,
        uint uTimeout,
        out UIntPtr lpdwResult);

    // user32.dll — Clipboard
    [DllImport(User32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport(User32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CloseClipboard();

    [DllImport(User32)]
    internal static extern uint EnumClipboardFormats(uint format);

    [DllImport(User32, CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern uint RegisterClipboardFormatW(string lpszFormat);

    [DllImport(User32, CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern int GetClipboardFormatNameW(uint format, StringBuilder lpszFormatName, int cchMaxCount);

    [DllImport(User32, SetLastError = true)]
    internal static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport(User32)]
    internal static extern uint GetClipboardSequenceNumber();

    // kernel32.dll
    [DllImport(Kernel32)]
    internal static extern uint GetCurrentThreadId();

    [DllImport(Kernel32, CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport(Kernel32, SetLastError = true)]
    internal static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport(Kernel32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport(Kernel32, SetLastError = true)]
    internal static extern UIntPtr GlobalSize(IntPtr hMem);

    [DllImport(Kernel32, SetLastError = true)]
    internal static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport(Kernel32, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport(Kernel32, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport(Kernel32, SetLastError = true)]
    internal static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport(Kernel32, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport(Kernel32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CloseHandle(IntPtr hObject);

    // gdi32.dll
    [DllImport(Gdi32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest, IntPtr hdcSrc, int xSrc, int ySrc, int rop);

    [DllImport(Gdi32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DeleteObject(IntPtr hObject);

    [DllImport(Gdi32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DeleteDC(IntPtr hdc);

    // advapi32.dll — Windows Credential Manager
    [DllImport(Advapi32, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CredWriteW([In] ref CREDENTIAL userCredential, uint flags);

    [DllImport(Advapi32, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CredReadW(string target, uint type, uint reservedFlag, out IntPtr credentialPtr);

    [DllImport(Advapi32, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CredDeleteW(string target, uint type, uint flags);

    [DllImport(Advapi32)]
    internal static extern void CredFree(IntPtr buffer);

    // dwmapi.dll
    [DllImport(Dwmapi)]
    internal static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport(Dwmapi)]
    internal static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    // shcore.dll
    [DllImport(Shcore)]
    internal static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    // winmm.dll
    [DllImport(Winmm)]
    internal static extern uint timeBeginPeriod(uint uMilliseconds);

    [DllImport(Winmm)]
    internal static extern uint timeEndPeriod(uint uMilliseconds);

    // dxva2.dll — DDC/CI monitor brightness
    [DllImport(Dxva2, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint pdwNumberOfPhysicalMonitors);

    [DllImport(Dxva2, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint dwPhysicalMonitorArraySize, [Out] PHYSICAL_MONITOR[] pPhysicalMonitorArray);

    [DllImport(Dxva2, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DestroyPhysicalMonitors(uint dwPhysicalMonitorArraySize, [In] PHYSICAL_MONITOR[] pPhysicalMonitorArray);

    [DllImport(Dxva2, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetMonitorBrightness(IntPtr hMonitor, out uint pdwMinimumBrightness, out uint pdwCurrentBrightness, out uint pdwMaximumBrightness);

    [DllImport(Dxva2, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetMonitorBrightness(IntPtr hMonitor, uint dwNewBrightness);

    private static IntPtr GenerateSyntheticEventTag()
    {
        while (true)
        {
            byte[] bytes = RandomNumberGenerator.GetBytes(8);
            long value = BinaryPrimitives.ReadInt64LittleEndian(bytes);
            nint tag = unchecked((nint)value);
            if (tag != 0) return tag;
        }
    }

    // Shared small helpers
    internal static string ReadWindowClassName(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return string.Empty;
        try
        {
            var sb = new StringBuilder(256);
            int copied = GetClassNameW(hwnd, sb, sb.Capacity);
            return copied > 0 ? sb.ToString(0, copied) : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    internal static string ReadWindowText(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return string.Empty;
        try
        {
            int len = GetWindowTextLengthW(hwnd);
            if (len <= 0) return string.Empty;
            int cap = Math.Min(len + 1, 2048);
            var sb = new StringBuilder(cap);
            int copied = GetWindowTextW(hwnd, sb, cap);
            return copied > 0 ? sb.ToString(0, copied) : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    internal static bool IsWindowCloaked(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            int hr = DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int));
            return hr == 0 && cloaked != 0;
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryGetVisibleWindowBounds(IntPtr hwnd, out RECT rect)
    {
        if (hwnd == IntPtr.Zero)
        {
            rect = default;
            return false;
        }
        try
        {
            int hr = DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT ext, Marshal.SizeOf<RECT>());
            if (hr == 0 && ext.Width > 0 && ext.Height > 0)
            {
                rect = ext;
                return true;
            }
        }
        catch
        {
            // Fall back to GetWindowRect below.
        }
        return GetWindowRect(hwnd, out rect) && rect.Width > 0 && rect.Height > 0;
    }

    internal static (int AbsX, int AbsY) ToAbsoluteVirtualDesktop(double x, double y)
    {
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        int vh = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));

        int absX = (int)Math.Round(((x - vx) * 65535.0) / Math.Max(1, vw - 1));
        int absY = (int)Math.Round(((y - vy) * 65535.0) / Math.Max(1, vh - 1));
        return (Math.Clamp(absX, 0, 65535), Math.Clamp(absY, 0, 65535));
    }

    internal static bool IsKeyDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    internal static bool IsClipboardConcealedNative()
    {
        bool opened = false;
        try
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (OpenClipboard(IntPtr.Zero))
                {
                    opened = true;
                    break;
                }
                Thread.Sleep(10);
            }
        }
        catch
        {
            return true;
        }
        // Fail closed when the clipboard cannot be opened for inspection.
        if (!opened) return true;

        try
        {
            uint fmt = 0;
            var nameBuf = new StringBuilder(128);
            while ((fmt = EnumClipboardFormats(fmt)) != 0)
            {
                if (fmt < 0xC000) continue; // Only registered format names can carry privacy markers.
                nameBuf.Clear();
                int n = GetClipboardFormatNameW(fmt, nameBuf, nameBuf.Capacity);
                if (n <= 0) continue;
                string name = nameBuf.ToString(0, n);
                if (name.Equals("ExcludeClipboardContentFromMonitorProcessing", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Clipboard Viewer Ignore", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("org.nspasteboard.ConcealedType", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("org.nspasteboard.TransientType", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                if (name.Equals("CanIncludeInClipboardHistory", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("CanUploadToCloudClipboard", StringComparison.OrdinalIgnoreCase))
                {
                    IntPtr hData = GetClipboardData(fmt);
                    if (hData == IntPtr.Zero) return true;
                    ulong size = GlobalSize(hData).ToUInt64();
                    if (size < 4) return true;
                    IntPtr ptr = GlobalLock(hData);
                    if (ptr == IntPtr.Zero) return true;
                    try
                    {
                        int val = Marshal.ReadInt32(ptr);
                        if (val == 0) return true;
                    }
                    finally
                    {
                        GlobalUnlock(hData);
                    }
                }
            }
            return false;
        }
        catch
        {
            return true;
        }
        finally
        {
            try { CloseClipboard(); } catch { }
        }
    }

    internal static void SendTaggedLeftClick(double x, double y, bool preserveCursor, long syntheticTag = 0)
    {
        _ = syntheticTag; // Always use the per-process random tag instead of a caller-supplied static constant.
        POINT saved = default;
        if (preserveCursor) GetCursorPos(out saved);

        var (ax, ay) = ToAbsoluteVirtualDesktop(x, y);
        IntPtr extra = ProcessSyntheticEventTag;
        uint moveFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK | MOUSEEVENTF_MOVE_NOCOALESCE;

        var inputs = new INPUT[3];
        inputs[0] = new INPUT
        {
            type = INPUT_MOUSE,
            u = new INPUTUNION { mi = new MOUSEINPUT { dx = ax, dy = ay, dwFlags = moveFlags, dwExtraInfo = extra } }
        };
        inputs[1] = new INPUT
        {
            type = INPUT_MOUSE,
            u = new INPUTUNION { mi = new MOUSEINPUT { dx = ax, dy = ay, dwFlags = moveFlags | MOUSEEVENTF_LEFTDOWN, dwExtraInfo = extra } }
        };
        inputs[2] = new INPUT
        {
            type = INPUT_MOUSE,
            u = new INPUTUNION { mi = new MOUSEINPUT { dx = ax, dy = ay, dwFlags = moveFlags | MOUSEEVENTF_LEFTUP, dwExtraInfo = extra } }
        };
        _ = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());

        if (preserveCursor)
        {
            Thread.Sleep(20);
            var (sx, sy) = ToAbsoluteVirtualDesktop(saved.X, saved.Y);
            var restore = new[]
            {
                new INPUT
                {
                    type = INPUT_MOUSE,
                    u = new INPUTUNION { mi = new MOUSEINPUT { dx = sx, dy = sy, dwFlags = moveFlags, dwExtraInfo = extra } }
                }
            };
            _ = SendInput(1, restore, Marshal.SizeOf<INPUT>());
        }
    }

    internal static T RunOnSta<T>(Func<T> func, T fallback, int timeoutMs = 2500)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            try { return func(); }
            catch { return fallback; }
        }

        T result = fallback;
        var thread = new Thread(() =>
        {
            try { result = func(); }
            catch { result = fallback; }
        })
        {
            IsBackground = true,
            Name = "Benson.StaWorker"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(timeoutMs);
        return result;
    }

    internal static bool RunOnSta(Action action, int timeoutMs = 2500) =>
        RunOnSta(() => { action(); return true; }, false, timeoutMs);
}
