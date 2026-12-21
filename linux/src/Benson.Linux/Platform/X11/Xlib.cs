using System.Runtime.InteropServices;

namespace Benson.Linux.Platform.X11;

/// <summary>
/// Minimal Xlib, XTest, XInput2, XFixes, XRandR and XShape bindings used by the X11 backend.
/// Every Display* is owned by a single thread; see <see cref="X11Connection"/>.
/// </summary>
internal static unsafe class Xlib
{
    private const string LibX11 = "libX11.so.6";
    private const string LibXtst = "libXtst.so.6";
    private const string LibXi = "libXi.so.6";
    private const string LibXrandr = "libXrandr.so.2";
    private const string LibXext = "libXext.so.6";

    public const int ZPixmap = 2;
    public static readonly nuint AllPlanes = nuint.MaxValue;

    public const int KeyPress = 2;
    public const int KeyRelease = 3;
    public const int ButtonPress = 4;
    public const int ClientMessage = 33;
    public const int MappingNotify = 34;
    public const int GenericEvent = 35;

    public const long SubstructureRedirectMask = 1L << 20;
    public const long SubstructureNotifyMask = 1L << 19;
    public const long KeyPressMask = 1L << 0;
    public const long PropertyChangeMask = 1L << 22;

    public const uint ShiftMask = 1 << 0;
    public const uint LockMask = 1 << 1;
    public const uint ControlMask = 1 << 2;
    public const uint Mod1Mask = 1 << 3;   // Alt
    public const uint Mod2Mask = 1 << 4;   // usually NumLock
    public const uint Mod4Mask = 1 << 6;   // Super

    public const int GrabModeAsync = 1;
    public const int AnyPropertyType = 0;
    public const int Success = 0;
    public const int BadAccess = 10;

    public const nuint XA_ATOM = 4;
    public const nuint XA_CARDINAL = 6;
    public const nuint XA_STRING = 31;
    public const nuint XA_WINDOW = 33;

    [StructLayout(LayoutKind.Sequential)]
    public struct XImage
    {
        public int width;
        public int height;
        public int xoffset;
        public int format;
        public IntPtr data;
        public int byte_order;
        public int bitmap_unit;
        public int bitmap_bit_order;
        public int bitmap_pad;
        public int depth;
        public int bytes_per_line;
        public int bits_per_pixel;
        public nuint red_mask;
        public nuint green_mask;
        public nuint blue_mask;
        public IntPtr obdata;
        public IntPtr create_image;
        public IntPtr destroy_image;
        public IntPtr get_pixel;
        public IntPtr put_pixel;
        public IntPtr sub_image;
        public IntPtr add_pixel;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XErrorEvent
    {
        public int type;
        public IntPtr display;
        public nuint resourceid;
        public nuint serial;
        public byte error_code;
        public byte request_code;
        public byte minor_code;
    }

    /// <summary>XEvent is a union of 24 longs.</summary>
    [StructLayout(LayoutKind.Sequential, Size = 192)]
    public struct XEvent
    {
        public int type;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XKeyEvent
    {
        public int type;
        public nuint serial;
        public int send_event;
        public IntPtr display;
        public nuint window;
        public nuint root;
        public nuint subwindow;
        public nuint time;
        public int x, y;
        public int x_root, y_root;
        public uint state;
        public uint keycode;
        public int same_screen;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XClientMessageEvent
    {
        public int type;
        public nuint serial;
        public int send_event;
        public IntPtr display;
        public nuint window;
        public nuint message_type;
        public int format;
        public nint l0, l1, l2, l3, l4;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XGenericEventCookie
    {
        public int type;
        public nuint serial;
        public int send_event;
        public IntPtr display;
        public int extension;
        public int evtype;
        public uint cookie;
        public IntPtr data;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XIRawEvent
    {
        public int type;
        public nuint serial;
        public int send_event;
        public IntPtr display;
        public int extension;
        public int evtype;
        public nuint time;
        public int deviceid;
        public int sourceid;
        public int detail;
        public int flags;
        public int mask_len;
        public IntPtr mask;
        public IntPtr values;
        public IntPtr raw_values;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XIEventMask
    {
        public int deviceid;
        public int mask_len;
        public byte* mask;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XIDeviceInfo
    {
        public int deviceid;
        public IntPtr name;
        public int use;
        public int attachment;
        public int enabled;
        public int num_classes;
        public IntPtr classes;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XRRMonitorInfo
    {
        public nuint name;
        public int primary;
        public int automatic;
        public int noutput;
        public int x;
        public int y;
        public int width;
        public int height;
        public int mwidth;
        public int mheight;
        public IntPtr outputs;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XRectangle
    {
        public short x, y;
        public ushort width, height;
    }

    public const int XIAllDevices = 0;
    public const int XIAllMasterDevices = 1;
    public const int XI_RawKeyPress = 13;
    public const int XI_RawKeyRelease = 14;
    public const int XI_RawButtonPress = 15;
    public const int XI_RawButtonRelease = 16;
    public const int XI_RawMotion = 17;
    public const int XISlaveKeyboard = 4;
    public const int XISlavePointer = 3;

    public const int ShapeInput = 2;
    public const int ShapeSet = 0;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int XErrorHandler(IntPtr display, ref XErrorEvent error);

    [DllImport(LibX11)] public static extern int XInitThreads();
    [DllImport(LibX11)] public static extern IntPtr XOpenDisplay(string? name);
    [DllImport(LibX11)] public static extern int XCloseDisplay(IntPtr display);
    [DllImport(LibX11)] public static extern int XConnectionNumber(IntPtr display);
    [DllImport(LibX11)] public static extern nuint XDefaultRootWindow(IntPtr display);
    [DllImport(LibX11)] public static extern int XDefaultScreen(IntPtr display);
    [DllImport(LibX11)] public static extern int XDisplayWidth(IntPtr display, int screen);
    [DllImport(LibX11)] public static extern int XDisplayHeight(IntPtr display, int screen);
    [DllImport(LibX11)] public static extern IntPtr XSetErrorHandler(XErrorHandler? handler);
    [DllImport(LibX11, EntryPoint = "XSetErrorHandler")] public static extern IntPtr XSetErrorHandlerPtr(IntPtr handler);
    [DllImport(LibX11)] public static extern int XSync(IntPtr display, int discard);
    [DllImport(LibX11)] public static extern int XFlush(IntPtr display);
    [DllImport(LibX11)] public static extern int XFree(IntPtr data);
    [DllImport(LibX11)] public static extern int XPending(IntPtr display);
    [DllImport(LibX11)] public static extern int XNextEvent(IntPtr display, out XEvent ev);
    [DllImport(LibX11)] public static extern int XGetEventData(IntPtr display, ref XGenericEventCookie cookie);
    [DllImport(LibX11)] public static extern void XFreeEventData(IntPtr display, ref XGenericEventCookie cookie);
    [DllImport(LibX11)] public static extern int XQueryExtension(IntPtr display, string name, out int majorOpcode, out int firstEvent, out int firstError);

    [DllImport(LibX11)]
    public static extern IntPtr XGetImage(IntPtr display, nuint drawable, int x, int y, uint width, uint height, nuint planeMask, int format);

    [DllImport(LibX11)]
    public static extern int XQueryPointer(IntPtr display, nuint window, out nuint root, out nuint child, out int rootX, out int rootY, out int winX, out int winY, out uint mask);

    [DllImport(LibX11)] public static extern nuint XInternAtom(IntPtr display, string name, int onlyIfExists);
    [DllImport(LibX11)] public static extern IntPtr XGetAtomName(IntPtr display, nuint atom);

    [DllImport(LibX11)]
    public static extern int XGetWindowProperty(
        IntPtr display, nuint window, nuint property, nint longOffset, nint longLength, int delete, nuint reqType,
        out nuint actualType, out int actualFormat, out nuint nItems, out nuint bytesAfter, out IntPtr prop);

    [DllImport(LibX11)]
    public static extern int XSendEvent(IntPtr display, nuint window, int propagate, nint eventMask, ref XClientMessageEvent ev);

    [DllImport(LibX11)]
    public static extern int XGetInputFocus(IntPtr display, out nuint focus, out int revertTo);

    [DllImport(LibX11)]
    public static extern int XTranslateCoordinates(IntPtr display, nuint src, nuint dest, int srcX, int srcY, out int destX, out int destY, out nuint child);

    [DllImport(LibX11)]
    public static extern int XGetGeometry(IntPtr display, nuint drawable, out nuint root, out int x, out int y, out uint width, out uint height, out uint border, out uint depth);

    [DllImport(LibX11)]
    public static extern int XQueryTree(IntPtr display, nuint window, out nuint root, out nuint parent, out IntPtr children, out uint count);

    [DllImport(LibX11)] public static extern int XDisplayKeycodes(IntPtr display, out int minKeycode, out int maxKeycode);
    [DllImport(LibX11)] public static extern IntPtr XGetKeyboardMapping(IntPtr display, byte firstKeycode, int count, out int keysymsPerKeycode);
    [DllImport(LibX11)] public static extern int XChangeKeyboardMapping(IntPtr display, int firstKeycode, int keysymsPerKeycode, nuint* keysyms, int numCodes);
    [DllImport(LibX11)] public static extern byte XKeysymToKeycode(IntPtr display, nuint keysym);
    [DllImport(LibX11)] public static extern nuint XStringToKeysym(string name);

    [DllImport(LibX11)]
    public static extern int XGrabKey(IntPtr display, int keycode, uint modifiers, nuint grabWindow, int ownerEvents, int pointerMode, int keyboardMode);

    [DllImport(LibX11)] public static extern int XUngrabKey(IntPtr display, int keycode, uint modifiers, nuint grabWindow);
    [DllImport(LibX11)] public static extern int XSelectInput(IntPtr display, nuint window, nint eventMask);

    [DllImport(LibX11)] public static extern int XChangeProperty(IntPtr display, nuint window, nuint property, nuint type, int format, int mode, byte* data, int nelements);
    [DllImport(LibX11)] public static extern int XDeleteProperty(IntPtr display, nuint window, nuint property);
    [DllImport(LibX11)] public static extern nuint XGetSelectionOwner(IntPtr display, nuint selection);

    public const int PropModeReplace = 0;

    [DllImport(LibX11)] public static extern int XMoveResizeWindow(IntPtr display, nuint window, int x, int y, uint width, uint height);

    [DllImport(LibXtst)] public static extern int XTestQueryExtension(IntPtr display, out int eventBase, out int errorBase, out int majorVersion, out int minorVersion);
    [DllImport(LibXtst)] public static extern int XTestFakeMotionEvent(IntPtr display, int screen, int x, int y, nuint delay);
    [DllImport(LibXtst)] public static extern int XTestFakeButtonEvent(IntPtr display, uint button, int isPress, nuint delay);
    [DllImport(LibXtst)] public static extern int XTestFakeKeyEvent(IntPtr display, uint keycode, int isPress, nuint delay);

    [DllImport(LibXi)] public static extern int XIQueryVersion(IntPtr display, ref int major, ref int minor);
    [DllImport(LibXi)] public static extern int XISelectEvents(IntPtr display, nuint window, XIEventMask* masks, int numMasks);
    [DllImport(LibXi)] public static extern IntPtr XIQueryDevice(IntPtr display, int deviceid, out int ndevices);
    [DllImport(LibXi)] public static extern void XIFreeDeviceInfo(IntPtr info);

    [DllImport(LibXrandr)] public static extern IntPtr XRRGetMonitors(IntPtr display, nuint window, int getActive, out int nmonitors);
    [DllImport(LibXrandr)] public static extern void XRRFreeMonitors(IntPtr monitors);

    [DllImport(LibXext)] public static extern int XShapeQueryExtension(IntPtr display, out int eventBase, out int errorBase);
    [DllImport(LibXext)] public static extern void XShapeCombineRectangles(IntPtr display, nuint window, int destKind, int xOff, int yOff, XRectangle* rectangles, int nRects, int op, int ordering);

    /// <summary>Calls the image's own destroy function (XDestroyImage is a macro in older Xlib headers).</summary>
    public static void DestroyImage(IntPtr image)
    {
        if (image == IntPtr.Zero) return;
        var img = (XImage*)image;
        if (img->destroy_image != IntPtr.Zero)
        {
            var fn = (delegate* unmanaged[Cdecl]<IntPtr, int>)img->destroy_image;
            fn(image);
        }
        else
        {
            if (img->data != IntPtr.Zero) XFree(img->data);
            XFree(image);
        }
    }

    public static string? GetAtomName(IntPtr display, nuint atom)
    {
        if (atom == 0) return null;
        IntPtr p = XGetAtomName(display, atom);
        if (p == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUTF8(p); }
        finally { XFree(p); }
    }
}
