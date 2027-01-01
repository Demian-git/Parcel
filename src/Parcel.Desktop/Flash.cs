using System.Runtime.InteropServices;

namespace Parcel.Desktop;

/// <summary>Lights the window's button in the taskbar until the user comes.</summary>
static partial class Flash
{
    [StructLayout(LayoutKind.Sequential)]
    struct Info { public uint Size; public nint Window; public uint Flags, Count, Time; }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FlashWindowEx(in Info info);

    public static void Call(nint window) =>
        FlashWindowEx(new Info { Size = (uint)Marshal.SizeOf<Info>(), Window = window, Flags = 2 | 12, Count = 3 });
}
