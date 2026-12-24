# RecursiveAI.OneVideo.Android

VP9 and AV1 decoding for OneVideo with Android's hardware decoders, through the NDK's media library (API level 28 or later). Plain `net10.0`: no Android workload is needed.

Register it after the managed decoders, so that it is preferred, and give it the same ones to fall back on:

```csharp
registry.Register(new Vp9DecoderFactory());
registry.Register(new Av1DecoderFactory());
registry.Register(new AndroidVideoDecoderFactory(new Vp9DecoderFactory(), new Av1DecoderFactory()));
```

## What runs where

- The factory claims VP9 (profiles 0 and 2) and AV1 (Main profile), 4:2:0, 8 and 10 bits, only where the device's preferred decoder is not one of Android's software decoders (`c2.android.*`, `OMX.google.*`). Elsewhere, and on other systems, the managed decoders are used. `UseSoftwareCodecs` overrides this for testing.
- A stream the device turns out not to decode (another chroma layout or bit depth, a codec that will not start or fails before its first frame) goes to the managed decoder from its first packet.
- A codec that fails later (reclaimed by the system, crashed, or silent for `CodecTimeout`) loses the frames inside it, and decoding goes on in the managed decoder from the next keyframe. `Flush` tries the codec again, up to three failures. A call that never returns retires hardware decoding for that factory.
- With no fallback decoder registered, such a stream ends in `UnsupportedVideoException`.

Frames are copied from the codec's buffers into ordinary planar `VideoFrame`s. Decoding straight to a `Surface` is not supported.

H.264 is not offered.
