using System.Runtime.InteropServices;

namespace RecursiveAI.OneVideo.Windows;

/// <summary>
/// The system's H.264 decoder (the Media Foundation transform CLSID_CMSH264DecoderMFT), with Direct3D 11 for the graphics
/// hardware. COM is called through the interfaces' tables; the slot numbers follow the declarations in the Windows SDK
/// headers. Every call into an object is on the thread that made it.
/// </summary>
internal sealed unsafe partial class MfApi : IMfApi
{
    public static readonly MfApi Instance = new();

    private const int MaxFrame = 8192;

    public MfCaps Probe()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new MfException("this is not Windows");
        }

        using var software = (Device)Open(1920, 1088, hardware: false);
        (int width, int height) = software.Accepts(4096, 2304) ? (4096, 2304) : (1920, 1088);
        (int hardwareWidth, int hardwareHeight) = (0, 0);
        using (var hardware = (Device)Open(1920, 1088, hardware: true))
        {
            if (hardware.IsHardware)
            {
                if (hardware.DecodesInHardware(width, height))
                {
                    (hardwareWidth, hardwareHeight) = (width, height);
                }
                else if (hardware.DecodesInHardware(1920, 1088))
                {
                    (hardwareWidth, hardwareHeight) = (1920, 1088);
                }
            }
        }

        return new MfCaps(width, height, hardwareWidth, hardwareHeight);
    }

    public IMfDevice Open(int width, int height, bool hardware)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new MfException("this is not Windows");
        }

        var device = new Device(this);
        try
        {
            device.Open(width, height, hardware);
            return device;
        }
        catch (Exception e)
        {
            device.Dispose();

            // A Windows without the media features lacks the libraries themselves.
            if (e is DllNotFoundException or EntryPointNotFoundException)
            {
                throw new MfException($"the system has no Media Foundation ({e.Message})");
            }

            throw;
        }
    }

    private readonly Lock _graphics = new();
    private nint _sharedDevice;
    private nint _sharedManager;

    // One Direct3D device for all decoders, since making one can take some 200 ms. It is kept while the process runs and
    // replaced once it is lost. The caller gets a reference to each object.
    private (nint Device, nint Manager) GraphicsDevice()
    {
        lock (_graphics)
        {
            if (_sharedDevice != 0 && ((delegate* unmanaged<nint, int>)Slot(_sharedDevice, 39))(_sharedDevice) < 0)
            {
                Release(ref _sharedManager);
                Release(ref _sharedDevice);
                _ = MFShutdown();
            }

            if (_sharedDevice == 0)
            {
                nint device = 0;
                nint context = 0;
                nint manager = 0;
                try
                {
                    // A hardware adapter only: the software one of Direct3D decodes no video.
                    Check(D3D11CreateDevice(0, 1, 0, 0x800 /* video support */, 0, 0, 7, out device, out _, out context), "D3D11CreateDevice");
                    Check(Query(device, Guids.Multithread, out nint multithread), "ID3D10Multithread");
                    ((delegate* unmanaged<nint, int, int>)Slot(multithread, 5))(multithread, 1);
                    Release(ref multithread);
                    Check(MFCreateDXGIDeviceManager(out uint token, out manager), "MFCreateDXGIDeviceManager");
                    Check(((delegate* unmanaged<nint, nint, uint, int>)Slot(manager, 7))(manager, device, token), "IMFDXGIDeviceManager::ResetDevice");
                    Check(MFStartup(0x0002_0070, 1), "MFStartup"); // for as long as the manager lives
                    (_sharedDevice, _sharedManager) = (device, manager);
                    (device, manager) = (0, 0);
                }
                finally
                {
                    Release(ref context);
                    Release(ref manager);
                    Release(ref device);
                }
            }

            ((delegate* unmanaged<nint, uint>)Slot(_sharedDevice, 1))(_sharedDevice);
            ((delegate* unmanaged<nint, uint>)Slot(_sharedManager, 1))(_sharedManager);
            return (_sharedDevice, _sharedManager);
        }
    }

    private static class Guids
    {
        public static readonly Guid H264Decoder = new("62CE7E72-4C71-4D20-B15D-452831A87D9D");
        public static readonly Guid Transform = new("bf94c121-5b05-4e6f-8000-ba598961414d");
        public static readonly Guid Buffer2D2 = new("33ae5ea6-4316-436f-8ddd-d73d22f829ec");
        public static readonly Guid DxgiBuffer = new("e7174cfa-1c9e-48b1-8866-626226bfc258");
        public static readonly Guid Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
        public static readonly Guid Multithread = new("9b7e4e00-342c-4106-a19f-4f2704f689f0");
        public static readonly Guid VideoDevice = new("10ec4d5b-975a-4689-b9e4-d0aac30fe333");
        public static readonly Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        public static readonly Guid Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        public static readonly Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
        public static readonly Guid InterlaceMode = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
        public static readonly Guid DisplayAperture = new("d7388766-18fe-48c6-a177-ee894867c8c4");
        public static readonly Guid DefaultStride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
        public static readonly Guid Video = new("73646976-0000-0010-8000-00aa00389b71");
        public static readonly Guid H264 = new("34363248-0000-0010-8000-00aa00389b71"); // FCC 'H264'
        public static readonly Guid Nv12 = new("3231564e-0000-0010-8000-00aa00389b71"); // FCC 'NV12'
        public static readonly Guid Interlaced = new("b1d5830a-deb8-40e3-90fa-389943716461");
        public static readonly Guid BottomFieldFirst = new("941ce0a3-6ae3-4dda-9a08-a64298340617");
        public static readonly Guid Discontinuity = new("9cdf01d9-a0f0-43ba-b077-eaa06cbd728a");
        public static readonly Guid D3D11Aware = new("206b4fc8-fcf9-4c51-afe3-9764369e33a0");
        public static readonly Guid H264Profile = new("1b81be68-a0c7-11d3-b984-00c04f2e73c5"); // D3D11_DECODER_PROFILE_H264_VLD_NOFGT
    }

    private const int NeedMoreInput = unchecked((int)0xC00D6D72);
    private const int StreamChange = unchecked((int)0xC00D6D61);
    private const int NotAccepting = unchecked((int)0xC00D36B5);
    private const int NoMoreTypes = unchecked((int)0xC00D36B9);
    private const int OutOfMemory = unchecked((int)0x8007000E);
    private const int DxgiOutOfMemory = unchecked((int)0x8876017C); // D3DERR_OUTOFVIDEOMEMORY

    // IMFTransform::ProcessMessage.
    private const uint CommandFlush = 0;
    private const uint CommandDrain = 1;
    private const uint SetD3DManager = 2;
    private const uint BeginStreaming = 0x1000_0000;
    private const uint EndOfStream = 0x1000_0002;
    private const uint StartOfStream = 0x1000_0003;

    [StructLayout(LayoutKind.Sequential)]
    private struct OutputStreamInfo
    {
        public uint Flags;
        public uint Size;
        public uint Alignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OutputDataBuffer
    {
        public uint StreamId;
        public nint Sample;
        public uint Status;
        public nint Events;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoDecoderDescription
    {
        public Guid Profile;
        public uint Width;
        public uint Height;
        public uint Format;
    }

    [LibraryImport("mfplat.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int MFStartup(uint version, uint flags);

    [LibraryImport("mfplat.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int MFShutdown();

    [LibraryImport("mfplat.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int MFCreateMediaType(out nint type);

    [LibraryImport("mfplat.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int MFCreateSample(out nint sample);

    [LibraryImport("mfplat.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int MFCreateAlignedMemoryBuffer(uint size, uint alignmentMask, out nint buffer);

    [LibraryImport("mfplat.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int MFCreateDXGIDeviceManager(out uint token, out nint manager);

    [LibraryImport("ole32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CoInitializeEx(nint reserved, uint model);

    [LibraryImport("ole32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint instance);

    [LibraryImport("d3d11.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int D3D11CreateDevice(
        nint adapter, int driverType, nint software, uint flags, nint featureLevels, uint featureLevelCount, uint sdkVersion,
        out nint device, out int featureLevel, out nint context);

    private static void Check(int result, string call)
    {
        if (result < 0)
        {
            throw new MfException($"{call} failed (0x{result:X8})", result is OutOfMemory or DxgiOutOfMemory);
        }
    }

    private static void* Slot(nint self, int index) => (*(void***)self)[index];

    private static void Release(ref nint self)
    {
        if (self != 0)
        {
            ((delegate* unmanaged<nint, uint>)Slot(self, 2))(self);
            self = 0;
        }
    }

    private static int Query(nint self, in Guid iid, out nint other)
    {
        fixed (Guid* id = &iid)
        fixed (nint* result = &other)
        {
            return ((delegate* unmanaged<nint, Guid*, nint*, int>)Slot(self, 0))(self, id, result);
        }
    }

    // IMFAttributes, which media types and samples extend.
    private static bool TryGetUInt32(nint self, in Guid key, out uint value)
    {
        fixed (Guid* k = &key)
        fixed (uint* v = &value)
        {
            return ((delegate* unmanaged<nint, Guid*, uint*, int>)Slot(self, 7))(self, k, v) >= 0;
        }
    }

    private static bool TryGetUInt64(nint self, in Guid key, out ulong value)
    {
        fixed (Guid* k = &key)
        fixed (ulong* v = &value)
        {
            return ((delegate* unmanaged<nint, Guid*, ulong*, int>)Slot(self, 8))(self, k, v) >= 0;
        }
    }

    private static void SetUInt32(nint self, in Guid key, uint value)
    {
        fixed (Guid* k = &key)
        {
            Check(((delegate* unmanaged<nint, Guid*, uint, int>)Slot(self, 21))(self, k, value), "IMFAttributes::SetUINT32");
        }
    }

    private static void SetUInt64(nint self, in Guid key, ulong value)
    {
        fixed (Guid* k = &key)
        {
            Check(((delegate* unmanaged<nint, Guid*, ulong, int>)Slot(self, 22))(self, k, value), "IMFAttributes::SetUINT64");
        }
    }

    private static void SetGuid(nint self, in Guid key, in Guid value)
    {
        fixed (Guid* k = &key)
        fixed (Guid* v = &value)
        {
            Check(((delegate* unmanaged<nint, Guid*, Guid*, int>)Slot(self, 24))(self, k, v), "IMFAttributes::SetGUID");
        }
    }

    private sealed class Device(MfApi api) : IMfDevice
    {
        private readonly MfApi _api = api;
        private bool _com;
        private bool _platform;
        private nint _transform;
        private nint _d3d;
        private nint _manager;
        private nint _spare; // an output sample of ours, when the transform does not bring its own
        private nint _held; // the sample of the picture last given
        private bool _heldIsOurs;
        private OutputStreamInfo _output;
        private bool _discontinuity;
        private MfPicture _format; // of the output type: sizes only
        private int _stride;
        private MfPicture _picture;

        public bool IsHardware => _manager != 0;

        public void Open(int width, int height, bool hardware)
        {
            Check(CoInitializeEx(0, 0 /* multithreaded */), "CoInitializeEx");
            _com = true;
            Check(MFStartup(0x0002_0070 /* MF_VERSION */, 1 /* MFSTARTUP_LITE */), "MFStartup");
            _platform = true;
            Check(CoCreateInstance(Guids.H264Decoder, 0, 1 /* in process */, Guids.Transform, out _transform), "creating the H.264 decoder");
            if (hardware)
            {
                try
                {
                    UseHardware();
                }
                catch (Exception e) when (e is MfException { OutOfMemory: false } or DllNotFoundException or EntryPointNotFoundException)
                {
                    DropHardware(); // decode in software
                }
            }

            SetInput(width, height);
            SetOutput();
            Message(BeginStreaming);
            Message(StartOfStream);
        }

        private void UseHardware()
        {
            nint attributes;
            Check(((delegate* unmanaged<nint, nint*, int>)Slot(_transform, 8))(_transform, &attributes), "IMFTransform::GetAttributes");
            bool aware = TryGetUInt32(attributes, Guids.D3D11Aware, out uint value) && value != 0;
            Release(ref attributes);
            if (!aware)
            {
                return;
            }

            (_d3d, _manager) = _api.GraphicsDevice();
            if (!DecodesInHardware(64, 64))
            {
                DropHardware();
                return;
            }

            Check(ProcessMessage(SetD3DManager, _manager), "giving the decoder the graphics device");
        }

        private void DropHardware()
        {
            if (_manager != 0)
            {
                ProcessMessage(SetD3DManager, 0);
            }

            Release(ref _manager);
            Release(ref _d3d);
        }

        public bool DecodesInHardware(int width, int height)
        {
            if (_d3d == 0 || Query(_d3d, Guids.VideoDevice, out nint video) < 0)
            {
                return false;
            }

            var description = new VideoDecoderDescription
            {
                Profile = Guids.H264Profile,
                Width = (uint)width,
                Height = (uint)height,
                Format = 103, // DXGI_FORMAT_NV12
            };
            uint count = 0;
            int result = ((delegate* unmanaged<nint, VideoDecoderDescription*, uint*, int>)Slot(video, 14))(video, &description, &count);
            Release(ref video);
            return result >= 0 && count > 0;
        }

        /// <summary>Whether the transform takes an input type of this size.</summary>
        public bool Accepts(int width, int height)
        {
            try
            {
                SetInput(width, height);
                SetOutput();
                return true;
            }
            catch (MfException)
            {
                return false;
            }
        }

        private void SetInput(int width, int height)
        {
            Check(MFCreateMediaType(out nint type), "MFCreateMediaType");
            try
            {
                SetGuid(type, Guids.MajorType, Guids.Video);
                SetGuid(type, Guids.Subtype, Guids.H264);
                SetUInt64(type, Guids.FrameSize, ((ulong)(uint)width << 32) | (uint)height);
                SetUInt32(type, Guids.InterlaceMode, 7); // mixed interlaced or progressive
                Check(((delegate* unmanaged<nint, uint, nint, uint, int>)Slot(_transform, 15))(_transform, 0, type, 0), "IMFTransform::SetInputType");
            }
            finally
            {
                Release(ref type);
            }
        }

        // Takes NV12 of what the transform offers, and reads what that means for the buffers.
        private void SetOutput()
        {
            for (uint index = 0; ; index++)
            {
                nint type;
                int result = ((delegate* unmanaged<nint, uint, uint, nint*, int>)Slot(_transform, 14))(_transform, 0, index, &type);
                if (result == NoMoreTypes || index > 64)
                {
                    throw new MfException("the decoder offers no NV12 output");
                }

                Check(result, "IMFTransform::GetOutputAvailableType");
                try
                {
                    Guid subtype;
                    Guid key = Guids.Subtype;
                    Check(((delegate* unmanaged<nint, Guid*, Guid*, int>)Slot(type, 10))(type, &key, &subtype), "IMFAttributes::GetGUID");
                    if (subtype != Guids.Nv12)
                    {
                        continue;
                    }

                    Check(((delegate* unmanaged<nint, uint, nint, uint, int>)Slot(_transform, 16))(_transform, 0, type, 0), "IMFTransform::SetOutputType");
                    ReadFormat(type);
                }
                finally
                {
                    Release(ref type);
                }

                OutputStreamInfo info;
                Check(((delegate* unmanaged<nint, uint, OutputStreamInfo*, int>)Slot(_transform, 7))(_transform, 0, &info), "IMFTransform::GetOutputStreamInfo");
                _output = info;
                Release(ref _spare);
                return;
            }
        }

        private void ReadFormat(nint type)
        {
            if (!TryGetUInt64(type, Guids.FrameSize, out ulong size))
            {
                throw new MfException("the decoder reports no picture size");
            }

            int width = (int)Math.Min(size >> 32, int.MaxValue);
            int height = (int)Math.Min(size & uint.MaxValue, int.MaxValue);
            if (width is <= 0 or > MaxFrame || height is <= 0 or > MaxFrame)
            {
                throw new MfException($"the decoder reports a picture of {width}x{height}");
            }

            // MFVideoArea: two MFOffsets (a fraction and a value, 16 bits each) and a SIZE.
            byte* area = stackalloc byte[16];
            uint length = 0;
            Guid key = Guids.DisplayAperture;
            bool cropped = ((delegate* unmanaged<nint, Guid*, byte*, uint, uint*, int>)Slot(type, 15))(type, &key, area, 16, &length) >= 0 && length == 16;
            _format = cropped
                ? new MfPicture(width, height, *(short*)(area + 2), *(short*)(area + 6), *(int*)(area + 8), *(int*)(area + 12), 0, false, false)
                : new MfPicture(width, height, 0, 0, width, height, 0, false, false);
            _stride = TryGetUInt32(type, Guids.DefaultStride, out uint stride) ? (int)stride : width;
        }

        private int ProcessMessage(uint message, nint parameter) =>
            ((delegate* unmanaged<nint, uint, nint, int>)Slot(_transform, 23))(_transform, message, parameter);

        private void Message(uint message) => Check(ProcessMessage(message, 0), "IMFTransform::ProcessMessage");

        public bool TryInput(ReadOnlySpan<byte> data, long time)
        {
            nint sample = 0;
            nint buffer = 0;
            try
            {
                Check(MFCreateSample(out sample), "MFCreateSample");
                Check(MFCreateAlignedMemoryBuffer((uint)data.Length, 0, out buffer), "MFCreateMemoryBuffer");
                byte* to;
                Check(((delegate* unmanaged<nint, byte**, uint*, uint*, int>)Slot(buffer, 3))(buffer, &to, null, null), "IMFMediaBuffer::Lock");
                data.CopyTo(new Span<byte>(to, data.Length));
                Check(((delegate* unmanaged<nint, int>)Slot(buffer, 4))(buffer), "IMFMediaBuffer::Unlock");
                Check(((delegate* unmanaged<nint, uint, int>)Slot(buffer, 6))(buffer, (uint)data.Length), "IMFMediaBuffer::SetCurrentLength");
                Check(((delegate* unmanaged<nint, nint, int>)Slot(sample, 42))(sample, buffer), "IMFSample::AddBuffer");
                Check(((delegate* unmanaged<nint, long, int>)Slot(sample, 36))(sample, time), "IMFSample::SetSampleTime");
                if (_discontinuity)
                {
                    SetUInt32(sample, Guids.Discontinuity, 1);
                }

                int result = ((delegate* unmanaged<nint, uint, nint, uint, int>)Slot(_transform, 24))(_transform, 0, sample, 0);
                if (result == NotAccepting)
                {
                    return false;
                }

                CheckDecode(result, "IMFTransform::ProcessInput");
                _discontinuity = false;
                return true;
            }
            finally
            {
                Release(ref buffer);
                Release(ref sample);
            }
        }

        public bool TryOutput(out MfPicture picture)
        {
            Let();
            picture = default;
            for (int changes = 0; changes < 8; changes++)
            {
                // MFT_OUTPUT_STREAM_PROVIDES_SAMPLES: the textures of the graphics hardware.
                bool provided = (_output.Flags & 0x100) != 0;
                var data = new OutputDataBuffer();
                if (!provided)
                {
                    data.Sample = Spare();
                }

                uint status;
                int result = ((delegate* unmanaged<nint, uint, uint, OutputDataBuffer*, uint*, int>)Slot(_transform, 25))(_transform, 0, 1, &data, &status);
                Release(ref data.Events);
                if (result < 0)
                {
                    if (provided)
                    {
                        Release(ref data.Sample);
                    }

                    if (result == NeedMoreInput)
                    {
                        CheckDevice();
                        return false;
                    }

                    if (result == StreamChange)
                    {
                        SetOutput();
                        continue;
                    }

                    CheckDecode(result, "IMFTransform::ProcessOutput");
                }

                if (data.Sample == 0)
                {
                    throw new MfException("the decoder gave no picture");
                }

                _held = data.Sample;
                _heldIsOurs = !provided;
                if (!provided)
                {
                    _spare = 0;
                }

                long time;
                Check(((delegate* unmanaged<nint, long*, int>)Slot(_held, 35))(_held, &time), "IMFSample::GetSampleTime");
                bool interlaced = TryGetUInt32(_held, Guids.Interlaced, out uint i) && i != 0;
                bool bottom = TryGetUInt32(_held, Guids.BottomFieldFirst, out uint b) && b != 0;
                picture = _picture = _format with { Time = time, Interlaced = interlaced, BottomFieldFirst = bottom };
                CheckDevice();
                return true;
            }

            throw new MfException("the decoder goes on changing its output");
        }

        public void Copy(Span<byte> luma, int lumaStride, Span<byte> chroma, int chromaStride)
        {
            MfPicture p = _picture;
            if (_held == 0 || p.Left < 0 || p.Top < 0 || p.Width <= 0 || p.Height <= 0 || p.Width > p.FrameWidth - p.Left
                || p.Height > p.FrameHeight - p.Top || ((p.Left | p.Top | p.Width | p.Height) & 1) != 0)
            {
                throw new MfException("the decoder's picture does not fit");
            }

            nint buffer = 0;
            nint flat = 0;
            try
            {
                Check(((delegate* unmanaged<nint, uint, nint*, int>)Slot(_held, 40))(_held, 0, &buffer), "IMFSample::GetBufferByIndex");
                if (Query(buffer, Guids.Buffer2D2, out flat) >= 0)
                {
                    byte* first;
                    byte* start;
                    int pitch;
                    uint length;
                    Check(
                        ((delegate* unmanaged<nint, int, byte**, int*, byte**, uint*, int>)Slot(flat, 10))(flat, 1 /* read */, &first, &pitch, &start, &length),
                        "IMF2DBuffer2::Lock2DSize");
                    try
                    {
                        int rows = TextureHeight(buffer) ?? p.FrameHeight;
                        CopyPlanes(p, first, pitch, rows, start + length - first, luma, lumaStride, chroma, chromaStride);
                    }
                    finally
                    {
                        ((delegate* unmanaged<nint, int>)Slot(flat, 4))(flat);
                    }
                }
                else
                {
                    byte* first;
                    uint length;
                    Check(((delegate* unmanaged<nint, byte**, uint*, uint*, int>)Slot(buffer, 3))(buffer, &first, null, &length), "IMFMediaBuffer::Lock");
                    try
                    {
                        CopyPlanes(p, first, _stride, p.FrameHeight, length, luma, lumaStride, chroma, chromaStride);
                    }
                    finally
                    {
                        ((delegate* unmanaged<nint, int>)Slot(buffer, 4))(buffer);
                    }
                }

                CheckDevice();
            }
            finally
            {
                Release(ref flat);
                Release(ref buffer);
            }
        }

        // NV12: the luma rows, then from row `rows` the interleaved chroma rows, all `pitch` apart.
        private static void CopyPlanes(
            in MfPicture p, byte* first, int pitch, int rows, long length, Span<byte> luma, int lumaStride, Span<byte> chroma, int chromaStride)
        {
            if (pitch < p.Left + p.Width || rows < p.Top + p.Height
                || (long)pitch * (rows + ((p.Top + p.Height) / 2) - 1) + p.Left + p.Width > length)
            {
                throw new MfException($"the decoder's buffer is too small for its picture ({length} bytes, pitch {pitch})");
            }

            for (int y = 0; y < p.Height; y++)
            {
                new ReadOnlySpan<byte>(first + ((long)pitch * (p.Top + y)) + p.Left, p.Width).CopyTo(luma[(y * lumaStride)..]);
            }

            for (int y = 0; y < p.Height / 2; y++)
            {
                new ReadOnlySpan<byte>(first + ((long)pitch * (rows + (p.Top / 2) + y)) + p.Left, p.Width).CopyTo(chroma[(y * chromaStride)..]);
            }
        }

        // A texture may be taller than the picture, and its chroma begins after its own height.
        private static int? TextureHeight(nint buffer)
        {
            if (Query(buffer, Guids.DxgiBuffer, out nint dxgi) < 0)
            {
                return null;
            }

            nint texture = 0;
            try
            {
                Guid iid = Guids.Texture2D;
                Check(((delegate* unmanaged<nint, Guid*, nint*, int>)Slot(dxgi, 3))(dxgi, &iid, &texture), "IMFDXGIBuffer::GetResource");
                uint* description = stackalloc uint[11]; // D3D11_TEXTURE2D_DESC
                ((delegate* unmanaged<nint, uint*, void>)Slot(texture, 10))(texture, description);
                return (int)Math.Min(description[1], MaxFrame);
            }
            finally
            {
                Release(ref texture);
                Release(ref dxgi);
            }
        }

        public void Drain()
        {
            Message(EndOfStream);
            Message(CommandDrain);
        }

        public void Flush()
        {
            Let();
            Message(CommandFlush);
            Message(StartOfStream);
            _discontinuity = true;
        }

        private nint Spare()
        {
            if (_spare != 0)
            {
                // The decoder writes only into a buffer that says it is empty.
                nint used;
                Check(((delegate* unmanaged<nint, uint, nint*, int>)Slot(_spare, 40))(_spare, 0, &used), "IMFSample::GetBufferByIndex");
                Check(((delegate* unmanaged<nint, uint, int>)Slot(used, 6))(used, 0), "IMFMediaBuffer::SetCurrentLength");
                Release(ref used);
                return _spare;
            }

            if (_output.Size is 0 or > MaxFrame * MaxFrame * 2u)
            {
                throw new MfException($"the decoder asks for a picture buffer of {_output.Size} bytes");
            }

            nint sample = 0;
            nint buffer = 0;
            try
            {
                Check(MFCreateSample(out sample), "MFCreateSample");
                Check(MFCreateAlignedMemoryBuffer(_output.Size, _output.Alignment > 1 ? _output.Alignment - 1 : 0, out buffer), "MFCreateMemoryBuffer");
                Check(((delegate* unmanaged<nint, nint, int>)Slot(sample, 42))(sample, buffer), "IMFSample::AddBuffer");
                _spare = sample;
                sample = 0;
                return _spare;
            }
            finally
            {
                Release(ref buffer);
                Release(ref sample);
            }
        }

        // Lets go of the picture held. A sample of our own is used again.
        private void Let()
        {
            if (_held == 0)
            {
                return;
            }

            if (_heldIsOurs && _spare == 0)
            {
                ((delegate* unmanaged<nint, int>)Slot(_held, 20))(_held); // IMFAttributes::DeleteAllItems
                _spare = _held;
                _held = 0;
            }
            else
            {
                Release(ref _held);
            }
        }

        private void CheckDecode(int result, string call)
        {
            CheckDevice();
            Check(result, call);
        }

        // A lost device can go on returning success, with pictures that hold nothing.
        private void CheckDevice()
        {
            if (_d3d != 0)
            {
                int reason = ((delegate* unmanaged<nint, int>)Slot(_d3d, 39))(_d3d);
                if (reason < 0)
                {
                    throw new MfException($"the graphics device was lost (0x{reason:X8})");
                }
            }
        }

        public void Dispose()
        {
            Release(ref _held);
            Release(ref _spare);
            if (_transform != 0)
            {
                DropHardware();
                Release(ref _transform);
            }

            Release(ref _manager);
            Release(ref _d3d);
            if (_platform)
            {
                _platform = false;
                _ = MFShutdown();
            }

            if (_com)
            {
                _com = false;
                CoUninitialize();
            }
        }
    }
}
