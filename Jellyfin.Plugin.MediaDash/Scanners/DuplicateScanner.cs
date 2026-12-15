using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.MediaDash.Data;
using Jellyfin.Plugin.MediaDash.Probing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MediaDash.Scanners;

/// <summary>
/// Groups movies and episodes that are the same title and flags the lower-quality copies for removal.
/// Grouping uses provider IDs (TMDb/IMDb/TVDb) when available, falling back to normalized name and year.
/// </summary>
public sealed partial class DuplicateScanner : IScanner
{
    /// <summary>Details kind for one file listed under two library names.</summary>
    internal const string KindLibraryAlias = "LibraryAlias";

    private static readonly string[] MovieProviders = ["Tmdb", "Imdb", "Tvdb"];

    // Jellyfin's per-item sidecar naming convention. Any file whose basename (without extension)
    // matches one of these is a poster / theme song / theme video / logo etc, NOT library content.
    // Kept as a HashSet<> so lookup is O(1) even for the ~15 names.
    private static readonly HashSet<string> SidecarFilenames = new(StringComparer.OrdinalIgnoreCase)
    {
        "theme", "themevideo",
        "poster", "folder", "backdrop", "banner", "logo", "clearart", "clearlogo",
        "disc", "thumb", "landscape", "characterart", "fanart"
    };

    // Folder names Jellyfin scans for extras/theme media. Files inside these subtrees are
    // trailers, deleted scenes, behind-the-scenes clips, theme songs — never real library items.
    private static readonly HashSet<string> SidecarFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "extras", "trailers", "theme-music", "theme music", "themes",
        "behind the scenes", "behindthescenes",
        "deleted scenes", "deletedscenes",
        "interviews", "scenes", "shorts", "featurettes", "others", "sample", "samples"
    };

    private readonly FfprobeService _ffprobe;
    private readonly FileHasher _hasher;
    private readonly ILogger<DuplicateScanner> _logger;
    private readonly MediaIdentityStore? _identities;
    private readonly Metadata.TvdbClient? _tvdb;

    /// <summary>
    /// Initializes a new instance of the <see cref="DuplicateScanner"/> class.
    /// </summary>
    /// <param name="ffprobe">The probe service, used to rank copies by quality.</param>
    /// <param name="hasher">SHA-256 hasher for Tier-0 byte-identical confirmation. Only invoked within a formed group of same-size candidates.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="identities">TVDb identities recorded by the grouping scan; groups episodes by TVDb series.</param>
    /// <param name="tvdb">TVDb client, used to read each series' episode list.</param>
    public DuplicateScanner(FfprobeService ffprobe, FileHasher hasher, ILogger<DuplicateScanner> logger, MediaIdentityStore? identities = null, Metadata.TvdbClient? tvdb = null)
    {
        _identities = identities;
        _tvdb = tvdb;
        _ffprobe = ffprobe;
        _hasher = hasher;
        _logger = logger;
    }

    /// <inheritdoc />
    public IssueType Type => IssueType.Duplicate;

    private static Configuration.PluginConfiguration Config => Plugin.Instance!.Configuration;

    /// <inheritdoc />
    public async Task<IReadOnlyList<Issue>> ScanAsync(IReadOnlyList<BaseItem> items, IProgress<double> progress, CancellationToken cancellationToken)
    {
        // TVDb identities (recorded by the grouping scan) let copies of one episode match across
        // differently named show folders; without them the Jellyfin series id is used as before.
        IReadOnlyDictionary<Guid, (int TvdbId, string Source)> episodeIds = new Dictionary<Guid, (int TvdbId, string Source)>();
        IReadOnlyDictionary<Guid, (int TvdbId, string Source)> movieIds = new Dictionary<Guid, (int TvdbId, string Source)>();
        if (_identities is not null)
        {
            episodeIds = _identities.GetTvdbIds("episode");
            movieIds = _identities.GetTvdbIds("movie");
        }

        var duplicateGroups = CandidateGroups(items, item => IdentifiedKey(item, episodeIds, movieIds));

        // Skip groups where any copy is younger than DuplicateMinAgeDays — Jellyfin's metadata scrape hasn't
        // stabilised yet, so a fresh import can transiently look like a duplicate of itself before provider IDs
        // land. Both copies must be past the cutoff for the pair to be worth flagging.
        if (Config.DuplicateMinAgeDays > 0)
        {
            var beforeAgeGate = duplicateGroups.Count;
            var cutoff = DateTime.UtcNow.AddDays(-Config.DuplicateMinAgeDays);
            duplicateGroups = duplicateGroups
                .Where(g => g.Value.All(v => v.Item.DateCreated <= cutoff))
                .ToList();
            // F-099: users report "duplicate detection is broken on a fresh library". The age gate
            // was blanking every match with no diagnostic. Say so out loud when the gate ate ≥ 1
            // candidate group, so the user can trace "why did the scanner find nothing" straight
            // to the setting.
            var vetoed = beforeAgeGate - duplicateGroups.Count;
            if (vetoed > 0)
            {
                _logger.LogInformation(
                    "DuplicateScanner: {Vetoed} candidate group(s) were dropped by the MinAgeDays gate ({Days} days). Reduce or clear Settings → Duplicates → 'Wait before flagging' if you expected matches on freshly imported content.",
                    vetoed,
                    Config.DuplicateMinAgeDays);
            }
        }

        var guides = await LoadEpisodeGuidesAsync(duplicateGroups.Select(group => group.Key), cancellationToken).ConfigureAwait(false);
        var issues = new List<Issue>();
        var processed = 0;

        foreach (var group in duplicateGroups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var guide = SeriesTvdbId(group.Key) is int seriesId && guides.TryGetValue(seriesId, out var listed) ? listed : null;
            foreach (var editionGroup in SplitByEdition(group.Key, group.Value))
            {
                if (editionGroup.Count < 2)
                {
                    continue;
                }

                issues.AddRange(await RankGroupAsync(group.Key, editionGroup, guide, cancellationToken).ConfigureAwait(false));
            }

            processed++;
            progress.Report(processed * 100.0 / duplicateGroups.Count);
        }

        // Separate from copies: one file reachable under two library names (hardlinks), which
        // Jellyfin lists as two items. Removing the extra name frees nothing but ends the double entry.
        issues.AddRange(FindLibraryAliases(items));
        progress.Report(100);
        return issues;
    }

    /// <summary>
    /// One physical file reachable under two or more library paths (hardlinks), listed by Jellyfin as
    /// separate items: production 2026-11-22, every Haunting of Bly Manor episode appeared under both
    /// "The Haunting of Bly Manor (2020)" and a mis-identified "The Haunting (2023)". The name whose
    /// show or movie folder best matches the filename is kept; each other name is a finding whose fix
    /// removes only that name. The file and any links outside the library are untouched.
    /// </summary>
    /// <param name="items">Library items.</param>
    /// <returns>One finding per extra name.</returns>
    internal static List<Issue> FindLibraryAliases(IReadOnlyList<BaseItem> items)
    {
        var byFile = new Dictionary<(ulong Volume, ulong FileId), List<(BaseItem Item, string Path)>>();
        foreach (var item in items)
        {
            if (item is not Video || string.IsNullOrEmpty(item.Path) || IsSidecarPath(item.Path)
                || !Probing.PhysicalFileIdentity.TryRead(item.Path, out var identity) || identity.IsReparsePoint || identity.LinkCount < 2)
            {
                continue;
            }

            var key = (identity.Volume, identity.FileId);
            if (!byFile.TryGetValue(key, out var names))
            {
                names = [];
                byFile[key] = names;
            }

            names.Add((item, item.Path));
        }

        var issues = new List<Issue>();
        foreach (var (file, names) in byFile)
        {
            var distinct = names.DistinctBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase).ToList();
            if (distinct.Count < 2 || distinct.Select(entry => entry.Item.Id).Distinct().Count() < 2)
            {
                continue;
            }

            var keeper = distinct.OrderByDescending(entry => FolderFit(entry.Path)).ThenBy(entry => entry.Path, StringComparer.Ordinal).First();
            var identity = new { vol = file.Volume.ToString(CultureInfo.InvariantCulture), id = file.FileId.ToString(CultureInfo.InvariantCulture) };
            foreach (var alias in distinct.Where(entry => !ReferenceEquals(entry.Item, keeper.Item) || entry.Path != keeper.Path))
            {
                issues.Add(new Issue
                {
                    Type = IssueType.Duplicate,
                    ItemId = alias.Item.Id,
                    Path = alias.Path,
                    Status = IssueStatus.Detected,
                    DetectedAtUtc = DateTime.UtcNow,
                    SizeSavings = 0,
                    Confidence = 0.95,
                    DetailsJson = JsonSerializer.Serialize(new
                    {
                        kind = KindLibraryAlias,
                        keeperPath = keeper.Path,
                        keeperIdentity = identity,
                        loserIdentity = identity
                    }),
                    SuggestedFix = "Remove this extra library entry. It is the same file as '" + Path.GetFileName(keeper.Path) + "' in '"
                        + Path.GetFileName(Path.GetDirectoryName(keeper.Path)) + "', which stays. No space is freed; the double listing goes away."
                });
            }
        }

        return issues;

        // How well a path's folders name what the file is: the best title overlap between the
        // filename and any of its three nearest folders.
        static double FolderFit(string path)
        {
            var name = Path.GetFileName(path);
            var best = 0.0;
            var folder = Path.GetDirectoryName(path);
            for (var depth = 0; depth < 3 && !string.IsNullOrEmpty(folder); depth++, folder = Path.GetDirectoryName(folder))
            {
                var fit = DuplicateSignals.TitleTokenJaccard(name, Path.GetFileName(folder));
                if (!double.IsNaN(fit) && fit > best)
                {
                    best = fit;
                }
            }

            return best;
        }
    }

    /// <summary>
    /// Groups items that name the same movie or episode. Each item contributes its primary path; an
    /// episode also contributes the versions Jellyfin merged into it when every one of those
    /// filenames carries the same episode number as the primary (S09E05 and S09E05).
    /// </summary>
    /// <remarks>
    /// Merged versions are otherwise left alone: Jellyfin also merges different episodes into one
    /// item ("all episodes of Firefly look like duplicates of one keeper", 2026-08-21 field report A4),
    /// and those never share an episode number. Production 2026-11-22: three releases of one Rick and
    /// Morty episode were merged as versions and so were never offered as duplicates.
    /// </remarks>
    /// <param name="items">Library items.</param>
    /// <param name="keyOf">Group key for an item; <see cref="GetGroupKey"/> when null.</param>
    /// <returns>Groups holding more than one distinct copy.</returns>
    internal static List<KeyValuePair<string, List<(BaseItem Item, string Path)>>> CandidateGroups(IReadOnlyList<BaseItem> items, Func<BaseItem, string?>? keyOf = null)
    {
        keyOf ??= GetGroupKey;
        var groups = new Dictionary<string, List<(BaseItem Item, string Path)>>(StringComparer.OrdinalIgnoreCase);
        var mergedVersionGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var key = keyOf(item);
            if (key is null || string.IsNullOrEmpty(item.Path))
            {
                continue;
            }

            // Only the item's primary path, plus same-episode merged versions (see remarks). Other
            // LocalAlternateVersions[] paths are user-declared or scraper-merged versions, which
            // are intentional or not duplicates at all (field report A4).
            var path = item.Path;
            if (IsSidecarPath(path))
            {
                continue;
            }

            if (!groups.TryGetValue(key, out var list))
            {
                list = [];
                groups[key] = list;
            }

            list.Add((item, path));
            if (item is Episode && item is Video video && video.LocalAlternateVersions is { Length: > 0 } versions
                && Fixers.MoveProvenance.ParseEpisodeMarker(Path.GetFileNameWithoutExtension(path)) is { } marker
                && versions.All(version => !string.IsNullOrWhiteSpace(version)
                    && Fixers.MoveProvenance.ParseEpisodeMarker(Path.GetFileNameWithoutExtension(version)) == marker))
            {
                foreach (var version in versions.Where(version => !IsSidecarPath(version)))
                {
                    list.Add((item, version));
                }

                mergedVersionGroups.Add(key);
            }
        }

        // Same-item collapse: a group whose entries all share one BaseItem.Id is not a duplication
        // finding, unless it holds same-episode merged versions.
        return groups
            .Where(g => g.Value.Select(v => v.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            .Where(g => mergedVersionGroups.Contains(g.Key) || g.Value.Select(v => v.Item.Id).Distinct().Count() > 1)
            .ToList();
    }

    /// <summary>
    /// The group key, using TVDb identities where the grouping scan recorded them: an episode is
    /// keyed by its TVDb series so copies in differently named show folders meet; an unidentified
    /// movie whose title TVDb recognised is keyed by that title and year (heuristic tier).
    /// </summary>
    /// <param name="item">Library item.</param>
    /// <param name="episodes">TVDb series ids by episode item id.</param>
    /// <param name="movies">TVDb movie ids by movie item id.</param>
    /// <returns>The key, or null when the item cannot be grouped.</returns>
    internal static string? IdentifiedKey(BaseItem item, IReadOnlyDictionary<Guid, (int TvdbId, string Source)> episodes, IReadOnlyDictionary<Guid, (int TvdbId, string Source)> movies)
    {
        var key = GetGroupKey(item);
        if (key is null)
        {
            return null;
        }

        if (item is Episode episode && episodes.TryGetValue(item.Id, out var series) && series.TvdbId > 0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"episode:tvdb:{series.TvdbId}:s{episode.ParentIndexNumber}:e{episode.IndexNumber}");
        }

        if (item is Movie movie && key.StartsWith("movie:name:", StringComparison.Ordinal)
            && movies.TryGetValue(item.Id, out var title) && title.TvdbId > 0 && movie.ProductionYear is int year)
        {
            return string.Create(CultureInfo.InvariantCulture, $"movie:tvdbtitle:{title.TvdbId}:{year}");
        }

        return key;
    }

    internal static int? SeriesTvdbId(string groupKey)
    {
        const string Prefix = "episode:tvdb:";
        if (!groupKey.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var end = groupKey.IndexOf(':', Prefix.Length);
        return end > Prefix.Length && int.TryParse(groupKey.AsSpan(Prefix.Length, end - Prefix.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : null;
    }

    private async Task<Dictionary<int, IReadOnlyList<Metadata.TvdbEpisode>>> LoadEpisodeGuidesAsync(IEnumerable<string> groupKeys, CancellationToken cancellationToken)
    {
        var guides = new Dictionary<int, IReadOnlyList<Metadata.TvdbEpisode>>();
        if (_identities is null)
        {
            return guides;
        }

        var apiKey = string.IsNullOrWhiteSpace(Config.TvdbApiKey) ? Metadata.TvdbClient.ProjectApiKey : Config.TvdbApiKey.Trim();
        // Null until the first series that needs a TVDb episode list; then TVDb is tested once
        // (issue #81) so an unreachable TVDb is skipped instead of costing a timeout.
        bool? online = _tvdb is null ? false : null;
        foreach (var seriesId in groupKeys.Select(SeriesTvdbId).OfType<int>().Distinct())
        {
            if (_identities.TryGetEpisodeGuide(seriesId, TimeSpan.FromDays(7), out var cached))
            {
                guides[seriesId] = cached;
                continue;
            }

            online ??= await _tvdb!.IsAvailableAsync(cancellationToken).ConfigureAwait(false);
            if (online == false)
            {
                continue;
            }

            try
            {
                var fetched = await _tvdb!.GetEpisodesAsync(apiKey, seriesId, cancellationToken).ConfigureAwait(false);
                _identities.SaveEpisodeGuide(seriesId, fetched);
                guides[seriesId] = fetched;
            }
            catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or Metadata.TvdbAuthenticationException or JsonException
                || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                // Episode titles only sharpen the check; without them file names still decide.
                online = false;
                _logger.LogWarning(ex, "DuplicateScanner: could not read TVDb episode lists; checking duplicate episodes by file names only this scan.");
            }
        }

        return guides;
    }

    internal static string? GetGroupKey(BaseItem item)
    {
        if (item is Episode episode)
        {
            if (episode.SeriesId.Equals(default) || episode.ParentIndexNumber is null || episode.IndexNumber is null)
            {
                return null;
            }

            return string.Create(
                CultureInfo.InvariantCulture,
                $"episode:{episode.SeriesId:N}:s{episode.ParentIndexNumber}:e{episode.IndexNumber}");
        }

        if (item is Movie movie)
        {
            foreach (var provider in MovieProviders)
            {
                if (movie.ProviderIds.TryGetValue(provider, out var id) && !string.IsNullOrEmpty(id))
                {
                    // F-097 / issue #3: Jellyfin's TMDB provider will auto-resolve two same-title films
                    // (The Thing 1982 vs 2011, Fright Night, etc.) to the same tmdb id when the user
                    // hasn't disambiguated by year. Grouping them collapses remakes at confidence 1.0
                    // and users lose the real file to the recycle bin. Bake ProductionYear into the
                    // key when we know it — two remakes with different years become different keys,
                    // while two files of the SAME movie (which always share year) still collide.
                    // Missing-year fixtures still work: they use the older year-less key.
                    var yearSuffix = movie.ProductionYear is int py ? py.ToString(CultureInfo.InvariantCulture) : string.Empty;
                    return $"movie:{provider}:{id}:{yearSuffix}".ToLowerInvariant();
                }
            }

            // Name-only matching needs a year AND the filename: Jellyfin often derives Movie.Name from
            // the containing folder for unidentified content (e.g. a "Season Pack" folder where every
            // .mp4 gets the same Name + year). Grouping on Name+Year alone would then flag every
            // distinct video in that folder as a duplicate of every other. Adding the normalized
            // filename makes false positives impossible for the fallback path — real duplicates come in
            // via the provider-ID branch above, which stays untouched.
            var name = NormalizeName(movie.Name);
            if (name.Length == 0 || movie.ProductionYear is null)
            {
                return null;
            }

            var fileNorm = NormalizeName(Path.GetFileName(movie.Path) ?? string.Empty);
            return string.Create(CultureInfo.InvariantCulture, $"movie:name:{name}:{movie.ProductionYear}:{fileNorm}");
        }

        var kind = item.GetBaseItemKind();

        if (kind == BaseItemKind.Book)
        {
            // ponytail: kind gates entry; cast still needed for property access. If v12 moved the type, return null cleanly.
            if (item is not MediaBrowser.Controller.Entities.Book book)
            {
                return null;
            }

            if (book.ProviderIds.TryGetValue("Isbn", out var isbn) && !string.IsNullOrEmpty(isbn))
            {
                return $"book:isbn:{isbn}".ToLowerInvariant();
            }

            var titleNorm = NormalizeName(book.Name);
            if (titleNorm.Length == 0)
            {
                return null;
            }

            // Filename must also match, same guard as the Movie fallback: two files both titled "Dune"
            // (a novel and a short-story collection, say) should not be flagged as duplicates on title alone.
            var bookFileNorm = NormalizeName(Path.GetFileName(book.Path) ?? string.Empty);
            return $"book:name:{titleNorm}:{bookFileNorm}";
        }

        if (kind == BaseItemKind.Audio || kind == BaseItemKind.AudioBook)
        {
            // ponytail: kind gates entry; cast still needed for property access. If v12 moved the type, return null cleanly.
            if (item is not Audio audio)
            {
                return null;
            }

            if (audio.ProviderIds.TryGetValue("MusicBrainzTrack", out var mbid) && !string.IsNullOrEmpty(mbid))
            {
                return $"audio:musicbrainztrack:{mbid}".ToLowerInvariant();
            }

            var artistNorm = NormalizeName(audio.Artists is { Count: > 0 } ? audio.Artists[0] : null);
            var albumNorm = NormalizeName(audio.Album);
            var titleNorm = NormalizeName(audio.Name);
            if (titleNorm.Length == 0)
            {
                return null;
            }

            // Require a known runtime for the fallback path. Without a MusicBrainz id, "artist+album+title"
            // alone is too loose — two tracks with the same generic title on different releases can collide.
            // Runtime is the strongest cross-file signal that survives re-encoding.
            if (audio.RunTimeTicks is not long ticks || ticks <= 0)
            {
                return null;
            }

            var seconds = (int)TimeSpan.FromTicks(ticks).TotalSeconds;
            var audioFileNorm = NormalizeName(Path.GetFileName(audio.Path));
            return string.Create(
                CultureInfo.InvariantCulture,
                $"audio:name:{artistNorm}:{albumNorm}:{titleNorm}:{seconds}:{audioFileNorm}");
        }

        return null;
    }

    private static string NormalizeName(string? name)
    {
        return name is null ? string.Empty : NonAlphanumericRegex().Replace(name.ToLowerInvariant(), string.Empty);
    }

    internal static bool IsSidecarPath(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        if (SidecarFilenames.Contains(stem))
        {
            return true;
        }

        // Jellyfin's per-item extras convention is the compact form ("MovieName-trailer.mp4",
        // "MovieName-behindthescenes.mp4") but users routinely write the spaced form too
        // ("Movie (2009) - Behind the scenes.m2ts", "Show - Deleted Scenes.mkv" — real 2026-08-07
        // bug report). A single regex catches BOTH: any of the extras keywords at end-of-stem,
        // preceded by a separator run that includes at least one dash/dot/underscore. Requiring
        // that separator keeps a title like "Deleted Scenes: The Movie" from tripping (its final
        // word wouldn't be an extras keyword). Multi-song themes ("theme-1.mp3") stay covered
        // by the prefix check below.
        if (SidecarSuffixRegex().IsMatch(stem))
        {
            return true;
        }

        if (stem.StartsWith("theme-", StringComparison.OrdinalIgnoreCase)
            || stem.StartsWith("themevideo-", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Any directory in the path matching an extras folder name → sidecar. Walks up the path
        // string once; cheap. Handles both Windows and POSIX separators.
        var dir = Path.GetDirectoryName(path);
        while (!string.IsNullOrEmpty(dir))
        {
            var name = Path.GetFileName(dir);
            if (SidecarFolders.Contains(name))
            {
                return true;
            }

            var parent = Path.GetDirectoryName(dir);
            if (string.Equals(parent, dir, StringComparison.Ordinal))
            {
                break;
            }

            dir = parent;
        }

        return false;
    }

    internal static IEnumerable<List<(BaseItem Item, string Path)>> SplitByEdition(string groupKey, List<(BaseItem Item, string Path)> group, bool treatEditionsAsDuplicates = false)
    {
        var distinct = group.DistinctBy(e => e.Path, StringComparer.OrdinalIgnoreCase).ToList();
        if (treatEditionsAsDuplicates || Plugin.Instance?.Configuration.TreatEditionsAsDuplicates == true)
        {
            yield return distinct;
            yield break;
        }

        if (groupKey.StartsWith("episode:", StringComparison.Ordinal))
        {
            // Episodes: different release names are copies of one episode, not editions. Using the
            // whole filename as the edition meant no two releases of an episode could ever be
            // flagged (production 2026-11-22). Only an explicit {edition-X} tag, or Jellyfin's
            // labelled versions ("Show S01E01 - 1080p" beside "Show S01E01 - 4K"), mark copies kept
            // on purpose.
            foreach (var tagged in distinct.GroupBy(e => ExplicitEdition(e.Path) ?? string.Empty, StringComparer.OrdinalIgnoreCase))
            {
                var copies = tagged.ToList();
                var prefixes = copies.Select(e => VersionPrefix(e.Path)).ToList();
                if (copies.Count > 1 && prefixes.All(prefix => prefix is not null)
                    && prefixes.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
                {
                    foreach (var labelled in copies)
                    {
                        yield return [labelled];
                    }

                    continue;
                }

                yield return copies;
            }

            yield break;
        }

        if (groupKey.StartsWith("movie:", StringComparison.Ordinal))
        {
            // Movies matched to one title: the release name (BluRay or WEB, x264 or HEVC, PROPER, the
            // group) does not make an edition. Production 2026-11-22: two 1080p releases of Mr. Bean's
            // Holiday were never offered as duplicates. Kept apart: an explicit {edition-X} tag, a
            // labelled version ("Movie - Directors Cut"), a named cut, or a different resolution tier
            // (users keep 4K beside 1080p on purpose).
            foreach (var edition in distinct.GroupBy(e => MovieEdition(e.Path), StringComparer.OrdinalIgnoreCase))
            {
                yield return edition.ToList();
            }

            yield break;
        }

        foreach (var editionGroup in distinct.GroupBy(e => GetEdition(e.Path), StringComparer.OrdinalIgnoreCase))
        {
            yield return editionGroup.ToList();
        }
    }

    /// <summary>What keeps one copy of a movie apart from another; empty when only the release differs.</summary>
    /// <param name="path">The movie file.</param>
    /// <returns>The edition key.</returns>
    internal static string MovieEdition(string path)
    {
        var stem = Metadata.MediaIdentityService.StripSite(Path.GetFileNameWithoutExtension(path));
        if (ExplicitEdition(path) is { } tagged)
        {
            return "edition:" + tagged;
        }

        var label = LabelSuffix().Match(stem);
        if (label.Success)
        {
            return "label:" + NormalizeName(label.Groups[1].Value);
        }

        var cuts = MovieCut().Matches(stem).Select(match => NormalizeName(match.Value).Replace(" ", string.Empty, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        var resolution = ResolutionTier().Match(stem) is { Success: true } tier
            ? tier.Value.ToLowerInvariant() switch { "4k" or "uhd" or "2160p" => "2160", var other => other.TrimEnd('p', 'i') }
            : string.Empty;
        return "cut:" + string.Join("+", cuts) + "|res:" + resolution;
    }

    // " - Directors Cut", " -finalcut", " - 1080p": Jellyfin's labelled versions.
    [GeneratedRegex(@"\s-\s*([^-]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex LabelSuffix();

    [GeneratedRegex(@"(?i)\b(?:director'?s[ ._-]?cut|extended|unrated|uncut|theatrical|remaster(?:ed)?|imax|special[ ._-]?edition|final[ ._-]?cut|ultimate[ ._-]?cut|redux|criterion|anniversary|despecialized|open[ ._-]?matte|alternate[ ._-]?ending|3d)\b")]
    private static partial Regex MovieCut();

    [GeneratedRegex(@"(?i)\b(?:2160p|4k|uhd|1080[pi]|720p|576[pi]|480[pi])\b")]
    private static partial Regex ResolutionTier();

    private static string? ExplicitEdition(string path)
    {
        var match = EditionRegex().Match(Path.GetFileNameWithoutExtension(path));
        return match.Success ? match.Groups[1].Value.Trim().ToLowerInvariant() : null;
    }

    // Jellyfin's version naming: "<shared name> - <label>". Null when the stem has no " - ".
    private static string? VersionPrefix(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        var split = stem.LastIndexOf(" - ", StringComparison.Ordinal);
        return split > 0 ? stem[..split].Trim() : null;
    }

    internal static string GetEdition(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);

        // Explicit {edition-X} marker (Jellyfin/Plex convention) wins when present.
        var match = EditionRegex().Match(stem);
        if (match.Success)
        {
            return "edition:" + match.Groups[1].Value.Trim().ToLowerInvariant();
        }

        // Fall through: the normalised filename IS the edition key. Any variation between two
        // TMDb-matched files — quality tag, source, group name, cut name, anything — means the
        // user filed them under different names, so treat them as different editions and don't
        // flag as duplicates. Byte-identical copies (Sonarr/Radarr places the same filename
        // in two library folders) still normalise to the same string and still get flagged.
        // Replaces the older regex-whitelist approach, which was fragile — users kept reporting
        // new suffix combinations (2026-08-07 bug report) and the list grew unbounded.
        return NormalizeName(stem);
    }

    private async Task<List<Issue>> RankGroupAsync(string groupKey, List<(BaseItem Item, string Path)> group, IReadOnlyList<Metadata.TvdbEpisode>? guide, CancellationToken cancellationToken)
    {
        // A file whose own name says it is a different episode was filed here by mistake (Jellyfin
        // numbering literal names, issue #3); it is not a copy of this episode, so it never competes.
        var slot = group.Select(entry => entry.Item).OfType<Episode>().FirstOrDefault() is { ParentIndexNumber: int slotSeason, IndexNumber: int slotEpisode }
            ? (Season: slotSeason, Episode: slotEpisode)
            : ((int Season, int Episode)?)null;
        var claims = new Dictionary<string, EpisodeEvidence.Claim>(StringComparer.OrdinalIgnoreCase);
        if (slot is { } filed)
        {
            foreach (var (item, path) in group)
            {
                claims[path] = EpisodeEvidence.Read(path, guide, (item as Episode)?.SeriesName);
            }

            group = group.Where(entry => claims[entry.Path].Names(filed.Season, filed.Episode) != false).ToList();
        }

        // Task-2 alias exclusion: filter symlinks / junctions / hardlinks BEFORE probing or
        // hashing. The historical behaviour (push them to the tail and still emit them as losers)
        // meant a hardlink to the real file got recycled, breaking the hardlink and leaving the
        // user with a weird "my file is still there but the dedup worked" state. PhysicalIdentity
        // read failures are inconclusive, not evidence of independence — those paths are also
        // excluded so an unverifiable candidate can never be marked disposable.
        var excludedForAlias = 0;
        var filtered = new List<(BaseItem Item, string Path, Probing.PhysicalFileIdentity.Value Identity, bool IdentityKnown)>();
        var seenIdentities = new HashSet<Probing.PhysicalFileIdentity.Value>();
        foreach (var (item, path) in group)
        {
            if (Probing.PhysicalFileIdentity.TryRead(path, out var ident))
            {
                if (ident.IsReparsePoint || ident.LinkCount > 1)
                {
                    excludedForAlias++;
                    continue;
                }

                if (!seenIdentities.Add(ident))
                {
                    // Another candidate in this group already represents this physical file.
                    excludedForAlias++;
                    continue;
                }

                filtered.Add((item, path, ident, IdentityKnown: true));
            }
            else
            {
                // Platform could not read the identity — refuse to rank it as a disposable loser.
                // Still keep it as an *identity-unknown* candidate so a conservative keeper tiebreak
                // can see it, but Rank() must never emit it as a loser.
                excludedForAlias++;
            }
        }

        if (excludedForAlias > 0)
        {
            Api.Diagnostics.Record("DuplicateScanner.AliasExcluded", "In duplicate group '" + groupKey + "', " + excludedForAlias.ToString(CultureInfo.InvariantCulture) + " file(s) were left out because they are shortcuts (symlinks or junctions) or hard links to another copy, or MediaDash could not tell. Removing one would remove the others too, so they are never offered for recycling. Nothing needs doing.");
        }

        if (filtered.Count < 2)
        {
            return [];
        }

        var candidates = new List<Candidate>();
        foreach (var (item, path, ident, _) in filtered)
        {
            if (item.GetBaseItemKind() == BaseItemKind.Book)
            {
                var fileInfo = new FileInfo(path);
                if (!fileInfo.Exists)
                {
                    continue;
                }

                candidates.Add(new Candidate
                {
                    Item = item,
                    Path = path,
                    Size = fileInfo.Length,
                    LastWriteTicks = fileInfo.LastWriteTimeUtc.Ticks,
                    Pixels = 0,
                    Codec = string.Empty,
                    Bitrate = 0,
                    Resolution = "book",
                    IsSymlink = false,
                    PhysicalIdentity = ident
                });
                continue;
            }

            var fileInfo2 = new FileInfo(path);
            if (!fileInfo2.Exists)
            {
                continue;
            }

            var probe = await _ffprobe.ProbeAsync(path, cancellationToken).ConfigureAwait(false);
            if (probe is null)
            {
                // MD-010 sibling: `probe is null` is INFRASTRUCTURE failure (SMB timeout, ffprobe
                // missing, permission blip on a network share), not evidence the file's content is
                // bad. Silently skipping this candidate biases the ranking against unreachable
                // copies — a NAS-based 4K master with a transient share hiccup would be excluded
                // and the ranker would designate a local 1080p as keeper, then recycle sibling
                // local copies against a downgraded keeper. Refuse to rank the group at all this
                // scan; the next scan re-attempts and produces the correct ranking once the
                // probe succeeds. Diagnostic surfaces on the Errors tab so the user can spot a
                // chronically-flaky share instead of the group silently under-flagging forever.
                Api.Diagnostics.Record("DuplicateScanner.ProbeUnavailable", "Duplicate group '" + groupKey + "' was not ranked this scan because '" + path + "' could not be analysed (its share may be offline, or analysis timed out). It will be tried again on the next scan.");
                return [];
            }

            var itemKind = item.GetBaseItemKind();
            var isAudioItem = itemKind == BaseItemKind.Audio || itemKind == BaseItemKind.AudioBook;
            var stream = isAudioItem
                ? probe.Streams?.FirstOrDefault(s => string.Equals(s.CodecType, "audio", StringComparison.OrdinalIgnoreCase))
                : probe.Streams?.FirstOrDefault(s => string.Equals(s.CodecType, "video", StringComparison.OrdinalIgnoreCase));
            if (stream is null)
            {
                // Probe SUCCEEDED but the file has no target stream — that's a content problem
                // (genuine broken file, or a mismatched-container ext that the playability scanner
                // will flag). Skipping this specific candidate from ranking is fine because the
                // other siblings can still be compared meaningfully against each other.
                continue;
            }

            candidates.Add(new Candidate
            {
                Item = item,
                Path = path,
                Size = fileInfo2.Length,
                LastWriteTicks = fileInfo2.LastWriteTimeUtc.Ticks,
                Pixels = isAudioItem ? 0 : (long)(stream.Width ?? 0) * (stream.Height ?? 0),
                Codec = stream.CodecName ?? string.Empty,
                Bitrate = ResolveBitrate(probe, stream, fileInfo2.Length),
                Resolution = isAudioItem
                    ? (stream.CodecName ?? "audio")
                    : $"{stream.Width}x{stream.Height}",
                IsSymlink = false,
                PhysicalIdentity = ident
            });
        }

        if (candidates.Count < 2)
        {
            return [];
        }

        var ranked = Rank(candidates, Config.KeeperPolicyOrder, Config.CodecPreferenceOrder);
        var keeper = ranked[0];
        var tier = DuplicateSignals.TierForKey(groupKey);
        var issues = new List<Issue>();
        foreach (var loser in ranked.Skip(1))
        {
            // Exact byte-match check is opt-in and only worth doing when sizes match — different
            // sizes cannot be byte-identical, and hashing them wastes IO. FileHasher caches by
            // (path, size, mtime) so a re-scan pays no disk cost on unchanged files.
            string? exactHash = null;
            if (Config.DuplicateExactHashEnabled && keeper.Size == loser.Size && keeper.Size > 0)
            {
                var keeperHash = await _hasher.HashAsync(keeper.Path, cancellationToken).ConfigureAwait(false);
                var loserHash = await _hasher.HashAsync(loser.Path, cancellationToken).ConfigureAwait(false);
                if (keeperHash is not null && string.Equals(keeperHash, loserHash, StringComparison.Ordinal))
                {
                    exactHash = keeperHash;
                }
            }

            var sameDirectoryDistinctStems = SameDirectoryDistinctStems(keeper.Path, loser.Path);
            EpisodeEvidence.Verdict? episodeVerdict = null;
            if (slot is { } filedAs && claims.TryGetValue(keeper.Path, out var keeperClaim) && claims.TryGetValue(loser.Path, out var loserClaim))
            {
                episodeVerdict = EpisodeEvidence.Compare(keeperClaim, loserClaim, filedAs.Season, filedAs.Episode);

                // Copies from two different show folders meet only through the TVDb key; a wrongly
                // identified folder must not pull another show's episode in. Both names must agree
                // on the show, or both must name this episode by title.
                if (!episodeVerdict.Veto && !episodeVerdict.Confirmed && keeper.Item is Episode keeperEpisode && loser.Item is Episode loserEpisode
                    && keeperEpisode.SeriesId != loserEpisode.SeriesId && !EpisodeEvidence.SameShowName(keeper.Path, loser.Path))
                {
                    episodeVerdict = new EpisodeEvidence.Verdict(true, "differentShowFolders", false);
                }
            }

            var (confidence, vetoed, signals) = ScorePair(keeper, loser, tier, sameDirectoryDistinctStems, exactHash is not null, Config, episodeVerdict);
            if (vetoed)
            {
                _logger.LogDebug("Duplicate pair vetoed for '{Loser}' vs keeper '{Keeper}' (groupKey {GroupKey}, tier {Tier})", loser.Path, keeper.Path, groupKey, tier);
                continue;
            }

            var detailsJson = JsonSerializer.Serialize(new
            {
                groupKey,
                keeperPath = keeper.Path,
                keeper = new { keeper.Resolution, keeper.Codec, keeper.Size, keeper.Bitrate },
                thisCopy = new { loser.Resolution, loser.Codec, loser.Size, loser.Bitrate },
                confidence,
                signals,
                keeperLastWriteTicks = keeper.LastWriteTicks,
                loserLastWriteTicks = loser.LastWriteTicks,
                exactHash,
                sidecarHashes = DuplicateSidecars.Capture(loser.Path, keeper.Path),
                // Task-2 alias binding: fixer re-reads identity at disposal and refuses when the
                // keeper or loser became a link to the same physical file between scan and fix.
                keeperIdentity = new { vol = keeper.PhysicalIdentity.Volume.ToString(CultureInfo.InvariantCulture), id = keeper.PhysicalIdentity.FileId.ToString(CultureInfo.InvariantCulture) },
                loserIdentity = new { vol = loser.PhysicalIdentity.Volume.ToString(CultureInfo.InvariantCulture), id = loser.PhysicalIdentity.FileId.ToString(CultureInfo.InvariantCulture) }
            });

            issues.Add(new Issue
            {
                Type = IssueType.Duplicate,

                // A merged version shares its item with the copy that is kept; the fixer reaps the
                // loser's item after recycling, so a version that is not the item's own file has none.
                ItemId = string.Equals(loser.Item!.Path, loser.Path, StringComparison.OrdinalIgnoreCase) ? loser.Item.Id : Guid.Empty,
                Path = loser.Path,
                Status = IssueStatus.Detected,
                DetectedAtUtc = DateTime.UtcNow,
                SizeSavings = loser.Size,
                Confidence = confidence,
                SuggestedFix = string.Format(
                    CultureInfo.InvariantCulture,
                    "Safe to delete — a better copy exists ({0}, {1}, confidence {2:F2}).",
                    keeper.Resolution,
                    keeper.Codec.ToUpperInvariant(),
                    confidence),
                DetailsJson = detailsJson
            });
        }

        return issues;
    }

    /// <summary>
    /// Scores a keeper↔loser candidate pair per the duplicate confidence ladder. Pure/deterministic —
    /// all IO (hash comparison, filesystem stems) is done by the caller and passed in.
    /// See docs/field-reports (2026-08-22 duplicate rework spec §2, §4).
    /// </summary>
    /// <param name="keeper">The candidate the ranker chose to keep.</param>
    /// <param name="loser">The candidate under evaluation.</param>
    /// <param name="tier">Tier derived from the group key (via <see cref="DuplicateSignals.TierForKey"/>).</param>
    /// <param name="sameDirectoryDistinctStems">True when both files sit in the same folder with different filename stems — the #3 shape of intentional distinct files sharing a bad metadata slot.</param>
    /// <param name="hashesMatch">True when caller already confirmed byte-identical (same size + same SHA-256).</param>
    /// <param name="cfg">Plugin config providing the veto thresholds.</param>
    /// <param name="episode">For episodes: what the two filenames say (parts, episode numbers, TVDb titles).</param>
    /// <returns>Confidence in [0,1], whether the pair was vetoed (skip emission entirely), and a signals dict for DetailsJson.</returns>
    internal static (double Confidence, bool Vetoed, IReadOnlyDictionary<string, object?> Signals) ScorePair(
        Candidate keeper,
        Candidate loser,
        ConfidenceTier tier,
        bool sameDirectoryDistinctStems,
        bool hashesMatch,
        Configuration.PluginConfiguration cfg,
        EpisodeEvidence.Verdict? episode = null)
    {
        var jaccard = DuplicateSignals.TitleTokenJaccard(
            System.IO.Path.GetFileName(keeper.Path),
            System.IO.Path.GetFileName(loser.Path));
        var runtimeDelta = DuplicateSignals.RuntimeDeltaFraction(keeper.Item?.RunTimeTicks, loser.Item?.RunTimeTicks);

        var signals = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["tier"] = tier.ToString(),
            ["titleJaccard"] = double.IsNaN(jaccard) ? null : jaccard,
            ["runtimeDelta"] = runtimeDelta,
            ["sameDirectoryDistinctStems"] = sameDirectoryDistinctStems,
            ["hashesMatch"] = hashesMatch
        };

        // Both filenames name the same episode (S09E05 and S09E05). Release names differ in how much
        // of the episode title they carry ("…S09E05.Jer.Bud.1080p…" vs "…s09e05.multi.1080p…"), which
        // dragged title similarity under the veto and silently dropped real duplicate episodes
        // (production 2026-11-22). The veto exists for distinct titles sharing one metadata slot,
        // which never carry the same episode marker; the runtime veto below still applies.
        var keeperEpisode = Fixers.MoveProvenance.ParseEpisodeMarker(System.IO.Path.GetFileNameWithoutExtension(keeper.Path));
        var sameEpisodeMarker = keeperEpisode is not null
            && keeperEpisode == Fixers.MoveProvenance.ParseEpisodeMarker(System.IO.Path.GetFileNameWithoutExtension(loser.Path));
        signals["sameEpisodeMarker"] = sameEpisodeMarker;

        // Tier 0: byte-identical wins outright — no veto path can override.
        if (hashesMatch)
        {
            signals["appliedTier"] = ConfidenceTier.Exact.ToString();
            return (1.0, Vetoed: false, signals);
        }

        if (episode is not null)
        {
            signals["episodeCheck"] = episode.Reason;
            if (episode.Veto)
            {
                signals["vetoReason"] = episode.Reason;
                return (0.0, Vetoed: true, signals);
            }
        }

        // Vetoes apply to Tier 1 (Identified) and Tier 2 (Heuristic). Title-token veto is
        // skipped when the signal is NaN — the caller literally cannot judge it, so we fall
        // back to the runtime veto alone. Do NOT collapse NaN to 0.0 here (would veto
        // everything unnamed after noise-stripping).
        if (!sameEpisodeMarker && !double.IsNaN(jaccard) && jaccard < cfg.DuplicateTitleJaccardVeto)
        {
            signals["vetoReason"] = "titleJaccardBelowThreshold";
            return (0.0, Vetoed: true, signals);
        }

        if (runtimeDelta is double delta && delta > (cfg.DuplicateRuntimeVetoPct / 100.0))
        {
            signals["vetoReason"] = "runtimeDeltaExceedsThreshold";
            return (0.0, Vetoed: true, signals);
        }

        var confidence = tier == ConfidenceTier.Identified ? 0.90 : 0.70;

        // Soft adjustments only for the Heuristic tier — Identified matches already carry
        // provider-ID evidence and don't need to be inflated further.
        if (tier == ConfidenceTier.Heuristic)
        {
            if (!double.IsNaN(jaccard) && jaccard >= 0.80)
            {
                confidence += 0.15;
            }

            if (runtimeDelta is double d && d <= 0.05)
            {
                confidence += 0.10;
            }

            if (sameDirectoryDistinctStems)
            {
                confidence -= 0.25;
            }
        }

        // Both filenames name this exact episode (by number or by its TVDb title).
        if (episode?.Confirmed == true)
        {
            confidence = Math.Max(confidence, tier == ConfidenceTier.Identified ? 0.95 : 0.85);
        }

        confidence = Math.Clamp(confidence, 0.0, 1.0);
        signals["appliedTier"] = tier.ToString();
        return (confidence, Vetoed: false, signals);
    }

    private static bool SameDirectoryDistinctStems(string keeperPath, string loserPath)
    {
        var kDir = Path.GetDirectoryName(keeperPath);
        var lDir = Path.GetDirectoryName(loserPath);
        if (string.IsNullOrEmpty(kDir) || string.IsNullOrEmpty(lDir))
        {
            return false;
        }

        if (!string.Equals(kDir, lDir, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return false;
        }

        var kStem = Path.GetFileNameWithoutExtension(keeperPath);
        var lStem = Path.GetFileNameWithoutExtension(loserPath);
        return !string.Equals(kStem, lStem, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    internal static long ResolveBitrate(FfprobeData probe, FfprobeStreamInfo stream, long size)
    {
        if (long.TryParse(stream.BitRate, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bitrate) && bitrate > 0)
        {
            return bitrate;
        }

        if (long.TryParse(probe.Format?.BitRate, NumberStyles.Integer, CultureInfo.InvariantCulture, out bitrate) && bitrate > 0)
        {
            return bitrate;
        }

        return probe.TryGetDuration(out var duration) ? (long)Math.Min(long.MaxValue, size * 8d / duration) : 0;
    }

    internal static List<Candidate> Rank(List<Candidate> candidates, string[] keeperPolicyOrder, string[] codecOrder)
    {
        // F-098 guards, applied BEFORE the policy sort:
        //   1. Symlinks/junctions never win keeper — the tiebreak would happily route a 0-byte
        //      link to keeper and label the real file "safe to delete".
        //   2. Zero-byte files never win keeper — a stub file (interrupted download, bad copy,
        //      empty placeholder) beats every real file on the SIZE tiebreak. Push both classes
        //      to the tail of the candidate list so the policy sort naturally picks something
        //      real. If EVERY candidate is symlink/zero-byte, the group is uninteresting —
        //      let it flow through so the caller can still surface it, but keeper is arbitrary.
        var realCandidates = candidates.Where(c => !c.IsSymlink && c.Size > 0).ToList();
        var pool = realCandidates.Count > 0 ? realCandidates : candidates;

        IOrderedEnumerable<Candidate>? ordered = null;
        foreach (var criterion in keeperPolicyOrder)
        {
            Func<Candidate, long> selector = criterion.ToUpperInvariant() switch
            {
                "RESOLUTION" => c => -c.Pixels,
                "CODEC" => c => CodecRank(c.Codec, codecOrder),
                "BITRATE" when pool.All(c => c.Bitrate > 0) => c => -c.Bitrate,
                // Smaller file wins the final tiebreak: same quality, less space.
                "SIZE" => c => c.Size,
                _ => c => 0
            };
            ordered = ordered is null ? pool.OrderBy(selector) : ordered.ThenBy(selector);
        }

        var ranked = (ordered ?? pool.OrderBy(c => -c.Pixels)).ToList();
        // Re-append any excluded candidates at the end so upstream callers still see them
        // (they'll be losers, marked for recycle, but the caller decides the final action).
        if (realCandidates.Count > 0 && realCandidates.Count < candidates.Count)
        {
            ranked.AddRange(candidates.Where(c => c.IsSymlink || c.Size <= 0));
        }

        return ranked;
    }

    private static long CodecRank(string codec, string[] order)
    {
        var index = Array.FindIndex(order, o => string.Equals(o, codec, StringComparison.OrdinalIgnoreCase));
        return index < 0 ? order.Length : index;
    }

    [GeneratedRegex(@"[^a-z0-9]")]
    private static partial Regex NonAlphanumericRegex();

    [GeneratedRegex(@"\{edition-([^}]+)\}", RegexOptions.IgnoreCase)]
    private static partial Regex EditionRegex();

    // Separator run must include at least one [-._] so a plain-space title ending in a keyword
    // ("The Trailer") is safe. Extras keywords are the Jellyfin-documented ones plus common spaced
    // variants: behind[-_ ]?the[-_ ]?scenes, deleted[-_ ]?scenes?, trailer, clip, featurette, etc.
    [GeneratedRegex(@"(?:\s+[-._]|[-._])[\s._-]*(behind[\s._-]?the[\s._-]?scenes|deleted[\s._-]?scenes?|featurettes?|interviews?|clips?|shorts?|trailers?|samples?|scenes?)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex SidecarSuffixRegex();

    internal sealed class Candidate
    {
        public BaseItem? Item { get; init; }

        public required string Path { get; init; }

        public long Size { get; init; }

        public long LastWriteTicks { get; init; }

        public long Pixels { get; init; }

        public string Codec { get; init; } = string.Empty;

        public long Bitrate { get; init; }

        public string Resolution { get; init; } = string.Empty;

        // F-098: True when the path resolves to a reparse point (symbolic link, junction).
        // Task-2 now filters symlinks out before this field is set, so it stays false in practice;
        // the field remains for backward compatibility with Rank's existing sort tie-breakers and
        // for the odd pre-Task-2 test fixture that still constructs Candidates by hand.
        public bool IsSymlink { get; init; }

        /// <summary>
        /// Gets the physical identity (volume + inode/FileID + link count + reparse flag) read
        /// from the OS at scan time. Default-constructed when the scanner could not read identity
        /// (and in that case the candidate is already excluded upstream). Used by
        /// <c>DuplicateFixer</c> to re-verify at disposal time that the loser is still an
        /// independent file, not a link to the keeper.
        /// </summary>
        public Probing.PhysicalFileIdentity.Value PhysicalIdentity { get; init; }
    }
}
