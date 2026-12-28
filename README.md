<p align="center">
  <img src="assets/lazercollab-icon.png" alt="LazerCollab" width="120" height="120" />
</p>

<h1 align="center">LazerCollab</h1>

<p align="center">
  Real-time collaborative osu!standard beatmap editor based on osu!lazer.
</p>

> [!IMPORTANT]
> **AI-Assisted Project:** This project was built with heavy AI assistance ("vibecoded"). Stated up front so anyone who prefers to avoid AI-assisted code knows immediately.

> [!NOTE]
> Unofficial MIT-licensed modification based on [ppy/osu](https://github.com/ppy/osu) (osu!lazer) — not affiliated with or endorsed by ppy Pty Ltd.

## Features

- **Real-time co-editing:** Live cursors on playfield & timeline, object selection locking, and live note dragging.
- **Per-user Undo/Redo:** `Ctrl+Z` / `Ctrl+Y` only reverts your own edits without duplicating or breaking others' changes.
- **Follow mode:** Follow another mapper's timestamp, playback state, and speed.
- **Automatic beatmap sync:** Transfers beatmap `.osz` assets automatically when joining or switching maps.
- **osu!lazer & osu!stable library browser:** Built-in sorting, collection detection, star ratings, and map attributes.
- **Room controls:** Password protection, host transfer, kick, and custom/self-hosted relay server support.

## Download & Guide

- Download the latest Windows installer from [**Releases**](https://github.com/Tori0833/LazerCollab/releases/latest).
- See the [**Wiki**](https://github.com/Tori0833/LazerCollab/wiki) for a full feature overview and step-by-step guide on mapping with friends.

> [!TIP]
> **Plug & Play:** You do **not** need to set up your own relay server — LazerCollab already connects to a default hosted relay server out of the box. Just install, create or join a room, and start mapping!

## Self-Host Relay Server (Optional)

Only needed if you want to run your own private relay. Requires Python 3.8+ (no external packages):

```bash
python3 server/lazercollab_server.py
```

Then set your `ws://` or `wss://` server address under **Collab → Relay server** in the app.

## Build From Source

Requires [.NET 10 SDK](https://dotnet.microsoft.com/download) (Windows x64):

```powershell
dotnet publish osu.Desktop\osu.Desktop.csproj -c Release -r win-x64 --self-contained true -o publish\win-x64
```

## Contact

For any further questions, ask **tori.toriko** on Discord.

## License

MIT License — see [`LICENCE`](LICENCE). Original osu!lazer codebase copyright (c) ppy Pty Ltd.
