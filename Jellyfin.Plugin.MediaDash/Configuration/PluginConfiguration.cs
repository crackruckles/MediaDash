using System;
using MediaBrowser.Model.Plugins;

// Arrays are required for XML-serialized plugin configuration.
#pragma warning disable CA1819

namespace Jellyfin.Plugin.MediaDash.Configuration;

/// <summary>
/// Plugin configuration.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PluginConfiguration"/> class.
    /// </summary>
    public PluginConfiguration()
    {
        MaxResolutionHeight = 1080;
        MaxBitrateMbpsAt1080p = 8;
        PreferredCodec = "hevc";
        QualityTolerancePercent = 15;
        AllowedAudioLanguages = [];
        AllowedSubtitleLanguages = [];
        CodecPreferenceOrder = ["av1", "hevc", "h264", "vp9", "mpeg4", "mpeg2video"];
        ReencodeFileTypes = [];
        TargetContainer = "mkv";
        UseHardwareEncoder = false;
        PreferredGpuIndex = null;
        SoftwareEncodePreset = EncodePreset.Balanced;
        MinScanFileSizeMb = 100;
        SkipHdrContent = true;
        KeeperPolicyOrder = ["Resolution", "Codec", "Bitrate", "Size"];
        ThoroughPlayabilityCheck = true;
        TreatEditionsAsDuplicates = true;
        DryRun = true;
        DuplicateFixMode = FixMode.ManualApprove;
        TranscodeFixMode = FixMode.ManualApprove;
        SubtitleFixMode = FixMode.ManualApprove;
        AudioFixMode = FixMode.ManualApprove;
        PlayabilityFixMode = FixMode.ManualApprove;
        DuplicateDisposal = DisposalMethod.RecycleBin;
        TranscodeDisposal = DisposalMethod.RecycleBin;
        SubtitleDisposal = DisposalMethod.RecycleBin;
        AudioDisposal = DisposalMethod.RecycleBin;
        PlayabilityDisposal = DisposalMethod.RecycleBin;
        RepairAttemptRemux = true;
        RepairAttemptDropStreams = true;
        RepairAttemptContainerCoerce = true;
        RepairAttemptAudioReencode = true;
        RepairAttemptReencode = true;
        RecycleBinPath = string.Empty;
        RecycleBinRetentionDays = 30;
        RecycleBinWarnThresholdGb = 10;
        RecycleBinPauseFixesAtGb = 0;
        PauseDuringPlayback = true;
        FixTaskSeeded = false;
        FirstRunDone = false;
        // On by default — the wizard opt-in path pre-ticks the box; users who skip the wizard also
        // report anonymous stats until they untick in Settings → Safety. No install ID is stored:
        // AnalyticsReporter derives a month-rotated hash of the Jellyfin SystemId at report time.
        AnalyticsEnabled = true;
#pragma warning disable CS0618 // legacy field retained for pre-1.0.6 config XML compatibility only
        AnalyticsInstallId = string.Empty;
#pragma warning restore CS0618
        EnabledLibraries = [];
        MisplacedFixMode = FixMode.ManualApprove;
        MoviesTargetPath = string.Empty;
        TvTargetPath = string.Empty;
        MusicTargetPath = string.Empty;
        BooksTargetPath = string.Empty;
        ComicsTargetPath = string.Empty;
        TvdbApiKey = string.Empty;
        PicturesTargetPath = string.Empty;
        MediaSortSource = MediaSortSource.JellyfinMetadata;
        RenameAfterTranscode = false;
        PreserveExternalIdInFilename = false;
        MissingSubtitlesFixMode = FixMode.ManualApprove;
        SubtitleIgnoreRateLimit = true;
        SubtitleHearingImpairedMode = false;
        ShowSystemPerformance = true;
        SmartMonitoringEnabled = true;
        FixerDisabled = [];
        AnimeTargetPath = string.Empty;
        StaleFixMode = FixMode.Off;
        StaleDisposal = DisposalMethod.RecycleBin;
        StaleThresholdDays = 365;
        StaleExcludedLibraryIds = [];
        StaleExcludedGenres = [];
        // F-099: default was 7 days. On a fresh library nothing has aged 7 days yet, so the
        // scanner emitted zero matches and the "0 duplicates" summary was indistinguishable
        // from "no dupes". Users hit it as "detection is broken". Default 0 = no age gate;
        // users who want the churning-import buffer can dial it back up in Settings.
        DuplicateMinAgeDays = 0;
        PostV12CleanupCompleted = false;
        SuspiciousFileFixMode = FixMode.ManualApprove;
        SuspiciousFileDisposal = DisposalMethod.RecycleBin;
        HistoryHiddenBeforeUtcTicks = 0;
        TrickplayFixMode = FixMode.ManualApprove;
        TrickplayWebPQuality = 80;
        TrickplayMinSizeMb = 10;
        SubtitleFontFixMode = FixMode.ManualApprove;
        SubtitleForceFont = string.Empty;
        OrphanCleanupFixMode = FixMode.ManualApprove;
        OrphanCleanupDisposal = DisposalMethod.RecycleBin;
        OrphanScanEmptyFolders = true;
        OrphanScanSubtitles = true;
        OrphanScanTrickplay = true;
        OrphanScanMetadata = true;
        NfoFixMode = FixMode.ManualApprove;
        NfoDisposal = DisposalMethod.RecycleBin;
        HeavyTranscodeFixMode = FixMode.ManualApprove;
        HeavyTranscodeDisposal = DisposalMethod.RecycleBin;
        HeavyTranscodeLookbackDays = 30;
        FailedTranscodeFixMode = FixMode.ManualApprove;
        FailedTranscodeDisposal = DisposalMethod.RecycleBin;
        EmbeddedCoverFixMode = FixMode.ManualApprove;
        EmbeddedCoverDisposal = DisposalMethod.RecycleBin;
        EmbeddedCoverStripFromAudio = true;
        EmbeddedCoverFilename = "cover.jpg";
        UngroupedFixMode = FixMode.ManualApprove;
        CorruptArtworkFixMode = FixMode.ManualApprove;
        // ponytail: 0 = auto = max(1, ProcessorCount/2). Leaves half the cores for Jellyfin/OS/other
        // work; on a 1–2 vCPU host that resolves to 1 thread. Field report A1: default-threaded
        // ffmpeg pinned every core on a Debian/Docker VM and locked up SSH.
        ScanCpuThreads = 0;
        ScanBelowNormalPriority = true;
        LowSystemImpactMode = false;
        // Empty = use FixTask's built-in D2 ordering. Populated with IssueType names via the
        // Overview "Fix order" dialog when the user has customised the fix order.
        FixerOrder = [];
        // Duplicate confidence-ladder defaults (2026-08-22 rework). Chosen to keep the Futurama-
        // style false positives out while still auto-fixing provider-ID-matched and byte-identical
        // dupes. All tunable via Settings → Duplicates.
        DuplicateAutoFixConfidence = 0.80;
        DuplicateExactHashEnabled = true;
        DuplicateTitleJaccardVeto = 0.40;
        DuplicateRuntimeVetoPct = 15;
        QualityMinSavingsPercent = 0;
        QualityMinSavingsBytes = 0;
        FormatCompatibilityFixMode = FixMode.ManualApprove;
        FormatCompatibilityDisposal = DisposalMethod.RecycleBin;
        ConvertEbooks = false;
        ConvertComics = false;
        ConvertAudiobooks = false;
        ConvertImages = false;
        ConvertMusic = false;
        ConvertVideos = false;
        AudiobookMergeMultiFile = false;
        CalibreOverridePath = string.Empty;
        EbookPreferredTarget = string.Empty;
        ImagePreferredTarget = string.Empty;
        MusicPreferredTarget = string.Empty;
        LibraryDriveLowSpaceWarningEnabled = true;
        LibraryDriveWarnThresholdPercent = 90;
    }

    /// <summary>
    /// Gets or sets a value indicating whether the first-run setup has been completed.
    /// </summary>
    public bool FirstRunDone { get; set; }

    /// <summary>
    /// Gets or sets the item ids of libraries MediaDash scans. Empty means all movie and TV libraries.
    /// </summary>
    public string[] EnabledLibraries { get; set; }

    /// <summary>
    /// Gets or sets how duplicate fixes run.
    /// </summary>
    public FixMode DuplicateFixMode { get; set; }

    /// <summary>
    /// Gets or sets how re-encode fixes run.
    /// </summary>
    public FixMode TranscodeFixMode { get; set; }

    /// <summary>
    /// Gets or sets how subtitle track removal runs.
    /// </summary>
    public FixMode SubtitleFixMode { get; set; }

    /// <summary>
    /// Gets or sets how audio track removal runs.
    /// </summary>
    public FixMode AudioFixMode { get; set; }

    /// <summary>
    /// Gets or sets how removal of unplayable files runs.
    /// </summary>
    public FixMode PlayabilityFixMode { get; set; }

    /// <summary>
    /// Gets or sets where removed unplayable files go.
    /// </summary>
    public DisposalMethod PlayabilityDisposal { get; set; }

    /// <summary>Gets or sets a value indicating whether rung 1 (quick remux) is attempted before deletion.</summary>
    public bool RepairAttemptRemux { get; set; }

    /// <summary>Gets or sets a value indicating whether rung 2 (drop broken streams) is attempted before deletion.</summary>
    public bool RepairAttemptDropStreams { get; set; }

    /// <summary>Gets or sets a value indicating whether rung 3 (container coercion to MKV) is attempted before deletion. Container change causes Jellyfin to re-index the file and reset watch history.</summary>
    public bool RepairAttemptContainerCoerce { get; set; }

    /// <summary>Gets or sets a value indicating whether rung 4a (audio-only re-encode) is attempted before the full video re-encode. Fires when the file's single audio track is broken and rung 2 refused because dropping it would leave zero audio streams. Cheap — minutes instead of hours because video is copied.</summary>
    public bool RepairAttemptAudioReencode { get; set; }

    /// <summary>Gets or sets a value indicating whether rung 4 (full video re-encode) is attempted before deletion. Can take hours per file; runs on the background scheduled scan.</summary>
    public bool RepairAttemptReencode { get; set; }

    /// <summary>
    /// Gets or sets where files removed by duplicate fixes go.
    /// </summary>
    public DisposalMethod DuplicateDisposal { get; set; }

    /// <summary>
    /// Gets or sets where replaced originals of re-encodes go.
    /// </summary>
    public DisposalMethod TranscodeDisposal { get; set; }

    /// <summary>
    /// Gets or sets where replaced originals of subtitle strips go.
    /// </summary>
    public DisposalMethod SubtitleDisposal { get; set; }

    /// <summary>
    /// Gets or sets where replaced originals of audio strips go.
    /// </summary>
    public DisposalMethod AudioDisposal { get; set; }

    /// <summary>
    /// Gets or sets the recycle bin folder. Empty uses a folder inside the plugin's data directory.
    /// </summary>
    public string RecycleBinPath { get; set; }

    /// <summary>
    /// Gets or sets how many days recycled files are kept before automatic purge.
    /// </summary>
    public int RecycleBinRetentionDays { get; set; }

    /// <summary>
    /// Gets or sets the recycle-bin size (in GB) that triggers the "bin is getting big" banner on the
    /// dashboard. 0 disables the banner entirely.
    /// </summary>
    public int RecycleBinWarnThresholdGb { get; set; }

    /// <summary>
    /// Gets or sets the recycle-bin size (in GB) at or above which the fix task refuses to run —
    /// paused with a banner until the user empties the bin. 0 disables the pause entirely (default).
    /// Dry-run runs ignore this because no bytes actually reach the bin.
    /// </summary>
    public int RecycleBinPauseFixesAtGb { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether Overview surfaces a dismissible banner when a
    /// library drive (or the plugin-data drive) crosses the low-space warning threshold.
    /// Advisory only — this never blocks fixes. The recycle-bin cap
    /// (<see cref="RecycleBinPauseFixesAtGb"/>) owns the hard stop.
    /// </summary>
    public bool LibraryDriveLowSpaceWarningEnabled { get; set; }

    /// <summary>
    /// Gets or sets the % used above which a drive triggers the low-space warning banner.
    /// Default 90. Copy-on-write filesystems (zfs, btrfs) auto-tighten this by 5 % because
    /// their allocators degrade earlier as free extents fragment. Set to 0 to disable per-drive
    /// warnings entirely — same effect as <see cref="LibraryDriveLowSpaceWarningEnabled"/> = false.
    /// </summary>
    public int LibraryDriveWarnThresholdPercent { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the plugin has already seeded the fix task's
    /// interval trigger. Once true, <see cref="ScheduledTasks.ScheduleMigrator"/> never re-seeds:
    /// if the user removes the trigger from Dashboard → Scheduled Tasks it stays removed until
    /// they hit "Reset scheduled task" in Settings → Maintenance.
    /// </summary>
    public bool FixTaskSeeded { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether scheduled scans and fixes only run while the server is idle:
    /// nobody playing media and no session active in the last 15 minutes. Manual runs from the dashboard ignore this.
    /// The fix task fires on an interval and returns immediately when this check fails, so it stays out of the
    /// way whenever someone is using the server.
    /// </summary>
    public bool PauseDuringPlayback { get; set; }

    /// <summary>
    /// Gets or sets the start time-of-day (24-hour <c>HH:mm</c>) of the window during which the fix
    /// task is allowed to run. Empty (with <see cref="FixWindowEnd"/> also empty) means no window —
    /// existing behaviour, run any time. When set, scheduled fix runs starting outside the window
    /// return immediately, and a run whose window closes mid-fix is cancelled and requeued.
    /// End earlier than Start means the window crosses midnight (e.g. 22:00 → 05:00).
    /// Manual "Run fixes now" clicks bypass the window, matching the idle-check bypass.
    /// </summary>
    public string FixWindowStart { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the end time-of-day (24-hour <c>HH:mm</c>) of the fix-run window. See
    /// <see cref="FixWindowStart"/> for semantics.
    /// </summary>
    public string FixWindowEnd { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether MediaDash reports aggregated, anonymous per-run statistics
    /// (per-scanner success counts + bytes freed, plus plugin and Jellyfin versions) to the community stats board.
    /// On by default; the first-run wizard exposes the toggle and Settings → Safety lets users opt out later.
    /// No paths, no filenames, no usernames — only counts, byte totals, and version strings are sent.
    /// </summary>
    public bool AnalyticsEnabled { get; set; }

    /// <summary>
    /// Gets or sets the legacy per-install UUID; previously stored a persistent GUID used as the
    /// analytics dedup key. Superseded by <c>AnalyticsReporter.ComputeMonthlyInstallId</c>
    /// (Time-Bounded Rotational Hash of SystemId + year-month). The property is kept as a no-op
    /// setter so upgrades from &lt;=1.0.5 config XML still deserialise; nothing reads it. Will be
    /// removed in a future major release.
    /// </summary>
    [Obsolete("Analytics dedup now uses a month-rotated hash of Jellyfin SystemId — no persistent ID is stored. Setter retained for XML deserialisation of pre-1.0.6 configs.")]
    public string AnalyticsInstallId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the maximum wanted video height in pixels (e.g. 1080). Files taller than this are flagged as oversized.
    /// </summary>
    public int MaxResolutionHeight { get; set; }

    /// <summary>
    /// Gets or sets the maximum wanted video bitrate in Mbps for 1080p content; scaled proportionally for other resolutions.
    /// </summary>
    public double MaxBitrateMbpsAt1080p { get; set; }

    /// <summary>
    /// Gets or sets the codec files should be transcoded to when they exceed the quality ceiling.
    /// </summary>
    public string PreferredCodec { get; set; }

    /// <summary>
    /// Gets or sets the tolerance percentage above the ceilings before a file is flagged, to avoid churn on borderline files.
    /// </summary>
    public int QualityTolerancePercent { get; set; }

    /// <summary>
    /// Gets or sets the minimum percentage saved (0-95) a Quality re-encode must achieve to be kept.
    /// 0 = disabled (existing larger-than-original rejection still applies). Applies to Quality fixes only —
    /// repair and compatibility conversions use their own acceptance rules.
    /// </summary>
    public int QualityMinSavingsPercent { get; set; }

    /// <summary>
    /// Gets or sets the minimum bytes saved a Quality re-encode must achieve to be kept.
    /// 0 = disabled. Applies to Quality fixes only. When both this and <see cref="QualityMinSavingsPercent"/>
    /// are set, both must be satisfied.
    /// </summary>
    public long QualityMinSavingsBytes { get; set; }

    /// <summary>Gets or sets how the format-compatibility scanner/fixer act.</summary>
    public FixMode FormatCompatibilityFixMode { get; set; }

    /// <summary>Gets or sets where format-compatibility replaced originals go.</summary>
    public DisposalMethod FormatCompatibilityDisposal { get; set; }

    /// <summary>Gets or sets a value indicating whether the ebook converter runs.</summary>
    public bool ConvertEbooks { get; set; }

    /// <summary>Gets or sets a value indicating whether the comic converter runs.</summary>
    public bool ConvertComics { get; set; }

    /// <summary>Gets or sets a value indicating whether the audiobook converter runs. Phase 3+.</summary>
    public bool ConvertAudiobooks { get; set; }

    /// <summary>Gets or sets a value indicating whether the image converter runs. Phase 4.</summary>
    public bool ConvertImages { get; set; }

    /// <summary>Gets or sets a value indicating whether the music converter runs. Phase 4.</summary>
    public bool ConvertMusic { get; set; }

    /// <summary>Gets or sets a value indicating whether the video converter runs. Phase 4.</summary>
    public bool ConvertVideos { get; set; }

    /// <summary>Gets or sets a value indicating whether the audiobook fixer merges folder-of-mp3 audiobooks into a single m4b.</summary>
    public bool AudiobookMergeMultiFile { get; set; }

    /// <summary>Gets or sets the folder path containing a user-installed <c>ebook-convert</c> executable.</summary>
    public string CalibreOverridePath { get; set; }

    /// <summary>Gets or sets the preferred ebook target format ("epub" or "pdf"). Empty = matrix default.</summary>
    public string EbookPreferredTarget { get; set; }

    /// <summary>Gets or sets the preferred image target format ("jpg", "png", "webp"). Empty = matrix default.</summary>
    public string ImagePreferredTarget { get; set; }

    /// <summary>Gets or sets the preferred music target format ("flac", "mp3"). Empty = matrix default.</summary>
    public string MusicPreferredTarget { get; set; }

    /// <summary>
    /// Gets or sets the ISO 639-2 codes of audio languages to keep. Empty means the audio language scanner is not configured and stays off.
    /// </summary>
    public string[] AllowedAudioLanguages { get; set; }

    /// <summary>
    /// Gets or sets the ISO 639-2 codes of subtitle languages to keep. Empty means the subtitle language scanner is not configured and stays off.
    /// </summary>
    public string[] AllowedSubtitleLanguages { get; set; }

    /// <summary>
    /// Gets or sets the codec ranking used when choosing which duplicate to keep; earlier entries win.
    /// </summary>
    public string[] CodecPreferenceOrder { get; set; }

    /// <summary>
    /// Gets or sets the file extensions (without dot) eligible for re-encoding, e.g. "mkv", "avi". Empty means all video files.
    /// </summary>
    public string[] ReencodeFileTypes { get; set; }

    /// <summary>
    /// Gets or sets the container format re-encoded files are written to (e.g. "mkv" or "mp4").
    /// </summary>
    public string TargetContainer { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether re-encodes use the server's configured hardware encoder
    /// (much faster, slightly larger files). Software fallback requires explicit opt-in.
    /// </summary>
    public bool UseHardwareEncoder { get; set; }

    /// <summary>Gets or sets a value indicating whether failed or unavailable hardware encoding may fall back to software. Off by default.</summary>
    public bool AllowSoftwareEncodingFallback { get; set; }

    /// <summary>
    /// Gets or sets the GPU index re-encodes should target when the host has more than one card
    /// (e.g., dedicated dGPU alongside an iGPU). Null = let ffmpeg pick (Jellyfin's default). Matches the
    /// index reported by the /Status endpoint under System.Gpus.
    /// </summary>
    public int? PreferredGpuIndex { get; set; }

    /// <summary>
    /// Gets or sets the speed-vs-quality preset for software re-encodes (ignored by hardware encoders,
    /// which don't support CRF and use the plugin's bitrate ceiling instead).
    /// </summary>
    public EncodePreset SoftwareEncodePreset { get; set; }

    /// <summary>
    /// Gets or sets the minimum file size in megabytes for a file to be considered by the quality scanner.
    /// Filters out sample files, trailers, and other small media that shouldn't be re-encoded.
    /// </summary>
    public int MinScanFileSizeMb { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether files detected as HDR (color_primaries=bt2020, transfer=smpte2084/arib-std-b67)
    /// are skipped by the quality scanner. Default: on. Naively re-encoding HDR content without proper color-space
    /// plumbing destroys HDR metadata, so opting in should be a deliberate choice.
    /// </summary>
    public bool SkipHdrContent { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the Quality scanner should also inspect audiobook items.
    /// Off by default because audiobooks are typically already low-bitrate spoken word and the audio ceiling produces false positives.
    /// </summary>
    public bool QualityScanAudiobooks { get; set; }

    /// <summary>
    /// Gets or sets the order of criteria used to pick the copy to keep among duplicates.
    /// </summary>
    public string[] KeeperPolicyOrder { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether playability scanning runs full multi-track audio
    /// and interleave checks in addition to decode sampling. When off, playback checks are sampled.
    /// </summary>
    public bool ThoroughPlayabilityCheck { get; set; }

    /// <summary>
    /// Gets or sets the ffmpeg/ffprobe <c>-threads</c> cap applied to every scan-time probe/decode.
    /// 0 means auto: <c>max(1, Environment.ProcessorCount / 2)</c> — leaves half the cores for
    /// Jellyfin, the OS, and any playback. Explicit values &gt; 0 override the auto calculation.
    /// Field report A1: unpinned ffmpeg saturated every core on a 1–2 vCPU Debian/Docker VM.
    /// </summary>
    public int ScanCpuThreads { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether MediaDash launches ffprobe/ffmpeg at below-normal
    /// priority. On Windows that's <see cref="System.Diagnostics.ProcessPriorityClass.BelowNormal"/>;
    /// on Linux it maps to a nice bump so the scheduler yields to interactive work first. On by
    /// default — the small speed penalty on an idle host is worth the responsiveness on a busy one.
    /// </summary>
    public bool ScanBelowNormalPriority { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether to run ffmpeg at 1x realtime speed (ffmpeg's
    /// <c>-re</c> input flag) to minimise CPU / disk peaks on machines that double as a media
    /// server and a daily driver. Off by default.
    /// Effect: encodes take roughly as long as the input's duration (a 45-minute episode encodes
    /// in ~45 minutes instead of ~5), and remux disk reads spread across the same duration
    /// instead of spiking. Combines with <see cref="ScanBelowNormalPriority"/> for the full
    /// "yield to interactive work" story.
    /// Trade-off worth telling the user about: with <see cref="FixWindowStart"/> /
    /// <see cref="FixWindowEnd"/> set to a short overnight window, a slow encode can be
    /// cancelled at window close and requeued for the next run.
    /// </summary>
    public bool LowSystemImpactMode { get; set; }

    /// <summary>
    /// Gets or sets the user-defined fixer execution order (see the "Fix order" dialog on Overview).
    /// Entries are <see cref="Data.IssueType"/> names, ordered highest-priority first within execution phases.
    /// Repairs precede filename/format changes, and folder moves always run last. Empty means
    /// use <see cref="ScheduledTasks.FixTask.FixerRank"/>'s built-in D2 ordering. Unknown or missing
    /// types fall to the end via the default rank as a soft fallback.
    /// </summary>
    public string[] FixerOrder { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether different editions of the same movie are treated as duplicates of each other.
    /// </summary>
    public bool TreatEditionsAsDuplicates { get; set; }

    /// <summary>
    /// Gets or sets the minimum per-pair confidence (0..1) required before a Duplicate issue is
    /// auto-queued under <see cref="FixMode.Automatic"/>. Below this threshold pairs remain
    /// visible in the Issues tab for manual approval but are never auto-deleted. Exact byte-match
    /// pairs (confidence 1.0) always clear the gate. See DuplicateScanner rework spec §2.
    /// </summary>
    public double DuplicateAutoFixConfidence { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the DuplicateScanner may SHA-256 candidates within
    /// an already-formed group to confirm byte-identical (Tier 0) matches. Only invoked when
    /// two candidates have exactly equal <see cref="System.IO.FileInfo.Length"/>. On by default.
    /// </summary>
    public bool DuplicateExactHashEnabled { get; set; }

    /// <summary>
    /// Gets or sets the minimum Jaccard similarity of filename title tokens for a pair to remain
    /// a duplicate candidate. Below this the pair is vetoed and no issue is emitted. Applies only
    /// to Tier 1 (Identified) and Tier 2 (Heuristic); Tier 0 hash matches override the veto.
    /// Default 0.40 — kills the GitHub #3 Futurama-specials false positive.
    /// </summary>
    public double DuplicateTitleJaccardVeto { get; set; }

    /// <summary>
    /// Gets or sets the maximum relative runtime delta (percent) tolerated between two candidates.
    /// If both runtimes are known and their delta exceeds this, the pair is vetoed. Only applied
    /// to Tier 1 and Tier 2. Default 15%.
    /// </summary>
    public int DuplicateRuntimeVetoPct { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether fixes only log what they would do instead of changing files. Defaults to on for safety.
    /// </summary>
    public bool DryRun { get; set; }

    /// <summary>
    /// Gets or sets how misplaced-media fixes run (a movie in the TV folder, or a TV episode in the Movies folder).
    /// </summary>
    public FixMode MisplacedFixMode { get; set; }

    /// <summary>
    /// Gets or sets the destination folder for movies that need to be moved. Empty disables the sorter.
    /// Must sit inside a Jellyfin library folder or moves are refused by <see cref="Fixers.LibraryGuard"/>.
    /// </summary>
    public string MoviesTargetPath { get; set; }

    /// <summary>
    /// Gets or sets the destination folder for TV episodes that need to be moved. Empty disables the sorter.
    /// Must sit inside a Jellyfin library folder or moves are refused by <see cref="Fixers.LibraryGuard"/>.
    /// </summary>
    public string TvTargetPath { get; set; }

    /// <summary>
    /// Gets or sets the destination folder music (Audio / MusicAlbum items) is moved into when the sorter
    /// finds it in a Movies / TV / Books library. Empty disables music sorting. Must sit inside a Jellyfin
    /// library folder or moves are refused by <see cref="Fixers.LibraryGuard"/>.
    /// </summary>
    public string MusicTargetPath { get; set; }

    /// <summary>
    /// Gets or sets the destination folder books (Book items — EPUB/PDF/MOBI/AZW3) are moved into when the
    /// sorter finds them in a non-book library. Empty disables book sorting. Must sit inside a Jellyfin
    /// library folder or moves are refused by <see cref="Fixers.LibraryGuard"/>.
    /// </summary>
    public string BooksTargetPath { get; set; }

    /// <summary>
    /// Gets or sets the destination folder comics (CBZ / CBR / CB7 files, currently classified as Book by
    /// Jellyfin until a native Comic entity ships) are moved into when the sorter finds them in a non-comic
    /// library. Empty disables comic sorting. Must sit inside a Jellyfin library folder or moves are refused
    /// by <see cref="Fixers.LibraryGuard"/>.
    /// </summary>
    public string ComicsTargetPath { get; set; }

    /// <summary>
    /// Gets or sets an optional personal TVDb v4 API key. Series and movies Jellyfin could not identify
    /// are looked up on TVDb (at most ~16 requests/second, answers cached) so grouping can merge every
    /// folder of the same title into one master folder. Empty uses MediaDash's built-in project key.
    /// </summary>
    public string TvdbApiKey { get; set; }

    /// <summary>
    /// Gets or sets the destination folder pictures / photos are moved into when the sorter finds them
    /// in a non-photo library. Empty disables picture sorting. Must sit inside a Jellyfin library folder
    /// or moves are refused by <see cref="Fixers.LibraryGuard"/>.
    /// </summary>
    public string PicturesTargetPath { get; set; }

    /// <summary>
    /// Gets or sets where the sorter reads a file's movie/TV classification from.
    /// </summary>
    public MediaSortSource MediaSortSource { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether successful re-encodes rename the output to a canonical filename
    /// (Movie: <c>Name (Year) - {height}p.{ext}</c>; TV: <c>SeriesName - S{ss:00}E{ee:00} - {height}p.{ext}</c>).
    /// </summary>
    public bool RenameAfterTranscode { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether canonical rename should carry over an existing
    /// <c>[tmdbid-...]</c> tag (movies) or <c>[tvdbid-...]</c> tag (episodes) from the source
    /// filename into the renamed output. Matches the Sonarr / Radarr default naming convention
    /// so users who rely on ID-in-filename tooling keep the IDs after a MediaDash re-encode.
    /// Falls back to Jellyfin's ProviderIds (BaseItem.ProviderIds) if the source filename
    /// doesn't carry the tag but Jellyfin's metadata does.
    /// </summary>
    public bool PreserveExternalIdInFilename { get; set; }

    /// <summary>
    /// Gets or sets how the missing-subtitle scanner acts. Fixes call Jellyfin's ISubtitleManager to download
    /// a matching subtitle from the admin-configured providers; requires at least one provider set up in Jellyfin.
    /// </summary>
    public FixMode MissingSubtitlesFixMode { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the missing-subtitle fixer bypasses provider-side rate-limit
    /// filtering. When true (default), searches run with <c>isAutomated=false</c>, matching Jellyfin's manual
    /// "Search subtitles" UI — OpenSubtitles.com returns full episode hit lists rather than the trimmed set
    /// its automated path emits to preserve free-tier quota. When false, MediaDash marks the search as
    /// automated and yields the more conservative result set. See <see cref="Fixers.MissingSubtitleFixer"/>.
    /// </summary>
    public bool SubtitleIgnoreRateLimit { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the plugin treats SDH/CC subtitles as the required
    /// format for hearing-impaired users. When on:
    ///   - <see cref="Scanners.SubtitleLanguageScanner"/> never removes a subtitle marked
    ///     hearing-impaired (embedded ffprobe <c>disposition.hearing_impaired</c> flag or Jellyfin's
    ///     <see cref="MediaBrowser.Model.Entities.MediaStream.IsHearingImpaired"/> for sidecars),
    ///     even when the language is outside <see cref="AllowedSubtitleLanguages"/>.
    ///   - <see cref="Scanners.MissingSubtitleScanner"/> only counts a language as satisfied when a
    ///     hearing-impaired subtitle in that language is present.
    ///   - <see cref="Fixers.MissingSubtitleFixer"/> prefers provider hits flagged
    ///     <c>HearingImpaired=true</c> when downloading.
    /// </summary>
    public bool SubtitleHearingImpairedMode { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the Overview tab's System Performance card is visible.
    /// User toggle via right-click / long-press on the card. When false, the card is replaced with a
    /// compact placeholder that carries the same context menu to bring it back. Purely a UI preference —
    /// no server-side collection changes.
    /// </summary>
    public bool ShowSystemPerformance { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether SMART monitoring runs at all. When false, the server-
    /// side probe short-circuits without shelling out to smartctl / WMI, no SmartHealth.* diagnostics
    /// are recorded, and the client hides drive-card SMART panels and shows the header pill in a
    /// "disabled" state. Toggled via right-click / long-press on any drive card's SMART pill.
    /// </summary>
    public bool SmartMonitoringEnabled { get; set; }

    /// <summary>Gets or sets a value indicating whether detailed scanner and fixer diagnostics are recorded and shown.</summary>
    public bool DiagnosticsEnabled { get; set; }

    /// <summary>
    /// Gets or sets the set of <see cref="Data.IssueType"/> names the user has muted from fix runs
    /// (via the disable icon in the "Fix order" dialog). Independent of <see cref="FixMode"/>: the
    /// scanner still detects and the row still surfaces on the Issues tab, but the fixer skips
    /// this type until the user re-enables it (or Reset to default clears the list).
    /// </summary>
    public string[] FixerDisabled { get; set; }

    /// <summary>
    /// Gets or sets the destination folder anime lands in when the media sorter runs. Empty disables anime
    /// routing — anime is treated as its underlying kind (Movie or TV episode). Must sit inside a Jellyfin
    /// library or moves are refused by <see cref="Fixers.LibraryGuard"/>. Detection uses Jellyfin's "Anime"
    /// genre tag (case-insensitive); falls back to normal movie/TV classification when absent.
    /// </summary>
    public string AnimeTargetPath { get; set; }

    /// <summary>
    /// Gets or sets how the stale-content scanner runs. Off by default because "stale" is a subjective call;
    /// ManualApprove surfaces the list on the Issues tab so the owner can delete per-item. Automatic is
    /// deliberately not offered (UI hides it; <see cref="NormaliseFixModes"/> clamps it to ManualApprove)
    /// — nothing age-based should auto-delete without an explicit per-row approval.
    /// </summary>
    public FixMode StaleFixMode { get; set; }

    /// <summary>Gets or sets where stale-content deletions go. RecycleBin default so an unwatched favourite
    /// is recoverable from the History tab.</summary>
    public DisposalMethod StaleDisposal { get; set; }

    /// <summary>
    /// Gets or sets the age in days above which an unwatched file is considered stale. Both the "no user has
    /// played it in this window" AND "the item has been on the server this long" conditions must be true —
    /// so freshly-imported items are never flagged as stale on their first scan.
    /// </summary>
    public int StaleThresholdDays { get; set; }

    /// <summary>
    /// Gets or sets the Jellyfin library item ids the stale scanner ignores entirely. Useful for libraries
    /// where "unwatched for a year" is the desired long-term state (Christmas movies, reference archives).
    /// </summary>
    public string[] StaleExcludedLibraryIds { get; set; }

    /// <summary>
    /// Gets or sets the genre names whose items the stale scanner skips (case-insensitive match against any
    /// tag on <c>BaseItem.Genres</c>). Complements <see cref="StaleExcludedLibraryIds"/> for finer control —
    /// e.g. keep everything tagged "Documentary" regardless of last-played date.
    /// </summary>
    public string[] StaleExcludedGenres { get; set; }

    /// <summary>
    /// Gets or sets the minimum age in days a duplicate copy must have before the scanner will flag it.
    /// Filters out fresh imports whose Jellyfin metadata hasn't stabilised yet — a movie imported 5 minutes
    /// ago will often match itself under the "no metadata" bucket for a short window before the provider
    /// scrape lands. Default 0 (no age gate — flag duplicates as soon as they're found). Set to a positive
    /// number to defer flagging until every copy is at least that old.
    /// </summary>
    public int DuplicateMinAgeDays { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the one-shot post-Jellyfin-12 upgrade cleanup has been run
    /// (or dismissed). Once true, the Overview banner offering the sweep stops appearing forever - by
    /// design, this is a "run once after your 10.x -> 12.x jump" action, not something to keep offering.
    /// </summary>
    public bool PostV12CleanupCompleted { get; set; }

    /// <summary>
    /// Gets or sets the UTC-ticks watermark at or below which history rows and recorded move updates are hidden from the History tab.
    /// The rows still exist and still count toward aggregate savings (per-library chart, "Reclaimed
    /// since install", monthly analytics) - only the visible list is truncated. Advanced past by the
    /// Clear-history button. 0 means show everything.
    /// </summary>
    public long HistoryHiddenBeforeUtcTicks { get; set; }

    /// <summary>
    /// Gets or sets how the suspicious-file scanner acts. Defaults to <see cref="FixMode.ManualApprove"/>
    /// so nothing gets deleted without the user clicking Approve — malware detection is only as good
    /// as the extension list, and we'd rather over-flag than silently nuke a file the user meant to keep.
    /// </summary>
    public FixMode SuspiciousFileFixMode { get; set; }

    /// <summary>
    /// Gets or sets where files removed by the suspicious-file fixer go. Defaults to
    /// <see cref="DisposalMethod.RecycleBin"/> because "MediaDash quarantined a random binary I meant
    /// to keep" is the recoverable-failure mode we care about.
    /// </summary>
    public DisposalMethod SuspiciousFileDisposal { get; set; }

    /// <summary>
    /// Gets or sets how the trickplay-optimise scanner acts. Ask-me-first by default so the very first
    /// scan surfaces the projected reclaim size (typically 40-55% of the trickplay data folder) before
    /// the user opts into rewriting sidecar images.
    /// </summary>
    public FixMode TrickplayFixMode { get; set; }

    /// <summary>
    /// Gets or sets the libwebp quality (0-100) used when re-encoding trickplay JPG sprites to WebP.
    /// Default 80 sits at the "indistinguishable at scrub-bar zoom" edge of the curve; below 75 starts
    /// showing soft edges on high-contrast text overlays, above 85 gives up size savings for pixel-peeping.
    /// </summary>
    public int TrickplayWebPQuality { get; set; }

    /// <summary>
    /// Gets or sets the minimum size (in MB) a trickplay folder must have before it's flagged as a
    /// LargeTrickplay issue. Prevents 1000s of low-savings items from swamping the Issues tab on
    /// libraries with many small clips. 0 disables the threshold (flag every convertible folder).
    /// </summary>
    public int TrickplayMinSizeMb { get; set; }

    /// <summary>
    /// Gets or sets how the subtitle-font optimiser acts. Ask-me-first by default so users see the
    /// projected reclaim size before opting into rewriting .ass sidecars.
    /// </summary>
    public FixMode SubtitleFontFixMode { get; set; }

    /// <summary>
    /// Gets or sets the family name every subtitle should be forced to use. Empty (default) means keep
    /// each sidecar's original per-style fonts and only strip unused embedded ones. Setting a value
    /// rewrites every Style.Fontname / <c>{\fn}</c> override to this name AND removes the entire
    /// <c>[Fonts]</c> section — the client is expected to have this font available.
    /// </summary>
    public string SubtitleForceFont { get; set; }

    /// <summary>
    /// Gets or sets how the orphan-cleanup task acts. Defaults to Off because deletion is destructive
    /// and users need to opt in after seeing what would be removed.
    /// </summary>
    public FixMode OrphanCleanupFixMode { get; set; }

    /// <summary>Gets or sets where orphan-cleanup deletions go — recycle bin by default so any misdetection stays recoverable.</summary>
    public DisposalMethod OrphanCleanupDisposal { get; set; }

    /// <summary>Gets or sets a value indicating whether the orphan-cleanup pass looks for empty media folders.</summary>
    public bool OrphanScanEmptyFolders { get; set; }

    /// <summary>Gets or sets a value indicating whether the orphan-cleanup pass looks for subtitle sidecars whose companion video is gone.</summary>
    public bool OrphanScanSubtitles { get; set; }

    /// <summary>Gets or sets a value indicating whether the orphan-cleanup pass looks for media-folder trickplay folders whose companion video is gone.</summary>
    public bool OrphanScanTrickplay { get; set; }

    /// <summary>Gets or sets a value indicating whether the orphan-cleanup pass looks for Jellyfin metadata folders whose item GUID no longer resolves.</summary>
    public bool OrphanScanMetadata { get; set; }

    /// <summary>
    /// Gets or sets how the NFO-integrity task acts. Ask-me-first by default so the user sees the list
    /// before opting into deletion — a hand-curated NFO that went corrupt is user work that's easy to
    /// mistake for regenerable metadata.
    /// </summary>
    public FixMode NfoFixMode { get; set; }

    /// <summary>Gets or sets where deleted corrupt NFOs go. RecycleBin default keeps hand-curated files recoverable.</summary>
    public DisposalMethod NfoDisposal { get; set; }

    /// <summary>Gets or sets how the heavy-transcode task acts. Fix reuses the transcode pipeline, so on Automatic
    /// the plugin will re-encode any file that has needed a live transcode in the lookback window.</summary>
    public FixMode HeavyTranscodeFixMode { get; set; }

    /// <summary>Gets or sets where the original goes after a heavy-transcode re-encode. RecycleBin default.</summary>
    public DisposalMethod HeavyTranscodeDisposal { get; set; }

    /// <summary>Gets or sets how many days back the transcode-log scanner reads. 30 by default; higher = more
    /// history but more log parsing per scan.</summary>
    public int HeavyTranscodeLookbackDays { get; set; }

    /// <summary>Gets or sets how the failed-transcode task acts. Same fix path as the heavy-transcode task.</summary>
    public FixMode FailedTranscodeFixMode { get; set; }

    /// <summary>Gets or sets where the original goes after a failed-transcode re-encode. RecycleBin default.</summary>
    public DisposalMethod FailedTranscodeDisposal { get; set; }

    /// <summary>Gets or sets how the embedded-cover-art task acts. Extract-only when just the mode is set;
    /// stripping requires <see cref="EmbeddedCoverStripFromAudio"/> to also be on.</summary>
    public FixMode EmbeddedCoverFixMode { get; set; }

    /// <summary>Gets or sets how loose files that should sit under a per-title folder are handled.</summary>
    public FixMode UngroupedFixMode { get; set; }

    /// <summary>Gets or sets how corrupt Jellyfin-managed artwork (poster/backdrop/thumb inside InternalMetadataPath) is handled.</summary>
    public FixMode CorruptArtworkFixMode { get; set; }

    /// <summary>Gets or sets where original audio files go after their embedded covers are stripped.
    /// Only meaningful when <see cref="EmbeddedCoverStripFromAudio"/> is on.</summary>
    public DisposalMethod EmbeddedCoverDisposal { get; set; }

    /// <summary>Gets or sets a value indicating whether the fixer also strips the redundant embedded cover
    /// from each audio file after writing the shared folder cover. Big savings (500 KB × track count per folder)
    /// but the audio files get rewritten — hence the recycle-bin disposal safety net.</summary>
    public bool EmbeddedCoverStripFromAudio { get; set; }

    /// <summary>Gets or sets the filename the fixer writes into each folder. Jellyfin recognises
    /// <c>cover.jpg</c> / <c>folder.jpg</c> equally; <c>cover.jpg</c> is the modern default.</summary>
    public string EmbeddedCoverFilename { get; set; } = "cover.jpg";

    /// <summary>
    /// Rewrites every <see cref="FixMode.DetectOnly"/> tombstone (left over from pre-1.0.9 configs)
    /// to <see cref="FixMode.ManualApprove"/>. Returns true when at least one property changed so
    /// the caller knows to persist. Called by <see cref="Plugin"/>'s constructor; also safe to call
    /// idempotently (unchanged configs return false). Covered by
    /// <c>PluginConfigurationNormaliseTests</c>.
    /// </summary>
    /// <returns>True if any field was promoted; false otherwise.</returns>
    public bool NormaliseFixModes()
    {
#pragma warning disable CS0618
        var changed = false;
        FixMode Promote(FixMode m)
        {
            if (m != FixMode.DetectOnly)
            {
                return m;
            }

            changed = true;
            return FixMode.ManualApprove;
        }

        // Stale has no safe Automatic path — age-based auto-delete can clear a library overnight.
        // UI already hides the option; server-side clamp defends against direct XML / API writes.
        if (StaleFixMode == FixMode.Automatic)
        {
            StaleFixMode = FixMode.ManualApprove;
            changed = true;
        }

        DuplicateFixMode = Promote(DuplicateFixMode);
        TranscodeFixMode = Promote(TranscodeFixMode);
        SubtitleFixMode = Promote(SubtitleFixMode);
        AudioFixMode = Promote(AudioFixMode);
        PlayabilityFixMode = Promote(PlayabilityFixMode);
        MisplacedFixMode = Promote(MisplacedFixMode);
        MissingSubtitlesFixMode = Promote(MissingSubtitlesFixMode);
        StaleFixMode = Promote(StaleFixMode);
        SuspiciousFileFixMode = Promote(SuspiciousFileFixMode);
        TrickplayFixMode = Promote(TrickplayFixMode);
        SubtitleFontFixMode = Promote(SubtitleFontFixMode);
        OrphanCleanupFixMode = Promote(OrphanCleanupFixMode);
        NfoFixMode = Promote(NfoFixMode);
        HeavyTranscodeFixMode = Promote(HeavyTranscodeFixMode);
        FailedTranscodeFixMode = Promote(FailedTranscodeFixMode);
        EmbeddedCoverFixMode = Promote(EmbeddedCoverFixMode);
        UngroupedFixMode = Promote(UngroupedFixMode);
        CorruptArtworkFixMode = Promote(CorruptArtworkFixMode);
        FormatCompatibilityFixMode = Promote(FormatCompatibilityFixMode);
        return changed;
#pragma warning restore CS0618
    }

    /// <summary>
    /// Gets the fix mode for an issue type.
    /// </summary>
    /// <param name="type">The issue type.</param>
    /// <returns>The configured mode.</returns>
    public FixMode GetFixMode(Data.IssueType type)
    {
        return type switch
        {
            Data.IssueType.Duplicate => DuplicateFixMode,
            Data.IssueType.Quality => TranscodeFixMode,
            Data.IssueType.SubtitleLanguage => SubtitleFixMode,
            Data.IssueType.AudioLanguage => AudioFixMode,
            Data.IssueType.Playability => PlayabilityFixMode,
            Data.IssueType.Misplaced => MisplacedFixMode,
            Data.IssueType.MissingSubtitles => MissingSubtitlesFixMode,
            Data.IssueType.Stale => StaleFixMode == FixMode.Automatic ? FixMode.ManualApprove : StaleFixMode,
            Data.IssueType.MalwareRisk => SuspiciousFileFixMode,
            Data.IssueType.LargeTrickplay => TrickplayFixMode,
            Data.IssueType.SubtitleFonts => SubtitleFontFixMode,
            Data.IssueType.OrphanedDebris => OrphanCleanupFixMode,
            Data.IssueType.CorruptNfo => NfoFixMode,
            Data.IssueType.HeavyTranscode => HeavyTranscodeFixMode,
            Data.IssueType.FailedTranscode => FailedTranscodeFixMode,
            Data.IssueType.EmbeddedCoverArt => EmbeddedCoverFixMode,
            Data.IssueType.Ungrouped => UngroupedFixMode,
            Data.IssueType.CorruptArtwork => CorruptArtworkFixMode,
            Data.IssueType.FormatCompatibility => FormatCompatibilityFixMode,
            _ => FixMode.ManualApprove
        };
    }

    /// <summary>
    /// Gets the disposal method for an issue type.
    /// </summary>
    /// <param name="type">The issue type.</param>
    /// <returns>The configured disposal method.</returns>
    public DisposalMethod GetDisposal(Data.IssueType type)
    {
        return type switch
        {
            Data.IssueType.Duplicate => DuplicateDisposal,
            Data.IssueType.SubtitleFonts => DisposalMethod.RecycleBin,
            Data.IssueType.Quality => TranscodeDisposal,
            Data.IssueType.SubtitleLanguage => SubtitleDisposal,
            Data.IssueType.AudioLanguage => AudioDisposal,
            Data.IssueType.Playability => PlayabilityDisposal,
            Data.IssueType.MalwareRisk => SuspiciousFileDisposal,
            Data.IssueType.Stale => StaleDisposal,
            Data.IssueType.OrphanedDebris => OrphanCleanupDisposal,
            Data.IssueType.CorruptNfo => NfoDisposal,
            Data.IssueType.HeavyTranscode => HeavyTranscodeDisposal,
            Data.IssueType.FailedTranscode => FailedTranscodeDisposal,
            Data.IssueType.EmbeddedCoverArt => EmbeddedCoverDisposal,
            Data.IssueType.FormatCompatibility => FormatCompatibilityDisposal,
            _ => DisposalMethod.RecycleBin
        };
    }
}
