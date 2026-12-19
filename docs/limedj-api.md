# LimeDJ API probe (2026-12-14)

Source: the API page in the LimeDJ account dashboard (Beta), plus live calls made with an account key.
The key itself is not stored in this repo. Limelton should keep it in Windows Credential Manager (or DPAPI), never in a config file.

## Endpoints (read-only; "write: coming soon")

| Call | Notes |
|---|---|
| `GET https://app.limedj.com/api/v1/shows?status=Active&limit=50[&cursor=]` | Lists shows. Paged with `paging.next_cursor`. |
| `GET https://app.limedj.com/api/v1/shows/{show_token}/requests?limit=200[&cursor=]` | Requests for one show, newest first. Default page size 25; `limit` goes up to 200 (larger values are capped at 200, checked 2026-12-15). Limelton reads one 200-request page every poll and every page once a minute. |

Auth: `Authorization: Bearer <key>`, `Accept: application/json`. Responses are `{ "data": [...], "paging": { "limit", "next_cursor" } }`.

## Verified live

- Both endpoints return 200 with the key.
- One active show existed; its request list was empty, so the request fields below were first taken from the docs.
- **Rate limit:** headers say `X-RateLimit-Limit: 60` per ~1-minute window; the docs say 20/minute. Plan for 20.
- **ETag / If-None-Match: don't use it.** An unchanged request list returns `304 Not Modified` with no body, and a 304 still counts against the rate limit. Worse, in the 2026-12-15 live test LimeDJ kept answering 304 after a request was marked Not Available, so the veto never arrived. A plain GET returned the new status. Limelton always does a plain GET.
- Server: LiteSpeed, PHP 7.3. CORS is open (`*`), GET only.

## Request fields (from docs)

`show_name, show_venue, show_token, request_song ("Artist - Title"), request_name, request_status, request_date (ISO, GMT), votes, spotify_uri, bpm, key, key_camelot, request_type (DJ | Karaoke)`

`request_status`: `requested`, `not_available`, `deleted`, `playing_now`, `played`.

## What this means for Limelton

1. **No request ID.** Dedup has to use a composite key: `show_token + request_date + request_name + request_song`. Store it in SQLite. Collisions would need the same person to request the same song in the same second.
2. **Song text is "Artist - Title" in one field.** Matching: normalize (case, punctuation, trailing `*`), try the whole string, then the part after the first `" - "`, against AbleSet names plus an alias table.
3. **Requests outside the song list** may arrive with a `spotify_uri` and no AbleSet match. Limelton skips and logs them.
4. **Approval trigger:** the API has no visibility/approved field. Usable signals are `request_status` (e.g. `playing_now`) or "every `requested` that matches". Whether Invisible Requests are hidden from the API is untested.
5. **Polling:** one show every 5 s = 12 calls/min, inside 20/min. Re-list shows only every few minutes or on startup. Back off on 429.
6. **No write API**, so Limelton can't mark requests as played in LimeDJ; that stays manual for now.

## Test show results (2026-12-14)

Test show: a show using a song database uploaded as CSV, with "Use Song Database" and "Database Requests Only" on. Requests are only accepted once "Accept requests" is on in Show Settings.

- `request_song` is exactly `"<CSV Artist> - <CSV Title>"`, e.g. `"The Cranberries - Zombie"`. Taking the text after the first `" - "` gives the exact AbleSet name.
- `bpm` comes from the CSV's Tempo column. `key`, `spotify_uri` and `request_type` are empty strings for database songs.
- `request_name` is whatever the requester typed (e.g. "Test 1" with a space), so don't rely on it beyond dedup.
- The list is sorted **newest first**. Limelton must process oldest first to keep requests FIFO.
- Requests have no position or order field (checked 2026-12-16): reordering the list in LimeDJ is not visible through the API.
- Text fields (`request_song`, `request_name`, `show_name`, `show_venue`) are HTML-encoded: an apostrophe arrives as `&#39;`. Decode them.
- A **duplicate request** depends on the show's repeat-request setting. With "once every 30 minutes" it was refused in the audience UI. With repeats always allowed (2026-12-15), a second Zombie from Test6 arrived as its **own entry** with its own `request_date`, `votes` 0, and the earlier Zombie untouched. No merging or vote bump.
- A **song not in the database** can't be requested with Database Requests Only on.
- Rate-limit headers showed `Remaining: 60` again a few minutes later, so the window does reset.

### Status changes (same day, after dashboard edits)

| Request | Dashboard action | API `request_status` | `request_date` |
|---|---|---|---|
| Zombie | none | `requested` | unchanged |
| Wonderwall | Playing Now | `playing_now` | unchanged |
| Mr. Brightside | none (no obvious "Played" control) | `requested` | unchanged |
| Creep | Not Available | `not_available` | unchanged |
| Torn | deleted | `deleted` (still listed) | unchanged |

- `request_date` stays the same through status changes, so the composite dedup key holds.
- Deleted requests **stay in the list** with status `deleted`. Limelton sees vetoes instead of having requests silently vanish.
- There's no direct "Played" control in the dashboard. Likely `played` is set when another request is marked Playing Now; untested.

## Still to test
- Whether Invisible Requests show up in the API.
- How votes appear when the audience upvotes a request.
