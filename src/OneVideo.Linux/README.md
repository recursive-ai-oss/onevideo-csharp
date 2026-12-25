# RecursiveAI.OneVideo.Linux

H.264 for OneVideo on Linux, decoded by the system's own decoder: the video engine of an NVIDIA graphics card (NVDEC),
reached through the libraries the installed NVIDIA driver brings (`libnvcuvid.so.1`, `libcuda.so.1`). The package holds no
decoder and ships no native code. It is **off unless the host turns it on**, and nothing is loaded until then.

```csharp
var nvdec = new LinuxVideoDecoderFactory { H264 = true, Log = log };
registry.Register(nvdec);
_ = nvdec.Prepare(); // look at the driver in the background, early
```

Whether to turn it on is the host's decision. H.264 is covered by patents, and NVIDIA's driver licence puts obligations on
developers whose products use the driver; read it before shipping.

## What it takes

- 64-bit desktop Linux with an NVIDIA card and NVIDIA's own driver with its decoding library (not nouveau). Cards of other
  makers report "not supported".
- Constrained Baseline, Main and High profile, 8-bit 4:2:0, progressive and interlaced, up to what the card reports
  (4096x4096 on a GeForce RTX 4070) and level 5.2. Not monochrome, 10-bit, 4:2:2 or 4:4:4.
- `avc1` and `avc3` in MP4 and Media Source, and Annex B.

Where the driver or card is missing, or the switch is off, `Supports` says no and `Create` throws
`UnsupportedVideoException`, as if the package were not there. There is no software fallback.

## Behaviour

- **`Supports` is quick.** The driver is looked at once. Until that is done, `Supports` waits 40 ms at most and then says
  no; it gives the right answer afterwards. Call `Prepare()` at startup, and await it if the first question must be right.
- **Pictures** are in main memory (planar 4:2:0), in presentation order with their packets' timestamps. An interlaced frame
  holds both fields, and `FieldOrder` says which comes first; nothing is deinterlaced.
- **Many videos.** Each decoder holds its own decoder on the card from its first keyframe until it is disposed. When the
  card has none to give or no memory left, `VideoDecoderBusyException` is thrown: dispose a paused player's and try again.
  A player reports it as the `Exception` of its `MediaError`.
- **Seeking** keeps the decoder. For an exact seek the pictures before the wanted time are decoded but not copied.
- **A lost device** (after standby, say) is replaced: a new decoder is given the packets since the last keyframe, and the
  pictures already given are left out. A driver that goes on failing ends in `VideoDataException`.
- **A call that does not return** within `CodecTimeout` (3 s) ends in `UnsupportedVideoException`, and H.264 is reported as
  unsupported while the call is still out.
- **Damaged data.** Sizes and formats are checked before they reach the driver. A fault inside the driver itself cannot be
  caught by the program that uses it.

## Costs

Indicative: one run on an AMD Ryzen 9 7950X3D with a GeForce RTX 4070 (driver 595.99.02), the machine busy with other work.

| | 1280x720 | 1920x1080 |
|---|---:|---:|
| Opening a decoder, to its first picture (median of 10) | 110 ms | 117 ms |
| Seek on an open decoder, to the keyframe's picture (median of 30) | 2 ms | 4 ms |
| Decoding with the copy to main memory | 1300 frames/s | 660 frames/s |

An exact seek further past a keyframe also decodes the pictures in between, at about the last row's rate. Each open
1280x720 decoder took about 35 MB of graphics memory; closing it gave the memory back.
