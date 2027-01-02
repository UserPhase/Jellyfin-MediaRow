using MediaBrowser.Model.Plugins;
using Jellyfin.Plugin.Mediarow.HomeScreen;

namespace Jellyfin.Plugin.Mediarow.Configuration;

/// <summary>
/// Preferred provider ID for Embedarr lookups.
/// </summary>
public enum PreferredProviderId
{
    /// <summary>IMDB ID (tt1234567 format). Most widely supported.</summary>
    Imdb = 0,

    /// <summary>TMDB ID (numeric). Available for movies from TMDB.</summary>
    Tmdb = 1,

    /// <summary>TVDB ID (numeric). Available for TV/anime from TVDB.</summary>
    Tvdb = 2,

    /// <summary>AniList ID (numeric). Available for anime from TVDB's remoteIds.</summary>
    AniList = 3
}

/// <summary>
/// Language preference mode.
/// </summary>
public enum LanguageMode
{
    /// <summary>Use the original language from the API (no translation requests).</summary>
    Default = 0,

    /// <summary>Request content in the specified language.</summary>
    Override = 1
}

/// <summary>
/// Stream provider selection for playback.
/// </summary>
public enum StreamProvider
{
    /// <summary>No streaming - just browse metadata.</summary>
    None = 0,

    /// <summary>Use Embedarr API for STRM generation.</summary>
    Embedarr = 1,

    /// <summary>Use URL templates directly for streaming.</summary>
    Direct = 2,

    /// <summary>Use AIOStreams Stremio addon for streaming.</summary>
    AIOStreams = 3
}

/// <summary>
/// API source for content metadata.
/// </summary>
public enum ApiSource
{
    /// <summary>Disabled - don't search this content type.</summary>
    None = 0,

    /// <summary>Use TMDB API.</summary>
    Tmdb = 1,

    /// <summary>Use TVDB API.</summary>
    Tvdb = 2
}

/// <summary>
/// Catalog provider selection for metadata and search.
/// </summary>
public enum CatalogProvider
{
    /// <summary>Use a Stremio addon (Cinemeta, AIOMetadata, etc.) for catalog and metadata.</summary>
    StremioAddon = 0,

    /// <summary>Use TVDB/TMDB APIs directly.</summary>
    Direct = 1
}

/// <summary>
/// Content types allowed in virtual home rows.
/// </summary>
public enum HomeRowContentType
{
    /// <summary>Movies and series.</summary>
    Mixed = 0,

    /// <summary>Movies only.</summary>
    Movies = 1,

    /// <summary>Series only.</summary>
    Series = 2
}

public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets the TVDB API key for TV shows and anime.
    /// </summary>
    public string TvdbApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the TMDB API key for movies.
    /// </summary>
    public string TmdbApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the Embedarr URL for STRM file generation.
    /// </summary>
    public string EmbedarrUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the Embedarr API key (if required).
    /// </summary>
    public string EmbedarrApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the cache TTL in minutes.
    /// </summary>
    public int CacheTtlMinutes { get; set; } = 60;

    /// <summary>
    /// Gets or sets a value indicating whether the plugin is enabled.
    /// </summary>
    public bool Enabled { get; set; } = true;

    // ==================== Catalog Provider Settings ====================

    /// <summary>
    /// Gets or sets the catalog provider for metadata and search.
    /// Direct = use TVDB/TMDB APIs directly.
    /// StremioAddon = use a Stremio addon (Cinemeta, AIOMetadata, etc.).
    /// </summary>
    public CatalogProvider CatalogProvider { get; set; } = CatalogProvider.StremioAddon;

    /// <summary>
    /// Gets or sets the Stremio addon URL for catalog and metadata.
    /// Only used when CatalogProvider is StremioAddon.
    /// Example: https://v3-cinemeta.strem.io or your AIOMetadata instance URL.
    /// </summary>
    public string StremioCatalogUrl { get; set; } = string.Empty;

    // ==================== Direct API Settings (when CatalogProvider=Direct) ====================

    /// <summary>
    /// Gets or sets the API source for movie searches.
    /// </summary>
    public ApiSource MovieApiSource { get; set; } = ApiSource.Tmdb;

    /// <summary>
    /// Gets or sets the API source for TV show searches.
    /// </summary>
    public ApiSource TvShowApiSource { get; set; } = ApiSource.Tvdb;

    /// <summary>
    /// Gets or sets the maximum number of movie search results to return.
    /// </summary>
    public int MaxMovieResults { get; set; } = 20;

    /// <summary>
    /// Gets or sets the maximum number of TV show search results to return.
    /// </summary>
    public int MaxTvShowResults { get; set; } = 20;

    /// <summary>
    /// Gets or sets a value indicating whether to automatically add media to Embedarr
    /// when viewing item details. When false, media is only added on-demand at playback time.
    /// Default is false.
    /// </summary>
    public bool CreateMediaOnView { get; set; } = false;

    // ==================== Stream Provider Settings ====================

    /// <summary>
    /// Gets or sets the stream provider for playback.
    /// None = browse only, Embedarr = use Embedarr API, Direct = use URL templates, AIOStreams = use Stremio addon.
    /// </summary>
    public StreamProvider StreamProvider { get; set; } = StreamProvider.None;

    /// <summary>
    /// Gets or sets the AIOStreams addon URL.
    /// This is the full addon URL including the encrypted configuration.
    /// Example: https://your-aiostreams-instance.example/E2_xxxxx
    /// </summary>
    public string AIOStreamsUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the total AIOStreams addon lookup budget in milliseconds, including the response body and any retry.</summary>
    public int AioStreamsLookupTimeoutMs { get; set; } = 8000;

    /// <summary>Gets or sets the bounded wait in milliseconds for cold movie/episode details stream resolution on first open (0 disables waiting).</summary>
    public int AioStreamsDetailsLookupTimeoutMs { get; set; } = 4000;

    /// <summary>Gets or sets the selected file's probe timeout in milliseconds.</summary>
    public int AioStreamsProbeTimeoutMs { get; set; } = 10000;

    /// <summary>
    /// Explicit opt-in allowing outbound relay/image/probe requests to loopback addresses (for local test fixtures).
    /// Must remain false in production to prevent loopback SSRF.
    /// </summary>
    public bool AllowLoopbackOutboundForTesting { get; set; } = false;

    /// <summary>
    /// Explicit opt-in allowing outbound stream relay/probe requests to the host and port of the configured
    /// <see cref="AIOStreamsUrl"/> even when it resolves to a private LAN, Docker, or Tailscale address.
    /// Cloud metadata / link-local addresses (169.254.0.0/16, fe80::/10) remain blocked.
    /// </summary>
    public bool AllowConfiguredAioStreamsOrigin { get; set; } = false;

    /// <summary>
    /// Optional comma-, semicolon-, or newline-separated list of admin-trusted self-hosted stream proxy hosts
    /// or origins (e.g., "192.168.1.10, stremthru:8080, https://mediaflow.lan:8888") permitted to resolve to
    /// private LAN, Docker, Tailscale (CGNAT), or ULA addresses. Link-local/metadata addresses remain blocked.
    /// </summary>
    public string TrustedStreamProxyHosts { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets whether every AIOStreams stream is relayed through this server so expired signed links are
    /// re-resolved mid-playback (401/403/404) and transient upstream errors are retried. Costs direct play: clients
    /// stream through Jellyfin instead of straight from the upstream host.
    /// </summary>
    public bool EnableStreamRecovery { get; set; } = true;
    /// <summary>
    /// Gets or sets whether to probe HLS streams for accurate duration.
    /// When enabled, fetches m3u8 playlists to determine exact runtime.
    /// This helps with scrubbing on Android TV and other players.
    /// Disable if experiencing playback issues with token-based streams.
    /// Default: false (disabled)
    /// </summary>
    public bool EnableHlsProbing { get; set; } = false;

    /// <summary>
    /// Gets or sets the original-language fallback for legacy configurations without a playback language scope.
    /// </summary>
    public bool PreferOriginalLanguageStreams { get; set; } = true;

    /// <summary>Gets or sets the active scope. An absent value preserves the previous AIOStreams fallback.</summary>
    public PlaybackLanguageScope? PlaybackLanguageScope { get; set; }

    /// <summary>Gets or sets the audio and subtitle preferences used for all accounts in Everyone mode.</summary>
    public PlaybackLanguagePreference? SharedPlaybackLanguagePreference { get; set; }

    /// <summary>
    /// Gets or sets per-user audio/subtitle language preferences, applied to every video the user plays.
    /// </summary>
    public List<UserLanguagePreference> UserLanguagePreferences { get; set; } = new();

    /// <summary>
    /// Gets or sets whether Mediarow sends a track-switch command after playback starts when a client
    /// ignored the preferred tracks chosen by the server.
    /// </summary>
    public bool CorrectTracksAfterPlaybackStart { get; set; } = true;

    /// <summary>
    /// Gets or sets whether episodes without intro/credits markers look them up online via AniSkip, TheIntroDB,
    /// IntroDB, and AniList. Opt-in only (disabled by default) because lookups send episode provider IDs to third-party services.
    /// </summary>
    public bool EnableOnlineSkipSegments { get; set; } = false;

    /// <summary>
    /// Gets or sets whether Jellyfin Web shows the skip and next-episode buttons in a Netflix-like style.
    /// </summary>
    public bool NetflixStylePlayerButtons { get; set; } = true;

    /// <summary>
    /// Gets or sets how many seconds before the end of an intro/recap/preview the Skip button hides in Jellyfin Web
    /// (0 keeps it visible for the whole segment). The button always shows for at least 5 seconds.
    /// </summary>
    public int SkipButtonHideBeforeEndSeconds { get; set; } = 0;

    /// <summary>Gets or sets whether Jellyfin Web skips intros automatically (server-wide default).</summary>
    public bool AutoSkipIntro { get; set; } = false;

    /// <summary>Gets or sets whether Jellyfin Web skips recaps automatically (server-wide default).</summary>
    public bool AutoSkipRecap { get; set; } = false;

    /// <summary>
    /// Gets or sets whether Mediarow leaves the Skip button alone when Intro Skipper manages it (its File
    /// Transformation skip-button patch or its skip-button CSS with --skip-hide-duration).
    /// </summary>
    public bool DeferSkipButtonToIntroSkipper { get; set; } = true;

    /// <summary>
    /// Gets or sets the URL template for movie streams in Direct mode.
    /// Placeholders: {id} (preferred ID), {imdb}, {tmdb}, {title}
    /// </summary>
    public string DirectMovieUrlTemplate { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the URL template for TV show streams in Direct mode.
    /// Placeholders: {id} (preferred ID), {imdb}, {tvdb}, {season}, {episode}, {title}
    /// </summary>
    public string DirectTvUrlTemplate { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the URL template for anime streams in Direct mode.
    /// Placeholders: {id} (preferred ID), {imdb}, {tvdb}, {anilist}, {season}, {episode}, {absolute}, {audio}, {title}
    /// Use {audio} placeholder for sub/dub selection (replaced with "sub" or "dub").
    /// </summary>
    public string DirectAnimeUrlTemplate { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets whether actor/crew virtual filmographies include all TMDB combined credits
    /// (including shorts, talk/news shows, archive/self appearances, and single-episode TV guest spots).
    /// When false (default), low-signal noise is filtered unless no stronger credits exist.
    /// </summary>
    public bool IncludeAllFilmographyCredits { get; set; } = false;

    /// <summary>
    /// Gets or sets whether to generate stream URLs for unreleased content.
    /// When disabled (default), skips unreleased movies/episodes to prevent playback errors.
    /// When enabled, generates stream URLs regardless of release date.
    /// </summary>
    public bool ShowUnreleasedStreams { get; set; } = false;

    /// <summary>
    /// Gets or sets whether to enable sub/dub audio version selection for anime.
    /// When enabled, shows audio track options for anime episodes.
    /// Requires {audio} placeholder in DirectAnimeUrlTemplate.
    /// Default: false
    /// </summary>
    public bool EnableAnimeAudioVersions { get; set; } = false;

    /// <summary>
    /// Gets or sets the comma-separated list of audio track options for anime.
    /// Each value is substituted into the {audio} placeholder in the URL template.
    /// Default: "sub,dub"
    /// </summary>
    public string AnimeAudioTracks { get; set; } = "sub,dub";

    // ==================== Language Settings ====================

    /// <summary>
    /// Gets or sets the language mode.
    /// Default = use original language from API.
    /// Override = force the specified language.
    /// </summary>
    public LanguageMode LanguageMode { get; set; } = LanguageMode.Default;

    /// <summary>
    /// Gets or sets the preferred language for metadata when LanguageMode is Override.
    /// Uses 3-letter ISO 639-2 codes (eng, jpn, spa, fra, deu).
    /// </summary>
    public string PreferredLanguage { get; set; } = "eng";

    // ==================== Provider ID Preferences ====================
    // These control which ID is used when calling Embedarr for playback.
    // Note: IMDB is the most universally available and recommended default.

    /// <summary>
    /// Gets or sets the preferred provider ID for movie lookups.
    /// Available options: IMDB (from TMDB details), TMDB (always available).
    /// Default: IMDB.
    /// </summary>
    public PreferredProviderId MoviePreferredId { get; set; } = PreferredProviderId.Imdb;

    /// <summary>
    /// Gets or sets the preferred provider ID for TV show lookups.
    /// Available options: IMDB (from TVDB RemoteIds), TVDB (always available).
    /// Default: IMDB.
    /// </summary>
    public PreferredProviderId TvShowPreferredId { get; set; } = PreferredProviderId.Imdb;

    /// <summary>
    /// Gets or sets the preferred provider ID for anime lookups.
    /// Available options: IMDB, TVDB, AniList (all from TVDB RemoteIds).
    /// Default: IMDB.
    /// </summary>
    public PreferredProviderId AnimePreferredId { get; set; } = PreferredProviderId.Imdb;

    // ==================== Helper Methods ====================


    /// <summary>
    /// Gets the 2-letter ISO 639-1 language code for TMDB API.
    /// Returns null if LanguageMode is Default.
    /// </summary>
    public string? GetTmdbLanguageCode()
    {
        if (LanguageMode != LanguageMode.Override)
        {
            return null;
        }

        return PreferredLanguage.ToLowerInvariant() switch
        {
            "eng" => "en",
            "jpn" => "ja",
            "spa" => "es",
            "fra" => "fr",
            "deu" => "de",
            "ita" => "it",
            "por" => "pt",
            "rus" => "ru",
            "zho" => "zh",
            "kor" => "ko",
            "ara" => "ar",
            "hin" => "hi",
            "tha" => "th",
            "vie" => "vi",
            "nld" => "nl",
            "pol" => "pl",
            "tur" => "tr",
            "swe" => "sv",
            "nor" => "no",
            "dan" => "da",
            "fin" => "fi",
            "ces" => "cs",
            "hun" => "hu",
            "ron" => "ro",
            "ell" => "el",
            "heb" => "he",
            "ind" => "id",
            "msa" => "ms",
            "ukr" => "uk",
            _ => "en" // Default to English if unknown
        };
    }

    /// <summary>
    /// Gets the 3-letter ISO 639-2 language code for TVDB API.
    /// Returns null if LanguageMode is Default.
    /// </summary>
    public string? GetTvdbLanguageCode()
    {
        if (LanguageMode != LanguageMode.Override)
        {
            return null;
        }

        return PreferredLanguage;
    }

    // ==================== Subtitle Settings ====================

    /// <summary>
    /// Gets or sets whether to enable automatic subtitle fetching from OpenSubtitles.
    /// </summary>
    public bool EnableSubtitles { get; set; } = false;

    /// <summary>
    /// Gets or sets the OpenSubtitles API key.
    /// Get one at https://www.opensubtitles.com/consumers
    /// </summary>
    public string OpenSubtitlesApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the preferred subtitle languages (comma-separated ISO 639-1 codes).
    /// Example: "en,es,fr"
    /// </summary>
    public string SubtitleLanguages { get; set; } = "en";

    /// <summary>
    /// Gets or sets the maximum number of subtitles to download per language.
    /// Default: 1 (download the best subtitle for each language)
    /// </summary>
    public int MaxSubtitlesPerLanguage { get; set; } = 1;

    /// <summary>
    /// Gets or sets Mediarow's own optional OpenSubtitles username for authenticated downloads.
    /// </summary>
    public string OpenSubtitlesUsername { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets Mediarow's own optional OpenSubtitles password for authenticated downloads.
    /// </summary>
    public string OpenSubtitlesPassword { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets whether to fall back to reading credentials from Jellyfin's OpenSubtitles plugin XML on disk.
    /// Opt-in only (disabled by default) to preserve plugin isolation.
    /// </summary>
    public bool UseJellyfinOpenSubtitlesCredentials { get; set; } = false;

    /// <summary>
    /// Gets or sets the path for caching downloaded subtitle files.
    /// Empty uses Jellyfin's private cache directory.
    /// </summary>
    public string SubtitleCachePath { get; set; } = string.Empty;

    // ==================== Persistence Settings ====================

    /// <summary>
    /// Gets or sets whether to enable persistent library items.
    /// When enabled, clicking on a dynamic item will create .strm files
    /// that become real Jellyfin library items with playback tracking.
    /// </summary>
    public bool EnablePersistence { get; set; } = false;

    /// <summary>
    /// Gets or sets the legacy root folder path for persistent library items.
    /// Empty by default so platforms require explicit absolute Movies/Series/Anime paths when persistence is enabled.
    /// </summary>
    public string PersistentLibraryPath { get; set; } = string.Empty;

    public string MoviesLibraryPath { get; set; } = string.Empty;

    public string SeriesLibraryPath { get; set; } = string.Empty;

    public string AnimeLibraryPath { get; set; } = string.Empty;

    public string GetPersistencePath(string category)
    {
        string configured = category switch
        {
            "movies" => MoviesLibraryPath,
            "tv" => SeriesLibraryPath,
            "anime" => AnimeLibraryPath,
            _ => throw new ArgumentOutOfRangeException(nameof(category))
        };
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim();
        }

        return string.IsNullOrWhiteSpace(PersistentLibraryPath)
            ? string.Empty
            : Path.Combine(PersistentLibraryPath.Trim(), category);
    }

    /// <summary>
    /// Gets or sets whether to trigger a library scan after creating new items.
    /// When enabled, Jellyfin will automatically scan for new content.
    /// </summary>
    public bool TriggerLibraryScan { get; set; } = true;

    /// <summary>
    /// Gets or sets whether to create persistent media for unreleased content.
    /// When disabled (default), only creates media for movies/episodes that have been released.
    /// When enabled, creates media regardless of release date.
    /// </summary>
    public bool CreateUnreleasedMedia { get; set; } = false;

    /// <summary>
    /// Gets or sets whether to check for updates when viewing persisted media.
    /// For TV/anime: checks for and adds new aired episodes.
    /// For movies: creates .strm if movie has now been released.
    /// </summary>
    public bool CheckForUpdatesOnView { get; set; } = true;

    /// <summary>
    /// Gets or sets whether the scheduled episode sync adds newly aired episodes to persisted series,
    /// so they reach Jellyfin's native Next Up without anyone opening the show.
    /// </summary>
    public bool EnableEpisodeSync { get; set; } = true;

    /// <summary>
    /// Gets or sets the minimum hours between checks of a continuing series without a known next air date.
    /// </summary>
    public int EpisodeSyncIntervalHours { get; set; } = 6;

    /// <summary>
    /// Gets or sets how many series the episode sync checks at the same time.
    /// </summary>
    public int EpisodeSyncConcurrency { get; set; } = 3;

    public bool CleanupWatchedMovies { get; set; } = false;

    public bool CleanupCompletedSeries { get; set; } = false;

    /// <summary>Remove idle generated titles unless any user has favorited them.</summary>
    public bool CleanupUnsavedItems { get; set; } = false;

    private int _unsavedItemGraceMinutes = 5;

    /// <summary>Minutes of inactivity before cleanup; checked approximately once a minute.</summary>
    public int UnsavedItemGraceMinutes
    {
        get => _unsavedItemGraceMinutes;
        set => _unsavedItemGraceMinutes = Math.Clamp(value, 1, 10080);
    }

    // ==================== Virtual Home Rows ====================

    /// <summary>
    /// Gets or sets whether virtual home rows are enabled.
    /// </summary>
    public bool EnableHomeRows { get; set; } = true;

    /// <summary>
    /// Gets or sets whether Home rows are also published as virtual libraries so native and
    /// TV apps (Android TV, Swiftfin, Findroid, Kodi, Tizen) show them as "Latest" rows.
    /// </summary>
    public bool EnableAppLibraries { get; set; } = true;

    /// <summary>
    /// Gets or sets whether the server-hosted web client also lists the app libraries.
    /// It already shows the injected rows, so this is off by default to avoid duplicates.
    /// </summary>
    public bool ShowAppLibrariesInWeb { get; set; }

    /// <summary>
    /// Gets or sets the genres registered as virtual home rows.
    /// </summary>
    public List<string> HomeRowGenres { get; set; } = new()
    {
        "Action", "Adventure", "Comedy", "Crime", "Drama", "Horror",
        "Science Fiction", "Thriller", "Fantasy", "Animation", "Romance",
        "Documentary", "Anime"
    };

    /// <summary>
    /// Gets or sets the number of virtual items returned per row.
    /// </summary>
    public int HomeRowItemCount { get; set; } = 20;

    /// <summary>
    /// Gets or sets the content types shown in virtual rows.
    /// </summary>
    public HomeRowContentType HomeRowContentType { get; set; } = HomeRowContentType.Mixed;

    /// <summary>
    /// Gets or sets selected Home content categories. Null preserves the legacy content-type setting.
    /// </summary>
    [System.Xml.Serialization.XmlArray(IsNullable = true)]
    public string[]? HomeRowContentCategories { get; set; }

    /// <summary>
    /// Gets or sets whether ranked results are deterministically shuffled.
    /// </summary>
    public bool HomeRowShuffle { get; set; } = true;

    /// <summary>
    /// Gets or sets how often the deterministic shuffle seed changes.
    /// </summary>
    public int HomeRowShuffleRefreshMinutes { get; set; } = 60;

    /// <summary>
    /// Gets or sets the minimum community rating for virtual rows.
    /// A value of zero disables the filter.
    /// </summary>
    public double HomeRowMinimumRating { get; set; } = 0;

    /// <summary>
    /// Gets or sets whether to include the Popular virtual row.
    /// </summary>
    public bool EnablePopularHomeRow { get; set; } = true;

    /// <summary>
    /// Gets or sets generic configurable Home section definitions.
    /// </summary>
    public List<HomeSectionDefinition> HomeSections { get; set; } = new();

    /// <summary>
    /// Gets or sets admin-selected catalog rows (explicit Stremio catalogs or structured TMDB discovery).
    /// Their order and visibility are stored with the other rows in <see cref="HomeSections"/>.
    /// </summary>
    public List<Models.HomeCatalogSelection> HomeCatalogs { get; set; } = new();
}
