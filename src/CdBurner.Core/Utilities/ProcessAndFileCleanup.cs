// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (c) 2026 tetherworks

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CdBurner.Core.Utilities;

/// <summary>
/// Terminates external process trees deterministically and cleans up temporary files and directories with
/// bounded retries so file handles held by exiting child processes or OS scanners do not leak temp artifacts.
/// </summary>
public static class ProcessAndFileCleanup
{
    private const uint Th32csSnapProcess = 0x00000002;
    private const uint ProcessTerminate = 0x0001;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint Synchronize = 0x00100000;
    private const uint WaitTimeout = 0x00000102;
    private static readonly IntPtr InvalidHandleValue = new(-1);
    private static readonly ConditionalWeakTable<Process, object> ProcessKillLocks = new();

    /// <summary>
    /// Terminates <paramref name="process"/> and its entire descendant tree, waiting until both the root process
    /// and any captured descendant processes have exited (up to <paramref name="timeoutMs"/>). Serialized per
    /// <see cref="Process"/> instance so concurrent cancellation/watchdog callbacks and catch handlers all wait
    /// until the process tree has finished exiting.
    /// </summary>
    /// <remarks>
    /// Every wait is on a process handle, never on <see cref="Process.HasExited"/>. Windows sets a process's exit code
    /// at the start of its shutdown and closes its files later; <c>HasExited</c> looks at the exit code, so it can be
    /// true while the output file is still locked. The handle is signalled only after the files are closed.
    /// </remarks>
    public static void KillTreeAndWait(Process? process, int timeoutMs = 5000)
    {
        if (process is null)
        {
            return;
        }

        object gate = ProcessKillLocks.GetOrCreateValue(process);
        lock (gate)
        {
            long deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
            List<ChildProcess> descendants = CaptureDescendantsSafe(process, out int rootPid, out DateTime? rootStartTime);

            try
            {
                try
                {
                    if (!HasExitedSafe(process))
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or ObjectDisposedException)
                {
                }

                int remainingRoot = RemainingTimeoutMs(deadline);
                try
                {
                    if (!process.WaitForExit(remainingRoot))
                    {
                        Trace.TraceWarning($"External process (PID {rootPid}) did not exit within {timeoutMs} ms after termination.");
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or ObjectDisposedException)
                {
                }

                // A child or grandchild spawned just before Kill() might not have been in the initial snapshot; repeat
                // discovery until every level of the tree has exited or the deadline expires.
                if (OperatingSystem.IsWindows() && rootPid > 0 && rootStartTime.HasValue)
                {
                    MergeNewDescendants(descendants, rootPid, rootStartTime.Value);
                }

                EndAndWait(descendants, deadline);

                if (OperatingSystem.IsWindows() && rootPid > 0 && rootStartTime.HasValue)
                {
                    for (int pass = 0; pass < 4 && RemainingTimeoutMs(deadline) > 0; pass++)
                    {
                        int beforeCount = descendants.Count;
                        MergeNewDescendants(descendants, rootPid, rootStartTime.Value);
                        if (descendants.Count == beforeCount)
                        {
                            break;
                        }

                        EndAndWait(descendants, deadline);
                    }
                }
            }
            finally
            {
                foreach (ChildProcess child in descendants)
                {
                    child.Handle.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// Deletes <paramref name="path"/> if it exists, retrying briefly on sharing or access violations and
    /// logging a warning via <see cref="Trace"/> instead of silently swallowing a persistent leak.
    /// </summary>
    public static bool TryDeleteFileWithRetry(string? path, int maxAttempts = 10, int initialDelayMs = 15)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return true;
        }

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                if (!File.Exists(path))
                {
                    return true;
                }

                File.Delete(path);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TryClearReadOnly(path);
                if (attempt == maxAttempts - 1)
                {
                    Trace.TraceWarning($"Could not delete temporary file '{path}' after {maxAttempts} attempts: {ex.Message}");
                    return false;
                }

                Thread.Sleep(Math.Min(250, initialDelayMs << Math.Min(attempt, 4)));
            }
        }

        return !File.Exists(path);
    }

    /// <summary>
    /// Deletes <paramref name="path"/> if it exists, retrying briefly on sharing or access violations and
    /// logging a warning via <see cref="Trace"/> instead of silently swallowing a persistent leak.
    /// </summary>
    public static bool TryDeleteDirectoryWithRetry(string? path, bool recursive = true, int maxAttempts = 10, int initialDelayMs = 15)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return true;
        }

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                if (!Directory.Exists(path))
                {
                    return true;
                }

                Directory.Delete(path, recursive);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (recursive)
                {
                    TryClearReadOnlyInDirectory(path);
                }

                if (attempt == maxAttempts - 1)
                {
                    Trace.TraceWarning($"Could not delete temporary directory '{path}' after {maxAttempts} attempts: {ex.Message}");
                    return false;
                }

                Thread.Sleep(Math.Min(250, initialDelayMs << Math.Min(attempt, 4)));
            }
        }

        return !Directory.Exists(path);
    }

    /// <summary>
    /// Deletes <paramref name="path"/> with bounded retries on transient sharing or access violations,
    /// throwing the final exception if deletion still fails.
    /// </summary>
    public static void DeleteDirectoryWithRetry(string path, bool recursive = true, int maxAttempts = 10, int initialDelayMs = 15)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                if (!Directory.Exists(path))
                {
                    return;
                }

                Directory.Delete(path, recursive);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < maxAttempts - 1)
            {
                if (recursive)
                {
                    TryClearReadOnlyInDirectory(path);
                }

                Thread.Sleep(Math.Min(250, initialDelayMs << Math.Min(attempt, 4)));
            }
        }
    }

    /// <summary>
    /// Moves <paramref name="sourcePath"/> to <paramref name="destinationPath"/>, retrying briefly on transient
    /// Windows sharing or access violations (for example when another scanner briefly opens the target file).
    /// </summary>
    public static void MoveFileWithRetry(string sourcePath, string destinationPath, bool overwrite = true, int maxAttempts = 10, int initialDelayMs = 15)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                File.Move(sourcePath, destinationPath, overwrite);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < maxAttempts - 1)
            {
                Thread.Sleep(Math.Min(250, initialDelayMs << Math.Min(attempt, 4)));
            }
        }
    }

    /// <summary>
    /// Moves <paramref name="sourceDirectory"/> to <paramref name="destinationDirectory"/>, retrying briefly on
    /// transient Windows sharing or access violations (for example while a scanner briefly holds a freshly unpacked
    /// executable or library inside the directory).
    /// </summary>
    public static void MoveDirectoryWithRetry(string sourceDirectory, string destinationDirectory, int maxAttempts = 10, int initialDelayMs = 15)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                Directory.Move(sourceDirectory, destinationDirectory);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < maxAttempts - 1)
            {
                Thread.Sleep(Math.Min(250, initialDelayMs << Math.Min(attempt, 4)));
            }
        }
    }

    /// <summary>
    /// Opens an exclusive <see cref="FileOptions.DeleteOnClose"/> lock file at <paramref name="path"/>, retrying
    /// briefly when Windows reports <see cref="UnauthorizedAccessException"/> because a previous handle's
    /// delete-on-close is still pending (<c>STATUS_DELETE_PENDING</c>). Active lock contention raises
    /// <see cref="IOException"/> immediately without retrying.
    /// </summary>
    public static FileStream OpenDeleteOnCloseLockFile(string path, int maxAttempts = 8, int initialDelayMs = 15)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                    FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (UnauthorizedAccessException) when (attempt < maxAttempts - 1)
            {
                Thread.Sleep(Math.Min(200, initialDelayMs << Math.Min(attempt, 4)));
            }
        }

        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    /// <summary>
    /// Opens <paramref name="path"/> with bounded retries on transient sharing or access violations.
    /// </summary>
    public static T RetryOnTransientIo<T>(Func<T> operation, int maxAttempts = 6, int initialDelayMs = 15)
    {
        ArgumentNullException.ThrowIfNull(operation);

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                return operation();
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < maxAttempts - 1)
            {
                Thread.Sleep(Math.Min(250, initialDelayMs << Math.Min(attempt, 4)));
            }
        }

        return operation();
    }

    private static List<ChildProcess> CaptureDescendantsSafe(Process root, out int rootPid, out DateTime? rootStartTime)
    {
        rootPid = 0;
        rootStartTime = null;
        var result = new List<ChildProcess>();

        if (!OperatingSystem.IsWindows())
        {
            return result;
        }

        try
        {
            // While this object holds the process open, Windows cannot give its ID to another program, so every process
            // with this parent ID that is not older than the tool was started by it. Do not compare with the tool's exit
            // time: a child being started at the moment of the kill can be stamped later than that.
            _ = root.SafeHandle;
            rootPid = root.Id;
            rootStartTime = root.StartTime;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or ObjectDisposedException)
        {
            return result;
        }

        if (rootPid <= 0 || !rootStartTime.HasValue)
        {
            return result;
        }

        CollectDescendants([rootPid], rootPid, rootStartTime.Value, result, seenPids: new HashSet<int> { rootPid });
        return result;
    }

    private static void MergeNewDescendants(List<ChildProcess> existing, int rootPid, DateTime rootStartTime)
    {
        var seen = new HashSet<int> { rootPid };
        var seedPids = new List<int>(existing.Count + 1) { rootPid };
        foreach (ChildProcess child in existing)
        {
            if (seen.Add(child.Pid))
            {
                seedPids.Add(child.Pid);
            }
        }

        CollectDescendants(seedPids, rootPid, rootStartTime, existing, seen);
    }

    private static void CollectDescendants(
        IReadOnlyList<int> seedPids,
        int rootPid,
        DateTime rootStartTime,
        List<ChildProcess> result,
        HashSet<int> seenPids)
    {
        List<(int Pid, int ParentPid, string Name)> snapshot = SnapshotProcesses();
        if (snapshot.Count == 0)
        {
            return;
        }

        var childrenByParent = new Dictionary<int, List<(int Pid, string Name)>>();
        foreach ((int pid, int ppid, string name) in snapshot)
        {
            if (pid == 0 || pid == ppid)
            {
                continue;
            }

            if (!childrenByParent.TryGetValue(ppid, out List<(int Pid, string Name)>? list))
            {
                list = [];
                childrenByParent[ppid] = list;
            }
            list.Add((pid, name));
        }

        var queue = new Queue<int>(seedPids.Count);
        foreach (int seed in seedPids)
        {
            queue.Enqueue(seed);
        }

        while (queue.Count > 0)
        {
            int current = queue.Dequeue();
            if (!childrenByParent.TryGetValue(current, out List<(int Pid, string Name)>? children))
            {
                continue;
            }

            foreach ((int childPid, string name) in children)
            {
                // A console host holds no files of the tool and ends by itself.
                if (!seenPids.Add(childPid) || IsConsoleHost(name))
                {
                    continue;
                }

                // The open handle also keeps Windows from giving this process ID to another program.
                SafeProcessHandle handle = OpenProcess(ProcessTerminate | ProcessQueryLimitedInformation | Synchronize, false, childPid);
                if (handle.IsInvalid)
                {
                    handle.Dispose();
                    continue;
                }

                // Windows reuses process IDs, so the recorded parent ID can be that of an older, unrelated program.
                // A real child is never older than its parent. A process of unknown age is left alone.
                DateTime? childStart = GetStartTime(handle);
                DateTime parentStart = result.Find(c => c.Pid == current)?.StartTime ?? rootStartTime;

                if (childStart is null || childStart < parentStart)
                {
                    handle.Dispose();
                    continue;
                }

                result.Add(new ChildProcess(childPid, name, childStart!.Value, handle));
                queue.Enqueue(childPid);
            }
        }
    }

    /// <summary>A process started by the tool, held open by handle until the whole tree has ended.</summary>
    private sealed record ChildProcess(int Pid, string Name, DateTime StartTime, SafeProcessHandle Handle);

    private static bool IsConsoleHost(string executableName) =>
        string.Equals(executableName, "conhost.exe", StringComparison.OrdinalIgnoreCase)
        || string.Equals(executableName, "OpenConsole.exe", StringComparison.OrdinalIgnoreCase);

    private static DateTime? GetStartTime(SafeProcessHandle handle) =>
        GetProcessTimes(handle, out long creation, out _, out _, out _) ? DateTime.FromFileTime(creation) : null;

    private static void EndAndWait(List<ChildProcess> descendants, long deadline)
    {
        // Fails harmlessly for a process that has ended or is already ending.
        foreach (ChildProcess child in descendants)
        {
            TerminateProcess(child.Handle, 1);
        }

        foreach (ChildProcess child in descendants)
        {
            if (WaitForSingleObject(child.Handle, (uint)RemainingTimeoutMs(deadline)) == WaitTimeout)
            {
                Trace.TraceWarning($"Descendant process '{child.Name}' (PID {child.Pid}) did not exit within timeout after termination.");
            }
        }
    }

    private static List<(int Pid, int ParentPid, string Name)> SnapshotProcesses()
    {
        var list = new List<(int, int, string)>();
        IntPtr snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snapshot == IntPtr.Zero || snapshot == InvalidHandleValue)
        {
            return list;
        }

        try
        {
            var entry = new ProcessEntry32 { dwSize = (uint)Marshal.SizeOf<ProcessEntry32>(), szExeFile = string.Empty };
            if (!Process32First(snapshot, ref entry))
            {
                return list;
            }

            do
            {
                list.Add((unchecked((int)entry.th32ProcessID), unchecked((int)entry.th32ParentProcessID), entry.szExeFile));
            }
            while (Process32Next(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }

        return list;
    }

    private static bool HasExitedSafe(Process proc)
    {
        try
        {
            return proc.HasExited;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or ObjectDisposedException)
        {
            return true;
        }
    }

    private static int RemainingTimeoutMs(long deadline)
    {
        long remaining = deadline - Environment.TickCount64;
        return remaining > 0 ? (int)Math.Min(int.MaxValue, remaining) : 0;
    }

    private static void TryClearReadOnly(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            FileAttributes attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
            }
        }
        catch
        {
        }
    }

    private static void TryClearReadOnlyInDirectory(string dir)
    {
        try
        {
            if (!Directory.Exists(dir))
            {
                return;
            }

            foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                TryClearReadOnly(file);
            }
        }
        catch
        {
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(IntPtr hSnapshot, ref ProcessEntry32 lppe);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(IntPtr hSnapshot, ref ProcessEntry32 lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle hProcess, out long lpCreationTime, out long lpExitTime, out long lpKernelTime, out long lpUserTime);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public nuint th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }
}
