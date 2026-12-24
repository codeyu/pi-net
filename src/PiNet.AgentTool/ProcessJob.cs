// This file wraps a Windows Job Object: a kernel object that groups processes.
// A process assigned to a job takes every process it later starts into the same
// job, whatever happens to the parent/child links in between. Terminating the
// job kills them all. pi-net uses it so that a bash timeout also kills the
// processes Git Bash (MSYS2) starts while emulating fork, which
// Process.Kill(entireProcessTree) cannot find.

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace PiNet.AgentTool;

/// <summary>ProcessJob is a Windows Job Object holding one process and all of its descendants.</summary>
internal sealed partial class ProcessJob : IDisposable
{
    private readonly SafeJobHandle handle;

    private ProcessJob(SafeJobHandle handle) => this.handle = handle;

    /// <summary>For tests: how long pinet does nothing between starting a process and putting it in a job.</summary>
    internal static readonly AsyncLocal<int> LateBy = new();

    /// <summary>
    /// TryAssign creates a job and puts the process in it. Returns null if that
    /// fails; the caller then falls back to Process.Kill(entireProcessTree).
    /// What the target has started before this call is looked for and put in the job
    /// too. That misses what comes from a process that has ended already, so a shell
    /// waits until it is held: see <see cref="Gate"/>. With killOnClose Windows ends them all when
    /// the handle is closed, which it also does when this program crashes.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static ProcessJob? TryAssign(Process process, bool killOnClose = false)
    {
        if (LateBy.Value > 0)
        {
            Thread.Sleep(LateBy.Value);
        }
        var handle = CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }
        var limits = new ExtendedLimits { LimitFlags = KillOnJobClose };
        if (killOnClose && !SetInformationJobObject(handle, ExtendedLimitInformation, limits, (uint)Marshal.SizeOf<ExtendedLimits>())
            || !AssignProcessToJobObject(handle, process.SafeHandle))
        {
            handle.Dispose();
            return null;
        }
        HoldChildren(handle, process);
        return new ProcessJob(handle);
    }

    /// <summary>
    /// Gate makes a command for bash wait for a line, or the end, of its input. The
    /// bash.exe of Git is a launcher that starts the real bash at once, before pinet can
    /// put it in a job; but until the line comes, that bash is all there is to hold.
    /// It is on the first line, so that the line numbers in error messages stay right.
    /// Elsewhere there are no jobs and nothing to wait for.
    /// </summary>
    internal static string Gate(string command) => OperatingSystem.IsWindows() ? "read -r; " + command : command;

    /// <summary>What a gated command must get before its own input, if it has any.</summary>
    internal static byte[] GateLine => OperatingSystem.IsWindows() ? [(byte)'\n'] : [];

    // HoldChildren puts the processes that come from root in the job. One look is not
    // enough: a process found now can have started another just before it was held.
    [SupportedOSPlatform("windows")]
    private static void HoldChildren(SafeJobHandle job, Process root)
    {
        var held = new Dictionary<int, DateTime>();
        try
        {
            held[root.Id] = root.StartTime;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            return; // it has ended
        }
        for (var found = true; found;)
        {
            found = false;
            foreach (var (id, parent) in Processes())
            {
                if (held.ContainsKey(id) || !held.TryGetValue(parent, out var since))
                {
                    continue;
                }
                try
                {
                    using var child = Process.GetProcessById(id);
                    // An older process is not its child: its real parent has ended, and
                    // Windows has used the number again.
                    if (child.StartTime < since)
                    {
                        continue;
                    }
                    AssignProcessToJobObject(job, child.SafeHandle);
                    held[id] = child.StartTime;
                    found = true;
                }
                catch (Exception e) when (e is ArgumentException or Win32Exception or InvalidOperationException)
                {
                    // It has ended meanwhile.
                }
            }
        }
    }

    // Processes are all of this computer, with the parent of each.
    [SupportedOSPlatform("windows")]
    private static List<(int Id, int Parent)> Processes()
    {
        var all = new List<(int, int)>();
        using var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot.IsInvalid)
        {
            return all;
        }
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        for (var more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
        {
            all.Add(((int)entry.Id, (int)entry.Parent));
        }
        return all;
    }

    /// <summary>Terminate kills every process in the job.</summary>
    public void Terminate() => TerminateJobObject(handle, 1);

    /// <summary>
    /// Dispose closes the job handle. Processes still in the job keep running
    /// unless it was made with killOnClose: a `cmd &` in a command should.
    /// </summary>
    public void Dispose() => handle.Dispose();

    private const uint SnapProcess = 2;

    // PROCESSENTRY32W. The name at its end is not used.
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ProcessEntry
    {
        public uint Size, Usage, Id;
        public nuint Heap;
        public uint Module, Threads, Parent;
        public int Priority;
        public uint Flags;
        public fixed char Name[260];
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeJobHandle CreateToolhelp32Snapshot(uint flags, uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Process32FirstW(SafeJobHandle snapshot, ref ProcessEntry entry);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Process32NextW(SafeJobHandle snapshot, ref ProcessEntry entry);

    private const int ExtendedLimitInformation = 9;
    private const uint KillOnJobClose = 0x2000;

    // JOBOBJECT_EXTENDED_LIMIT_INFORMATION, with its two inner structures written out.
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(SafeJobHandle job, int infoClass, in ExtendedLimits info, uint length);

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
