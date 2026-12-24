using System.Runtime.InteropServices;

namespace RecursiveAI.OneVideo.Android;

/// <summary>The NDK media calls used (Android NDK reference, "Media" module; API level 28 or later). Loaded on first use.</summary>
internal static unsafe partial class MediaNdk
{
    private const string Lib = "libmediandk.so";

    public const int InfoTryAgainLater = -1;
    public const int InfoOutputFormatChanged = -2;
    public const int InfoOutputBuffersChanged = -3;
    public const uint FlagEndOfStream = 4;
    public const uint FlagCodecConfig = 2;

    [StructLayout(LayoutKind.Sequential)]
    public struct BufferInfo
    {
        public int Offset;
        public int Size;
        public long PresentationTimeUs;
        public uint Flags;
    }

    /// <summary>Whether this system has the library with the calls of API level 28.</summary>
    public static bool IsPresent { get; } = NativeLibrary.TryLoad(Lib, out nint lib)
        && NativeLibrary.TryGetExport(lib, "AMediaCodec_getName", out _)
        && NativeLibrary.TryGetExport(lib, "AMediaCodec_getBufferFormat", out _);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint AMediaCodec_createDecoderByType(string mime);

    [LibraryImport(Lib)]
    public static partial int AMediaCodec_delete(nint codec);

    [LibraryImport(Lib)]
    public static partial int AMediaCodec_configure(nint codec, nint format, nint window, nint crypto, uint flags);

    [LibraryImport(Lib)]
    public static partial int AMediaCodec_start(nint codec);

    [LibraryImport(Lib)]
    public static partial int AMediaCodec_stop(nint codec);

    [LibraryImport(Lib)]
    public static partial int AMediaCodec_flush(nint codec);

    [LibraryImport(Lib)]
    public static partial nint AMediaCodec_dequeueInputBuffer(nint codec, long timeoutUs);

    [LibraryImport(Lib)]
    public static partial byte* AMediaCodec_getInputBuffer(nint codec, nuint index, out nuint size);

    // The offset is an off_t, which on Android is as wide as a pointer.
    [LibraryImport(Lib)]
    public static partial int AMediaCodec_queueInputBuffer(nint codec, nuint index, nint offset, nuint size, ulong time, uint flags);

    [LibraryImport(Lib)]
    public static partial nint AMediaCodec_dequeueOutputBuffer(nint codec, BufferInfo* info, long timeoutUs);

    [LibraryImport(Lib)]
    public static partial byte* AMediaCodec_getOutputBuffer(nint codec, nuint index, out nuint size);

    [LibraryImport(Lib)]
    public static partial int AMediaCodec_releaseOutputBuffer(nint codec, nuint index, [MarshalAs(UnmanagedType.U1)] bool render);

    [LibraryImport(Lib)]
    public static partial nint AMediaCodec_getBufferFormat(nint codec, nuint index);

    [LibraryImport(Lib)]
    public static partial int AMediaCodec_getName(nint codec, out nint name);

    [LibraryImport(Lib)]
    public static partial void AMediaCodec_releaseName(nint codec, nint name);

    [LibraryImport(Lib)]
    public static partial nint AMediaFormat_new();

    [LibraryImport(Lib)]
    public static partial int AMediaFormat_delete(nint format);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial void AMediaFormat_setString(nint format, string name, string value);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial void AMediaFormat_setInt32(nint format, string name, int value);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial void AMediaFormat_setBuffer(nint format, string name, byte* data, nuint size);

    [LibraryImport(Lib)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool AMediaFormat_getInt32(nint format, byte* name, int* value);

    [LibraryImport(Lib)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool AMediaFormat_getRect(nint format, byte* name, int* left, int* top, int* right, int* bottom);
}

/// <summary><see cref="ICodec"/> on <c>AMediaCodec</c>. Not thread-safe; <see cref="TimedCodec"/> gives it one thread.</summary>
internal sealed unsafe class NdkCodec : ICodec
{
    private nint _codec;
    private bool _started;

    // Where each dequeued buffer's picture starts.
    private readonly int[] _offsets = new int[256];

    private NdkCodec(nint codec, string name)
    {
        _codec = codec;
        Name = name;
    }

    public string Name { get; }

    private nint Handle => _codec != 0 ? _codec : throw new CodecException("The codec has been released.");

    /// <summary>The platform's preferred decoder of the type, which is a hardware one where there is one.</summary>
    public static NdkCodec Create(string mime)
    {
        if (!MediaNdk.IsPresent)
        {
            throw new CodecException("The system has no usable media library.");
        }

        nint codec = MediaNdk.AMediaCodec_createDecoderByType(mime);
        if (codec == 0)
        {
            throw new CodecException($"The system has no decoder for {mime}.");
        }

        if (MediaNdk.AMediaCodec_getName(codec, out nint pointer) != 0 || pointer == 0)
        {
            _ = MediaNdk.AMediaCodec_delete(codec);
            throw new CodecException("The decoder has no name.");
        }

        string name = Marshal.PtrToStringUTF8(pointer) ?? "";
        MediaNdk.AMediaCodec_releaseName(codec, pointer);
        return new NdkCodec(codec, name);
    }

    public void Start(CodecSettings settings)
    {
        nint format = MediaNdk.AMediaFormat_new();
        try
        {
            MediaNdk.AMediaFormat_setString(format, "mime", settings.Mime);
            MediaNdk.AMediaFormat_setInt32(format, "width", settings.Width);
            MediaNdk.AMediaFormat_setInt32(format, "height", settings.Height);
            MediaNdk.AMediaFormat_setInt32(format, "color-format", settings.ColorFormat);
            MediaNdk.AMediaFormat_setInt32(format, "max-input-size", settings.MaxInputSize);
            if (settings.Csd.Length > 0)
            {
                fixed (byte* csd = settings.Csd)
                {
                    MediaNdk.AMediaFormat_setBuffer(format, "csd-0", csd, (nuint)settings.Csd.Length);
                }
            }

            Check(MediaNdk.AMediaCodec_configure(Handle, format, 0, 0, 0), "configure");
        }
        finally
        {
            _ = MediaNdk.AMediaFormat_delete(format);
        }

        Check(MediaNdk.AMediaCodec_start(Handle), "start");
        _started = true;
    }

    public int DequeueInput(long timeoutUs)
    {
        nint index = MediaNdk.AMediaCodec_dequeueInputBuffer(Handle, timeoutUs);
        if (index >= 0)
        {
            return (int)index;
        }

        return index == MediaNdk.InfoTryAgainLater ? -1 : throw new CodecException($"The codec failed ({index}) giving an input buffer.");
    }

    public nint GetInput(int index, out int capacity)
    {
        byte* buffer = MediaNdk.AMediaCodec_getInputBuffer(Handle, (nuint)index, out nuint size);
        if (buffer == null)
        {
            throw new CodecException("The codec gave no input buffer.");
        }

        capacity = (int)nuint.Min(size, int.MaxValue);
        return (nint)buffer;
    }

    public void QueueInput(int index, int size, long presentationTimeUs, bool endOfStream) =>
        Check(
            MediaNdk.AMediaCodec_queueInputBuffer(
                Handle, (nuint)index, 0, (nuint)size, (ulong)presentationTimeUs, endOfStream ? MediaNdk.FlagEndOfStream : 0),
            "queueInputBuffer");

    public bool DequeueOutput(long timeoutUs, out CodecOutput output)
    {
        output = default;
        MediaNdk.BufferInfo info;
        // A change of format or of the buffers themselves says nothing a buffer's own format does not.
        for (int changes = 0; changes < 8; changes++)
        {
            nint index = MediaNdk.AMediaCodec_dequeueOutputBuffer(Handle, &info, timeoutUs);
            if (index >= 0)
            {
                bool end = (info.Flags & MediaNdk.FlagEndOfStream) != 0;
                if ((info.Flags & MediaNdk.FlagCodecConfig) != 0)
                {
                    ReleaseOutput((int)index);
                    continue;
                }

                if (index >= _offsets.Length)
                {
                    throw new CodecException($"The codec gave buffer {index}.");
                }

                output = new CodecOutput((int)index, info.PresentationTimeUs, end, info.Size > 0);
                _offsets[(int)index] = info.Offset;
                return true;
            }

            if (index == MediaNdk.InfoTryAgainLater)
            {
                return false;
            }

            if (index is not (MediaNdk.InfoOutputFormatChanged or MediaNdk.InfoOutputBuffersChanged))
            {
                throw new CodecException($"The codec failed ({index}) giving an output buffer.");
            }
        }

        return false;
    }

    public nint GetOutput(int index, out int length, out OutputLayout layout)
    {
        byte* buffer = MediaNdk.AMediaCodec_getOutputBuffer(Handle, (nuint)index, out nuint size);
        int offset = _offsets[index];
        if (buffer == null || offset < 0 || (nuint)offset > size)
        {
            throw new CodecException("The codec gave no output buffer.");
        }

        nint format = MediaNdk.AMediaCodec_getBufferFormat(Handle, (nuint)index);
        if (format == 0)
        {
            throw new CodecException("The codec gave no output format.");
        }

        try
        {
            int width = Read(format, "width\0"u8);
            int height = Read(format, "height\0"u8);
            int left, top, right, bottom;
            bool cropped;
            fixed (byte* crop = "crop\0"u8)
            {
                cropped = MediaNdk.AMediaFormat_getRect(format, crop, &left, &top, &right, &bottom);
            }

            if (!cropped)
            {
                left = Read(format, "crop-left\0"u8);
                top = Read(format, "crop-top\0"u8);
                right = Read(format, "crop-right\0"u8, width - 1);
                bottom = Read(format, "crop-bottom\0"u8, height - 1);
            }

            layout = new OutputLayout(
                Read(format, "color-format\0"u8), width, height, Read(format, "stride\0"u8), Read(format, "slice-height\0"u8),
                left, top, right, bottom);
        }
        finally
        {
            _ = MediaNdk.AMediaFormat_delete(format);
        }

        length = (int)nuint.Min(size - (nuint)offset, int.MaxValue);
        return (nint)(buffer + offset);
    }

    public void ReleaseOutput(int index) => Check(MediaNdk.AMediaCodec_releaseOutputBuffer(Handle, (nuint)index, false), "releaseOutputBuffer");

    public void Flush() => Check(MediaNdk.AMediaCodec_flush(Handle), "flush");

    public void Dispose()
    {
        nint codec = _codec;
        _codec = 0;
        if (codec == 0)
        {
            return;
        }

        if (_started)
        {
            _ = MediaNdk.AMediaCodec_stop(codec);
        }

        _ = MediaNdk.AMediaCodec_delete(codec);
    }

    private static int Read(nint format, ReadOnlySpan<byte> name, int fallback = 0)
    {
        int value;
        fixed (byte* pointer = name)
        {
            return MediaNdk.AMediaFormat_getInt32(format, pointer, &value) ? value : fallback;
        }
    }

    private static void Check(int status, string call)
    {
        if (status != 0)
        {
            throw new CodecException($"The codec's {call} failed ({status}).");
        }
    }
}
