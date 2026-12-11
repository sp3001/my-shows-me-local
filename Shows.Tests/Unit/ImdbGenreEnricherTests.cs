using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shows.Application;
using Shows.Infrastructure.Configuration;
using Shows.Infrastructure.Discovery;
using Xunit;

namespace Shows.Tests.Unit;

/// <summary>
/// Acceptance for the optional IMDb genre top-up (user request, 2026-12-10): only shows that exist in the
/// snapshot <b>only</b> via an archived capture are touched, only when the flag is on, and the union keeps
/// TVmaze's values first. Pure file I/O against a tiny fixture TSV — no network, no database.
/// </summary>
public sealed class ImdbGenreEnricherTests : IDisposable
{
    private readonly string _baseDir = Path.Combine(Path.GetTempPath(), "imdb-genre-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_baseDir))
        {
            Directory.Delete(_baseDir, recursive: true);
        }
    }

    [Fact]
    public void Flag_off_leaves_the_snapshot_untouched()
    {
        WriteBasics(("tt2", "tvSeries", "Drama,Horror"));

        var merged = Merged();
        var result = Enricher(enrichment: false).Enrich(merged, Live, CancellationToken.None);

        Assert.Same(merged, result);
    }

    [Fact]
    public void Archive_only_show_with_an_imdb_id_gets_the_imdb_genres_appended()
    {
        WriteBasics(("tt2", "tvSeries", "Drama,Horror,Thriller"));

        var result = Enricher(enrichment: true).Enrich(Merged(), Live, CancellationToken.None);

        var archived = result.Single(e => e.TvmazeId == ArchivedId);
        // TVmaze's values first (the card's primary vocabulary), IMDb's extras appended.
        Assert.Equal(new[] { "Drama", "Horror", "Thriller" }, archived.Show.Genres);
    }

    [Fact]
    public void A_live_schedule_show_is_never_touched_even_when_its_imdb_genres_differ()
    {
        WriteBasics(("tt1", "tvSeries", "Sci-Fi"), ("tt2", "tvSeries", "Drama"));

        var result = Enricher(enrichment: true).Enrich(Merged(), Live, CancellationToken.None);

        Assert.Equal(["Drama"], result.Single(e => e.TvmazeId == LiveId).Show.Genres);
    }

    [Fact]
    public void An_archive_only_show_without_an_imdb_id_is_left_as_is()
    {
        WriteBasics(("tt2", "tvSeries", "Drama"));

        var result = Enricher(enrichment: true).Enrich(Merged(), Live, CancellationToken.None);

        Assert.Empty(result.Single(e => e.TvmazeId == NoImdbId).Show.Genres);
    }

    [Fact]
    public void A_tvEpisode_row_is_not_matched_even_if_its_tconst_is_wanted()
    {
        // IMDb episode rows inherit the parent's genres; matching one would be a coincidence, not a fact.
        WriteBasics(("tt2", "tvEpisode", "Comedy"));

        var result = Enricher(enrichment: true).Enrich(Merged(), Live, CancellationToken.None);

        // Unchanged: still exactly TVmaze's single genre, no "Comedy" appended.
        Assert.Equal(new[] { "Drama" }, result.Single(e => e.TvmazeId == ArchivedId).Show.Genres);
    }

    [Fact]
    public void A_missing_dataset_file_leaves_the_snapshot_untouched()
    {
        // No WriteBasics call: the flag is on but data/imdb has no title.basics.
        var merged = Merged();
        var result = Enricher(enrichment: true).Enrich(merged, Live, CancellationToken.None);

        Assert.Same(merged, result);
    }

    [Fact]
    public void A_dataset_file_that_cannot_be_read_leaves_the_snapshot_untouched()
    {
        // The feed must not be lost over a cosmetic top-up: an unreadable dataset (a partial download, a
        // locked file) degrades to the TVmaze genres rather than failing the snapshot build.
        WriteBasics(("tt2", "tvSeries", "Drama,Horror"));
        var merged = Merged();
        using var held = new FileStream(
            BasicsPath(), FileMode.Open, FileAccess.Read, FileShare.None);

        var result = Enricher(enrichment: true).Enrich(merged, Live, CancellationToken.None);

        Assert.Same(merged, result);
    }

    [Fact]
    public void A_genre_both_sources_agree_on_appears_once()
    {
        WriteBasics(("tt2", "tvSeries", "drama,Horror,Mystery"));

        var result = Enricher(enrichment: true).Enrich(Merged(), Live, CancellationToken.None);

        var archived = result.Single(e => e.TvmazeId == ArchivedId);
        // "drama" from IMDb must not duplicate TVmaze's "Drama" (case-insensitive dedupe).
        Assert.Equal(new[] { "Drama", "Horror", "Mystery" }, archived.Show.Genres);
    }

    // ---- fixtures ----

    private const int LiveId = 1;
    private const int ArchivedId = 2;
    private const int NoImdbId = 3;

    private static readonly HashSet<int> Live = [LiveId];

    private static IReadOnlyList<DiscoveryEntry> Merged() =>
    [
        Entry(LiveId, "Live Show", ["Drama"], imdb: "tt1"),
        Entry(ArchivedId, "Archived Show", ["Drama"], imdb: "tt2"),
        Entry(NoImdbId, "Archived No IMDb", [], imdb: null),
    ];

    private static DiscoveryEntry Entry(int tvmazeId, string title, string[] genres, string? imdb) =>
        new(tvmazeId, new CatalogShow(
            tvmazeId, title, null, null, null, null, null, genres, null, null, null, null, null, imdb,
            IsAlreadyTracked: false), [], null, null, null);

    private string BasicsPath() => Path.Combine(_baseDir, "data", "imdb", "title.basics.tsv");

    private void WriteBasics(params (string Tconst, string Type, string Genres)[] rows)
    {
        var dir = Path.Combine(_baseDir, "data", "imdb");
        Directory.CreateDirectory(dir);
        var lines = new List<string>
        {
            "tconst\ttitleType\tprimaryTitle\toriginalTitle\tisAdult\tstartYear\tendYear\truntimeMinutes\tgenres",
        };
        foreach (var (tconst, type, genres) in rows)
        {
            lines.Add($"{tconst}\t{type}\tTitle\tTitle\t0\t2020\t\\N\t\\N\t{genres}");
        }

        File.WriteAllLines(Path.Combine(dir, "title.basics.tsv"), lines);
    }

    private ImdbGenreEnricher Enricher(bool enrichment)
    {
        var options = Options.Create(new ShowsOptions
        {
            Data = { BaseDirectory = _baseDir },
            Discovery = { ImdbGenreEnrichment = enrichment },
        });
        return new ImdbGenreEnricher(
            new DataPaths(options), options, NullLogger<ImdbGenreEnricher>.Instance);
    }
}
