using Microsoft.EntityFrameworkCore;
using Neox.Server.Data;
using Neox.Server.Services;
using Neox.Tests.Support;

namespace Neox.Tests;

/// <summary>The server's record of who is logged in, on a real database and a clock that the test moves.</summary>
public class LoginsTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private readonly FakeTime _time = new();

    private Logins New() => new(database.Factory, new SettingsStore(database.Factory), _time);

    private async Task<int> UserAsync()
    {
        var user = Seed.User($"user-{Guid.NewGuid():N}", "some-password");
        await database.ChangeAsync(db => db.Users.Add(user));
        return user.Id;
    }

    private Task<List<Login>> RowsAsync(int userId) => database.ReadAsync(db => db.Logins.Where(l => l.UserId == userId).ToListAsync());

    [DatabaseFact]
    public async Task A_login_lasts_a_day_from_the_last_activity()
    {
        var logins = New();
        var user = await UserAsync();
        Assert.False(logins.IsLoggedIn(user));

        var id = await logins.StartAsync(user);
        Assert.True(logins.IsLoggedIn(user));
        Assert.Equal(1, logins.UserCount);

        _time.Advance(TimeSpan.FromHours(23.9));
        Assert.True(logins.Touch(id, user));
        _time.Advance(TimeSpan.FromHours(23.9));
        Assert.True(logins.IsLoggedIn(user)); // 47.8 hours after the login, 23.9 after the last activity.

        _time.Advance(TimeSpan.FromHours(0.2));
        Assert.False(logins.IsLoggedIn(user));
        Assert.False(logins.Touch(id, user)); // Too late: activity doesn't bring a login back.
        Assert.Equal(0, logins.UserCount);
    }

    [DatabaseFact]
    public async Task A_login_only_counts_for_its_own_user()
    {
        var logins = New();
        var (one, other) = (await UserAsync(), await UserAsync());
        var id = await logins.StartAsync(one);
        Assert.False(logins.Touch(id, other));
        Assert.False(logins.Touch(Guid.NewGuid(), one));
        Assert.False(logins.IsLoggedIn(other));
    }

    [DatabaseFact]
    public async Task Whoever_waits_on_a_user_is_told_when_their_last_login_ends()
    {
        var logins = New();
        var user = await UserAsync();
        Assert.True(logins.Watch(user).IsCancellationRequested); // No login: nothing to wait for.

        var first = await logins.StartAsync(user);
        var second = await logins.StartAsync(user);
        var watch = logins.Watch(user);
        Assert.False(watch.IsCancellationRequested);

        await logins.EndAsync(first);
        Assert.False(watch.IsCancellationRequested); // The other browser is still logged in.
        await logins.EndAsync(second);
        Assert.True(watch.IsCancellationRequested);
        Assert.Empty(await RowsAsync(user));
    }

    [DatabaseFact]
    public async Task Ending_all_logins_of_a_user_leaves_other_users_alone()
    {
        var logins = New();
        var (one, other) = (await UserAsync(), await UserAsync());
        await logins.StartAsync(one);
        await logins.StartAsync(one);
        await logins.StartAsync(other);
        var (watchOne, watchOther) = (logins.Watch(one), logins.Watch(other));

        await logins.EndAllAsync(one);
        Assert.True(watchOne.IsCancellationRequested);
        Assert.False(watchOther.IsCancellationRequested);
        Assert.False(logins.IsLoggedIn(one));
        Assert.True(logins.IsLoggedIn(other));
        Assert.Empty(await RowsAsync(one));
        Assert.Single(await RowsAsync(other));
    }

    [DatabaseFact]
    public async Task Watching_through_the_stream_link_counts_as_activity_on_every_login()
    {
        var logins = New();
        var user = await UserAsync();
        Assert.False(logins.TouchUser(user)); // Without a login the link stays off, and no login appears.
        Assert.False(logins.IsLoggedIn(user));

        var id = await logins.StartAsync(user);
        for (var day = 0; day < 5; day++)
        {
            _time.Advance(TimeSpan.FromHours(20));
            Assert.True(logins.TouchUser(user));
        }
        Assert.True(logins.Touch(id, user)); // The browser's login is still good after 100 hours.

        _time.Advance(TimeSpan.FromHours(24.1));
        Assert.False(logins.TouchUser(user));
    }

    [DatabaseFact]
    public async Task The_housekeeping_removes_logins_whose_time_is_up_and_tells_who_waits()
    {
        var logins = New();
        var user = await UserAsync();
        await logins.StartAsync(user);
        var watch = logins.Watch(user);

        _time.Advance(TimeSpan.FromHours(24.1));
        Assert.False(watch.IsCancellationRequested); // Nobody has looked yet.
        await logins.SaveAsync();
        Assert.True(watch.IsCancellationRequested);
        Assert.Empty(await RowsAsync(user));
    }

    [DatabaseFact]
    public async Task Logins_outlive_a_restart_of_the_server_with_their_last_activity()
    {
        var logins = New();
        var (active, idle) = (await UserAsync(), await UserAsync());
        var activeId = await logins.StartAsync(active);
        await logins.StartAsync(idle);

        _time.Advance(TimeSpan.FromHours(20));
        Assert.True(logins.Touch(activeId, active));
        await logins.SaveAsync(); // What the housekeeping does every few seconds, and at shutdown.
        var saved = Assert.Single(await RowsAsync(active));
        Assert.Equal(_time.UtcNow, saved.LastActive, TimeSpan.FromMilliseconds(1));

        // The server starts again ten hours later: 30 hours after the idle user was last seen, 10 after the active one.
        _time.Advance(TimeSpan.FromHours(10));
        var restarted = New();
        await restarted.LoadAsync();
        Assert.True(restarted.IsLoggedIn(active));
        Assert.True(restarted.Touch(activeId, active));
        Assert.False(restarted.IsLoggedIn(idle));
    }

    [DatabaseFact]
    public async Task The_admin_s_setting_decides_how_long_a_login_lasts()
    {
        var settings = new SettingsStore(database.Factory);
        var logins = new Logins(database.Factory, settings, _time);
        var user = await UserAsync();
        await logins.StartAsync(user);
        try
        {
            await settings.SaveAsync(new AccessSettings { LoginHours = 1 });
            _time.Advance(TimeSpan.FromMinutes(59));
            Assert.True(logins.IsLoggedIn(user));
            _time.Advance(TimeSpan.FromMinutes(2));
            Assert.False(logins.IsLoggedIn(user));

            // Values outside the allowed range are pulled back into it: a quarter of an hour at least.
            Assert.Equal(TimeSpan.FromMinutes(15), new AccessSettings { LoginHours = 0 }.LoginTime);
            Assert.Equal(TimeSpan.FromDays(30), new AccessSettings { LoginHours = 100_000 }.LoginTime);
        }
        finally
        {
            await database.ChangeAsync(db => db.Settings.RemoveRange(db.Settings.Where(s => s.Name == nameof(AccessSettings))));
        }
    }

    [DatabaseFact]
    public async Task Removing_a_user_removes_their_logins()
    {
        var logins = New();
        var user = await UserAsync();
        await logins.StartAsync(user);
        await database.ChangeAsync(db => db.Users.RemoveRange(db.Users.Where(u => u.Id == user)));
        Assert.Empty(await RowsAsync(user));
    }
}
