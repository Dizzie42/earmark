# Earmark

A Spotify-style Windows app for your Audible library: a real desktop player, read-along "lyrics" of the narration, and spoiler-safe chapter recaps.

![Now Playing: read-along text, with what to look for in this chapter](docs/screenshots/now-playing.png)

![Recaps: every chapter you've heard, with who's who](docs/screenshots/recaps.png)

> Earmark is an unofficial hobby project. It isn't made by, endorsed by or affiliated with Audible or Amazon. It plays books through Audible's own web player with your own account and never touches DRM.

## Install (for friends)

1. Download the latest **Earmark-…-win-x64.zip** from [Releases](../../releases).
2. Right-click the zip, choose **Properties**, tick **Unblock**, then **OK**. Extract it anywhere.
3. Double-click **Install Earmark.cmd**. If Windows says *"Windows protected your PC"*, click **More info**, then **Run anyway** (the app isn't code-signed).
4. Earmark opens. Sign in to Audible on Amazon's own sign-in page, once. Earmark never sees your password.

It installs for your Windows account only (no admin) into `%LOCALAPPDATA%\Programs\Earmark`, with a Start menu shortcut. Right-click its taskbar icon and choose **Pin to taskbar**.

**Needs:** Windows 10 or 11 (64-bit) and an Audible account. Read-ahead lyrics need Windows 11. Everything runs on your PC; nothing extra to pay for.

**Uninstall:** close Earmark, delete `%LOCALAPPDATA%\Programs\Earmark` (the app) and `%LOCALAPPDATA%\Earmark` (sign-in, settings, transcripts, recaps), and remove the Start menu shortcut.

## What it does

- **Library, Recently Played, Recaps and Now Playing tabs.** Drag tabs to reorder them. The library is your real `audible.com/library` page, so search, sort and filters all work.
- **A native player bar:** play/pause, ±30 s, chapters, speed, volume, sleep timer, media keys, headset buttons, the Windows media flyout, and Back 30 / Play / Forward 30 in the taskbar preview. The player can be dragged and tucked away.
- **It's always Audible playing.** Streaming, DRM and position sync are Audible's, so your phone picks up where you left off.
- **Dark Mode** for Audible's pages, and a switch to hide Audible's store header.

## Read along (lyrics)

The narration as large text, Spotify-lyrics style. The line being read is highlighted and kept centered; click any line to jump there.

- **On your PC:** Whisper speech recognition (Whisper.net, CPU). Nothing is uploaded, and you don't need the Kindle e-book. Turning it on downloads the speech model once (`base.en`, 142 MB, from Hugging Face).
- **Read-ahead (Windows 11):** Audible's stream is DRM-protected, so Earmark can't read the audio directly. It opens a hidden, silent second copy of the book (about 66 dB down, volume locked), runs it at 3× to stay about 10 minutes ahead of you, captures only that copy's audio and transcribes it. After a jump the text catches up within about 15–25 seconds.
- **Whole book:** by default it keeps going to the end, with two more silent copies helping, so you can jump anywhere later and the text is already there.
- **Nothing goes back to Audible from the hidden copies.** Apart from the license they need to play, everything they try to send (position, bookmarks, listening stats, analytics) is answered inside Earmark. They also never play a book's last minute, so Audible can't mark it finished.
- **What you hear is untouched:** your Audible player, at your volume. Lyrics happen behind the scenes.
- **Saved per book** in `%LOCALAPPDATA%\Earmark\transcripts`, so anything transcribed once is instant later. About 2 MB per book in all.

## Chapter recaps (optional, uses an AI app you sign in to)

When a chapter ends, a recap pops up across the bottom of the window, with **threads to watch** in the next chapter. The **Recaps** tab lists every chapter in order. Character names are **bold**, places are *italic*, and terms are underlined with a tooltip. Chapters you haven't reached stay hidden unless you click **Peek**.

- **On first open of a book,** Earmark looks up a guide to its names, places and terms, then recaps for the chapters around you first, then the rest of the book, quietly in the background. The names also help Whisper spell them right.
- **Recaps come from the web** (summary sites, study guides, wikis, reader discussions), with the sites listed under each recap. If a chapter isn't covered online, its recap is written from your transcript instead.
- **Now Playing** has a strip above the player with **What to look for**, **Last chapter** and **Story so far**, ready when you need them.

### Which AI app

Earmark uses an AI app installed on your PC, signed in to your own plan. There's no API key and no extra charge; it counts toward your plan's normal usage limits.

![AI setup](docs/screenshots/ai-setup.png)

| App | Plan | Notes |
| --- | --- | --- |
| **Claude Code** (Anthropic) | Paid Claude plan: Pro, Max, Team or Enterprise | Best results. Looks up the whole book in the background. |
| **Codex** (OpenAI) | Any ChatGPT plan, including Free | Free and Go plans have small limits, so Earmark only looks up the chapters near where you are. Turn on **Look up the whole book in the background** in the Recaps menu if you have Plus or higher. |

- **Setup:** if neither is installed, Earmark offers **AI setup** the first time it starts (or Recaps menu → **AI app…** any time). Tick the ones you want; installed ones are greyed out. **Install selected** opens each maker's official installer in a PowerShell window, then its sign-in. Then click **Check again**.
- **If both are installed,** pick one with **Use this one**.
- **Usage limits:** if your plan's limit is reached, Earmark stops asking for about an hour, then carries on.
- **What it sends:** the book's title, author and chapter names, and, for the from-your-transcript fallback, that chapter's transcript. Claude Code runs with only web search and web fetch allowed; Codex runs in its read-only sandbox from an empty folder. Neither can change anything on your PC.
- **Without an AI app,** everything else works and recaps stay off.

Recaps are saved per book in `%LOCALAPPDATA%\Earmark\recaps`.

## Settings and files

Everything you change is saved in `%LOCALAPPDATA%\Earmark\settings.json`: speed, volume, window, layout, the last book (restored paused at launch) and `BaseUrl`. Change `BaseUrl` to `https://www.audible.co.uk` etc. for other marketplaces. For better accuracy with names, set `"LyricsModel": "small.en"` (466 MB); for slow PCs use `tiny.en`. `"ReadAhead": false` turns the hidden copy off.

`%LOCALAPPDATA%\Earmark\playback.log` records what the player and read-ahead are doing (it rotates at 2 MB).

## Build from source

You need the .NET SDK 8 or newer and the WebView2 Runtime (included with Windows 10/11).

```
Build-and-Install.cmd      # build and install with developer mode on
```

Or from PowerShell:

```
./build.ps1                # -> publish/ (self-contained; no .NET runtime needed to run)
./install.ps1              # -> %LOCALAPPDATA%\Programs\Earmark + Start menu shortcut
./build.ps1 -Package       # -> release/Earmark-<version>-win-x64.zip
```

The release zip holds `app\` (the build), `install.ps1`, `Install Earmark.cmd` and this README. Attach it to a GitHub release.

### Developer mode

Start Earmark with `--dev` (or set `EARMARK_DEV=1`, or create a file named `developer-mode` in `%LOCALAPPDATA%\Earmark`; `install.ps1 -Dev` does both) to turn on:

- **Detailed logging:** every position save, player event and hidden-player request.
- **The test remote:** commands written to `%LOCALAPPDATA%\Earmark\remote\commands.txt` while that folder exists (play, pause, seek, chapter, speed, status, `ai list|test`, `shot <name>` for screenshots, ...). See `MainWindow.Remote.cs`.
- **Freeze diagnostics:** a watchdog that reports what the window was doing when it stops responding.

## Known limits

- Audible has no public API. The selectors for its player buttons come from community userscripts; if Audible changes them, the bridge falls back to the `<audio>` element (prev/next chapter has no fallback).
- Lyrics run on the CPU. A GPU build (`Whisper.net.Runtime.Vulkan`) would allow bigger models.
- AI recaps depend on what's written about a book online; for new or obscure books more of them come from your transcript.
