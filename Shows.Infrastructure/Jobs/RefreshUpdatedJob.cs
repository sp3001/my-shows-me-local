using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Shows.Application;
using Shows.Infrastructure.Configuration;
using Shows.Infrastructure.Persistence;
using Shows.Infrastructure.Tvmaze;

namespace Shows.Infrastructure.Jobs;

/// <summary>
/// The <c>RefreshUpdated</c> job body: ask TVmaze <b>once</b> which of its shows changed
/// (<c>/updates/shows</c> → <c>{ tvmazeId: updated }</c>), then re-fetch and re-map only the actively
/// tracked shows whose provider timestamp is newer than what we last stored. It is the cheap alternative
/// to <c>EpisodeRefresh</c>'s "refresh everything airing" sweep — one bulk call plus a fetch per genuinely
/// changed show, instead of a fetch per tracked show.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why one bulk call.</b> <c>/updates/shows</c> returns the update timestamp for every show on the site,
/// so the response is large; it is fetched once and cached (<see cref="HttpCacheStore"/>), never per show.
/// The comparison against our stored <c>provider_updated</c> decides who to refresh. The stored timestamp is
/// read through the mapper (<see cref="TvmazeShowMapper.GetProviderUpdatedAsync"/>) — source-table
/// containment (SPEC R11, step 8.1) forbids this job reaching into <c>tvmaze_show</c> directly.
/// </para>
/// <para>
/// <b>Selection is still <c>deleted_at IS NULL</c></b> (R8): a soft-deleted show is never refreshed, so the
/// bulk map is only ever consulted for shows the user actually tracks. A show absent from the update map, or
/// whose map timestamp is not newer than ours, is skipped — no signal means no refresh.
/// </para>
/// <para>
/// <b>Idempotence:</b> a refresh writes the new payload through the mapper, which stamps the source row's
/// <c>provider_updated</c> to the value we just acted on. A second run sees <c>map[id] == stored</c> and
/// skips it, so <c>items_changed</c> reports 0 on a re-run — the same honesty the other refresh jobs keep.
/// </para>
/// <para>
/// <b>R14:</b> the bulk map fetch is the one whole-run network op — if TVmaze is unreachable the job cannot
/// know what changed, so it aborts without touching anything (<see cref="RefreshUpdatedReport.ProviderUnavailable"/>).
/// A per-show re-fetch failure (the mapper's own fetch) is a per-show failure, leaving that show for the next
/// run, never a crash and never counted as "no change".
/// </para>
/// <para>
/// <b>Akas backfill</b> (user request: the refresh should also pick up alternate titles): for every
/// actively tracked show the mapper reports as having no stored akas, the job fetches
/// <c>/shows/{id}/akas</c> and writes it through <see cref="TvmazeShowMapper.MapAkasAsync"/>. This runs
/// <b>independently of the update map</b> — a show can be unchanged on TVmaze and still never have had its
/// akas fetched, so gating it on the timestamp comparison would leave those shows title-less forever. The
/// containment rule is the same as the timestamp read: the job asks the mapper
/// (<see cref="TvmazeShowMapper.HasAkasAsync"/>), never <c>tvmaze_akas</c> (SPEC R11). A show TVmaze has no
/// akas for is re-checked each run and costs a cached conditional GET — see the note on that method.
/// </para>
/// <para>
/// <b>Lease-guarded</b> (ADR-028) with a heartbeat; a renewal that updates zero rows stops the run.
/// </para>
/// </remarks>
internal sealed class RefreshUpdatedShowJob(
    ShowsDbContext db,
    ITrackedShowRepository trackedShows,
    ICatalogProvider provider,
    TvmazeShowMapper mapper,
    IWriterLease lease,
    IIdGenerator idGenerator,
    ShowsOptions options,
    ILogger<RefreshUpdatedShowJob> logger)
{
    // progress is optional and LAST so the console/test call RunAsync(ct) still binds; only the
    // in-process Manage path passes it.
    public async Task<RefreshUpdatedReport> RunAsync(
        CancellationToken cancellationToken, IProgress<JobProgress>? progress = null)
    {
        const string jobName = "RefreshUpdated";

        await using var handle = await lease.TryAcquireAsync("refresh_updated", cancellationToken);
        if (handle is null)
        {
            logger.LogWarning("Another writer holds the lease; {Job} refused.", jobName);
            return new RefreshUpdatedReport(Refused: true, ProviderUnavailable: false, 0, 0, 0);
        }

        var startedAt = DateTimeOffset.UtcNow;
        // job_run.id is client-minted (ValueGenerated.Never, ADR-026/027).
        var run = new JobRun { Id = idGenerator.NextId(), JobName = jobName, StartedAt = startedAt };
        db.JobRuns.Add(run);
        await db.SaveChangesAsync(cancellationToken);

        // The one bulk fetch. R14: unreachable → we cannot know what changed, so abort without touching
        // anything rather than reporting a clean run that refreshed nothing.
        IReadOnlyDictionary<int, long> updates;
        try
        {
            updates = await provider.GetShowUpdateTimestampsAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw; // the caller cancelled; not a provider failure
        }
        catch (TvmazeUnavailableException ex)
        {
            logger.LogError(ex, "{Job}: TVmaze updates endpoint unreachable; aborting without changes.", jobName);
            run.FinishedAt = DateTimeOffset.UtcNow;
            run.Succeeded = false;
            await db.SaveChangesAsync(cancellationToken);
            return new RefreshUpdatedReport(Refused: false, ProviderUnavailable: true, 0, 0, 0);
        }

        var targets = await trackedShows.ListActiveAsync(cancellationToken);

        var renewInterval = TimeSpan.FromSeconds(options.Sync.LeaseRenewIntervalSeconds);
        var lastRenew = DateTimeOffset.UtcNow;
        var cap = options.Tvmaze.MaxRequestsPerRun;
        var changed = 0;
        var failed = 0;
        var refreshed = 0;
        var akasFetched = 0;
        var index = 0;

        // Both per-show network ops (a payload re-fetch and an akas fetch) draw from the same budget, so a
        // run bounded by MaxRequestsPerRun stays bounded no matter how the two kinds split up.
        var requests = 0;
        var capReached = false;

        foreach (var show in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            index++;

            // Read the stored timestamp through the mapper (never the source table directly). A show whose
            // provider timestamp is not strictly newer than ours — or absent from the map — needs no refresh.
            var stored = await mapper.GetProviderUpdatedAsync(show.TvmazeId, cancellationToken);
            var needsRefresh = updates.TryGetValue(show.TvmazeId, out var latest)
                && (!stored.HasValue || latest > stored.Value);

            if (!needsRefresh && capReached)
            {
                // Nothing else this show needs, and the budget is gone; the rest of the list waits too.
                continue;
            }

            if (DateTimeOffset.UtcNow - lastRenew >= renewInterval)
            {
                if (!await handle.RenewAsync(cancellationToken))
                {
                    logger.LogError("Lost the refresh_updated lease after {Changed} changes; stopping.", changed);
                    break;
                }

                lastRenew = DateTimeOffset.UtcNow;
            }

            progress?.Report(new JobProgress(jobName, index, targets.Count, $"tvmaze {show.TvmazeId}"));

            if (needsRefresh)
            {
                // The cap bounds the number of per-show re-fetches (the bulk map is a single request).
                if (cap > 0 && requests >= cap)
                {
                    logger.LogInformation(
                        "{Job}: reached the {Cap}-request cap this run; the rest wait for the next run.",
                        jobName, cap);
                    capReached = true;
                }
                else
                {
                    requests++;
                    refreshed++;

                    logger.LogInformation(
                        "{Job} {Index}/{Total}: tvmaze {TvmazeId} updated {Stored} -> {Latest}.",
                        jobName, index, targets.Count, show.TvmazeId, stored?.ToString() ?? "none", latest);

                    try
                    {
                        // MapShowAsync(int) re-fetches the show + episodes and writes the source rows (stamping the
                        // new provider_updated) and the mapped rows. Each show is its own unit of work.
                        var result = await mapper.MapShowAsync(show.TvmazeId, cancellationToken);
                        await db.SaveChangesAsync(cancellationToken);

                        if (result.AnyChange)
                        {
                            changed++;
                        }
                    }
                    catch (Exception ex) when (ex is TvmazeUnavailableException or InvalidOperationException)
                    {
                        // R14: unreachable, or TVmaze genuinely has no show N. Leave this show for the next run;
                        // discard any partial writes so the next show starts from a clean context.
                        db.ChangeTracker.Clear();
                        failed++;
                        logger.LogWarning(ex, "{Job}: show {TvmazeId} failed; leaving for the next run.", jobName, show.TvmazeId);
                    }
                }
            }

            // The akas backfill, deliberately OUTSIDE the needsRefresh branch: an unchanged show can still be
            // a show whose alternate titles were never fetched. Asked through the mapper (SPEC R11).
            if (!capReached && !await mapper.HasAkasAsync(show.TvmazeId, cancellationToken))
            {
                if (cap > 0 && requests >= cap)
                {
                    logger.LogInformation(
                        "{Job}: reached the {Cap}-request cap this run; the rest wait for the next run.",
                        jobName, cap);
                    capReached = true;
                }
                else
                {
                    requests++;

                    logger.LogInformation(
                        "{Job} {Index}/{Total}: tvmaze {TvmazeId} has no stored akas; fetching.",
                        jobName, index, targets.Count, show.TvmazeId);

                    try
                    {
                        var akas = await provider.GetAkasAsync(show.TvmazeId, cancellationToken);
                        var akaResult = await mapper.MapAkasAsync(
                            show.TvmazeId, akas, options.Localization.TargetCountryCode, cancellationToken);
                        await db.SaveChangesAsync(cancellationToken);

                        akasFetched++;
                        if (akaResult.Changed)
                        {
                            changed++;
                        }
                    }
                    catch (Exception ex) when (ex is TvmazeUnavailableException)
                    {
                        // R14: unreachable. Leave this show's akas for the next run; discard partial writes.
                        db.ChangeTracker.Clear();
                        failed++;
                        logger.LogWarning(
                            ex, "{Job}: akas for {TvmazeId} failed; leaving for the next run.", jobName, show.TvmazeId);
                    }
                }
            }
        }

        run.FinishedAt = DateTimeOffset.UtcNow;
        run.Succeeded = true;
        run.ItemsTotal = refreshed;
        run.ItemsChanged = changed;
        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "{Job} done: {Tracked} tracked, {Refreshed} needed refresh, {Akas} akas fetched, {Changed} changed, {Failed} failed.",
            jobName, targets.Count, refreshed, akasFetched, changed, failed);

        return new RefreshUpdatedReport(
            Refused: false, ProviderUnavailable: false, refreshed, changed, failed, akasFetched);
    }
}

/// <summary>
/// What one <c>RefreshUpdated</c> run did. <see cref="Refused"/> means another writer held the lease;
/// <see cref="ProviderUnavailable"/> means TVmaze could not be reached for the bulk map, so nothing was
/// refreshed (R14) — distinct from a clean run that found no changes. <see cref="Akas"/> counts the shows
/// whose akas were fetched because none were stored (the backfill), which is not a refresh.
/// </summary>
internal sealed record RefreshUpdatedReport(
    bool Refused, bool ProviderUnavailable, int Total, int Changed, int Failed, int Akas = 0);
