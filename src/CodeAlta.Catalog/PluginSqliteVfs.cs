using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;

namespace CodeAlta.Catalog;

// SQLite's VFS is the boundary below SqliteConnection, including commands constructed by plugins
// themselves. One unpooled connection gets one private, single-use name. No callback opens an OS file.
// See https://sqlite.org/c3ref/vfs.html and https://sqlite.org/c3ref/io_methods.html (version 1).
internal static unsafe class PluginSqliteVfs
{
    private const int Ok = 0, IoError = 10, NotFound = 12, CannotOpen = 14, ShortRead = IoError | (2 << 8);
    private const int MainDatabase = 0x100;
    private static readonly ConcurrentDictionary<string, PluginPageFile> Pending = new();
    private static readonly Lazy<string> Name = new(Register);
    private static Methods* _methods;

    internal static SqliteConnection Open(PluginPageFile file)
    {
        // Initialize the bundled SQLite provider before registering with that same native library.
        var connection = new SqliteConnection();
        var id = Guid.NewGuid().ToString("N");
        try
        {
            connection.ConnectionString = new SqliteConnectionStringBuilder
            {
                DataSource = id, Vfs = Name.Value, Pooling = false, Cache = SqliteCacheMode.Private
            }.ToString();
            if (!Pending.TryAdd(id, file)) throw new IOException("Duplicate SQLite operation name.");
            try
            {
                connection.Open();
                return connection;
            }
            finally { Pending.TryRemove(id, out _); }
        }
        catch
        {
            connection.Dispose();
            file.ThrowIfFailed();
            throw;
        }
    }

    [DllImport("e_sqlite3", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_vfs_register(Vfs* vfs, int makeDefault);

    [DllImport("e_sqlite3", CallingConvention = CallingConvention.Cdecl)]
    private static extern Vfs* sqlite3_vfs_find(byte* name);

    // Registration belongs to the SQLite library for the process lifetime. It is never the default.
    private static string Register()
    {
        // The native registry retains pointers to both the method table and the managed callbacks.
        if (typeof(PluginSqliteVfs).IsCollectible)
            throw new NotSupportedException("The plugin SQLite VFS must run in the host assembly load context.");
        var name = "codealta-plugins-" + Guid.NewGuid().ToString("N");
        _methods = (Methods*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(PluginSqliteVfs), sizeof(Methods));
        *_methods = new Methods
        {
            Version = 1, Close = &Close, Read = &Read, Write = &Write, Truncate = &Truncate, Sync = &NoOp,
            FileSize = &Size, Lock = &NoOp, Unlock = &NoOp, CheckReservedLock = &Reserved,
            FileControl = &Control, SectorSize = &SectorSize, DeviceCharacteristics = &Characteristics
        };
        var vfs = (Vfs*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(PluginSqliteVfs), sizeof(Vfs));
        var system = sqlite3_vfs_find(null);
        if (system == null) throw new IOException("SQLite has no system VFS.");
        // Inherit only the platform services (clock, randomness, sleep and extension loader).
        *vfs = *system;
        vfs->Version = 1;
        vfs->Next = null;
        vfs->FileSize = sizeof(Handle);
        vfs->MaxPath = 128;
        vfs->Name = (byte*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(PluginSqliteVfs), name.Length + 1);
        System.Text.Encoding.ASCII.GetBytes(name, new Span<byte>(vfs->Name, name.Length));
        vfs->Name[name.Length] = 0;
        vfs->Open = &OpenFile;
        vfs->Access = &Access;
        vfs->Delete = &RefuseDelete;
        vfs->FullPath = &FullPath;
        if (sqlite3_vfs_register(vfs, 0) != Ok) throw new IOException("Cannot register the plugin SQLite VFS.");
        return name;
    }

    // Only the main database may be opened. Journals and temporary tables stay private to SQLite.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OpenFile(Vfs* vfs, byte* path, Handle* handle, int flags, int* resultFlags)
    {
        *handle = default;
        try
        {
            if ((flags & MainDatabase) == 0 || path == null
                || !Pending.TryRemove(Marshal.PtrToStringUTF8((nint)path)!, out var file)) return CannotOpen;
            handle->Target = GCHandle.ToIntPtr(GCHandle.Alloc(file));
            handle->Methods = _methods;
            if (resultFlags != null) *resultFlags = flags;
            return Ok;
        }
        catch { return CannotOpen; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Close(Handle* handle)
    {
        GCHandle.FromIntPtr(handle->Target).Free();
        *handle = default;
        return Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FullPath(Vfs* vfs, byte* path, int capacity, byte* output)
    {
        if (path == null || output == null || capacity <= 0) return CannotOpen;
        var source = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(path);
        if (source.Length >= capacity) return CannotOpen;
        source.CopyTo(new Span<byte>(output, capacity));
        output[source.Length] = 0;
        return Ok;
    }

    // Never let a store exception unwind through native code. The managed boundary rethrows it.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Read(Handle* handle, void* buffer, int count, long offset)
    {
        var file = handle->File;
        try { return file.Read(offset, new Span<byte>(buffer, count)) ? Ok : ShortRead; }
        catch (Exception error) { file.Fail(error); return IoError; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Write(Handle* handle, void* buffer, int count, long offset)
    {
        var file = handle->File;
        try { file.Write(offset, new ReadOnlySpan<byte>(buffer, count)); return Ok; }
        catch (Exception error) { file.Fail(error); return IoError; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Truncate(Handle* handle, long length)
    {
        var file = handle->File;
        try { file.Truncate(length); return Ok; }
        catch (Exception error) { file.Fail(error); return IoError; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Size(Handle* handle, long* length) { *length = handle->File.Length; return Ok; }

    // Handles are private to a transaction. The host serializes writers and the store validates
    // ownership at publication. Sync is staging only until the outer callback commits.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NoOp(Handle* handle, int flags) => Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Reserved(Handle* handle, int* result) { *result = 0; return Ok; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Control(Handle* handle, int op, void* argument) => NotFound;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SectorSize(Handle* handle) => 4096;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Characteristics(Handle* handle) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Access(Vfs* vfs, byte* path, int flags, int* result) { *result = 0; return Ok; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RefuseDelete(Vfs* vfs, byte* path, int syncDirectory) => IoError;

    [StructLayout(LayoutKind.Sequential)]
    private struct Handle
    {
        public Methods* Methods;
        public nint Target;
        public readonly PluginPageFile File => (PluginPageFile)GCHandle.FromIntPtr(Target).Target!;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Vfs
    {
        public int Version, FileSize, MaxPath;
        public Vfs* Next;
        public byte* Name;
        public nint AppData;
        public delegate* unmanaged[Cdecl]<Vfs*, byte*, Handle*, int, int*, int> Open;
        public delegate* unmanaged[Cdecl]<Vfs*, byte*, int, int> Delete;
        public delegate* unmanaged[Cdecl]<Vfs*, byte*, int, int*, int> Access;
        public delegate* unmanaged[Cdecl]<Vfs*, byte*, int, byte*, int> FullPath;
        public nint DlOpen, DlError, DlSym, DlClose, Randomness, Sleep, CurrentTime, GetLastError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Methods
    {
        public int Version;
        public delegate* unmanaged[Cdecl]<Handle*, int> Close;
        public delegate* unmanaged[Cdecl]<Handle*, void*, int, long, int> Read, Write;
        public delegate* unmanaged[Cdecl]<Handle*, long, int> Truncate;
        public delegate* unmanaged[Cdecl]<Handle*, int, int> Sync;
        public delegate* unmanaged[Cdecl]<Handle*, long*, int> FileSize;
        public delegate* unmanaged[Cdecl]<Handle*, int, int> Lock, Unlock;
        public delegate* unmanaged[Cdecl]<Handle*, int*, int> CheckReservedLock;
        public delegate* unmanaged[Cdecl]<Handle*, int, void*, int> FileControl;
        public delegate* unmanaged[Cdecl]<Handle*, int> SectorSize, DeviceCharacteristics;
    }
}
