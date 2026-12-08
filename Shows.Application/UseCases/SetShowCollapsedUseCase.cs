namespace Shows.Application.UseCases;

/// <summary>
/// Collapses or expands a tracked show in the Started list. A collapsed card renders as a single title
/// line — no poster, no meta, no progress, no seasons — so the user can park shows they are not actively
/// working through without untracking them.
/// </summary>
/// <remarks>
/// The sibling of <see cref="SetShowPinnedUseCase"/>, with the same shape and the same reasoning: a tiny
/// write use case rather than letting the ViewModel reach <see cref="IUserShowRepository"/> directly
/// (<c>ARCHITECTURE.md</c> §3), keeping the one write to <c>user_show.is_collapsed</c> behind the seam
/// every other mutation uses. Collapsing is a user decision (SPEC P4), so it is stored, not held in a UI
/// preference — it must survive a relaunch and a rebuild. Orthogonal to category and the logical-delete
/// state, so neither is touched.
/// </remarks>
public sealed class SetShowCollapsedUseCase(
    IUserShowRepository userShows,
    IUnitOfWork unitOfWork)
{
    /// <summary>
    /// Sets the collapsed flag and returns the new value, so the caller can reflect it without a reload.
    /// The repository requires the <c>user_show</c> row to exist (SPEC P4), so collapsing an untracked
    /// show throws rather than silently doing nothing.
    /// </summary>
    public async Task<bool> ExecuteAsync(
        long trackedShowId, bool isCollapsed, CancellationToken cancellationToken)
    {
        await userShows
            .SetCollapsedAsync(trackedShowId, isCollapsed, cancellationToken)
            .ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return isCollapsed;
    }
}
