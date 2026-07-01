# QuickTranscribe

A janky little voice-to-text app for my personal use. Press `Ctrl+Alt+R` (customizable), speak, transcript goes straight to clipboard. Paste it into your CLI agent and move on.

## Why?

I do a lot of AI-assisted modding using CLI-based agents (OpenCode, Codex, Cloud Code). None of them support voice input. I got tired of typing long prompts. So I made this.

## Why WPF? Isn't it heavy?

Yeah, it's WPF. Self-contained build is ~183MB. Not efficient, not elegant. But it was quick to build. Good enough for an MVP.

## Features

- **Global hotkey** `Ctrl+Alt+R` (customizable) — record from anywhere
- **Transcription via API** — uses OpenAI Whisper API (or any compatible endpoint)
- **System tray** — minimize to tray, stays out of your way
- **Launch on startup** — auto-start silently in the background
- **Single instance** — opening it again just shows the existing window

## Disclaimer

This is a personal hobby project. Lots of bugs probably. I'm not going to maintain it seriously. If something breaks... oh well. It works on my machine.

## Build from source

```bash
# Clone
git clone https://github.com/multica-ai/QuickTranscribe.git
cd QuickTranscribe

# Build single-file portable exe
dotnet publish QuickTranscribe/QuickTranscribe.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

Output: `QuickTranscribe/bin/Release/net10.0-windows/win-x64/publish/QuickTranscribe.exe`

Copy it anywhere, run it.