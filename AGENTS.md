# Agent Instructions — `jellyfin-mediarow-publish`

## Mandatory Read First
Before planning, auditing, refactoring, or editing any file in this repository, **read [`docs/feature-contracts.md`](docs/feature-contracts.md) first**.

- Treat `docs/feature-contracts.md` as the single source of truth for behavior, wire contracts, security boundaries, and performance/UX invariants (`C1`–`C6`).
- **Flag conflicts before changing behavior:** If a request or fix conflicts with any `[Implemented]` contract in `docs/feature-contracts.md`, explicitly call it out and confirm intent before changing that behavior.
- **Prevent contract drift:** Whenever a change alters a route, HTTP status code, cache TTL, auth/SSRF guard, or default toggle—or implements a `[Target]` item—update the matching `C1`–`C6` bullet in `docs/feature-contracts.md` in the same diff. Keep this file concise as a pointer to `docs/feature-contracts.md`.

## Core Invariants (Summary)
- **Cross-client playback (`C2`):** Preserve Direct Play, honest `DeviceProfile`/codec negotiation, `PlaybackInfo`/`OpenLiveStream`/`/Videos` parity across Web, JMP (`mpv`), Android (ExoPlayer), Android TV, Swiftfin, and Findroid. Always clone `MediaSourceInfo` before rewriting client-facing DTOs.
- **Cold-open TTFF (`C1`, `C3`):** Keep version lookups bounded/coalesced; never add extra blocking HTTP requests, full-series synchronous scrapes, or blocking DB writes to `GetItem`, `PlaybackInfo`, or `OpenMediaSource`.
- **Security & isolation (`C3`, `C4`, `C5`):** Keep `OutboundHttpSecurity` SSRF/redirect/header protections, loopback-only relay, library-root-bounded reparse checks, and per-user isolation intact. Never store per-user `UserData` in shared `DynamicItemCache`.
- **Tracks, subtitles & Intro Skipper (`C5`):** Preserve embedded/external subtitle selection and delivery, `MediaSourceId`-scoped `TrackDecision`, `EnableOnlineSkipSegments = false` default, zero external HTTP on `GetItem`/`PlaybackInfo`, and local Intro Skipper precedence.
- **Web UX & test isolation (`C6`):** Keep `mediarow-home.js` ES5-safe, `EnableHomeRows = false` clean, `.docspinner` dismissal on `404`/`409`/`502`/`503`/`504`, `ServiceRegistrator` filter ordering, and `TestAssemblyConfig` sequential execution.

## Required Verification Commands
Run from the repository root (`jellyfin-mediarow-publish`) after any code change:

```bash
dotnet test tests/Jellyfin.Plugin.Mediarow.Tests/Jellyfin.Plugin.Mediarow.Tests.csproj
node --test tests/*.test.cjs
dotnet build Jellyfin.Plugin.Mediarow/Jellyfin.Plugin.Mediarow.csproj -c Release
```
