<p align="center">
  <img src="apps/windows/src/SubtitleAdder/Assets/AppIcon.png" width="64" height="64" alt="Subtitle Adder icon">
</p>

<h1 align="center">Subtitle Adder</h1>

<p align="center">
  Adds subtitles to video automatically, entirely on your own computer.<br>
  Native apps for macOS (SwiftUI) and Windows (WinUI 3) around one shared Python engine.
</p>

<p align="center"><a href="#türkçe">Türkçe</a></p>

## What it does

- **Transcribes speech** with word timestamps, using Whisper, NVIDIA Parakeet or Canary, or GigaAM.
- **Makes readable subtitles**: cuts at sentence ends and pauses, and splits long sentences at a natural point.
- **Tells speakers apart** (optional): a subtitle never mixes two speakers, and SRT and VTT mark a change with a dash.
- **Translates** between Turkish, English, Portuguese, Spanish, Russian, German, French, Japanese and Chinese.
- **Uses what is already in the video**: reads its own text subtitles into the editor, shows its picture subtitles (PGS,
  VobSub, DVB, XSUB) over the picture, and lets you choose the audio track to hear and to transcribe.
- **Plays what the system player cannot**, from a temporary copy the engine makes.
- **Lets you edit** text and timing over the playing video, split and merge lines, undo, and translate selected lines
  again. Lines that could not be translated are marked for review.
- **Opens** SRT, VTT, ASS, SSA and JSON subtitles and **exports** SRT, VTT and JSON.
- **Works through playlists**, one video after another, and has a file explorer whose search looks in all
  folders below the open one.
- **Keeps local profiles** (optional, with a password) with watch progress, ratings and lists, encrypted on disk.
- Has a Turkish and an English user interface.

## What stays on your computer

Speech recognition, speaker separation and, by default, translation run locally. Audio and video are never uploaded.

The app uses the network only to download the models you choose and the runtimes they need (llama.cpp, and the CUDA
libraries on Windows with an NVIDIA GPU). If you set up an external translation server, on your own network or a cloud
API, the subtitle **text** is sent there. **Offline mode** in Settings blocks all of this except a server on your own
network.

## Install

Packages are on the [Releases page](https://github.com/vefacaglar/subtitle-adder/releases). The native apps described
here start with version 1.1.0; the 1.0.x releases are an earlier app written in Rust (branch `rust-final`).

| System | Package | First start |
|---|---|---|
| macOS 15 or later, Apple Silicon | `Subtitle-Adder-<version>-macos-arm64.dmg` (or `.zip`) | Drag the app to Applications. The release notes say whether that build is notarized and what to do if it is not. |
| Windows 10 version 2004 or later, x64 | `SubtitleAdder-<version>-win-x64.zip` | Extract it anywhere and run `Subtitle Adder\SubtitleAdder.exe`. It is not signed, so SmartScreen may warn: **More info**, then **Run anyway**. |

Models are not included. Each one is downloaded on first use to the Hugging Face cache (`~/.cache/huggingface`) and can
be deleted in Settings.

## Models

| Use | Models | Download | License |
|---|---|---|---|
| Speech, all languages | Whisper `base`, `small`, `medium`, `large-v3-turbo`, `large-v3` | 0.1 to 3 GB | MIT |
| Speech, 25 European languages (not Turkish) | Parakeet TDT 0.6B v3, Canary 1B v2 | 0.6 and 1 GB | CC-BY-4.0 |
| Speech, Russian | GigaAM v3 | 0.2 GB | MIT |
| Speakers | pyannote segmentation 3.0 with 3D-Speaker CAM++ | 29 MB | MIT and Apache-2.0 |
| Translation | MADLAD-400 3B (default) | 2.8 GB | Apache-2.0 |
| Translation | Qwen 3.5 4B and 9B, Gemma 4 E4B and 12B | 2.6 to 6.8 GB | Apache-2.0 |
| Translation | NLLB-200 1.3B | 1.3 GB | CC-BY-NC-4.0, **no commercial use** |

## Build

You need [uv](https://docs.astral.sh/uv/) for the engine, Swift 6 for the macOS app, and the .NET 11 SDK and PowerShell 7
for the Windows app.

```bash
cd engine && uv sync && uv run pytest                       # engine
cd apps/macos && swift build && swift test                  # macOS app
cd apps/macos && swift run SubtitleAdderApp                 # run it from source
dotnet build apps/windows/SubtitleAdder.slnx                # Windows app
```

Packages with the engine inside, written to `build/`:

```bash
MAKE_DMG=1 scripts/package-macos.sh                         # Subtitle Adder.app and .dmg
pwsh scripts/package-windows.ps1 -Zip                       # Subtitle Adder\ and .zip
```

The macOS package is ad-hoc signed unless `SIGN_IDENTITY` is set; both scripts list their options at the top.

The engine is a command-line tool too:

```bash
cd engine && uv run subtitle-engine transcribe video.mp4 --model small --language tr --format srt vtt
```

[CLAUDE.md](CLAUDE.md) describes the architecture and the protocol between the apps and the engine.

### Release

`VERSION` is the only place with the version; `scripts/bump-version.sh` (or `.ps1`) raises it. The *Release* workflow is
started by hand or by pushing a `v*` tag that matches the file. It builds both packages into a **draft** release, which
someone then checks and publishes on GitHub.

## License

[MIT](LICENSE). The models have their own licenses (above). The packages also contain third-party libraries under
theirs, among them an FFmpeg build with x264 and x265, which are GPL.

---

## Türkçe

Subtitle Adder videolara otomatik altyazı ekler ve bunu tamamen kendi bilgisayarınızda yapar. macOS ve Windows için
yerel uygulamaları vardır; arayüz Türkçe ve İngilizcedir.

- **Ne yapar:** konuşmayı yazıya döker, okunaklı altyazılara böler, isterseniz konuşmacıları ayırır ve dokuz dil
  arasında çeviri yapar. Altyazıyı video üzerinde düzenleyip SRT, VTT veya JSON olarak kaydedebilirsiniz.
- **Videonun içindekiler:** kendi altyazılarını düzenleyiciye alır, resim altyazılarını görüntünün üzerinde gösterir; hangi
  ses parçasının dinleneceğini ve yazıya döküleceğini seçebilirsiniz.
- **Gizlilik:** ses ve video hiçbir yere gönderilmez. İnternet yalnızca seçtiğiniz modelleri ve gereken bileşenleri
  indirmek için kullanılır. Harici bir çeviri sunucusu ayarlarsanız altyazı **metni** o sunucuya gider.
- **Kurulum:** paketler [Releases sayfasındadır](https://github.com/vefacaglar/subtitle-adder/releases); bu uygulamalar
  1.1.0 sürümüyle başlar. macOS'ta (15 veya üstü, Apple Silicon) `.dmg` dosyasını açıp uygulamayı Applications klasörüne
  sürükleyin. Windows'ta (10 sürüm 2004 veya üstü, x64) `.zip` dosyasını bir klasöre çıkarıp
  `Subtitle Adder\SubtitleAdder.exe` dosyasını çalıştırın; SmartScreen uyarırsa **Ek bilgi**, ardından **Yine de
  çalıştır** deyin.
- **Türkçe konuşma** için Whisper modellerinden birini seçin; Parakeet, Canary ve GigaAM Türkçe desteklemez.
- **Lisans:** MIT. Modellerin lisansları ayrıdır; NLLB çeviri modeli ticari amaçla kullanılamaz.
