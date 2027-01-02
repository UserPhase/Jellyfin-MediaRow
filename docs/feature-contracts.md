# Mediarow Feature Contracts

Single source of truth for expected behavior, wire contracts, performance budgets, security invariants, and verification guardrails in `jellyfin-mediarow-publish`.

**Status legend:**
- `[Implemented]` — Implemented in the current codebase and verified by automated `.NET` / Node.js tests.
- `[Implemented — Live-Device Pending]` — Implemented and unit-tested on the server/script contract, but end-to-end client behavior depends on live Jellyfin server/client quirks and still requires real-device verification.
- `[Target]` — Desired behavior not yet implemented or only partially covered in the current codebase (agents must not assume it already exists).

---

## C1. Poster Click & Details Page

### C1.1 Poster Click Resolution & Recovery
- `[Implemented]` Clicking any poster across **Home**, **See All**, **Search**, **App Libraries**, **Continue Watching**, or **Next Up** opens the native Jellyfin details page (`#/details?id=...` in Web; standard `GetItem` / `GetItems?ids=` in native clients), even for cold/unpersisted virtual titles:
  - Web Home / See All cards call `POST /Mediarow/Playback/Resolve/{itemId}` (`MediarowController`) before navigating to the resolved native ID.
  - Native/search/library lookups resolve cold virtual `Movie`, `Series`, and `Episode` items transparently in `ItemLookupFilter` (`GetItem`, `GetItemLegacy`, `GetItemByNameType`, and `GetItems` with `ids`).
  - After cache expiry or server restart, `ItemLookupFilter`, `DynamicItemEndpointsFilter`, `AioStreamsPlaybackFilter`, and `MediarowController` fall back to user-scoped `VirtualResumeTracker` snapshots without writing per-user data into shared `DynamicItemCache`, always enforcing `UserPermissionGuard.CanView`.

### C1.2 First-Open Version Picker (AIOStreams)
- `[Implemented]` Opening a persisted AIOStreams `Movie` or `Episode` details page populates `BaseItemDto.MediaSources` on the **first open** via a bounded wait (`AioStreamsDetailsLookupTimeoutMs`, clamped by `AioStreamsLookupTimeoutMs`) coalesced with background prefetch and in-flight addon lookups.
- `[Implemented]` If the addon times out or fails, the details page still loads promptly without erroring while any in-flight lookup completes in the background.
- `[Implemented]` Selecting a specific AIOStreams version alias (`GET /Users/{u}/Items/{sourceId}`) resolves back to the owning native library item in `ItemLookupFilter` so playback and watch state belong to the real item.

### C1.3 Cast, Crew & Virtual Filmographies
- **Performance ceiling (mandatory invariant):** Populating cast/crew must add **zero extra blocking HTTP requests** on `GetItem` or `PlaybackInfo`, and no NFO generation or metadata scraping may delay first-open Time-to-First-Frame (TTFF) or details navigation.
- `[Implemented]` **First-click cast/crew & deterministic Person IDs:** `SearchResultFactory` populates `BaseItemDto.People` (actors, directors, writers, producers) from the single metadata response already fetched (TMDB `append_to_response=credits,...` or Stremio `meta.Cast`/`Director`/`Writer`), preferring existing native Jellyfin `Person` entities (matched by TMDB provider ID or name) and minting namespace-separated deterministic virtual Person IDs with cached headshot URLs (`ImageFilter`) only for unpersisted cast/crew.
- `[Implemented]` **First-open persisted movies & series:** Initial movie `.nfo` generation in `PersistenceService` emits `<actor>` (with `<name>`, `<role>`, `<thumb>`), `<director>`, and `<credits>` without `<lockdata>true</lockdata>`, while `ItemLookupFilter` overlays cached `TitlePeople` onto newly imported movies when `dto.People` is empty (in-memory only, zero DB writes or background refresh lock races). Persisted series write lightweight locked NFOs for fast availability and unlock/refresh cast/artwork asynchronously in the background.
- `[Implemented]` **On-demand virtual Person profiles & full filmographies (`PersonFilmographyService`, `PersonFilmographyFilter`, `ItemLookupFilter`, `TmdbClient`):**
  - `GET /Users/{u}/Items/{personId}` and `GET /Items/{personId}/Images/Primary` are intercepted for virtual Person IDs only (native `Person` entities pass through to Jellyfin normally, with `ItemLookupFilter` ensuring `MovieCount >= 1` and `SeriesCount >= 1` on permitted `Person` DTOs when TMDB is configured—zero extra HTTP calls—so Jellyfin Web's `itemsByName.js` renders both Movies and Shows shelves even when an actor is only linked to one media type locally); `GET /person/{tmdbPersonId}` is fetched on demand for virtual Persons with hardened `OutboundHttpSecurity` transport, bounded timeout/JSON cap, in-flight coalescing, short negative TTL on transient `429`/5xx errors, and no cache poisoning on caller cancellation.
  - `GET /Users/{u}/Items?personIds={personId}` uses TMDB `combined_credits` as the primary filmography index (cast + crew movies and TV show-level credits; per-episode/season accuracy for cameos/anthologies is not guaranteed), merges with local library items, deduplicates by TMDB/IMDb ID so saved titles never appear twice, writes zero `.strm` files for browsing, and enforces `UserPermissionGuard` authorization/parental controls:
    - **Default ordering & explicit sort parity:** Defaults to reverse-chronological year order — released titles newest-first, upcoming/unreleased titles grouped cleanly after released (soonest-first), and undated titles pushed to the end (with local/saved items prioritized on ties). Explicit client `sortBy`/`sortOrder` parameters (e.g., `SortName`, `ProductionYear`, `PremiereDate`, `CommunityRating`) override default ordering while keeping undated titles at the end on year/date sorts and preserving exact `startIndex`/`limit` (including `limit=0` with deduplicated `TotalRecordCount`), `includeItemTypes`, `years`, `genres`, `fields`, and personal-only filter bypass.
    - **Signal-first curation (non-destructive):** By default, deprioritizes/filters obvious noise (`video: true` compilations, shorts, TV Talk/News genres `10767`/`10763` without a primary creative crew role, Self/Archive/Uncredited/Host/Guest cast noise, crew Thanks/Archive credits, low-vote cast-only documentaries, single-episode TV guest spots, and posterless low-vote filler) while always surfacing saved local library items and falling back to all credits if zero stronger credits exist. Completionists can opt in to all `combined_credits` non-destructively via `IncludeAllFilmographyCredits` in plugin settings or `?includeAllCredits=true` per request.
    - **Bounded off-hot-path provider enrichment:** When a Stremio/Cinemeta catalog provider is configured, already-cached provider metadata (IMDb ID, poster/rating fallback) is applied synchronously with zero extra HTTP calls, and at most 3 IMDb-backed items missing poster/rating per call are queued asynchronously off the hot path with bounded concurrency (2 slots), 6 s timeout, and cached hit/negative TTLs (never firing unbounded per-item HTTP fan-out during initial rendering).
- `[Implemented — Live-Device Pending]` **Cross-client cast card & filmography rendering:** Clickable cast/director cards, headshots, and `personIds` filmography shelves across Jellyfin Web, JMP, Android, Android TV, Swiftfin, and Findroid are best-effort until verified live on each client app.

---

## C2. Cross-Client Playback Parity

Target clients: **Jellyfin Web**, **Jellyfin Media Player (Desktop / mpv)**, **Jellyfin Android (WebView + ExoPlayer)**, **Jellyfin Android TV (Kotlin / Leanback)**, **Swiftfin / iOS**, and **Findroid**.

### C2.1 `PlaybackInfo` & `OpenLiveStream` Parity
- `[Implemented]` `AioStreamsPlaybackFilter` supports `POST /Items/{id}/PlaybackInfo` (`GetPostedPlaybackInfo`), `GET /Items/{id}/PlaybackInfo` (`GetPlaybackInfo`), and `POST /LiveStreams/Open` (`OpenLiveStream`).
- `[Implemented]` Query arguments take precedence over `PlaybackInfoDto` body properties only when non-whitespace, so an empty query parameter (`?mediaSourceId=`) never shadows a body value.
- `[Implemented]` A `mediaSourceId` matching `itemId` or `originalItemId` (static `.strm` default, any GUID casing/format) is treated as default candidate selection (`candidates[0].Id`) without forcing a cache-evicting upstream refresh.
- `[Implemented]` Client-supplied `mediaSourceId` values are canonicalized to the matched candidate's exact casing (in both query arguments and `PlaybackInfoDto.MediaSourceId`) so Jellyfin's case-sensitive `MediaInfoController` lookup always invokes `OpenMediaSource`.
- `[Implemented]` Direct `PlaybackInfo` calls that skip `GetItem` (virtual `Movie` or `Episode` IDs) resolve to the persisted native item before source negotiation.

### C2.2 Direct Play, Device Profiles & Server-Proxy Transparency
- `[Implemented — Live-Device Pending]` **Honest probed metadata & `DeviceProfile` negotiation:** `OpenMediaSource` probes the selected file (`ffprobe`) and populates `MediaSourceInfo` with real `MediaStreams`, `Container`, `Formats`, `Bitrate`, `Size`, and `RunTimeTicks` so Jellyfin evaluates the client's `DeviceProfile` against the probed `MediaSourceInfo` metadata on `POST /PlaybackInfo`. Non-HLS streams advertise `SupportsDirectPlay = true` while HLS/DASH manifests keep `SupportsDirectPlay = false`, so **Jellyfin Media Player (`mpv`)**, **Android TV**, **Swiftfin**, **Findroid**, **Android (ExoPlayer)**, and **Web** negotiate Direct Play, remux, or transcode honestly without silent failures or unnecessary full transcodes.
- `[Implemented — Live-Device Pending]` **Cloned client DTO routing & loopback scrubbing:** `AioStreamsPlaybackFilter` clones returned `MediaSourceInfo` DTOs (never mutating the live `RemoteStream.MediaSource` inside `IMediaSourceManager`) so:
  - Relayed non-HLS streams—and non-relayed non-HLS Direct Play streams on **Jellyfin Android** mobile (avoiding ExoPlayer's `MediaProtocol.Http` → `APPLICATION_M3U8` bug)—present `Protocol = MediaProtocol.File`, `IsRemote = false`, and a non-loopback display `Path`, routing clients cleanly through Jellyfin's `/Videos/{id}/stream?static=true` server-side remote proxy rather than raw `127.0.0.1` URLs.
  - Relayed HLS manifests scrub `127.0.0.1` from client-visible `Path` while keeping `SupportsDirectPlay = false` so clients consume Jellyfin's server-generated `TranscodingUrl`.
- `[Implemented]` **`/Videos` static stream bridging:** For `Videos` stream requests (`GetVideoStream`, `GetVideoStreamByContainer`, `HeadVideoStream`, `HeadVideoStreamByContainer`) with `static = true`:
  - Missing `liveStreamId` is attached from the active stream registry (unauthenticated requests require an exact `playSessionId`; authenticated requests may fall back to `(itemId, mediaSourceId)` with `UserPermissionGuard` and `IsVisibleStandalone` checks).
  - Whether `liveStreamId` was missing or already supplied, virtual `itemId` is remapped to the native library `ItemId` and `mediaSourceId` casing is canonicalized.

### C2.3 Secondary Endpoint Wire Contracts
- `[Implemented]` `DynamicItemEndpointsFilter` returns Jellyfin-compliant wire types for dynamic items:
  - `GetIntros`, `GetSimilarItems` → `QueryResult<BaseItemDto>` (`Items = []`, `TotalRecordCount = 0`).
  - `GetThemeMedia` → `AllThemeMediaResult`.
  - `GetThemeSongs`, `GetThemeVideos` → `ThemeMediaResult`.
  - `GetSpecialFeatures`, `GetLocalTrailers` → `BaseItemDto[]`.
- `[Implemented]` `SeasonEpisodeFilter` handles `TvShows` (`GetSeasons`, `GetEpisodes`, `GetNextUp`) and `Items` (`GetItems` / `GetItemsByUserIdLegacy` with `parentId`), including Android TV `startItemId` reordering and virtual→native series/season resolution.

---

## C3. Playback Speed, Relay & Recovery

### C3.1 Cold-Open TTFF & Concurrency Bounds
- `[Implemented]` **No unbounded fan-out or cold-open stalls:**
  - Single-pass catalog enrichment with per-title in-flight coalescing across `PlaybackItemResolver` and `AIOStreamsClient` (bounded concurrent upstream lookup slots, short-circuit cooldown after repeated transient failures).
  - Narrow lock scope in `PlaybackItemResolver`: serialization covers only library import registration, never upstream metadata fetches or polling waits.
  - No full-series synchronous online metadata scraping before Episode 1 can play: series `.strm` files and lightweight NFOs are imported directly while full online metadata refreshes in the background.
- `[Implemented]` **Single-candidate probing & non-blocking open:**
  - Only the selected candidate is probed via `ffprobe` (shared in-flight probe coalescing between background warm-up and Play, cached by stable source ID).
  - `OpenMediaSource` never blocks on synchronous database writes (runtime persistence runs asynchronously).
  - Bounded candidate fallback and refresh cooldown prevent upstream cascades; relay tickets are registered lazily only when probing/opening and revoked on close or unconsumed preflight cleanup.

### C3.2 Loopback Relay, Seeking, Recovery & Security
- `[Implemented]` `AioStreamsSourceController` (`GET`/`HEAD /Mediarow/AIOStreams/Source/{ticket}`) accepts direct loopback requests only (loopback IP, loopback `Host`, zero forwarding headers `X-Forwarded-*`/`X-Real-IP`/`Forwarded`).
- `[Implemented]` Streams zero-buffer (`ResponseHeadersRead`) with an idle-read stall watchdog and clean abort on client disconnect.
- `[Implemented]` Preserves `206 Partial Content`, `Content-Range`, `Accept-Ranges`, `ETag`, `Last-Modified`, `Range`, and `If-Range`, omitting stale `If-Range` after expired-link recovery so range seeking succeeds against newly signed URLs.
- `[Implemented]` Recovers expired links (`401`/`403`/`404`/`410`) by re-resolving the same file identity (`StableKey`), retries transient `408`/`429`/`5xx` once, re-fetches extensionless HLS manifests when a ranged probe returns `206`, isolates multi-viewer tickets, and cascade-revokes rewritten HLS child tickets.
- `[Implemented]` **SSRF & header safety (`OutboundHttpSecurity`):** Hardened HTTP handler disables automatic redirects, validates every redirect hop and resolved DNS IP against loopback/private/CGNAT/link-local/NAT64-mapped ranges (cloud metadata `169.254.0.0/16` and `fe80::/10` are always blocked), allows private origins only via explicit admin opt-in (`TrustedStreamProxyHosts`, `AllowConfiguredAioStreamsOrigin`, `AllowLoopbackOutboundForTesting`), and strips disallowed hop-by-hop/routing headers without dropping otherwise valid streams.
- `[Implemented]` **Reparse-point safety (`PersistenceService`):** Blocks symlinks/junctions inside managed library roots while stopping ancestor reparse walks at the configured library root so symlinked NAS/Docker mounts above the root remain supported.

---

## C4. Watch State, Continue Watching & Next Up

### C4.1 Continue Watching, Next Up Removal & Multi-User Isolation
- `[Implemented — Live-Device Pending]` **Jellyfin Web `.actionSheet` menu (`mediarow-home.js`):** Injects native-styled **Remove from Continue Watching** / **Remove from Next Up** (and multi-select bulk removal) strictly on Continue Watching and Next Up cards, defers to Jellyfin Enhanced on native rows when enabled (while preserving Mediarow's virtual CW row), avoids detaching `.dialogContainer` mid-animation, and evicts in-memory TanStack Query caches plus IndexedDB (`keyval-store`/`keyval`/`jellyfin-query-cache`) so removals hold across refreshes.
- `[Implemented]` **Server endpoints & trailing-event suppression (`MediarowHomeController`, `HomeRowVisibilityFilter`, `VirtualPlaybackProgressFilter`):**
  - `POST /Mediarow/Home/ContinueWatching/Hide/{itemId}` and `POST /Mediarow/Home/NextUp/Hide/{itemId}` (used by `.actionSheet`) hide items non-destructively per user, emit `Cache-Control: no-store`, preserve native watch history, and auto-unhide on an explicit new `ReportPlaybackStart`.
  - `DELETE /Mediarow/Home/ContinueWatching/{itemId}` (used by Mediarow's virtual CW row) and `DELETE /Mediarow/Home/NextUp/{itemId}` additionally clear native `PlaybackPositionTicks = 0` without altering `Played`/`IsFavorite`.
  - Continue Watching hide/delete paths (and `DELETE /Mediarow/Home/NextUp/{itemId}` for native episodes) register a **2-minute dismissal suppression window** in `VirtualResumeTracker` so trailing `ReportPlaybackProgress` or `ReportPlaybackStopped` reports after removal cannot resurrect a dismissed item; Next Up hides stay suppressed across trailing progress/stop reports via `HiddenNextUpIds` (auto-unhiding only on an explicit new `ReportPlaybackStart`).
- `[Implemented]` **Server-side per-user isolation:** All resume snapshots, dismissals, and hidden lists are scoped per `UserId` via `UserPermissionGuard` and never leak across accounts.
- `[Target]` **Same-browser account-switch DOM/cache teardown:** `mediarow-home.js` re-keys cached `homesection{N}` display preferences on `userId` change and rebuilds rows on `hashchange`, but does not yet explicitly listen for `localusersignedout` or stamp/verify `userId` on the mounted `.mediarowHomeRows` container to guarantee zero stale DOM or browser query-cache bleed on in-place account switches without a hash change (requires live multi-account browser testing).

### C4.2 Query Semantics & Binge Auto-Advance
- `[Implemented]` `SeasonEpisodeFilter` honors `enableResumable=false` on both global and per-series `TvShows.GetNextUp` so Continue Watching and Next Up do not duplicate in-progress episodes.
- `[Implemented]` `AppLibraryFilter.QueryItems`, `SeasonEpisodeFilter.HandleGetEpisodes`, and `SearchActionFilter` honor `limit=0` (returning `Items = []` with accurate `TotalRecordCount`; `SearchActionFilter` keeps Jellyfin's local query count-only even when `startIndex > 0` while `MediarowService.SearchAsync` deduplicates overlapping library titles via provider IDs).
- `[Implemented]` `SearchActionFilter` bypasses virtual augmentation on personal-only filters (`isFavorite`, `isPlayed`, `IsFavorite`/`IsFavoriteOrLikes`/`Likes`/`IsPlayed`/`IsResumable`) and post-filters dynamic results against `years` and `genres`.
- `[Implemented — Live-Device Pending]` **Binge / Auto-Advance:** `mediarow-home.js` drives a Netflix-style credits countdown on `.upNextContainer` / `.btnStartNow` (respecting pause state), while `LanguagePlaybackStartConsumer` and `LanguageTrackChangeConsumer` prefetch `episode + 1` streams in the background.

---

## C5. Tracks, Subtitles & Intro Skipper

### C5.1 Audio & Subtitle Track Selection and Delivery
- `[Implemented]` **Preflight & `OpenMediaSource` selection:**
  - `LanguagePreferenceFilter` (MVC order `1`, after `AioStreamsPlaybackFilter` order `0`) applies per-user or shared (`PlaybackLanguageScope`) audio/subtitle preferences and `SeriesLanguageMemory` overrides on `POST /Items/{id}/PlaybackInfo` (all items) and `GET /Items/{id}/PlaybackInfo` (static non-AIOStreams items), tagging cached `TrackDecision` entries with `MediaSourceId`.
  - On `GET /Items/{id}/PlaybackInfo` for AIOStreams items, `LanguagePreferenceFilter` skips probing `candidates[0]` because Jellyfin's `GET` action cannot open a live stream or accept stream indices; `OpenMediaSource` applies `TrackLanguageSelector` (`DefaultAudioStreamIndex` and `DefaultSubtitleStreamIndex`) directly on the opened candidate during `POST /LiveStreams/Open`.
  - `TrackLanguageSelector` respects `SubtitleMode` (`Default`, `WhenNeeded`, `ForcedOnly`, `Always`, `Off`), `UnderstoodAudioLanguages`, `PreferNonForcedSubtitles`, and `PreferForcedWhenAudioMatches` so subtitles are never forced on when disabled or when the spoken audio is already understood.
- `[Implemented]` **Post-start correction safety:** `LanguagePlaybackStartConsumer` (`CorrectTracksAfterPlaybackStart`, default `true`) waits for player initialization, re-reads live `SessionInfo`, verifies `decision.MediaSourceId` matches the playing source, checks `SupportedCommands`, and only sends `SetAudioStreamIndex`/`SetSubtitleStreamIndex` when the active track differs and was not manually selected. `LanguageTrackChangeConsumer` applies a startup grace period so automated switches or companion plugins (e.g., Language Failover) are not misrecorded as manual series overrides.
- `[Implemented]` **Virtual-item external subtitle delivery:** `SubtitleFilter` serves `.vtt` and `.js` (TrackEvents JSON) subtitles for virtual items with `X-Content-Type-Options: nosniff`, `UserPermissionGuard` authorization, and `SubtitleService` file-size, symlink, and cache-root containment guards.
- `[Implemented — Live-Device Pending]` **Cross-client embedded & external subtitle playback:** Embedded and external subtitles must work reliably across Direct Play, remux, and transcode on **Web**, **JMP (`mpv`)**, **Android (ExoPlayer)**, **Android TV**, **Swiftfin**, and **Findroid**.
  - `[Target]` **Relayed live-stream subtitle extraction verification:** Server-side embedded subtitle extraction via Jellyfin's `SubtitleController` when a client requests external text tracks on an active relayed live stream (where the client DTO presents `MediaProtocol.File` while the live `RemoteStream` holds `MediaProtocol.Http`) has not yet been proven on a live Jellyfin server and requires real-device verification (and a bridge if `SubtitleController` does not resolve the active `LiveStreamId`).

### C5.2 Online Skip Segments & Intro Skipper Interoperability
- `[Implemented]` `EnableOnlineSkipSegments` defaults to `false` (strict opt-in).
- `[Implemented]` Zero external HTTP calls occur on `GetItem`, `PlaybackInfo`, or `OpenLiveStream`; `SkipSegmentFilter` sets `HasSegments = true` only when eligible provider IDs exist (`Imdb`/`Tmdb` with season for episodes, `Mal`/`AniList` for season `<= 1` or null, `Tmdb` for movies).
- `[Implemented]` `SkipSegmentFilter` intercepts `GetItemSegments`, `GetPlaybackInfo`, `GetPostedPlaybackInfo`, and `OpenLiveStream`, remapping AIOStreams `MediaSourceId`, Direct anime `MediaSourceId`, active virtual `OriginalItemId`, and cached virtual `Movie`/`Episode` IDs to the native item.
- `[Implemented]` **Local Intro Skipper precedence & persistence:** Foreign segment types always shadow Mediarow rows; core local markers (`Intro` + `Outro` for episodes; `Outro` for movies) skip external lookups unless optional types are explicitly requested; `MediarowSegmentStore` and `MediarowSegmentProvider` (`IMediaSegmentProvider`) persist Mediarow rows in Jellyfin's `MediaSegments` table strictly under Mediarow's provider ID (clamping stored `EndTicks` to `RunTimeTicks`, while cold-miss `Outro` responses retain their extended tail for Up Next triggers).
- `[Implemented]` **Resilient lookup & scheduled sync:** `SkipSegmentService` uses the hardened SSRF-safe HTTP client, bounded per-source and AniList MAL-ID timeouts, cached positive/negative MAL IDs, response size caps, in-flight request coalescing, caller-cancellation protection (never poisoning cache on abort), shorter negative TTL on transient failures/429s, and `IOException` resilience. The configurable **`Mediarow: Sync Skip Segments`** scheduled task (`MediarowSkipSegmentsSync`, default interval **24 hours**) and debounced `ItemAdded` auto-sync pre-warm eligible items with bounded concurrency, pacing, and 429 backoff/early-stop.
- `[Implemented — Live-Device Pending]` Jellyfin Web's skip button keeps Intro/Recap visible Netflix-style, supports hide-before-end / auto-skip settings, and defers cleanly when Intro Skipper manages `.skip-button` (`DeferSkipButtonToIntroSkipper`, default `true`).

---

## C6. Home Rows, Error UX & Testing Guardrails

### C6.1 Home Rows & Disabled-State Cleanup
- `[Implemented]` `MediarowHomeController.GetSections` exposes `HomeRowsEnabled = config.EnableHomeRows`. When `false`, `mediarow-home.js` exits without mounting `.mediarowHomeRows`, moving Recently Added, polling, or showing empty Customize chrome—while keeping credits auto-advance, skip-button handling, `.actionSheet` removal, and poster-play error guards active.
- `[Implemented]` `mediarow-home.js` uses ES5-compatible syntax so legacy webOS/Tizen/Xbox browsers parse it cleanly.

### C6.2 Pre-Play & Playback Error UX
- `[Implemented — Live-Device Pending]` `mediarow-home.js` and `tools/patch-jellyfin-web-playback.cjs` (SHA-256 verified for Jellyfin Web v12.0; unpatched/newer Web builds rely on `mediarow-home.js`'s unhandled-rejection and `playbackManager.play` guards) dismiss `.docspinner` / `loading.hide()` on pre-play/playback errors (`404`, `409`, `502`, `503`, `504`, or empty playable items) and display HTML-escaped retry guidance.
- `[Implemented]` Backend filters (`AioStreamsPlaybackFilter`, `ItemLookupFilter`, `MediarowController`) return structured HTTP `404`/`409`/`502`/`504` JSON `{ Error }` responses (and `PlaybackErrorCode.NoCompatibleStream` when zero compatible sources remain) without leaking private addon URLs or stack traces.

### C6.3 Testing, Build & Contract-Drift Guardrails
- `[Implemented]` `tests/Jellyfin.Plugin.Mediarow.Tests/TestAssemblyConfig.cs` enforces `[assembly: CollectionBehavior(DisableTestParallelization = true)]` so tests touching static `MediarowPlugin.Instance` state stay deterministic.
- `[Implemented]` **Required verification commands before finishing any code change:**
  - `dotnet test tests/Jellyfin.Plugin.Mediarow.Tests/Jellyfin.Plugin.Mediarow.Tests.csproj`
  - `node --test tests/*.test.cjs`
  - `dotnet build Jellyfin.Plugin.Mediarow/Jellyfin.Plugin.Mediarow.csproj -c Release` (`0 warnings, 0 errors`)
- **Contract-drift & `AGENTS.md` hygiene rule:** Any change that alters a route, HTTP status code, cache TTL, authorization/SSRF guard, or default configuration toggle **must** update the matching `C1`–`C6` bullet in this file in the same diff (or mark it `[Target]` if deferred). Keep `AGENTS.md` concise as a pointer to this document rather than duplicating full contract specs there.
