using Microsoft.EntityFrameworkCore;
using Shows.Application.UseCases;
using Shows.Domain;
using Shows.Infrastructure.Persistence;
using Shows.Infrastructure.Persistence.Repositories;
using Shows.Infrastructure.Persistence.Sources;
using Xunit;

namespace Shows.Tests.Integration;

/// <summary>
/// Acceptance for <see cref="SetShowCollapsedUseCase"/>: collapsing a tracked show sets
/// <c>user_show.is_collapsed</c>, expanding clears it, and the write is orthogonal to the other user
/// fields — collapsing must not disturb <c>category_id</c> or the logical-delete state (SPEC P4). Driven
/// by the real repositories over a temp DB; no network, no real shows.db.
/// </summary>
public sealed class SetShowCollapsedUseCaseTests : IClassFixture<DatabaseFixture>, IAsyncLifetime
{
    private const int TvmazeId = 308;
    private const long ShowId = 6_400_001;

    private readonly DatabaseFixture _fixture;

    public SetShowCollapsedUseCaseTests(DatabaseFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        _fixture.Reset();
        await SeedShowAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Collapsing_sets_the_flag_and_returns_the_new_value()
    {
        await using (var context = _fixture.CreateContext())
        {
            var result = await CollapseAsync(context, ShowId, isCollapsed: true);
            Assert.True(result);
        }

        await using var verify = _fixture.CreateContext();
        var user = await verify.UserShows.SingleAsync(u => u.TrackedShowId == ShowId);
        Assert.True(user.IsCollapsed);
    }

    [Fact]
    public async Task Expanding_clears_the_flag()
    {
        await using (var context = _fixture.CreateContext())
        {
            await CollapseAsync(context, ShowId, isCollapsed: true);
        }

        await using (var context = _fixture.CreateContext())
        {
            var result = await CollapseAsync(context, ShowId, isCollapsed: false);
            Assert.False(result);
        }

        await using var verify = _fixture.CreateContext();
        var user = await verify.UserShows.SingleAsync(u => u.TrackedShowId == ShowId);
        Assert.False(user.IsCollapsed);
    }

    // Collapsing is orthogonal to the other user decisions (SPEC P4): it must not touch category, the
    // logical-delete state, or the pin.
    [Fact]
    public async Task Collapsing_does_not_disturb_category_delete_state_or_pin()
    {
        await using (var context = _fixture.CreateContext())
        {
            await new SetShowPinnedUseCase(new UserShowRepository(context), new UnitOfWork(context))
                .ExecuteAsync(ShowId, isPinned: true, CancellationToken.None);
        }

        await using var context2 = _fixture.CreateContext();
        await CollapseAsync(context2, ShowId, isCollapsed: true);

        await using var verify = _fixture.CreateContext();
        var user = await verify.UserShows.SingleAsync(u => u.TrackedShowId == ShowId);
        Assert.Equal(ShowCategory.Started, user.Category);
        Assert.Null(user.DeletedAt);
        Assert.True(user.IsPinned);
        Assert.True(user.IsCollapsed);
    }

    // ---- helpers ----

    private static Task<bool> CollapseAsync(ShowsDbContext context, long trackedShowId, bool isCollapsed) =>
        new SetShowCollapsedUseCase(new UserShowRepository(context), new UnitOfWork(context))
            .ExecuteAsync(trackedShowId, isCollapsed, CancellationToken.None);

    private async Task SeedShowAsync()
    {
        await using var context = _fixture.CreateContext();

        context.TvmazeShows.Add(new TvmazeShow
        {
            TvmazeId = TvmazeId,
            Name = "Seed",
            StatusRaw = "Running",
            RawJson = "json",
            FetchedAt = DateTimeOffset.UtcNow,
        });

        var show = new TrackedShow
        {
            Id = ShowId,
            TvmazeId = TvmazeId,
            Title = "Seed Show",
        };
        context.Entry(show).Property("tvmaze_show_id").CurrentValue = TvmazeId;
        show.User = new UserShow
        {
            TrackedShowId = ShowId,
            Category = ShowCategory.Started,
            AddedAt = DateTimeOffset.UtcNow,
            CategoryChangedAt = DateTimeOffset.UtcNow,
        };
        context.TrackedShows.Add(show);
        await context.SaveChangesAsync();
    }
}
