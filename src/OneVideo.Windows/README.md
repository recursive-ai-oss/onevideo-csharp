# RecursiveAI.OneVideo.Windows

H.264 for OneVideo on Windows, decoded by the system's own decoder (Media Foundation): on the graphics card through
Direct3D 11 where it can, otherwise in the system's software. The package holds no decoder and ships no native code. It is
**off unless the host turns it on**, and nothing of the system is loaded until then. On other systems it loads and reports
"not supported".

```csharp
var system = new WindowsVideoDecoderFactory { H264 = true, Log = log };
registry.Register(system);
_ = system.Prepare(); // look at the system in the background, early
```

Whether to turn it on is the host's decision: H.264 is covered by patents.

## What it takes

- Constrained Baseline, Main and High profile, 8-bit 4:2:0, progressive and interlaced, 48x48 to 4096x2304, up to level
  5.1. Not monochrome, 10-bit, 4:2:2 or 4:4:4.
- `avc1` and `avc3` in MP4 and Media Source, and Annex B.
- Not streams cropped at the left or top edge, which encoders for the web do not make: the system's software decoder gives
  wrong pictures for them, so they end in `UnsupportedVideoException`.

Where Windows comes without the media features (some N editions) or the switch is off, `Supports` says no and `Create`
throws `UnsupportedVideoException`, as if the package were not there. `IsPowerEfficient` is true only where the graphics
card decodes the size.

## Behaviour

- **`Supports` is quick.** The system is looked at once. Until that is done, `Supports` waits 40 ms at most and then says
  no; it gives the right answer afterwards. Call `Prepare()` at startup, and await it if the first question must be right.
- **Pictures** are in main memory (planar 4:2:0), in presentation order with their packets' timestamps. An interlaced frame
  holds both fields, and `FieldOrder` says which comes first; nothing is deinterlaced.
- **Many videos.** Each decoder holds its own system decoder from its first keyframe until it is disposed. All share one
  Direct3D device, which is kept while the process runs. In software that is about 60 MB and several threads for 1280x720, so dispose the decoders of players that are
  gone.
- **Seeking** keeps the decoder. For an exact seek the pictures before the wanted time are decoded but not copied.
- **A lost graphics device** (standby, driver update, remote session) is replaced: a new decoder is given the packets since
  the last keyframe, and the pictures already given are left out. A card that goes on failing, or has nothing to give,
  leaves the stream to the software decoder. Where that fails too the error is `VideoDecoderBusyException` (no memory:
  dispose a paused player's decoder and try again) or `VideoDataException`.
- **A call that does not return** within `CodecTimeout` (3 s) ends in `UnsupportedVideoException`, and H.264 is reported as
  unsupported while the call is still out.
- **Damaged data.** Sizes and formats are checked before they reach the system, and what comes back is checked before it
  is read. A fault inside the system's decoder itself cannot be caught by the program that uses it.

## Speed

Indicative, High profile with B-frames at 30 frames a second, medians of 10 openings and 30 seeks. Decoding is flat out,
with the copy to main memory.

| Machine, decoder | Clip | Open to first picture | Seek to first picture | Decoding |
|---|---|---:|---:|---:|
| Intel Iris Xe laptop, graphics card | 1280x720 | 85 ms | 15 ms | 120 frames/s |
| | 1920x1080 | 105 ms | 25 ms | 120 frames/s |
| Virtual machine, 4 cores, software (Windows build 26300) | 1280x720 | 65 ms | 55 ms | 200 frames/s |
| | 1920x1080 | 80 ms | 90 ms | 150 frames/s |
