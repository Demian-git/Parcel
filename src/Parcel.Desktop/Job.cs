using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Parcel.Desktop;

/// <summary>Programs in here end with this one, however it ends: no drive is left without its owner.</summary>
[SupportedOSPlatform("windows")]
sealed partial class Job
{
    readonly nint handle = CreateJobObjectW(0, 0);

    public unsafe Job()
    {
        // JOBOBJECT_EXTENDED_LIMIT_INFORMATION, 64-bit: 144 bytes, with the flags at 16.
        var limits = stackalloc byte[144];
        new Span<byte>(limits, 144).Clear();
        *(uint*)(limits + 16) = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        SetInformationJobObject(handle, 9, limits, 144);
    }

    public void Add(Process process) => AssignProcessToJobObject(handle, process.Handle);

    [LibraryImport("kernel32.dll")]
    private static partial nint CreateJobObjectW(nint security, nint name);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetInformationJobObject(nint job, int kind, byte* data, int size);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(nint job, nint process);
}
