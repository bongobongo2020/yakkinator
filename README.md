# The Yakkinator 🤖

> A retro-futuristic Text-to-Speech studio powered by IndexTTS-2, Echo-TTS and Indic-Speak. Point it at a voice sample (or describe a brand-new voice), type your words, and let The Yakkinator do the talking.

---

## Yakkinator in Action 🎬

![Yakkinator in action](yakkinator-in-action.gif)

---

## Download 💾

**[Get TheYakkinator-v1.4.0-win-x64.zip](https://github.com/bongobongo2020/yakkinator/releases/download/v1.4.0/TheYakkinator-v1.4.0-win-x64.zip)**

---

## Quick Start ⚡

**One-click setup!** Extract the zip, double-click `Yakkinator.exe` and you're off to the races. Extra engines and voice designers are optional and install from the **Setup** page.

> **💾 Heads up:** The first run downloads ~16GB of model files to your `%LOCALAPPDATA%` folder. It's a one-time download — future launches are instant! Coffee break recommended on first run. ☕

---

## Prerequisites

### 1. Python 3.10 or later
Download from [python.org](https://www.python.org/downloads/).
During installation, check **"Add Python to PATH"**.

Verify:
```
python --version
```

### 2. CUDA Toolkit (NVIDIA GPU only, optional)
The **Setup** page detects your GPU: with an NVIDIA card it installs PyTorch with CUDA, and without one (AMD, Intel or no graphics card) it installs the CPU version instead, so you can skip this step. Everything except Echo-TTS runs on the CPU, but much slower.

- Download CUDA 11.8 or 12.x from [developer.nvidia.com/cuda-downloads](https://developer.nvidia.com/cuda-downloads)
- CPU-only mode works but is slow

### 3. IndexTTS Python Package
Open a terminal and run:
```
pip install indextts
```

Or for GPU support with a specific torch version:
```
pip install torch torchvision torchaudio --index-url https://download.pytorch.org/whl/cu118
pip install indextts
```

### 4. FastAPI & Uvicorn
```
pip install fastapi uvicorn
```

### 5. IndexTTS-2 Model Checkpoints
Download the model files from Hugging Face:
[IndexTeam/IndexTTS-2](https://huggingface.co/IndexTeam/IndexTTS-2)

Place the downloaded files in a folder called `checkpoints` next to the app:
```
TheYakkinator/
├── Yakkinator.exe
├── checkpoints/
│   ├── config.yaml
│   └── ... (model files)
```

### 6. .NET 8 Runtime (if not using the self-contained build)
Download from [dotnet.microsoft.com](https://dotnet.microsoft.com/download/dotnet/8.0).

---

## Yakkinator on Android 📱

The Android app is a remote control for the Yakkinator on your PC. You type and pick a voice on the phone, the PC's GPU does the talking, and the clip plays on your phone.

**On the PC**
1. Open **Settings → Remote Access (Android app)** and switch it on. Windows may ask to let Yakkinator through the firewall; allow it.
2. Under **Address the phone uses**, pick your PC's [Tailscale](https://tailscale.com) address (`100.x.x.x`). It's listed first when Tailscale is running.

**On the phone**
1. Install `Yakkinator-android.apk` (build it from `android/`, see below) and the Tailscale app, signed into the same account as the PC.
2. In the Yakkinator app, open **Connect** and tap **Scan pairing QR code**, then scan the QR code shown in the PC's settings.

What you can do from the phone:
- Use any voice in the PC's library, pick an audio file on the phone, or record a new sample with the mic. New samples can be saved to the PC's library.
- Switch between IndexTTS-2, Echo-TTS and Indic-Speak (app 1.1.0 or later). The PC loads whichever engine you choose. For Indic-Speak, pick its language, speaker and style on the phone.
- Use voices you designed on the PC: they're in the library like any other voice.
- Use emotion sliders, emotion-from-text and emotion-from-audio, plus the advanced sampling settings.
- Play, share and delete your generated clips. They're also saved to the PC's History.

> **🔒 Security:** The remote API uses plain HTTP, protected by an access token. Use it over Tailscale, which encrypts traffic end to end with no open ports, or over an HTTPS tunnel such as Cloudflare Tunnel (enter the tunnel's `https://` URL as the address). **Don't port-forward it directly to the internet.** If a phone is lost, click **↻** next to the token to lock it out.

**Building it yourself** (needs Android Studio, or its bundled JDK 17 plus the Android SDK):
```
cd android
gradlew assembleDebug
```
The APK is written to `android/app/build/outputs/apk/debug/app-debug.apk`. Signed release builds for Google Play are covered in [android/PLAY_STORE.md](android/PLAY_STORE.md).

---

## Choosing an Engine 🎛️

Click one of the **engine buttons** at the top of the Generate page to switch. The selected engine is highlighted with a check mark, and each button shows whether that engine is installed or loaded:

- **IndexTTS-2** (default): voice cloning with emotion control (reference audio, sliders, or inferred from text).
- **Indic-Speak**: [bodhan-ai/indic-speak](https://huggingface.co/bodhan-ai/indic-speak), built for 22 Indian languages plus Indian English, with 95 built-in voices. Pick a **language** and **speaker** instead of a voice sample (it can't clone voices). Mixed text like Hinglish, numbers and formulas stays in one voice. An optional **style** can be an emotion label (`ANGER`, `FEAR`) or a short description; style control is still preview quality. Install it from the **Setup** page (PyTorch ~2.5 GB + model ~6.6 GB, NVIDIA GPU with ~10 GB VRAM recommended). The model is gated: accept its license on Hugging Face, create a Read token at [huggingface.co/settings/tokens](https://huggingface.co/settings/tokens), and paste it into Setup. The token is used for that download only and isn't saved. Weights are under the Indic Open Model License.
- **Echo-TTS**: a fast C++ engine ([echo-tts-cpp](https://github.com/Cirius0310/echo-tts-cpp)) that clones the voice sample directly. Install it once from the **Setup** page (portable runtime ~1.7 GB + Q8 model ~5 GB, NVIDIA GPU required: it has no CPU version). Its model weights and outputs are CC-BY-NC-SA 4.0, so non-commercial use only.

Only one engine is loaded at a time, so switching frees the others' GPU memory. You can't switch while a generation is running. Indic-Speak starts loading as soon as you pick it, and long texts are generated sentence by sentence. Echo-TTS loads on your first generation, and reloads when you use a new voice or change its parameters.

---

## Designing Original Voices 🎨

Don't have a voice sample? Describe one. The **Voice Library** page has a **Design a voice** panel with four designers to pick from; Breeze TTS 2 is the default once installed. Install any of them from the **Setup** page (Qwen3-TTS and MOSS are Apache-2.0; OmniVoice's model is CC BY-NC, and Breeze TTS 2's model and the audio it makes are for research and non-commercial use only):

| Designer | Best for | Download |
|---|---|---|
| [Breeze TTS 2](https://huggingface.co/BreezeBlue/Breeze-TTS-2) (default) | Following free-form descriptions, English and Chinese. The sample script can include sounds such as `(laugh)`, `(sigh)` or `(clears throat)` | ~7.7 GB |
| [Qwen3-TTS VoiceDesign](https://huggingface.co/Qwen/Qwen3-TTS-12Hz-1.7B-VoiceDesign) | All-round prompt following, 10 languages | ~4.5 GB |
| [MOSS-VoiceGenerator](https://huggingface.co/OpenMOSS-Team/MOSS-VoiceGenerator) | **Irish** accents, also Scottish and British | ~11 GB |
| [OmniVoice](https://github.com/k2-fsa/OmniVoice) | Fast (about a second per clip) and small. Takes attributes, not free text: gender, age, pitch, whisper, and an English accent such as British, American, Indian or Russian | ~3.1 GB |

Each also installs PyTorch (~2.5 GB with CUDA, far less for the CPU version) in its own environment. An NVIDIA GPU with free VRAM is recommended (~8 GB for Breeze TTS 2, 6–8 GB for Qwen3-TTS and MOSS, less for OmniVoice); without one they run on the CPU, slowly, except Breeze TTS 2, which needs an NVIDIA GPU. The accent picks come from a test with the [CommonAccent](https://huggingface.co/Jzuluaga/accent-id-commonaccent_ecapa) accent classifier: Qwen3-TTS turned Irish and Scottish requests into American accents, and MOSS was the only designer that produced Irish ones and was close on Scottish. OmniVoice picks its attributes out of your description ("Female, 28, Polish roots, low contralto" becomes *female, young adult, low pitch, russian accent*) and the panel shows what it used. Accents it doesn't have map to the closest one it does (Scottish and Irish to British, Eastern European to Russian).

1. Pick a designer and describe the voice (age, gender, accent, timbre, pace, mood), e.g. *"A middle-aged man with a strong Scottish accent from Glasgow, gruff but warm"*. The example list includes Irish and Scottish prompts that switch to the right designer.
2. Edit the sample script it will read (~10 to 15 s of neutral speech makes the best reference).
3. Click **Design Voices** to get up to four candidates, listen, and **save** the one you like to the library.
4. Pick it on the **Generate** page with Echo-TTS or IndexTTS-2 like any other voice sample.

The saved clip *is* the voice: designing again from the same description gives a different one. Only one designer is loaded at a time. Starting one unloads the speech engine, and generating speech (or **Unload Designer**) frees it again. Anything Echo-TTS speaks with a designed voice is still CC-BY-NC-SA 4.0 (non-commercial).

---

## The Setup Page 🧰

The **Setup** page installs each engine and voice designer into its own environment under `%LOCALAPPDATA%\IndexTTSStudio`. Anything that still needs setup is listed at the top and opened, with its **Install** button; installed engines are collapsed underneath with an **Installed** badge (expand one to reinstall it). Progress and errors show at the top of the page, and the full output is in the **Setup Log** at the bottom.

---

## Running The Yakkinator 🚀

1. **Double-click** `Yakkinator.exe` — sit back, relax, maybe grab a snack
2. **Watch the magic** — the app auto-starts the Python backend (first run takes a few minutes)
3. **Pick a voice** — drop in any WAV/MP3 file to clone its style, or design one on the **Voice Library** page
4. **Type & Create** — enter your text and hit Generate. Let the yakking begin!

**Building from source:** run `publish.bat`, or build `src/IndexTTSStudio` in Visual Studio or with `dotnet build`. A Yakkinator running from the output folder is closed automatically first, so its locked files don't stop the build.

---

## Troubleshooting 🛠️

| Problem | Fix |
|---|---|
| `python not found` | Re-install Python and check "Add to PATH" |
| `indextts not found` | Run `pip install indextts` in terminal |
| Slow generation | Normal without an NVIDIA GPU: everything runs on the CPU, and OmniVoice is the smallest engine. If you added an NVIDIA card after installing, install its driver and reinstall the engines from **Setup** (for IndexTTS-2, delete `%LOCALAPPDATA%\IndexTTSStudio\setup-state.json` first so **Begin Setup** comes back) |
| Model not found | Ensure `checkpoints/config.yaml` exists next to the .exe |
| Voice designer runs out of GPU memory | Close other GPU apps; designing already unloads the speech engine. MOSS decodes on the CPU (slower) when less than ~9 GB is free |
| Designed accent sounds American | Switch designer: MOSS for Irish and Scottish. Seeds vary, so design a few candidates |
| Can't see the Install button on Setup | Engines still needing setup are listed first; scroll the page or collapse installed engines |

---

**Need help?** Open an issue on GitHub and we'll get you yakking in no time! 🎙️
