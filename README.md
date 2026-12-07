# Tablo Extractinator 4000

A personal Windows utility for extracting and archiving recordings from a **Tablo 4th-generation** network DVR. Browse your library, schedule new recordings via the built-in TV guide, and pull recordings off the device as standard MP4 files.

---

## Download

→ **[Latest release — Releases page](https://github.com/Nootonian/TabloExtractinator4000/releases/latest)**

**Easiest option:** download `TabloExtractinator4000-Setup-vX.XX.zip` from the Assets section. It bundles ffmpeg, ffprobe, and mpv, and checks for the .NET 10 runtime for you — see [Installer](#installer-recommended) below.

Alternatively, download the bare `TabloExtractinator4000.exe` if you'd rather manage ffmpeg/mpv yourself — see [Manual setup](#manual-setup).

You do not need to download the source code either way.

---

## Features

- **Recordings browser** — grouped list of all episodes, movies, and sports on your Tablo, with right-click details and batch selection
- **One-click extraction** — downloads and re-muxes recordings to MP4 using ffmpeg (no re-encoding by default — fast and lossless)
- **Scheduling** — review, change and remove series rules and upcoming recordings; search the guide to add new ones
- **TV Guide** — 48-hour scrollable program grid with channel list; schedule or cancel individual recordings
- **Live TV** — launch any channel's live stream directly from the guide into mpv or VLC
- **Settings** — configurable output folders, filename templates, ffmpeg encoding options, and media player path

---

## Installer (recommended)

1. Download `TabloExtractinator4000-Setup-vX.XX.zip` from the [latest release](https://github.com/Nootonian/TabloExtractinator4000/releases/latest) and extract it anywhere
2. Run **`Install.bat`** (double-click it — if Windows SmartScreen warns you, click **More info → Run anyway**; this is normal for unsigned indie tools)
3. The installer will:
   - Check for the **.NET 10 Desktop Runtime** and open the official download page if it's missing (install it, then re-run `Install.bat` or just launch the app from the Start Menu)
   - Copy the app, plus **bundled ffmpeg, ffprobe, and mpv**, to `%LocalAppData%\Programs\TabloExtractinator4000`
   - Create a Start Menu shortcut (and optionally a Desktop shortcut)
   - Offer to launch the app immediately

No admin rights needed — everything installs to your user profile. To uninstall, just delete the `TabloExtractinator4000` folder under `%LocalAppData%\Programs` and remove the shortcuts.

---

## Manual setup

If you'd rather not use the installer, grab the bare `TabloExtractinator4000.exe` and set up the tools yourself:

### .NET 10 Runtime (required)
The app is framework-dependent — it does **not** bundle the .NET runtime.

Download: https://dotnet.microsoft.com/en-us/download/dotnet/10.0
→ Install **.NET Desktop Runtime 10.x (Windows x64)**

### ffmpeg (required for extraction)
Download the Windows build from https://www.gyan.dev/ffmpeg/builds/
→ Get `ffmpeg-release-essentials.zip`
→ Extract `ffmpeg.exe` and `ffprobe.exe` into the `tools\` folder next to the EXE

```
TabloExtractinator4000.exe
tools\
    ffmpeg.exe
    ffprobe.exe
```

### mpv (recommended media player)
mpv is the recommended player for both **live TV** and **recording playback**.

Download: https://mpv.io/installation/
→ Windows builds at https://sourceforge.net/projects/mpv-player-windows/files/

**Why mpv over VLC:**
- Hardware-accelerated HEVC/H.265 decoding (what Tablo 4th-gen records in)
- Lower latency for live streams
- Clean keyboard controls: `Space` pause, `←`/`→` seek 5s, `9`/`0` volume, `q` quit

The app launches mpv with `--volume=25` so it starts at a sane volume level. You can adjust this — the path is set in **Settings → Media Player**.

VLC also works and can be set the same way.

---

## Setup

1. Copy `TabloExtractinator4000.exe` and the `tools\` folder to a permanent location
2. Launch the app
3. Go to **Settings**, enter your Tablo account email and password, and click **Reconnect to Tablo**
4. Set your output folders and media player path
5. Click **Save Settings**

Your password is stored encrypted using Windows DPAPI — it is tied to your Windows account and cannot be read on another machine.

---

## Extraction

- Switch to the **Recordings** tab (loads automatically on connect)
- Check the boxes next to recordings you want to extract, or use the group checkbox to select a whole series
- Click **Extract Selected**
- Files are saved to the output folder with the configured filename template

**Default filename templates:**
- Episodes: `{SeriesTitle} - S{Season:00}E{Episode:00} - {EpisodeTitle}`
- Movies: `{Title} ({Year})`

**Default encoding:** copy-mux only (`-c copy`) — no re-encoding, very fast. Change in **Settings → ffmpeg Encoding Options** if you want to transcode.

Output format is **MP4**, which is the correct container for the HEVC video and AAC audio that Tablo 4th-gen produces.

---

## TV Guide

- Switch to the **Live TV** tab — it loads the first time you open it
- **Double-click** an airing to see details, schedule a recording, or watch live
- **Right-click** for quick access: Watch Live, Schedule Recording, Cancel Recording, Details
- Click **↺ Load Guide** to refresh
- Click **⊙ Now** to scroll the grid back to the current time

---

## Scheduling

- Switch to the **Scheduling** tab — it reads the schedule the first time you open it (about 20–30 seconds)
- Change a series rule (**All episodes / New only / Off**) or how many episodes to **keep**; changes apply immediately
- **Find a program to record:** type part of a title, then double-click a match to record single airings or a whole series
- Hover over or double-click an upcoming episode for its details, including the original air date

---

## License & Disclaimer

This software is provided free of charge for personal, non-commercial use. You may use, copy, and modify it for your own purposes. No warranty is provided, express or implied. The author is not responsible for any data loss, device damage, or terms-of-service violations that may result from use of this software.

This tool accesses your Tablo device on your local network using the device's own API. It does not circumvent copy protection or DRM. Use it only with recordings you are legally entitled to access and archive.
