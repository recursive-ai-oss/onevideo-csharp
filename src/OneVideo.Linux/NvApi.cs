using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RecursiveAI.OneVideo.Linux;

/// <summary>
/// NVIDIA's decoding library (NVDECODE API, libnvcuvid) and the few calls of the CUDA driver API it needs, loaded at run time
/// from the installed driver. The structures follow the MIT-licensed headers <c>cuviddec.h</c> and <c>nvcuvid.h</c> that NVIDIA
/// publishes; the CUDA calls follow its public reference. C's <c>unsigned long</c> is <see cref="CULong"/>.
/// </summary>
internal sealed unsafe class NvApi : INvApi
{
    private const int CodecH264 = 4; // cudaVideoCodec_H264
    private const int Chroma420 = 1; // cudaVideoChromaFormat_420
    private const int OutOfMemory = 2; // CUDA_ERROR_OUT_OF_MEMORY

    public static NvApi Instance { get; } = new();

    private readonly Lazy<(Functions Functions, string? Missing)> _library = new(Load);

    private readonly Lock _lock = new();
    private Context? _current; // the context new decoders join

    public NvCaps Probe()
    {
        using Device device = new(this, Require(), null);
        return device.Caps();
    }

    public INvDevice Open(INvSink sink) => new Device(this, Require(), sink);

    private Functions Require()
    {
        (Functions functions, string? missing) = _library.Value;
        return missing is null ? functions : throw new NvException(missing);
    }

    private static (Functions, string?) Load()
    {
        if (!OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() || !Environment.Is64BitProcess)
        {
            return (default, "this is not 64-bit desktop Linux");
        }

        if (!NativeLibrary.TryLoad("libcuda.so.1", out nint cuda) || !NativeLibrary.TryLoad("libnvcuvid.so.1", out nint cuvid))
        {
            return (default, "NVIDIA's libraries libcuda.so.1 and libnvcuvid.so.1 are not installed");
        }

        string? missing = null;
        nint Find(nint library, string name)
        {
            if (!NativeLibrary.TryGetExport(library, name, out nint address))
            {
                missing ??= $"the NVIDIA driver is too old: it has no {name}";
            }

            return address;
        }

        Functions f = new()
        {
            Init = (delegate* unmanaged<uint, int>)Find(cuda, "cuInit"),
            DeviceGet = (delegate* unmanaged<int*, int, int>)Find(cuda, "cuDeviceGet"),
            Create = (delegate* unmanaged<nint*, uint, int, int>)Find(cuda, "cuCtxCreate_v2"),
            Destroy = (delegate* unmanaged<nint, int>)Find(cuda, "cuCtxDestroy_v2"),
            Push = (delegate* unmanaged<nint, int>)Find(cuda, "cuCtxPushCurrent_v2"),
            Pop = (delegate* unmanaged<nint*, int>)Find(cuda, "cuCtxPopCurrent_v2"),
            Memcpy = (delegate* unmanaged<Memcpy2D*, int>)Find(cuda, "cuMemcpy2D_v2"),
            GetCaps = (delegate* unmanaged<DecodeCaps*, int>)Find(cuvid, "cuvidGetDecoderCaps"),
            CreateDecoder = (delegate* unmanaged<nint*, DecodeCreateInfo*, int>)Find(cuvid, "cuvidCreateDecoder"),
            DestroyDecoder = (delegate* unmanaged<nint, int>)Find(cuvid, "cuvidDestroyDecoder"),
            DecodePicture = (delegate* unmanaged<nint, nint, int>)Find(cuvid, "cuvidDecodePicture"),
            DecodeStatus = (delegate* unmanaged<nint, int, DecodeStatus*, int>)Find(cuvid, "cuvidGetDecodeStatus"),
            Map = (delegate* unmanaged<nint, int, ulong*, uint*, ProcParams*, int>)Find(cuvid, "cuvidMapVideoFrame64"),
            Unmap = (delegate* unmanaged<nint, ulong, int>)Find(cuvid, "cuvidUnmapVideoFrame64"),
            CreateParser = (delegate* unmanaged<nint*, ParserParams*, int>)Find(cuvid, "cuvidCreateVideoParser"),
            ParseData = (delegate* unmanaged<nint, SourcePacket*, int>)Find(cuvid, "cuvidParseVideoData"),
            DestroyParser = (delegate* unmanaged<nint, int>)Find(cuvid, "cuvidDestroyVideoParser"),
        };
        return (f, missing);
    }

    // One context serves the decoders of a process, each counted, the last one out destroying it. After any failure but a
    // lack of memory it takes no newcomers: a device lost, in standby for one, takes its context with it, and a decoder
    // opened afresh must not be handed the dead one because another has not noticed yet.
    private Context Join(in Functions f, int device)
    {
        lock (_lock)
        {
            nint handle;
            if (_current is { } context)
            {
                Check(f.Push(context.Handle), "cuCtxPushCurrent");
            }
            else
            {
                Check(f.Create(&handle, 0, device), "cuCtxCreate"); // it is current on this thread
                context = _current = new Context(handle);
            }

            context.Users++;
            return context;
        }
    }

    private void Leave(in Functions f, Context context, bool failed)
    {
        lock (_lock)
        {
            nint popped;
            f.Pop(&popped);
            if ((failed || context.Users == 1) && _current == context)
            {
                _current = null;
            }

            if (--context.Users == 0)
            {
                f.Destroy(context.Handle);
            }
        }
    }

    private sealed class Context(nint handle)
    {
        public nint Handle { get; } = handle;

        public int Users { get; set; }
    }

    private static void Check(int result, string call)
    {
        if (result != 0)
        {
            throw new NvException($"{call} failed with CUDA error {result}", result == OutOfMemory);
        }
    }

    private struct Functions
    {
        public delegate* unmanaged<uint, int> Init;
        public delegate* unmanaged<int*, int, int> DeviceGet;
        public delegate* unmanaged<nint*, uint, int, int> Create;
        public delegate* unmanaged<nint, int> Destroy;
        public delegate* unmanaged<nint, int> Push;
        public delegate* unmanaged<nint*, int> Pop;
        public delegate* unmanaged<Memcpy2D*, int> Memcpy;
        public delegate* unmanaged<DecodeCaps*, int> GetCaps;
        public delegate* unmanaged<nint*, DecodeCreateInfo*, int> CreateDecoder;
        public delegate* unmanaged<nint, int> DestroyDecoder;
        public delegate* unmanaged<nint, nint, int> DecodePicture;
        public delegate* unmanaged<nint, int, DecodeStatus*, int> DecodeStatus;
        public delegate* unmanaged<nint, int, ulong*, uint*, ProcParams*, int> Map;
        public delegate* unmanaged<nint, ulong, int> Unmap;
        public delegate* unmanaged<nint*, ParserParams*, int> CreateParser;
        public delegate* unmanaged<nint, SourcePacket*, int> ParseData;
        public delegate* unmanaged<nint, int> DestroyParser;
    }

    private sealed class Device : INvDevice
    {
        private readonly NvApi _api;
        private readonly Functions _f;
        private bool _failed;
        private GCHandle _sink;
        private Context? _context;
        private nint _parser;
        private nint _decoder;
        private int _width;
        private int _height;

        public Device(NvApi api, in Functions functions, INvSink? sink)
        {
            _api = api;
            _f = functions;
            Check(_f.Init(0), "cuInit");
            int device;
            Check(_f.DeviceGet(&device, 0), "cuDeviceGet");
            _context = api.Join(_f, device);
            if (sink is not null)
            {
                _sink = GCHandle.Alloc(sink);
            }
        }

        // A call of this device's that fails for another reason than memory makes its context suspect.
        private void Use(int result, string call)
        {
            _failed |= result is not (0 or OutOfMemory);
            Check(result, call);
        }

        public NvCaps Caps()
        {
            DecodeCaps caps = new() { Codec = CodecH264, ChromaFormat = Chroma420 };
            Use(_f.GetCaps(&caps), "cuvidGetDecoderCaps");
            return caps.IsSupported != 0
                ? new NvCaps(caps.MinWidth, caps.MinHeight, Capped(caps.MaxWidth), Capped(caps.MaxHeight), caps.MaxMacroblocks)
                : throw new NvException("the graphics card does not decode H.264");

            static int Capped(uint value) => (int)Math.Min(value, 1u << 20);
        }

        public void CreateParser()
        {
            DestroyParser();
            ParserParams parameters = new()
            {
                CodecType = CodecH264,
                MaxDecodeSurfaces = 1, // the sequence callback says how many
                ClockRate = 10_000_000,
                ErrorThreshold = 100, // decode damaged pictures too: the decode status marks them
                MaxDisplayDelay = 2,
                UserData = GCHandle.ToIntPtr(_sink),
                Sequence = &OnSequence,
                Decode = &OnDecode,
                Display = &OnDisplay,
            };
            nint parser;
            Use(_f.CreateParser(&parser, &parameters), "cuvidCreateVideoParser");
            _parser = parser;
        }

        public void Parse(ReadOnlySpan<byte> data, long timestamp, bool endOfStream)
        {
            fixed (byte* bytes = data)
            {
                // CUVID_PKT_ENDOFSTREAM, or CUVID_PKT_TIMESTAMP | CUVID_PKT_ENDOFPICTURE.
                SourcePacket packet = new()
                {
                    Flags = new CULong(endOfStream ? 1u : 2u | 8u),
                    Size = new CULong((uint)data.Length),
                    Payload = bytes,
                    Timestamp = timestamp,
                };
                Use(_f.ParseData(_parser, &packet), "cuvidParseVideoData");
            }
        }

        public void CreateDecoder(in NvFormat format, int surfaces)
        {
            DestroyDecoder();
            _width = format.Right - format.Left;
            _height = format.Bottom - format.Top;
            DecodeCreateInfo info = new()
            {
                Width = new CULong((uint)format.CodedWidth),
                Height = new CULong((uint)format.CodedHeight),
                DecodeSurfaces = new CULong((uint)surfaces),
                CodecType = CodecH264,
                ChromaFormat = Chroma420,
                CreationFlags = new CULong(4), // cudaVideoCreate_PreferCUVID: the video engine
                MaxWidth = new CULong((uint)format.CodedWidth),
                MaxHeight = new CULong((uint)format.CodedHeight),
                DisplayLeft = (short)format.Left,
                DisplayTop = (short)format.Top,
                DisplayRight = (short)format.Right,
                DisplayBottom = (short)format.Bottom,
                OutputFormat = 0, // NV12
                DeinterlaceMode = 0, // weave: both fields, as they are
                TargetWidth = new CULong((uint)_width),
                TargetHeight = new CULong((uint)_height),
                OutputSurfaces = new CULong(1),
            };
            nint decoder;
            Use(_f.CreateDecoder(&decoder, &info), "cuvidCreateDecoder");
            _decoder = decoder;
        }

        public void Decode(nint picture) => Use(_f.DecodePicture(_decoder, picture), "cuvidDecodePicture");

        public bool Copy(in NvDisplay display, Span<byte> luma, int lumaStride, Span<byte> chroma, int chromaStride)
        {
            int chromaHeight = (_height + 1) / 2;
            int chromaBytes = 2 * ((_width + 1) / 2);
            ArgumentOutOfRangeException.ThrowIfLessThan(luma.Length, ((long)lumaStride * (_height - 1)) + _width);
            ArgumentOutOfRangeException.ThrowIfLessThan(chroma.Length, ((long)chromaStride * (chromaHeight - 1)) + chromaBytes);
            ProcParams parameters = new()
            {
                ProgressiveFrame = display.Progressive ? 1 : 0,
                TopFieldFirst = display.TopFieldFirst ? 1 : 0,
                UnpairedField = display.RepeatFirstField < 0 ? 1 : 0,
            };
            ulong source;
            uint pitch;
            Use(_f.Map(_decoder, display.Index, &source, &pitch, &parameters), "cuvidMapVideoFrame");
            try
            {
                DecodeStatus status = default;
                bool sound = _f.DecodeStatus(_decoder, display.Index, &status) != 0 || status.Status is not (8 or 9);
                fixed (byte* y = luma)
                fixed (byte* uv = chroma)
                {
                    ToHost(source, pitch, y, lumaStride, _width, _height);
                    ToHost(source + ((ulong)pitch * (ulong)_height), pitch, uv, chromaStride, chromaBytes, chromaHeight);
                }

                return sound;
            }
            finally
            {
                _f.Unmap(_decoder, source);
            }
        }

        private void ToHost(ulong source, uint pitch, byte* to, int stride, int width, int rows)
        {
            Memcpy2D copy = new()
            {
                SourceMemoryType = 2, // CU_MEMORYTYPE_DEVICE
                SourceDevice = source,
                SourcePitch = pitch,
                DestinationMemoryType = 1, // CU_MEMORYTYPE_HOST
                DestinationHost = to,
                DestinationPitch = (nuint)stride,
                WidthInBytes = (nuint)width,
                Height = (nuint)rows,
            };
            Use(_f.Memcpy(&copy), "cuMemcpy2D");
        }

        public void Dispose()
        {
            if (_context is null)
            {
                return;
            }

            DestroyParser();
            DestroyDecoder();
            _api.Leave(_f, _context, _failed);
            _context = null;
            if (_sink.IsAllocated)
            {
                _sink.Free();
            }
        }

        private void DestroyParser()
        {
            if (_parser != 0)
            {
                _f.DestroyParser(_parser);
                _parser = 0;
            }
        }

        private void DestroyDecoder()
        {
            if (_decoder != 0)
            {
                _f.DestroyDecoder(_decoder);
                _decoder = 0;
            }
        }

        private static INvSink Sink(nint user) => (INvSink)GCHandle.FromIntPtr(user).Target!;

        // The sink catches what goes wrong in it: an exception must not reach the library.
        [UnmanagedCallersOnly]
        private static int OnSequence(nint user, VideoFormat* format)
        {
            NvFormat found = new(
                format->Codec,
                8 + Math.Max(format->BitDepthLumaMinus8, format->BitDepthChromaMinus8),
                format->ChromaFormat,
                (int)format->CodedWidth,
                (int)format->CodedHeight,
                format->Left,
                format->Top,
                format->Right,
                format->Bottom,
                format->MinDecodeSurfaces);
            return Sink(user).Sequence(found);
        }

        // Of CUVIDPICPARAMS only the first three numbers are read; the rest goes back to the library as it came.
        [UnmanagedCallersOnly]
        private static int OnDecode(nint user, int* picture) =>
            Sink(user).Decode(picture[0], picture[1], picture[2], (nint)picture) ? 1 : 0;

        [UnmanagedCallersOnly]
        private static int OnDisplay(nint user, DisplayInfo* info)
        {
            if (info is null)
            {
                return 1; // the end of the stream
            }

            NvDisplay display = new(info->Index, info->Progressive != 0, info->TopFieldFirst != 0, info->RepeatFirstField, info->Timestamp);
            return Sink(user).Display(display) ? 1 : 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoFormat
    {
        public int Codec;
        public uint FrameRateNumerator;
        public uint FrameRateDenominator;
        public byte ProgressiveSequence;
        public byte BitDepthLumaMinus8;
        public byte BitDepthChromaMinus8;
        public byte MinDecodeSurfaces; // reserved in older headers, which leaves it zero
        public uint CodedWidth;
        public uint CodedHeight;
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public int ChromaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SourcePacket
    {
        public CULong Flags;
        public CULong Size;
        public byte* Payload;
        public long Timestamp;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ParserParams
    {
        public int CodecType;
        public uint MaxDecodeSurfaces;
        public uint ClockRate;
        public uint ErrorThreshold;
        public uint MaxDisplayDelay;
        public fixed uint Reserved[5];
        public nint UserData;
        public delegate* unmanaged<nint, VideoFormat*, int> Sequence;
        public delegate* unmanaged<nint, int*, int> Decode;
        public delegate* unmanaged<nint, DisplayInfo*, int> Display;
        public fixed long Reserved2[7];
        public nint ExtendedInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayInfo
    {
        public int Index;
        public int Progressive;
        public int TopFieldFirst;
        public int RepeatFirstField;
        public long Timestamp;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DecodeCaps
    {
        public int Codec;
        public int ChromaFormat;
        public uint BitDepthMinus8;
        public fixed uint Reserved1[3];
        public byte IsSupported;
        public fixed byte Reserved2[3];
        public uint MaxWidth;
        public uint MaxHeight;
        public uint MaxMacroblocks;
        public ushort MinWidth;
        public ushort MinHeight;
        public fixed uint Reserved3[11];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DecodeCreateInfo
    {
        public CULong Width;
        public CULong Height;
        public CULong DecodeSurfaces;
        public int CodecType;
        public int ChromaFormat;
        public CULong CreationFlags;
        public CULong BitDepthMinus8;
        public CULong IntraDecodeOnly;
        public CULong MaxWidth;
        public CULong MaxHeight;
        public CULong Reserved1;
        public short DisplayLeft;
        public short DisplayTop;
        public short DisplayRight;
        public short DisplayBottom;
        public int OutputFormat;
        public int DeinterlaceMode;
        public CULong TargetWidth;
        public CULong TargetHeight;
        public CULong OutputSurfaces;
        public nint VideoLock;
        public short TargetLeft;
        public short TargetTop;
        public short TargetRight;
        public short TargetBottom;
        public CULong Reserved2;
        public CULong Reserved3;
        public CULong Reserved4;
        public CULong Reserved5;
        public CULong Reserved6;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcParams
    {
        public int ProgressiveFrame;
        public int SecondField;
        public int TopFieldFirst;
        public int UnpairedField;
        public uint ReservedFlags;
        public uint ReservedZero;
        public ulong RawInput;
        public uint RawInputPitch;
        public uint RawInputFormat;
        public ulong RawOutput;
        public uint RawOutputPitch;
        public uint Reserved1;
        public nint OutputStream;
        public fixed uint Reserved[46];
        public nint Reserved2;
        public nint Reserved3;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DecodeStatus
    {
        public int Status;
        public fixed uint Reserved[31];
        public fixed long Reserved2[8];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Memcpy2D
    {
        public nuint SourceX;
        public nuint SourceY;
        public uint SourceMemoryType;
        public void* SourceHost;
        public ulong SourceDevice;
        public nint SourceArray;
        public nuint SourcePitch;
        public nuint DestinationX;
        public nuint DestinationY;
        public uint DestinationMemoryType;
        public void* DestinationHost;
        public ulong DestinationDevice;
        public nint DestinationArray;
        public nuint DestinationPitch;
        public nuint WidthInBytes;
        public nuint Height;
    }
}
