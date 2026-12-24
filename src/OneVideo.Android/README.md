# RecursiveAI.OneVideo.Android

VP9 and AV1 decoding for OneVideo with Android's hardware decoders, through the NDK's media library (API level 28 or later). Plain `net10.0`: no Android workload is needed.

Register it after the managed decoders, so that it is preferred, and give it the same ones to fall back on:

```csharp
registry.Register(new Vp9DecoderFactory());
registry.Register(new Av1DecoderFactory());
registry.Register(new AndroidVideoDecoderFactory(new Vp9DecoderFactory(), new Av1DecoderFactory()));
```

## Which decoder is in use

`Log` is told, for each decoder, which codec was opened, the layout of its first picture, and why and how the managed decoder took over:

```csharp
new AndroidVideoDecoderFactory(new Vp9DecoderFactory(), new Av1DecoderFactory())
{
    Log = message => Android.Util.Log.Info("OneVideo", message),
}
```

## What runs where

- The factory claims VP9 (profiles 0 and 2) and AV1 (Main profile), 4:2:0, 8 and 10 bits, only where the device's preferred decoder is not one of Android's software decoders (`c2.android.*`, `OMX.google.*`). Elsewhere, and on other systems, the managed decoders are used. `UseSoftwareCodecs` overrides this for testing.
- A stream the device turns out not to decode (another chroma layout or bit depth, a codec that will not start or fails before its first frame) goes to the managed decoder from its first packet.
- The compressed packets since the last keyframe are kept, at most 32 MiB (about 50 s at 5 Mbit/s) or 36,000 packets per decoder. When a codec fails (reclaimed by the system, crashed, stalled), the managed decoder decodes them again and leaves out the frames already given: none is lost or given twice. Playback goes on with sound while the picture catches up. Beyond the bound, decoding goes on at the next keyframe.
- A codec is given up as stalled after 1.5 s without progress once it has given a frame (`StallTimeout`), and after 3 s before that or in a call that does not return (`CodecTimeout`). `Flush` tries the codec again, up to three failures. A call that never returns retires hardware decoding for that factory.
- With no fallback decoder registered, such a stream ends in `UnsupportedVideoException`.

Frames are copied from the codec's buffers into ordinary planar `VideoFrame`s. Decoding straight to a `Surface` is not supported.

H.264 is not offered.
