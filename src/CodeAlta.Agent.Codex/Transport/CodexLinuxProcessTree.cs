using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CodeAlta.Codex;

// Retained pidfds keep captured descendants addressable after native terminal wrappers exit.
internal sealed partial class CodexLinuxProcessTree : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Identity _root;
    private readonly Dictionary<(int Pid, ulong StartTicks), OwnedProcess> _owned = new();
    private bool _disposed;
    private bool _terminating;

    internal static void ValidateSupport()
    {
        if (RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64)) throw new IOException("Codex Linux process ownership requires x64 or arm64 pidfd support.");
        var identity = ReadIdentity(Environment.ProcessId) ?? throw new IOException("The process identity could not be read for Codex Linux ownership preflight.");
        using var handle = Open(identity) ?? throw new IOException("Codex Linux pidfd ownership preflight failed.");
    }

    internal CodexLinuxProcessTree(int pid)
    {
        if (RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64)) throw new IOException("Codex Linux process ownership requires x64 or arm64 pidfd support.");
        _root = ReadIdentity(pid) ?? throw new IOException("The owned Codex process identity could not be read.");
        var handle = Open(_root);
        if (handle is null) throw new IOException("The owned Codex process exited before its identity could be secured.");
        _owned.Add((pid, _root.StartTicks), new(_root, handle, 0));
    }

    internal void CaptureDescendants()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed || _terminating, this);
            foreach (var process in _owned.Values.Where(process => process.Identity.Pid != _root.Pid && HasExited(process.Handle)).ToArray())
            {
                _owned.Remove((process.Identity.Pid, process.Identity.StartTicks));
                process.Handle.Dispose();
            }
            if (HasExited(_owned[(_root.Pid, _root.StartTicks)].Handle)) return;
            if (ReadIdentity(_root.Pid) is not { } root || root.StartTicks != _root.StartTicks) throw new IOException("The owned Codex process identity changed before the descendant census.");
            var graph = new Dictionary<int, Identity>();
            foreach (var path in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(path), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) continue;
                if (ReadIdentity(pid) is { } identity) graph[pid] = identity;
            }
            foreach (var identity in graph.Values)
            {
                var depth = OwnedDepth(identity, graph);
                if (depth == 0 || _owned.ContainsKey((identity.Pid, identity.StartTicks))) continue;
                var handle = Open(identity);
                if (handle is null) continue;
                // Recheck the entire ancestry after obtaining a stable handle; stale graph rows confer no ownership.
                if (!StillOwned(identity, graph)) { handle.Dispose(); continue; }
                _owned.Add((identity.Pid, identity.StartTicks), new(identity, handle, depth));
            }
        }
    }

    private int OwnedDepth(Identity identity, IReadOnlyDictionary<int, Identity> graph)
    {
        var depth = 0;
        var seen = new HashSet<int>();
        while (identity.Pid != _root.Pid)
        {
            if (!seen.Add(identity.Pid) || !graph.TryGetValue(identity.ParentPid, out identity)) return 0;
            depth++;
        }
        return identity.StartTicks == _root.StartTicks ? depth : 0;
    }

    private bool StillOwned(Identity identity, IReadOnlyDictionary<int, Identity> graph)
    {
        while (true)
        {
            if (ReadIdentity(identity.Pid) is not { } fresh || fresh.StartTicks != identity.StartTicks || fresh.ParentPid != identity.ParentPid) return false;
            if (identity.Pid == _root.Pid) return true;
            if (!graph.TryGetValue(identity.ParentPid, out identity)) return false;
        }
    }

    internal async Task TerminateAsync()
    {
        OwnedProcess[] owned;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed || _terminating, this);
            _terminating = true;
            owned = _owned.Values.OrderByDescending(process => process.Depth).ToArray();
        }
        try
        {
            var failures = new List<Exception>();
            foreach (var process in owned)
            {
                if (SendSignal(424, process.Handle, 9, IntPtr.Zero, 0) != 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error != 3) failures.Add(new Win32Exception(error, "An owned Codex process could not be terminated through its pidfd."));
                }
            }
            var deadline = Stopwatch.StartNew();
            while (owned.Any(process => !HasExited(process.Handle)))
            {
                if (deadline.Elapsed >= TimeSpan.FromSeconds(5)) { failures.Add(new TimeoutException("Owned Codex descendants did not exit within the cleanup deadline.")); break; }
                await Task.Delay(25).ConfigureAwait(false);
            }
            if (failures.Count != 0) throw new IOException("Owned Codex Linux process cleanup failed.", new AggregateException(failures));
        }
        finally { lock (_gate) _terminating = false; }
    }

    private static SafeFileHandle? Open(Identity identity)
    {
        var fd = OpenPid(434, identity.Pid, 0);
        if (fd < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == 3) return null;
            throw new IOException("Codex Linux ownership requires accessible pidfds (Linux 5.3 or newer).", new Win32Exception(error));
        }
        var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
        try
        {
            if (HasExited(handle) || ReadIdentity(identity.Pid) is not { } fresh || fresh.StartTicks != identity.StartTicks) { handle.Dispose(); return null; }
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    private static bool HasExited(SafeFileHandle handle)
    {
        var descriptor = new PollDescriptor { FileDescriptor = (int)handle.DangerousGetHandle(), Events = 1 };
        var result = Poll(ref descriptor, 1, 0);
        if (result < 0) throw new IOException("The owned Codex pidfd could not be polled.", new Win32Exception(Marshal.GetLastPInvokeError()));
        if ((descriptor.ReturnedEvents & ~17) != 0) throw new IOException("The owned Codex pidfd returned an unexpected poll condition.");
        return (descriptor.ReturnedEvents & 17) != 0;
    }

    private static Identity? ReadIdentity(int pid)
    {
        try
        {
            var value = File.ReadAllText($"/proc/{pid}/stat");
            var end = value.LastIndexOf(')');
            if (end < 0) throw new IOException("The Codex process identity is malformed.");
            var fields = value.AsSpan(end + 2).ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 20 || !int.TryParse(fields[1], CultureInfo.InvariantCulture, out var parent) || !ulong.TryParse(fields[19], CultureInfo.InvariantCulture, out var ticks)) throw new IOException("The Codex process identity is malformed.");
            return new(pid, parent, ticks);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException) { return null; }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var process in _owned.Values) process.Handle.Dispose();
            _owned.Clear();
        }
    }

    private readonly record struct Identity(int Pid, int ParentPid, ulong StartTicks);
    private sealed record OwnedProcess(Identity Identity, SafeFileHandle Handle, int Depth);
    [StructLayout(LayoutKind.Sequential)]
    private struct PollDescriptor { internal int FileDescriptor; internal short Events; internal short ReturnedEvents; }

    // These syscall numbers are shared by the supported Linux x64 and arm64 ABIs.
    [LibraryImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static partial long OpenPid(long number, int pid, uint flags);
    [LibraryImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static partial long SendSignal(long number, SafeFileHandle pidfd, int signal, IntPtr information, uint flags);
    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static partial int Poll(ref PollDescriptor descriptors, nuint count, int timeout);
}
