# RecursiveAI.OneVideo.MacOS

H.264 for OneVideo on macOS, decoded by the system's own decoder (VideoToolbox): on the media engine where it can, otherwise
in the system's software. The package holds no decoder and ships no native code. It is **off unless the host turns it on**,
and nothing of the system is loaded until then. On other systems it loads and reports "not supported".

```csharp
var system = new MacOSVideoDecoderFactory { H264 = true, Log = log };
registry.Register(system);
_ = system.Prepare(); // look at the system in the background, early
```

Whether to turn it on is the host's decision: H.264 is covered by patents.

## What it takes

- Constrained Baseline, Main and High profile, 8-bit 4:2:0, progressive and interlaced, up to 8192x8192 (within
  `VideoDecoderOptions`' limits) and level 6.2.
- `avc1` and `avc3` in MP4 and Media Source, and Annex B.
- Not High 10, 4:2:2, 4:4:4 or monochrome. The media engine accepts High 10 and the wider chroma layouts but would hand
  them back converted, and the system's software decoder refuses them.
- Not flexible macroblock ordering (FMO), which the system does not decode. It ends in `UnsupportedVideoException`.

Where the switch is off or the system is not macOS, `Supports` says no and `Create` throws `UnsupportedVideoException`, as
if the package were not there. `IsPowerEfficient` is true only for sizes the media engine takes.

## Exactness

Progressive 8-bit 4:2:0 streams of the ITU-T conformance suite that are in the profiles above, FMO aside, decode to the
published frames. Interlaced streams are decoded by the system's software, and not always exactly: the conformance stream
MR9_BT_B comes out different, as does the chroma of some frames of an interlaced stream made with x264. All other
interlaced conformance streams in these profiles match.

## Behaviour

- **`Supports` is quick.** The system is looked at once. Until that is done, `Supports` waits 40 ms at most and then says
  no; it gives the right answer afterwards. Call `Prepare()` at startup, and await it if the first question must be right.
- **Pictures** are in main memory (planar 4:2:0), in presentation order with their packets' timestamps. The system gives
  them in decoding order, so the decoder holds them until their turn (ITU-T H.264, section C.4): as many as the stream says
  it reorders, and where it does not say, as many as its level allows, which is up to 16. `Drain` gives the rest. An
  interlaced frame holds both fields, and `FieldOrder` says which comes first; nothing is deinterlaced.
- **Many videos.** Each decoder holds its own system decoder from its first keyframe until it is disposed.
- **Seeking** keeps the system's decoder. For an exact seek the pictures before the wanted time are decoded but not copied.
- **A lost decoder** (the system's video service restarted) is replaced: a new one is given the packets since the last
  keyframe, and the pictures already given are left out. Where the system has none to give the error is
  `VideoDecoderBusyException` (dispose a paused player's decoder and try again).
- **A call that does not return** within `CodecTimeout` (3 s) ends in `UnsupportedVideoException`, and H.264 is reported as
  unsupported while the call is still out.
- **Damaged data.** A picture the system refuses is left out and those after it are marked `IsCorrupt`; a refused keyframe is
  a `VideoDataException`. Sizes are checked before they reach the system, and what comes back is checked before it is read.
  A fault inside the system's decoder itself cannot be caught by the program that uses it.

## Speed

Indicative, High profile with B-frames at 30 frames a second, on an Apple M2 (macOS 27.0, three cores, a machine shared with
other work), medians of 10 openings and 30 seeks. Decoding is flat out, with the copy to main memory.

| Decoder | Clip | Open to first picture | Seek to first picture | Decoding |
|---|---|---:|---:|---:|
| Media engine | 1280x720 | 9 ms | 2.5 ms | 1,300 frames/s |
| | 1920x1080 | 15 ms | 5 ms | 700 frames/s |
| System's software | 1920x1080 | 19 ms | 15 ms | 200 frames/s |
