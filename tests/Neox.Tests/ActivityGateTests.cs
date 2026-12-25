using Neox.Server.Storage;
using Neox.Tests.Support;

namespace Neox.Tests;

public class ActivityGateTests
{
    private readonly FakeTime _time = new();

    [Fact]
    public void Nobody_online_means_no_downloads()
    {
        var gate = new ActivityGate(_time);

        Assert.Equal(0, gate.OnlineCount);
        Assert.Throws<NobodyOnlineException>(() => gate.Enter());
    }

    [Fact]
    public void A_user_with_the_site_open_lets_downloads_through()
    {
        var gate = new ActivityGate(_time);

        gate.Touch(7);

        Assert.True(gate.IsOnline(7));
        Assert.Equal(1, gate.OnlineCount);
        Assert.False(gate.Enter().IsCancellationRequested);
    }

    [Fact]
    public void Running_downloads_are_cancelled_when_the_last_user_logs_out()
    {
        var gate = new ActivityGate(_time);
        gate.Touch(7);
        gate.Touch(8);
        var running = gate.Enter();

        gate.Leave(7);
        Assert.False(running.IsCancellationRequested);

        gate.Leave(8);
        Assert.True(running.IsCancellationRequested);
        Assert.Throws<NobodyOnlineException>(() => gate.Enter());
    }

    [Fact]
    public void A_user_who_closed_the_site_is_gone_after_the_timeout()
    {
        var gate = new ActivityGate(_time);
        gate.Touch(7);
        var running = gate.Enter();

        _time.Advance(ActivityGate.Timeout - TimeSpan.FromSeconds(1));
        gate.Sweep();
        Assert.False(running.IsCancellationRequested);

        _time.Advance(TimeSpan.FromSeconds(2));
        gate.Sweep();
        Assert.True(running.IsCancellationRequested);
        Assert.Equal(0, gate.OnlineCount);
    }

    [Fact]
    public void A_stream_link_counts_for_a_minute_after_its_player_last_asked()
    {
        var gate = new ActivityGate(_time);
        gate.Touch(7, ActivityGate.StreamTimeout);
        var running = gate.Enter();

        _time.Advance(59);
        Assert.True(gate.IsOnline(7));

        _time.Advance(2);
        Assert.False(gate.IsOnline(7));
        gate.Sweep();
        Assert.True(running.IsCancellationRequested);
    }

    [Fact]
    public void A_stream_link_does_not_shorten_the_time_of_an_open_page()
    {
        var gate = new ActivityGate(_time);
        gate.Touch(7);
        gate.Touch(7, ActivityGate.StreamTimeout);

        _time.Advance(100);

        Assert.True(gate.IsOnline(7));
    }

    [Fact]
    public void Downloads_work_again_when_somebody_comes_back()
    {
        var gate = new ActivityGate(_time);
        gate.Touch(7);
        var first = gate.Enter();
        gate.Leave(7);

        gate.Touch(7);
        var second = gate.Enter();

        Assert.True(first.IsCancellationRequested);
        Assert.False(second.IsCancellationRequested);
    }
}
