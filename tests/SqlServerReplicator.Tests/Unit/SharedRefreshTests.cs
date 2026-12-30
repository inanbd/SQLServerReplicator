using SqlServerReplicator.Core.Monitoring;

namespace SqlServerReplicator.Tests.Unit;

public class SharedRefreshTests
{
    private readonly List<TaskCompletionSource> _runs = [];
    private readonly SharedRefresh _refresh;

    public SharedRefreshTests() => _refresh = new SharedRefresh(() =>
    {
        _runs.Add(new TaskCompletionSource());
        return _runs[^1].Task;
    });

    [Fact]
    public async Task A_request_during_a_refresh_gets_one_that_starts_afterwards()
    {
        var timer = _refresh.RunAsync();
        // Something changed on the server after the timer's refresh had read it.
        var afterAction = _refresh.RunAsync();
        var another = _refresh.RunAsync();
        Assert.Single(_runs);

        _runs[0].SetResult();
        await timer;
        await WaitForRunsAsync(2);
        Assert.False(afterAction.IsCompleted);

        _runs[1].SetResult();
        await Task.WhenAll(afterAction, another);
        Assert.Equal(2, _runs.Count);
        Assert.False(_refresh.IsRunning);
    }

    [Fact]
    public async Task A_failed_refresh_does_not_take_the_waiting_request_with_it()
    {
        var first = _refresh.RunAsync();
        var second = _refresh.RunAsync();

        _runs[0].SetException(new InvalidOperationException("Server gone"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        await WaitForRunsAsync(2);
        _runs[1].SetResult();
        await second;

        var third = _refresh.RunAsync();
        Assert.Equal(3, _runs.Count);
        _runs[2].SetResult();
        await third;
    }

    private async Task WaitForRunsAsync(int count)
    {
        for (var i = 0; i < 200 && _runs.Count < count; i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Assert.Equal(count, _runs.Count);
    }
}
