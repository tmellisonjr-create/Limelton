# Limelton

Limelton adds approved [LimeDJ](https://limedj.com) song requests to the [AbleSet](https://ableset.app) setlist in Ableton Live, automatically.

It was built for a live karaoke band: the audience requests songs in LimeDJ, and Limelton queues each one in AbleSet so the band can just press play. Nobody has to copy requests over by hand, and the band can run the show even when the person who normally does that isn't there.

Limelton is a small Windows tray app. It has been used in production at a live show.

## How it works

- **Automatic, with a veto window.** A new request waits 30 seconds (adjustable), then Limelton adds it to AbleSet. To cancel a request, mark it **Not Available** or delete it in LimeDJ, or click **Skip** in Limelton. If it was already added, Limelton takes it out again. Set it back to requested in LimeDJ and it's added after all.
- **First in, first out.** Requests are queued in the order they were made, after the last request that hasn't played yet, not straight after the current song.
- **Repeats are fine.** An AbleSet setlist can hold each song only once, so a repeat waits until the earlier one has played, then joins the queue in its turn.
- **Follows AbleSet.** Limelton watches what AbleSet actually plays, so it knows what's queued, playing and done. It never starts playback; the band does.
- **Plays well with the band.** Songs can still be reordered in AbleSet, **Pause** holds all changes during a break, and a request moved back by AbleSet's setlist editor is added again.
- **Picks the show itself.** Each day it selects that day's active LimeDJ show.

It talks to LimeDJ's read-only Beta REST API, and to AbleSet through the same local REST API that AbleSet's own web app uses. See [`docs/`](docs) for the details of both.

## Requirements

- Windows 10 or 11, 64-bit.
- [AbleSet](https://ableset.app) with Ableton Live, on the same computer or one on the same network.
- A LimeDJ account with API access (the API is in Beta), and an API key created in the LimeDJ dashboard.

## Install

1. Download `Limelton-<version>-win-x64.zip` from [Releases](../../releases) and unzip it somewhere permanent, such as `Documents\Limelton`. Nothing else needs installing.
2. Run `Limelton.exe`. The exe isn't code-signed, so Windows may say "Windows protected your PC": click **More info**, then **Run anyway**.
3. In **Settings**, paste your LimeDJ API key, check the AbleSet address (`http://127.0.0.1` if AbleSet runs on the same computer), tick **Start Limelton when Windows starts**, and click **Save**.

Both lights turn green when Limelton can reach LimeDJ and AbleSet. Full instructions are in the built-in Help (`Help\index.html`).

Your API key is stored in Windows Credential Manager, never in a file. Settings and the request history are in `%APPDATA%\Limelton`.

## Build from source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
dotnet test Limelton.slnx
dotnet run --project src/Limelton.App
```

To make a release package (runs the tests, then publishes a self-contained single-file exe with the Help folder, README and license into `dist\`):

```powershell
powershell -ExecutionPolicy Bypass -File build\package.ps1
```

### Layout

| Path | Contents |
|---|---|
| `src/Limelton.Core` | The bridge: LimeDJ and AbleSet clients, the request queue, song matching, SQLite history. No UI. |
| `src/Limelton.App` | The WPF tray app, settings, About window and HTML Help. |
| `tests/Limelton.Core.Tests` | xUnit tests, run against fakes of LimeDJ and AbleSet and a real AbleSet setlist. |
| `docs` | What was learned about the LimeDJ and AbleSet APIs while building Limelton. |

The setlist in `tests/Limelton.Core.Tests/Fixtures` is a real AbleSet setlist, included with the band's permission.

## Reporting a problem

Open an issue, or email bdni.consulting@gmail.com. In Limelton, click **About**, then **Copy details**, and paste them in (they never include your API key). Say what happened, what you expected and roughly when, and add a screenshot of the Activity list if you can. Never post your LimeDJ API key.

## License

[MIT](LICENSE). Copyright © 2026 BDNI Consulting.

LimeDJ, AbleSet and Ableton Live are trademarks of their respective owners. Limelton is an independent project and is not affiliated with or endorsed by them.
