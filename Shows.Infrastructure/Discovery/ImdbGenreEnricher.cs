using Shows.Infrastructure.Configuration;
using Shows.Infrastructure.Import;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Shows.Infrastructure.Discovery;

/// <summary>
/// Optional IMDb genre top-up for the Discovery snapshot (user request, 2026-12-10;
/// <c>DiscoveryOptions.ImdbGenreEnrichment</c>).
/// </summary>
/// <remarks>
/// <para>
/// <b>What it fixes.</b> A show that survives in the snapshot only from an archived <c>/schedule/full</c>
/// capture carries the genres TVmaze reported on the day that capture was taken. TVmaze adds genres late,
/// so an archived show can show one genre on the Discovery card while its details page (a live
/// <c>/shows/:id</c> read) shows three — the reported case: "The Body" archived as <c>["Drama"]</c> with
/// TVmaze now reporting Drama, Horror, Mystery.
/// </para>
/// <para>
/// <b>Scope is exactly the archive-only shows.</b> A show present in today's live response already carries
/// today's TVmaze payload and is never touched. Only entries absent from the live schedule — recoverable
/// solely from an archived layer — are candidates, and only those whose embedded show carries
/// <c>externals.imdb</c> (measured: about half of them do).
/// </para>
/// <para>
/// <b>One streaming pass, on the refresh path only.</b> <c>title.basics.tsv</c> is ~1.1 GB; the scan runs
/// once per snapshot build (at most once per <c>RefreshHours</c>), never per query, beside the archive
/// re-parses that already dominate that path. <see cref="TsvReader"/> streams one line at a time, so the
/// pass holds one row in memory.
/// </para>
/// <para>
/// <b>No vocabulary mapping, by explicit user decision.</b> IMDb's genre set differs from TVmaze's
/// ("Thriller" where TVmaze says "Mystery"); the union is appended verbatim, TVmaze's values first. The
/// alternative — a mapping table — was considered and rejected for this feature.
/// </para>
/// <para>
/// <b>Failure is invisible by design.</b> A missing dataset file logs a warning and leaves the snapshot
/// exactly as it was: this is an enhancement over an already-serving feed, not a provider read, so the
/// R14 host-naming rule does not apply (a cold <c>/schedule/full</c> still throws upstream).
/// </para>
/// </remarks>
internal sealed class ImdbGenreEnricher(
    DataPaths paths,
    IOptions<ShowsOptions> options,
    ILogger<ImdbGenreEnricher> logger)
{
    /// <summary>
    /// Union the IMDb genres onto the archive-only entries that carry an IMDb id. Returns
    /// <paramref name="merged"/> unchanged when the flag is off, no entry qualifies, or the dataset is
    /// absent.
    /// </summary>
    /// <param name="merged">The merged snapshot (live + archived layers folded together).</param>
    /// <param name="liveTvmazeIds">The ids present in today's live response — these are never enriched.</param>
    public IReadOnlyList<DiscoveryEntry> Enrich(
        IReadOnlyList<DiscoveryEntry> merged,
        IReadOnlySet<int> liveTvmazeIds,
        CancellationToken cancellationToken)
    {
        if (!options.Value.Discovery.ImdbGenreEnrichment)
        {
            return merged;
        }

        // Candidates first, before touching the 1.1 GB file: no flag-worthy shows means no scan at all
        // (the common case on a first run, when the archive is still empty).
        var candidates = new List<DiscoveryEntry>();
        var wantedTconsts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in merged)
        {
            if (!liveTvmazeIds.Contains(entry.TvmazeId) && !string.IsNullOrWhiteSpace(entry.Show.ImdbId))
            {
                candidates.Add(entry);
                wantedTconsts.Add(entry.Show.ImdbId!);
            }
        }

        if (wantedTconsts.Count == 0)
        {
            return merged;
        }

        var path = ResolveBasicsPath();
        if (path is null)
        {
            logger.LogWarning(
                "Discovery IMDb genre enrichment is enabled but title.basics.tsv is not in {Dir}; "
                + "the snapshot keeps its TVmaze genres.",
                paths.ImdbDatasetPath);
            return merged;
        }

        Dictionary<string, string[]> genresByTconst;
        try
        {
            genresByTconst = ReadGenres(path, wantedTconsts, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A dataset that cannot be read (a partial download, a locked file, a full disk) must not cost
            // the user the feed: the caller would fall back to the previous snapshot over a cosmetic top-up.
            // Cancellation is NOT swallowed — it propagates so a shutdown stays a shutdown.
            logger.LogWarning(ex,
                "Discovery IMDb genre enrichment could not read {File}; the snapshot keeps its TVmaze genres.",
                path);
            return merged;
        }

        if (genresByTconst.Count == 0)
        {
            logger.LogInformation(
                "Discovery IMDb genre enrichment: none of the {Wanted} archived shows matched a row in "
                + "title.basics.tsv.",
                wantedTconsts.Count);
            return merged;
        }

        var result = new List<DiscoveryEntry>(merged.Count);
        var enriched = 0;
        foreach (var entry in merged)
        {
            if (liveTvmazeIds.Contains(entry.TvmazeId)
                || string.IsNullOrWhiteSpace(entry.Show.ImdbId)
                || !genresByTconst.TryGetValue(entry.Show.ImdbId!, out var imdbGenres)
                || imdbGenres.Length == 0)
            {
                result.Add(entry);
                continue;
            }

            result.Add(entry with { Show = entry.Show with { Genres = Union(entry.Show.Genres, imdbGenres) } });
            enriched++;
        }

        logger.LogInformation(
            "Discovery IMDb genre enrichment: {Enriched} of {Candidates} archived shows topped up from "
            + "{File}.",
            enriched, candidates.Count, Path.GetFileName(path));
        return result;
    }

    // One streaming pass over title.basics.tsv collecting the genres column for the wanted tconsts.
    // tvEpisode rows are skipped: their genres are inherited from the parent show and are not meaningful
    // per episode (LOG step 7.4), so matching one would be a coincidence, not a fact. Every other type is
    // accepted — unlike the importer's pass 1, this lookup must also cover a tvMovie/tvSpecial that a
    // TVmaze externals.imdb may point at.
    private Dictionary<string, string[]> ReadGenres(
        string path, HashSet<string> wantedTconsts, CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var row in TsvReader.ReadRows(path, minColumns: 9))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var tconst = row[0];
            if (!wantedTconsts.Contains(tconst) || TsvReader.Null(row[1]) == "tvEpisode")
            {
                continue;
            }

            var genres = TsvReader.Null(row[8]);
            if (genres is not null)
            {
                found[tconst] = SplitGenres(genres);
            }

            if (found.Count == wantedTconsts.Count)
            {
                break; // every wanted id resolved; the rest of the gigabyte is irrelevant
            }
        }

        return found;
    }

    private static string[] SplitGenres(string genres) =>
        genres.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // TVmaze's values first (the card's primary vocabulary), IMDb's extras appended in IMDb's order.
    // Deduped case-insensitively so "Drama" never appears twice over a case difference.
    private static List<string> Union(IReadOnlyList<string> tvmaze, IReadOnlyList<string> imdb)
    {
        var union = new List<string>(tvmaze);
        var seen = new HashSet<string>(tvmaze, StringComparer.OrdinalIgnoreCase);
        foreach (var genre in imdb)
        {
            if (seen.Add(genre))
            {
                union.Add(genre);
            }
        }

        return union;
    }

    // The same resolution the importer uses (plain .tsv the user placed, else the .tsv.gz a prior run kept);
    // no download here — the feed must not reach the network for an optional cosmetic top-up.
    private string? ResolveBasicsPath()
    {
        var plain = Path.Combine(paths.ImdbDatasetPath, "title.basics.tsv");
        if (File.Exists(plain))
        {
            return plain;
        }

        var gz = Path.Combine(paths.ImdbDatasetPath, "title.basics.tsv.gz");
        return File.Exists(gz) ? gz : null;
    }
}
