# OneVideo

Under development. Nothing is published yet, and the API can still change.

Video decoding and playback for .NET 10 in managed C#, with no native binaries.

- **Decoders:** H.264, VP8, VP9 and AV1.
- **Player:** plays files and streams with sound in step, and seeks to the exact frame.
- **Media Source:** buffers for adaptive streaming, after the W3C specification.

`RecursiveAI.OneVideo.Av1` is the AV1 decoder on its own (Main and High profiles: 8 and 10-bit, 4:2:0, 4:4:4 and monochrome), for .NET 10 and .NET 8, with no other dependency. `RecursiveAI.OneVideo` builds on it.

## Build

With the .NET 10 SDK:

```
dotnet build OneVideo.slnx -c Release
```

The conformance streams the tests can use are not in this repository. `tools/fetch-corpus.py` downloads them from their publishers.

## Android

What an app has to do to play on a phone, and a test player, are in [tools/AndroidPlay](tools/AndroidPlay/README.md).

## License

Licensed under MIT or Apache-2.0, at your option. See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for the parts with other notices.
