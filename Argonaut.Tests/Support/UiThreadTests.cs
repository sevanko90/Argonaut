using Avalonia.Threading;

namespace Argonaut.Tests.Support;

public class UiThreadTests
{
    [Fact]
    public async Task APlainFact_StartsAndResumesOnTheUiThread()
    {
        Assert.True(Dispatcher.UIThread.CheckAccess(), "starts elsewhere");
        Assert.NotNull(SynchronizationContext.Current);
        int started = Environment.CurrentManagedThreadId;

        await Task.Run(() => Thread.Sleep(20), TestContext.Current.CancellationToken);

        Assert.Equal(started, Environment.CurrentManagedThreadId);
    }

    [Theory]
    [InlineData(1)]
    public void APlainTheory_RunsOnTheUiThread(int _) => Assert.IsType<AvaloniaSynchronizationContext>(SynchronizationContext.Current);
}
