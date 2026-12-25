using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RecursiveAI.OneVideo.MacOS;

/// <summary>VideoToolbox, with the parts of Core Media, Core Video and Core Foundation it needs.</summary>
internal sealed unsafe partial class VtApi : IVtApi
{
    private const string VideoToolbox = "/System/Library/Frameworks/VideoToolbox.framework/VideoToolbox";
    private const string CoreMedia = "/System/Library/Frameworks/CoreMedia.framework/CoreMedia";
    private const string CoreVideo = "/System/Library/Frameworks/CoreVideo.framework/CoreVideo";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    private const uint CodecH264 = 0x61766331; // 'avc1'
    private const uint Nv12VideoRange = 0x34323076; // '420v'
    private const uint Nv12FullRange = 0x34323066; // '420f'
    private const int NumberSInt32 = 3;
    private const uint AssureMemoryNow = 1;
    private const ulong ReadOnly = 1;
    private const uint FrameDropped = 2;

    public static VtApi Instance { get; } = new();

    public VtCaps Probe()
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new VtException("the system is not macOS", VtFailure.Unsupported);
        }

        try
        {
            _ = Symbols.Instance;
            return new VtCaps(VTIsHardwareDecodeSupported(CodecH264) != 0);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new VtException(e.Message, VtFailure.Unsupported);
        }
    }

    public IVtDevice Open(bool hardware) => new Device(hardware);

    public void Release(nint picture)
    {
        if (picture != 0)
        {
            CFRelease(picture);
        }
    }

    // Constants the frameworks export, which have no function to ask for them.
    private sealed class Symbols
    {
        private static Symbols? s_instance;

        private Symbols()
        {
            nint foundation = NativeLibrary.Load(CoreFoundation);
            nint video = NativeLibrary.Load(CoreVideo);
            nint toolbox = NativeLibrary.Load(VideoToolbox);
            KeyCallbacks = NativeLibrary.GetExport(foundation, "kCFTypeDictionaryKeyCallBacks");
            ValueCallbacks = NativeLibrary.GetExport(foundation, "kCFTypeDictionaryValueCallBacks");
            True = *(nint*)NativeLibrary.GetExport(foundation, "kCFBooleanTrue");
            False = *(nint*)NativeLibrary.GetExport(foundation, "kCFBooleanFalse");
            NoDeallocator = *(nint*)NativeLibrary.GetExport(foundation, "kCFAllocatorNull");
            PixelFormat = *(nint*)NativeLibrary.GetExport(video, "kCVPixelBufferPixelFormatTypeKey");
            EnableHardware = *(nint*)NativeLibrary.GetExport(toolbox, "kVTVideoDecoderSpecification_EnableHardwareAcceleratedVideoDecoder");
            UsingHardware = *(nint*)NativeLibrary.GetExport(toolbox, "kVTDecompressionPropertyKey_UsingHardwareAcceleratedVideoDecoder");
        }

        public static Symbols Instance => s_instance ??= new Symbols();

        public nint KeyCallbacks { get; }

        public nint ValueCallbacks { get; }

        public nint True { get; }

        public nint False { get; }

        public nint NoDeallocator { get; }

        public nint PixelFormat { get; }

        public nint EnableHardware { get; }

        public nint UsingHardware { get; }
    }

    // What the output callback leaves behind.
    private struct Output
    {
        public nint Picture;
        public int Status;
        public uint Flags;
        public int Calls;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CMTime
    {
        public long Value;
        public int Timescale;
        public uint Flags;
        public long Epoch;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OutputCallbackRecord
    {
        public delegate* unmanaged<nint, nint, int, uint, nint, CMTime, CMTime, void> Callback;
        public nint Context;
    }

    // VTDecompressionOutputCallback. Decoding is synchronous, so it has run when the decode call returns.
    [UnmanagedCallersOnly]
    private static void OnOutput(nint context, nint source, int status, uint flags, nint picture, CMTime time, CMTime duration)
    {
        var output = (Output*)context;
        output->Calls++;
        output->Status = status;
        output->Flags = flags;
        if (status == 0 && picture != 0 && output->Picture == 0)
        {
            output->Picture = CVPixelBufferRetain(picture);
        }
    }

    private static VtException Failure(string call, int status)
    {
        VtFailure failure = status switch
        {
            -12909 or -8969 or -8960 or -17690 => VtFailure.Data, // bad data, missing reference
            -12904 or -12915 or -12913 or -12912 or -108 => VtFailure.Busy, // allocation, instance not available
            -12906 or -12910 or -8971 or -12905 => VtFailure.Unsupported, // no decoder, data format, property
            _ => VtFailure.Decoder, // malfunction (-12911), invalid session (-12903) and anything unknown
        };
        return new VtException($"{call} failed with status {status}", failure);
    }

    private sealed class Device : IVtDevice
    {
        private readonly bool _hardware;
        private readonly Output* _output;
        private nint _session;
        private nint _format;

        public Device(bool hardware)
        {
            _hardware = hardware;
            _output = (Output*)NativeMemory.AllocZeroed((nuint)sizeof(Output));
        }

        public bool IsHardware { get; private set; }

        public void Configure(IReadOnlyList<byte[]> sets, bool fullRange, bool fresh)
        {
            nint format = Describe(sets);
            // A session that says it accepts new sets may go on decoding with the old ones.
            if (!fresh && _session != 0 && VTDecompressionSessionCanAcceptFormatDescription(_session, format) != 0)
            {
                CFRelease(_format);
                _format = format;
                return;
            }

            CloseSession();
            _format = format;
            Create(fullRange);
        }

        public nint Decode(ReadOnlySpan<byte> sample)
        {
            if (_session == 0)
            {
                throw new VtException("there is no decoder session");
            }

            nint block = 0;
            nint buffer = 0;
            try
            {
                int status = CMBlockBufferCreateWithMemoryBlock(0, 0, (nuint)sample.Length, 0, 0, 0, (nuint)sample.Length, AssureMemoryNow, &block);
                if (status != 0)
                {
                    throw new VtException($"CMBlockBufferCreateWithMemoryBlock failed with status {status}", VtFailure.Busy);
                }

                fixed (byte* data = sample)
                {
                    status = CMBlockBufferReplaceDataBytes(data, block, 0, (nuint)sample.Length);
                }

                if (status != 0)
                {
                    throw Failure(nameof(CMBlockBufferReplaceDataBytes), status);
                }

                nuint size = (nuint)sample.Length;
                status = CMSampleBufferCreateReady(0, block, _format, 1, 0, 0, 1, &size, &buffer);
                if (status != 0)
                {
                    throw Failure(nameof(CMSampleBufferCreateReady), status);
                }

                *_output = default;
                uint info = 0;
                status = VTDecompressionSessionDecodeFrame(_session, buffer, 0, 0, &info);
                if (status == 0)
                {
                    status = VTDecompressionSessionWaitForAsynchronousFrames(_session);
                }

                if (status == 0)
                {
                    status = _output->Status;
                }

                if (status != 0)
                {
                    throw Failure(nameof(VTDecompressionSessionDecodeFrame), status);
                }

                nint picture = _output->Picture;
                _output->Picture = 0;
                if (picture == 0 && ((info | _output->Flags) & FrameDropped) == 0 && _output->Calls == 0)
                {
                    throw new VtException("the decoder gave nothing back");
                }

                return picture;
            }
            finally
            {
                if (_output->Picture != 0)
                {
                    CFRelease(_output->Picture);
                    _output->Picture = 0;
                }

                if (buffer != 0)
                {
                    CFRelease(buffer);
                }

                if (block != 0)
                {
                    CFRelease(block);
                }
            }
        }

        public VtPicture Describe(nint picture)
        {
            if (CVPixelBufferGetPlaneCount(picture) != 2)
            {
                throw new VtException("the picture is not in the format asked for");
            }

            uint format = CVPixelBufferGetPixelFormatType(picture);
            if (format is not (Nv12VideoRange or Nv12FullRange))
            {
                throw new VtException("the picture is not in the format asked for");
            }

            return new VtPicture(checked((int)CVPixelBufferGetWidthOfPlane(picture, 0)), checked((int)CVPixelBufferGetHeightOfPlane(picture, 0)));
        }

        public void Copy(nint picture, int left, int top, int width, int height, Span<byte> luma, int lumaStride, Span<byte> chroma, int chromaStride)
        {
            int status = CVPixelBufferLockBaseAddress(picture, ReadOnly);
            if (status != 0)
            {
                throw new VtException($"CVPixelBufferLockBaseAddress failed with status {status}");
            }

            try
            {
                CopyPlane(picture, 0, left, top, width, height, luma, lumaStride);
                CopyPlane(picture, 1, left, top / 2, (width + 1) & ~1, (height + 1) / 2, chroma, chromaStride);
            }
            finally
            {
                _ = CVPixelBufferUnlockBaseAddress(picture, ReadOnly);
            }
        }

        public void Dispose()
        {
            CloseSession();
            NativeMemory.Free(_output);
        }

        // Rows of bytes; in the chroma plane a pair of bytes is one position across.
        private static void CopyPlane(nint picture, nuint plane, int left, int top, int width, int height, Span<byte> to, int stride)
        {
            byte* from = (byte*)CVPixelBufferGetBaseAddressOfPlane(picture, plane);
            long pitch = (long)CVPixelBufferGetBytesPerRowOfPlane(picture, plane);
            long rows = (long)CVPixelBufferGetHeightOfPlane(picture, plane);
            if (from is null || left < 0 || top < 0 || (long)left + width > pitch || (long)top + height > rows)
            {
                throw new VtException("the picture is smaller than it says");
            }

            for (int row = 0; row < height; row++)
            {
                new ReadOnlySpan<byte>(from + ((top + row) * pitch) + left, width).CopyTo(to[(row * stride)..]);
            }
        }

        private static nint Describe(IReadOnlyList<byte[]> sets)
        {
            var handles = new GCHandle[sets.Count];
            var pointers = new nint[sets.Count];
            var sizes = new nuint[sets.Count];
            try
            {
                for (int i = 0; i < sets.Count; i++)
                {
                    handles[i] = GCHandle.Alloc(sets[i], GCHandleType.Pinned);
                    pointers[i] = handles[i].AddrOfPinnedObject();
                    sizes[i] = (nuint)sets[i].Length;
                }

                nint format = 0;
                int status;
                fixed (nint* p = pointers)
                fixed (nuint* s = sizes)
                {
                    status = CMVideoFormatDescriptionCreateFromH264ParameterSets(0, (nuint)sets.Count, p, s, 4, &format);
                }

                return status == 0 ? format : throw new VtException($"the system refuses the parameter sets with status {status}", VtFailure.Data);
            }
            finally
            {
                foreach (GCHandle handle in handles)
                {
                    if (handle.IsAllocated)
                    {
                        handle.Free();
                    }
                }
            }
        }

        private void Create(bool fullRange)
        {
            Symbols symbols = Symbols.Instance;
            int pixelFormat = (int)(fullRange ? Nv12FullRange : Nv12VideoRange);
            nint number = 0;
            nint attributes = 0;
            nint specification = 0;
            try
            {
                number = CFNumberCreate(0, NumberSInt32, &pixelFormat);
                attributes = Dictionary(symbols.PixelFormat, number);
                specification = Dictionary(symbols.EnableHardware, _hardware ? symbols.True : symbols.False);
                var callback = new OutputCallbackRecord { Callback = &OnOutput, Context = (nint)_output };
                nint session = 0;
                int status = VTDecompressionSessionCreate(0, _format, specification, attributes, &callback, &session);
                if (status != 0)
                {
                    throw Failure(nameof(VTDecompressionSessionCreate), status);
                }

                _session = session;
                nint value = 0;
                IsHardware = VTSessionCopyProperty(session, symbols.UsingHardware, 0, &value) == 0 && value == symbols.True;
                if (value != 0)
                {
                    CFRelease(value);
                }
            }
            finally
            {
                foreach (nint made in (ReadOnlySpan<nint>)[number, attributes, specification])
                {
                    if (made != 0)
                    {
                        CFRelease(made);
                    }
                }
            }
        }

        private static nint Dictionary(nint key, nint value) =>
            CFDictionaryCreate(0, &key, &value, 1, Symbols.Instance.KeyCallbacks, Symbols.Instance.ValueCallbacks);

        private void CloseSession()
        {
            if (_session != 0)
            {
                VTDecompressionSessionInvalidate(_session);
                CFRelease(_session);
                _session = 0;
            }

            if (_format != 0)
            {
                CFRelease(_format);
                _format = 0;
            }
        }
    }

    [LibraryImport(VideoToolbox)]
    private static partial byte VTIsHardwareDecodeSupported(uint codec);

    [LibraryImport(VideoToolbox)]
    private static partial int VTDecompressionSessionCreate(nint allocator, nint format, nint specification, nint attributes, OutputCallbackRecord* callback, nint* session);

    [LibraryImport(VideoToolbox)]
    private static partial int VTDecompressionSessionDecodeFrame(nint session, nint sample, uint flags, nint sourceFrame, uint* info);

    [LibraryImport(VideoToolbox)]
    private static partial int VTDecompressionSessionWaitForAsynchronousFrames(nint session);

    [LibraryImport(VideoToolbox)]
    private static partial byte VTDecompressionSessionCanAcceptFormatDescription(nint session, nint format);

    [LibraryImport(VideoToolbox)]
    private static partial void VTDecompressionSessionInvalidate(nint session);

    [LibraryImport(VideoToolbox)]
    private static partial int VTSessionCopyProperty(nint session, nint key, nint allocator, nint* value);

    [LibraryImport(CoreMedia)]
    private static partial int CMVideoFormatDescriptionCreateFromH264ParameterSets(
        nint allocator, nuint count, nint* sets, nuint* sizes, int lengthSize, nint* format);

    [LibraryImport(CoreMedia)]
    private static partial int CMBlockBufferCreateWithMemoryBlock(
        nint allocator, nint memory, nuint length, nint blockAllocator, nint source, nuint offset, nuint dataLength, uint flags, nint* block);

    [LibraryImport(CoreMedia)]
    private static partial int CMBlockBufferReplaceDataBytes(byte* source, nint block, nuint offset, nuint length);

    [LibraryImport(CoreMedia)]
    private static partial int CMSampleBufferCreateReady(
        nint allocator, nint data, nint format, nint samples, nint timings, nint timing, nint sizes, nuint* size, nint* sample);

    [LibraryImport(CoreVideo)]
    [SuppressGCTransition]
    private static partial nint CVPixelBufferRetain(nint buffer);

    [LibraryImport(CoreVideo)]
    private static partial int CVPixelBufferLockBaseAddress(nint buffer, ulong flags);

    [LibraryImport(CoreVideo)]
    private static partial int CVPixelBufferUnlockBaseAddress(nint buffer, ulong flags);

    [LibraryImport(CoreVideo)]
    private static partial uint CVPixelBufferGetPixelFormatType(nint buffer);

    [LibraryImport(CoreVideo)]
    private static partial nuint CVPixelBufferGetPlaneCount(nint buffer);

    [LibraryImport(CoreVideo)]
    private static partial nint CVPixelBufferGetBaseAddressOfPlane(nint buffer, nuint plane);

    [LibraryImport(CoreVideo)]
    private static partial nuint CVPixelBufferGetBytesPerRowOfPlane(nint buffer, nuint plane);

    [LibraryImport(CoreVideo)]
    private static partial nuint CVPixelBufferGetWidthOfPlane(nint buffer, nuint plane);

    [LibraryImport(CoreVideo)]
    private static partial nuint CVPixelBufferGetHeightOfPlane(nint buffer, nuint plane);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFNumberCreate(nint allocator, nint type, int* value);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFDictionaryCreate(nint allocator, nint* keys, nint* values, nint count, nint keyCallbacks, nint valueCallbacks);

    [LibraryImport(CoreFoundation)]
    private static partial void CFRelease(nint value);
}
