# OneVideo on an Android phone

`AndroidPlay` is a test player: it plays a file with `MediaPlayer`, draws the frames into a `SurfaceView` and writes what it
sees to logcat. It runs on CoreCLR, precompiled with ReadyToRun and fully trimmed.

```
dotnet build tools/AndroidPlay -c Release                # needs the android workload, an Android SDK and a JDK
ANDROID_HOME=<sdk> tools/AndroidPlay/run.sh <apk> <media directory> <output directory> [scenario...]
```

The media directory holds `vp9-opus-720.webm`, `vp9-opus-1080.webm`, `av1-aac-720.mp4`, `av1-aac-1080.mp4` and
`av1-aac-720-frag.mp4` (fragmented), each about 10 seconds long.

## What an app has to do

**Packages.** `RecursiveAI.OneVideo.Av1`, `RecursiveAI.OneVideo`, `RecursiveAI.OneVideo.Playback` (and
`RecursiveAI.OneVideo.H264` for H.264), with OneMedia and, on arm64, **OneAudio and OneAudio.Devices 1.11.2 or later**:
with 1.11.1 and earlier, a program run by CoreCLR ends at the first sound.

**Drive the player from one thread.** Call `Update` once per displayed frame (`Choreographer`), take the picture with
`TryGetFrame`, convert it with `VideoColorConverter` (RGBA matches an `ARGB_8888` bitmap) and draw it.

**Background.** In `onStop`, call `Pause()`; the sound stops at once and the audio stream is stopped, so it costs no power.
Remember whether it was playing, and call `Play()` in `onStart`.

**Audio focus** is the app's: the library never asks for it. Request focus (usage media) before `Play()`. Pause on
`AUDIOFOCUS_LOSS`; pause and remember on `AUDIOFOCUS_LOSS_TRANSIENT`, and play again on `AUDIOFOCUS_GAIN`.

**Headphones pulled out.** Receive `ACTION_AUDIO_BECOMING_NOISY` and pause; otherwise playback moves to the speaker.

**A lost or changed audio device** needs nothing from the app: the stream is opened again and playback goes on. The player
raises no event for it.

**Volume keys.** Set `VolumeControlStream` to the music stream.

**Screen.** Keep it on while a video plays (`FLAG_KEEP_SCREEN_ON`), and clear that when paused.
