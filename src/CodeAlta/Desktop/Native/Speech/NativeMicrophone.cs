using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace CodeAlta.Desktop.Native;

/// <summary>Delivers 16 kHz, mono, signed little-endian 16-bit PCM on the recording thread.</summary>
internal interface INativeMicrophone
{
    void Record(Action<byte[]> send, CancellationToken token);
}

/// <summary>Microphone data stays in memory. Device handles live only for the explicit recording.</summary>
internal sealed class NativeMicrophone : INativeMicrophone
{
    private const int Rate = 16_000;
    private const int ChunkBytes = Rate * sizeof(short) / 10;
    private const string DeviceError = "Could not record from the default microphone. Check the input device and microphone permissions.";

    public void Record(Action<byte[]> send, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            if (OperatingSystem.IsWindows()) WaveInput.Record(send, token);
            else if (OperatingSystem.IsLinux()) Alsa.Record(send, token);
            else if (OperatingSystem.IsMacOS()) AudioQueue.Record(send, token);
            else throw new PlatformNotSupportedException("Microphone recording is unavailable on this platform.");
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new PlatformNotSupportedException(OperatingSystem.IsLinux()
                ? "Microphone recording requires ALSA (libasound.so.2) with a default input device."
                : "This system does not provide the required audio library.", exception);
        }
    }

    private static class Alsa
    {
        private const string Library = "libasound.so.2";

        internal static void Record(Action<byte[]> send, CancellationToken token)
        {
            // Nonblocking capture permits stopping even when a device goes silent.
            if (snd_pcm_open(out var device, "default", 1, 1) < 0) throw new IOException(DeviceError);
            try
            {
                const int signed16Le = 2, readWriteInterleaved = 3;
                if (snd_pcm_set_params(device, signed16Le, readWriteInterleaved, 1, Rate, 1, 100_000) < 0)
                    throw new IOException(DeviceError);
                var buffer = new byte[ChunkBytes];
                while (!token.IsCancellationRequested)
                {
                    var frames = (int)snd_pcm_readi(device, buffer, ChunkBytes / sizeof(short));
                    if (frames is 0 or -11) token.WaitHandle.WaitOne(10); // EAGAIN
                    else if (frames > 0) send(buffer[..(frames * sizeof(short))]);
                    else if (snd_pcm_recover(device, frames, 1) < 0) throw new IOException(DeviceError);
                }
            }
            finally { snd_pcm_close(device); }
        }

        [DllImport(Library)] private static extern int snd_pcm_open(out nint device, string name, int stream, int mode);
        [DllImport(Library)] private static extern int snd_pcm_set_params(nint device, int format, int access, uint channels, uint rate, int resample, uint latency);
        [DllImport(Library)] private static extern nint snd_pcm_readi(nint device, [Out] byte[] buffer, nuint frames);
        [DllImport(Library)] private static extern int snd_pcm_recover(nint device, int error, int silent);
        [DllImport(Library)] private static extern int snd_pcm_close(nint device);
    }

    private static byte[] Copy(nint address, uint length)
    {
        if (length > ChunkBytes || length % sizeof(short) != 0) throw new IOException(DeviceError);
        var bytes = new byte[length];
        Marshal.Copy(address, bytes, 0, bytes.Length);
        return bytes;
    }

    private static class WaveInput
    {
        private const string Library = "winmm.dll";
        private static readonly uint HeaderSize = (uint)Marshal.SizeOf<Header>();

        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        private struct Format
        {
            public ushort Tag, Channels;
            public uint SampleRate, BytesPerSecond;
            public ushort BlockAlign, BitsPerSample, Extra;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Header
        {
            public nint Data;
            public uint Capacity, Recorded;
            public nuint User;
            public uint Flags, Loops;
            public nint Next;
            public nuint Reserved;
        }

        internal static void Record(Action<byte[]> send, CancellationToken token)
        {
            var format = new Format { Tag = 1, Channels = 1, SampleRate = Rate, BytesPerSecond = Rate * 2, BlockAlign = 2, BitsPerSample = 16 };
            var headers = new nint[4];
            Check(waveInOpen(out var device, uint.MaxValue, ref format, 0, 0, 0));
            try
            {
                // Both header and data have to remain at fixed addresses until the driver returns them.
                for (var index = 0; index < headers.Length; index++)
                {
                    var header = headers[index] = Marshal.AllocHGlobal((int)HeaderSize + ChunkBytes);
                    Marshal.StructureToPtr(new Header { Data = header + (int)HeaderSize, Capacity = ChunkBytes }, header, false);
                    Check(waveInPrepareHeader(device, header, HeaderSize));
                    Check(waveInAddBuffer(device, header, HeaderSize));
                }
                Check(waveInStart(device));
                var current = 0;
                while (!token.IsCancellationRequested)
                {
                    var header = headers[current];
                    var block = Marshal.PtrToStructure<Header>(header);
                    if ((block.Flags & 1) == 0) // WHDR_DONE
                    {
                        token.WaitHandle.WaitOne(10);
                        continue;
                    }
                    if (block.Recorded > 0) send(Copy(block.Data, block.Recorded));
                    Check(waveInAddBuffer(device, header, HeaderSize));
                    current = (current + 1) % headers.Length;
                }
            }
            finally
            {
                waveInReset(device);
                foreach (var header in headers)
                    if (header != 0 && waveInUnprepareHeader(device, header, HeaderSize) == 0)
                        Marshal.FreeHGlobal(header);
                waveInClose(device);
            }
        }

        private static void Check(uint result)
        {
            if (result != 0) throw new IOException(DeviceError);
        }

        [DllImport(Library)] private static extern uint waveInOpen(out nint device, uint id, ref Format format, nint callback, nuint user, uint flags);
        [DllImport(Library)] private static extern uint waveInPrepareHeader(nint device, nint header, uint size);
        [DllImport(Library)] private static extern uint waveInAddBuffer(nint device, nint header, uint size);
        [DllImport(Library)] private static extern uint waveInStart(nint device);
        [DllImport(Library)] private static extern uint waveInReset(nint device);
        [DllImport(Library)] private static extern uint waveInUnprepareHeader(nint device, nint header, uint size);
        [DllImport(Library)] private static extern uint waveInClose(nint device);
    }

    private static class AudioQueue
    {
        private const string Library = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";

        [StructLayout(LayoutKind.Sequential)]
        private struct Format
        {
            public double SampleRate;
            public uint Id, Flags, BytesPerPacket, FramesPerPacket, BytesPerFrame, Channels, Bits, Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Buffer
        {
            public uint Capacity;
            public nint Data;
            public uint Length;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void Input(nint user, nint queue, nint buffer, nint timestamp, uint packets, nint descriptions);

        internal static void Record(Action<byte[]> send, CancellationToken token)
        {
            // macOS may terminate a process that opens input without a usage description.
            var directory = Path.GetDirectoryName(Environment.ProcessPath);
            if (directory is null || !directory.EndsWith(".app/Contents/MacOS", StringComparison.Ordinal) ||
                !File.ReadAllText(Path.Combine(directory, "..", "Info.plist")).Contains("NSMicrophoneUsageDescription", StringComparison.Ordinal))
                throw new PlatformNotSupportedException("Run the packaged CodeAlta.app to request microphone access on macOS.");

            var format = new Format
            {
                SampleRate = Rate, Id = 0x6C70636D, Flags = 12, // linear PCM, signed integer, packed
                BytesPerPacket = 2, FramesPerPacket = 1, BytesPerFrame = 2, Channels = 1, Bits = 16,
            };
            using var chunks = new BlockingCollection<byte[]>(10);
            Input callback = (_, queue, pointer, _, _, _) =>
            {
                try
                {
                    if (token.IsCancellationRequested) return;
                    var buffer = Marshal.PtrToStructure<Buffer>(pointer);
                    if (buffer.Length > 0 && !chunks.TryAdd(Copy(buffer.Data, buffer.Length))) chunks.CompleteAdding();
                    else if (AudioQueueEnqueueBuffer(queue, pointer, 0, 0) != 0) chunks.CompleteAdding();
                }
                catch (Exception) { chunks.CompleteAdding(); } // Never unwind through the native callback.
            };

            Check(AudioQueueNewInput(ref format, callback, 0, 0, 0, 0, out var queue));
            try
            {
                for (var index = 0; index < 4; index++)
                {
                    Check(AudioQueueAllocateBuffer(queue, ChunkBytes, out var pointer));
                    Check(AudioQueueEnqueueBuffer(queue, pointer, 0, 0));
                }
                Check(AudioQueueStart(queue, 0));
                while (!token.IsCancellationRequested)
                {
                    if (!chunks.TryTake(out var chunk, 5000, token)) throw new IOException(DeviceError);
                    send(chunk);
                }
            }
            finally
            {
                AudioQueueStop(queue, 1);
                AudioQueueDispose(queue, 1);
                GC.KeepAlive(callback);
            }
        }

        private static void Check(int result)
        {
            if (result != 0) throw new IOException(DeviceError);
        }

        [DllImport(Library)] private static extern int AudioQueueNewInput(ref Format format, Input input, nint user, nint loop, nint mode, uint flags, out nint queue);
        [DllImport(Library)] private static extern int AudioQueueAllocateBuffer(nint queue, uint size, out nint buffer);
        [DllImport(Library)] private static extern int AudioQueueEnqueueBuffer(nint queue, nint buffer, uint count, nint descriptions);
        [DllImport(Library)] private static extern int AudioQueueStart(nint queue, nint startTime);
        [DllImport(Library)] private static extern int AudioQueueStop(nint queue, byte immediately);
        [DllImport(Library)] private static extern int AudioQueueDispose(nint queue, byte immediately);
    }
}
