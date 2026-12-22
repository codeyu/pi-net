// This file wraps a Windows Job Object: a kernel object that groups processes.
// A process assigned to a job takes every process it later starts into the same
// job, whatever happens to the parent/child links in between. Terminating the
// job kills them all. pi-net uses it so that a bash timeout also kills the
// processes Git Bash (MSYS2) starts while emulating fork, which
// Process.Kill(entireProcessTree) cannot find.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace PiNet.AgentTool;

/// <summary>ProcessJob is a Windows Job Object holding one process and all of its descendants.</summary>
[SupportedOSPlatform("windows")]
internal sealed partial class ProcessJob : IDisposable
{
    private readonly SafeJobHandle handle;

    private ProcessJob(SafeJobHandle handle) => this.handle = handle;

    /// <summary>
    /// TryAssign creates a job and puts the process in it. Returns null if that
    /// fails; the caller then falls back to Process.Kill(entireProcessTree).
    /// Processes the target started before this call are not in the job, so
    /// call it right after Process.Start.
    /// </summary>
    public static ProcessJob? TryAssign(Process process)
    {
        var handle = CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }
        if (!AssignProcessToJobObject(handle, process.SafeHandle))
        {
            handle.Dispose();
            return null;
        }
        return new ProcessJob(handle);
    }

    /// <summary>Terminate kills every process in the job.</summary>
    public void Terminate() => TerminateJobObject(handle, 1);

    /// <summary>
    /// Dispose closes the job handle. Processes still in the job keep running
    /// (no JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE), like a background `cmd &` should.
    /// </summary>
    public void Dispose() => handle.Dispose();

    // LibraryImport generates the marshalling code at compile time (instead of
    // DllImport's run-time stubs). Every parameter here is a handle or an integer.
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeJobHandle CreateJobObjectW(IntPtr jobAttributes, IntPtr name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(SafeJobHandle job, SafeProcessHandle process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateJobObject(SafeJobHandle job, uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);

    // SafeJobHandle closes the job handle exactly once, even if the owner forgets
    // to dispose it (the finalizer does it then).
    internal sealed class SafeJobHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }
}
