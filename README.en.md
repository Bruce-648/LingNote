<div align="center">
  <img src="src/LingNote/Assets/app-logo.png" alt="LingNote" width="80" />
  <h1>LingNote</h1>
  <p><a href="README.md">简体中文</a> · <strong>English</strong></p>
  <p><strong>Turn any audio into live bilingual subtitles and structured notes you can revisit.</strong></p>
  <p>Live bilingual subtitles · Push-to-talk interpreting · On-demand course captions · Local offline ASR · Multi-scene AI notes & mind maps</p>
  <p>
    <img src="assets/badges/version.svg" alt="Version 0.5.0" />
    <img src="https://img.shields.io/badge/platform-Windows_11_x64-0078D4?style=flat-square" alt="Windows 11 x64" />
    <img src="https://img.shields.io/badge/ASR-sherpa--onnx_%7C_Offline-10B981?style=flat-square" alt="Local Offline ASR" />
    <img src="https://img.shields.io/badge/NMT-Bergamot_INT8_0--VRAM-6366F1?style=flat-square" alt="0-VRAM Local Translation" />
  </p>
  <p>
    <a href="https://github.com/Bruce-648/LingNote/releases"><strong>Download v0.5.0</strong></a>
    · <a href="#quick-start">Quick Start</a>
    · <a href="#key-features">Key Features</a>
    · <a href="assets/RELEASE-NOTES-0.5.0.md">0.5.0 Release Notes</a>
    · <a href="https://github.com/Bruce-648/LingNote/issues">Report an Issue</a>
  </p>
</div>

---

## What is LingNote?

**LingNote** is a lightweight **Windows 11 x64** desktop app for real-time bilingual subtitles, simultaneous interpreting, and structured AI note-taking.

**No bot joins your meeting.** LingNote captures **system playback audio + microphone** (or either source individually) directly via Windows WASAPI, runs low-latency offline speech recognition and 0-VRAM local translation right on your CPU, displays smooth, flicker-free live subtitles on your desktop, and turns your recordings into structured Markdown notes with clickable `[mm:ss]` audio citations and native vector mind maps.

> Note: The application UI is primarily in Simplified Chinese (`简体中文`); Chinese labels are noted alongside English terms below for convenience.

### Works With Anything That Plays Audio

| Scenario | Compatible Apps & Platforms |
| --- | --- |
| **Meetings & Calls** | Zoom, Microsoft Teams, Google Meet, Discord, Feishu, Tencent Meeting, DingTalk, WeCom |
| **Courses & Lectures** | Coursera, edX, YouTube, Bilibili, MOOCs, university livestreams & recorded lectures |
| **Podcasts & Local Media** | Podcasts, X Spaces, Twitch, and local audio/video files (via built-in player) |

---

## Screenshots

**Live Bilingual Desktop Subtitles**

![Live bilingual captions preview](docs/images/live-captions-preview.png)

**Multi-Scene AI Notes & Side-by-Side Refinement**

![Side-by-side Classroom Notes and Refined Notes](docs/images/notes.png)

<details>
<summary>View more screenshots: caption languages, recording controls, settings, appearance, and batch actions</summary>

**Caption Language & Model Selection**

![Caption language preview](docs/images/caption-language-preview.png)

**Recording Controls**

![Recording screen](docs/images/recording.png)

**Settings**

![Settings screen](docs/images/settings.png)

**Appearance Themes**

![Appearance colors](docs/images/appearance.png)

**Batch Selection & Export**

![Batch recording selection](docs/images/bulk-delete.png)

</details>

> Screenshots use isolated demo data and contain no personal recordings.

---

## Key Features

### 1. Live Bilingual Subtitles (CPU-Only, Offline & Low-Latency)
- **Local Streaming ASR with One-Click Download**: Powered by **sherpa-onnx** (streaming Zipformer / SenseVoice + Silero VAD). Download directly inside Settings via **China mirror acceleration** or official sources—runs completely offline on CPU with zero GPU VRAM required.
- **0-VRAM Local Translation**: Integrates **Bergamot / MarianMT INT8** (`BergamotTranslatorSharp`) for ~15–50ms/sentence offline CPU translation with one-click EN↔ZH model downloads, plus seamless fallback or dual-track refinement with your configured online AI endpoint.
- **Flexible Audio Capture & Mic Self-Test**: Switch between **System + Microphone**, **System Only**, and **Microphone Only**, with a built-in 5-second mic record-and-playback self-test.
- **Smooth, Flicker-Free Caption Overlay**: Floating desktop subtitle window with drag, resize, opacity, and font size controls. Features speech-paced character reveal, hard-locked displayed prefixes (preventing NMT rewrites from flashing), and monotonic utterance guards.

### 2. Push-to-Talk Simultaneous Interpreting
- Hold a hotkey to speak in your native language during cross-lingual meetings. LingNote captures your microphone, transcribes, translates, and synthesizes speech directly to your chosen output device (such as **VB-Cable**), piping translated audio into your call with no bot required.

### 3. On-Demand Course Subtitles (Built-in Media Player)
- Open local audio/video files via **App (应用) → Open course media (打开课程媒体)** or play back recorded sessions in the built-in **LibVLC** player with pause, seek, and variable playback speed.
- Automatically loads matching `SRT` / `VTT` files or lets you import external subtitles.
- For uncaptioned media, generates and time-aligns subtitles locally via **Qwen3-ASR / ForcedAligner** across 11 source languages (Mandarin, Cantonese, English, Japanese, Korean, French, German, Spanish, Russian, Portuguese, Italian), with optional AI subtitle translation preserving original timestamps.

### 4. Multi-Scene AI Notes with `[mm:ss]` Audio Citations
Automatically structure transcripts using 5 purpose-built templates. Key conclusions and action items include `[mm:ss]` timestamps—**click any timestamp to jump straight to that moment in the audio**:

| Scene Template | Best For | Output Highlights |
| --- | --- | --- |
| **Classroom (网课学习, default)** | Online courses, lectures | Structured outline, core concepts & formulas; supports side-by-side Classroom & Refined Notes |
| **Meeting (工作会议)** | Team syncs, reviews | Summary, agenda topics, decisions, `- [ ]` action items, and terminology |
| **Lecture (学术讲座)** | Talks, tech seminars | Core thesis, frameworks/methodology, supporting data/cases, and takeaways |
| **Interview (访谈沟通)** | 1-on-1s, podcasts, customer calls | Context summary, clustered Q&A, speaker viewpoints, and follow-ups |
| **Custom (自定义模板)** | Any specialized workflow | Organize notes with your own custom instructions and structure |

### 5. AI Note Studio
- **Native Vector Mind Maps**: Zero WebView dependencies—renders Markdown notes directly into scalable Bezier-curved mind maps in WPF, with one-click export to **Mermaid** syntax or PNG image.
- **Ask AI (AI 追问)**: Multi-turn Q&A grounded in the current recording's transcript and notes.
- **Quick Notes & Screenshot Drawer**: Jot down thoughts while listening and keep screenshots linked to the session.
- **Smart Glossary**: Automatically discovers domain terms and proper nouns from recordings to improve future accuracy.
- **Transcript View Switcher**: Toggle seamlessly between Original, Translated, and Bilingual transcripts.

### 6. Polished Desktop Workflow
- **Floating Bar & Ghost Bubble**: Control recording and live captions when minimized or working in other windows; stays on top and collapses into a compact ghost bubble.
- **Window & Region Screenshots**: Capture via floating bar or global shortcuts (`Ctrl+Shift+1` / `Ctrl+Shift+2`), with per-topic save folders.
- **Topics, Sections & Batch Actions**: Organize recordings into folder-style topics and custom sections; batch export to Markdown or batch delete with active-task protection.
- **Themes, Cloud Balance & Mirror Updates**: 12 accent colors and 6 light backgrounds; live **cloud API balance display** in Settings for ASR, translation, and AI notes; built-in cloud setup guide; and in-app update checks with China mirror acceleration and SHA-256 verification.

---

## Quick Start

### System Requirements
- **OS**: Windows 11 x64 (the installer bundles self-contained .NET 10 runtime dependencies; no .NET SDK required)
- **Virtual Audio Cable (Optional)**: For push-to-talk interpreting into meeting apps, install [VB-Cable](https://vb-audio.com/Cable/)

### Getting Started
1. **Install LingNote** (the installer **does not bundle offline models** to keep downloads lightweight):
   - Download and run `LingNote-0.5.0-Setup.exe` from **[Releases](https://github.com/Bruce-648/LingNote/releases)** (local build: `artifacts/0.5.0/LingNote-0.5.0-Setup.exe`).
2. **Prepare Local Models (One-Click Download or Manual Import)**:
   - Open **Settings (设置) → Speech & Subtitles (语音与字幕) → Local Offline Models (本地离线模型)**. China mirror acceleration is enabled by default (you can switch to Official or Custom mirrors anytime).
   - Click **Direct Download (直接下载)** next to Offline ASR and Offline Translation to download, verify, and set up models automatically—or use the Import buttons for existing local model folders.
3. **Configure Cloud APIs & View Balances (Optional)**:
   - Under **Settings (设置) → AI connection (AI 连接)** and **Speech & Subtitles (语音与字幕)**, enter your endpoint, model name, and API key (supports Alibaba Bailian/DashScope, DeepSeek, Deepgram, Gemini, Moonshot/Kimi, SiliconFlow, OpenRouter, etc.), or open the built-in **Cloud Config Guide (云端配置指南)**.
   - Each card displays live **cloud API balance** (or a direct billing console link for providers that do not expose API-key balance queries).
4. **Start Capturing**:
   - **Live Subtitles & Recording**: Play your course or join a call → pick a scene template → start recording or live subtitles → click **Stop and organize (结束并整理)** when done.
   - **On-Demand Course Subtitles**: Open **App (应用) → Open course media (打开课程媒体)** to play local media with synchronized subtitles.

> **Cost Note**: System recording, local speech recognition, and local Bergamot translation run offline for free with no API key. Only AI note generation, refinement, Ask AI, and online translation use your configured API provider.

---

## Shortcuts & Settings

### Global Screenshot Shortcuts

| Shortcut | Action |
| --- | --- |
| `Ctrl + Shift + 1` | Capture the foreground window as PNG (auto-hides floating bar) |
| `Ctrl + Shift + 2` | Drag to capture a screen region (dims only outside the selection) |
| `Esc` | Cancel region selection / exit batch selection mode |

### Settings Overview

| Category | Controls |
| --- | --- |
| **General (常规)** | Audio input source (System + Mic / System / Mic), mic device & 5s self-test, auto AI organize, note mode, thinking mode, ghost bubble & caption font size |
| **AI connection (AI 连接)** | OpenAI-compatible endpoint, model, API key, **AI note balance display**, connection test, cloud config guide, timeout & SSE streaming |
| **Speech & Subtitles (语音与字幕)** | Cloud/local ASR & balance, live translation & balance, glossary, interpreting output device, **one-click offline model download & mirror source** |
| **Storage and data (存储与数据)** | Open or migrate data folder, configure default screenshot directory |
| **Shortcuts (快捷键)** | Screenshot and quick-action shortcut reference |
| **Appearance (外观)** | 12 accent colors, 6 light backgrounds, and reset to defaults |
| **About & Updates (关于与更新)** | Installed version, update checks, and **China mirror update source** |

---

## Data & Privacy

- **Local-First Storage**: Audio, transcripts, notes, subtitle caches, and settings default to the `Data` folder (view or migrate to any empty folder under **Settings → Storage and data**; migration preserves the original directory).
- **On-Device Audio Processing**: Audio capture, sherpa-onnx / Whisper transcription, and Bergamot translation run locally on your machine—raw audio is never uploaded.
- **Encrypted Credentials**: API keys are encrypted per Windows user via **Windows DPAPI** (re-enter when moving to another PC or user account).
- **AI Transparency**: Text context is sent to your configured AI endpoint only when you trigger note generation, refinement, Ask AI, or online translation. Always verify critical figures, terms, and definitions using the clickable `[mm:ss]` audio timestamps.

---

## Feedback & Acknowledgments

- Report bugs or request features via **[Issues](https://github.com/Bruce-648/LingNote/issues)** (include version, steps to reproduce, and redacted screenshots; never share API keys or private recordings).
- Built with **sherpa-onnx**, **Bergamot / MarianMT**, **LibVLCSharp / VLC**, **NAudio**, **Markdig**, **Whisper**, and the **.NET** ecosystem. See **[THIRD-PARTY-NOTICES.txt](assets/THIRD-PARTY-NOTICES.txt)** for full component licenses.
