# AbleSet web app probe: findings

Probe run on 2026-12-13 against AbleSet **3.1.9** (Windows). The remote script is version 4.0.4, and AbleSet was connected to Ableton Live 12.4.17.

The findings come from reading the web app's network traffic and its JavaScript bundles at http://127.0.0.1/. We haven't sent any write request yet.

## Summary

**AbleSet's web app adds songs with a plain HTTP POST to its own REST API. There's no WebSocket message involved.** Limelton can make the same call with `HttpClient`, so it needs no browser automation.

## Transport

| Channel | Purpose |
|---|---|
| `GET /api/<area>` | Reads state: `/api/setlist`, `/api/settings`, `/api/global/status`, `/api/osc/values`, and others |
| `POST /api/<command>` | Runs commands ("broadcastCommand" in the web app's code) |
| Socket.IO (`/socket.io/`, EIO=4) with namespaces `setlist`, `global`, `osc`, `settings`, `devices`, `ablenet` | Pushes live updates to the browser (`cuePoints`, `activeSongId`, `queuedSongId`, and so on). It also relays OSC as `emit("osc", address, args, …)`. |
| OSC over UDP 39051 | The documented interface. UDP ports 39071 and 62017 are also open. |

### Command call format (from the bundle)
```
POST http://<host>/api/<command>
Content-Type: application/json
X-UUID: <random uuid per call>
Authorization: Bearer <password>      // only if an AbleSet password is set (none is set now)
Body: <JSON>
```
The web app sends a POST only when the UI is unlocked and authenticated.

## Reading the setlist: `GET /api/setlist`
The response has these top-level keys: `songs, setlistName, files, isWorking, isCountingIn, activeSongId, queuedSongId, activeCueId, queuedCueId, queuedCueType, isJumpingToQueued, loopBracket, ..., remainingTimeInSet`.

Each entry in `songs[]` is a locator ("cue"). For example:
```json
{ "type":"cue", "id":"57856", "time":57856, "songType":"song",
  "meta": { "raw":"9 To 5", "name":"9 To 5" },
  "cue": { "id":"live_2331868192", "name":"9 To 5", "time":57856 },
  "internalMeta": { "id":"98687834-…", "time":57856, "lastKnownName":"9 To 5",
                    "skipped":false, "order":1, "lastKnownLiveId":"live_2331868192" },
  "isSkipped":false, "startTime":57856, "endTime":58192, "duration":192, "tempo":105 }
```
- `id` is the song's start time in beats, as a string. `activeSongId` refers to it.
- `internalMeta.id` is AbleSet's stable UUID for the song.
- `internalMeta.order` and `internalMeta.skipped` are the setlist itself. A song with `skipped:true` is not in the setlist; the setlist editor shows it greyed out.

The current project's setlist is "Master Setlist". It has 246 cues: 124 songs, and the rest are End or Stop markers. All 124 songs are in the setlist, and none are unused.

## Adding a song: `insertSongAfterCurrent`
This is the web app's own function behind "Add a Song". It works out the whole new order **in the browser** and sends it to the server:

1. If the song is already next, it does nothing.
2. It takes the visible setlist without the song, then inserts the song **right after the current song**, with `skipped:false`.
3. It builds `metaMap = [{ time, id: internalMeta.id, skipped, order: index }, …]`.
4. It sends **`POST /api/setlist/setCueMeta`** with body `{ "metaMap": [...], "setlistName": <optional> }`.
5. If nothing was playing, or the setlist was empty, it also jumps to that song.

So **the "insert after current song" behavior is confirmed in the code**. The docs' "added to the end" describes the "+" button in the setlist editor.

### Related commands found
- `setlist/clearCueMeta`: resets the setlist.
- `setlist/saveSetlist {name, setlist, oldName?}`: saves a named setlist file.
- `GET /api/setlist/get/<file>`: reads a saved setlist file.
- `POST /api/setlist/makeSetlist`: used when importing a setlist.
- `setlist/getCueTimes`, `setlist/setLocatorsFromClips`, `setlist/removeClipLocators`, `setlist/setClipColorsFromNames`.

## What Limelton needs to do
1. `GET /api/setlist` returns the songs, the current order and the active song.
2. Match the requested title against `songs[].meta.name` where `songType == "song"`. Titles here can end in `*`, for example `Thriller*`, so remove that before matching.
3. Rebuild the order exactly as `insertSongAfterCurrent` does, then `POST /api/setlist/setCueMeta`.
4. Confirm the change with `GET /api/setlist` again, or by listening to the Socket.IO `setlist` namespace for `cuePoints`.

## Live test results (2026-12-14, Live stopped)

Before testing, I saved a snapshot of the setlist (it is the test fixture in `tests/`). AbleSet wouldn't save a setlist file because the Live project itself hasn't been saved yet.

1. **Removing songs in the setlist editor.** I removed Zombie, Wonderwall and Wicked Game, then clicked ✓. Edits stay in the browser until ✓ is clicked, and then the editor sends one `POST /api/setlist/setCueMeta`:
   - The body is `{ metaMap: [...all 246 cues...], setlistName: "Master Setlist" }`.
   - Each entry is `{ id, time, order, skipped, lastKnownName, lastKnownLiveId }`.
   - Removed songs are sent with `skipped: true`.
2. **Adding a song with Add a Song.** I added Zombie through the dialog. It sends one `POST /api/setlist/setCueMeta`:
   - The body is `{ metaMap: [...] }` with **only the 122 visible entries**, each `{ time, id, skipped, order }`. There's no `setlistName`.
   - Songs left out of `metaMap` stay skipped, so a partial `metaMap` is safe.
   - Headers: `Content-Type: application/json` and `X-UUID: <random>`. No Authorization header, because no password is set.
   - Result: Zombie was inserted right after the current song, Crazy Fingers.
3. **The same call sent directly from outside the browser.** A small PowerShell script called `GET /api/setlist`, built the order, then sent `POST /api/setlist/setCueMeta`. **It worked.** Wonderwall is now next after Crazy Fingers, and the web page updated straight away over Socket.IO.
   - Title matching ignored upper and lower case and a trailing `*`.
   - The guard for a song that's already next works.
   - No browser, no cookies and no token were needed.

**Current state:** Crazy Fingers (current) → Wonderwall → Zombie. Wicked Game is still out of the setlist, kept for the during-playback test.

### Design finding: queue order
"Insert after current" is last in, first out. A second request goes ahead of the first: Wonderwall now comes before Zombie. **Limelton should insert after the last song it added that hasn't played yet**, so requests play in the order they arrive (or in LimeDJ's queue order). That's easy, because Limelton builds `metaMap` itself.

## Playback test (2026-12-14)

With Crazy Fingers playing, I added Wicked Game with that script and read the playhead (`/api/global/status` → `songTime`) about every 220 ms for 3 seconds before and 4 seconds after the request.

- **The playhead didn't jump.** Every interval matched the tempo to within 0.05 beats, and none was off by more than 1 beat. The one longer gap is just the time the request took (about 0.6 s, including starting the script), and its beats match the tempo exactly.
- **Playback never stopped.** `isPlaying` stayed true throughout.
- **AbleSet's state was right afterwards.** `/setlist/nextSongName` changed to **Wicked Game**, `/setlist/songCount` went to 124, and nothing was queued.
- **AbleSet's log was clean.** It recorded "Cue meta has changed, sending updates..." along with the request body and where it came from. The only warnings were "No project folder detected", which come from the Live project not being saved, not from this change.
- **Not yet confirmed by listening:** an audible check, and the actual change from Crazy Fingers to Wicked Game at the end of the song. Crazy Fingers is the last locator in the project, so reaching its end needs a longer run.

**Current state:** Crazy Fingers (current) → Wicked Game → Wonderwall → Zombie. Playback is paused.

## Risks and open questions
- **The API is undocumented.** Pin the AbleSet version and check `/version/app` (over OSC) or `/api/global/status` when Limelton starts.
- **A race with someone editing the setlist in the UI at the same moment.** Reading, modifying, then writing isn't atomic. Read again just before writing, and compare afterwards.
- **Behavior during playback**, such as whether a queued jump survives the change, still needs testing.
- **The setlist lives in the Live project.** Changes are lost if the project is reloaded without saving.

## Next steps
1. Listen to a full song change into a song Limelton added, with a song that isn't the last one in the project.
2. Test with a jump already queued, to see whether `setCueMeta` cancels it.
3. Restore the original order from the snapshot, or leave the test order in place.
