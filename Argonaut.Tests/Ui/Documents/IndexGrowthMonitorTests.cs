using Argonaut.Ui.Documents;

namespace Argonaut.Tests.Ui.Documents;

/// <summary>
/// The growth monitor is documented as UI-thread-only, and under a real dispatcher it is: the
/// completion await resumes where it started. Away from one, that continuation resumes on whatever
/// thread completed the scan and can run alongside the owner's Dispose, so the test runs on a pool
/// thread to make the two race. Both paths tear the timer down, so the teardown has to be claimed atomically rather than
/// guarded by a null check.
/// </summary>
public class IndexGrowthMonitorTests
{
    [Fact]
    public Task CompletionRacingDispose_DoesNotThrow_AndTearsDownOnce()
        => Task.Run(RaceCompletionAgainstDisposeAsync, TestContext.Current.CancellationToken);

    private static async Task RaceCompletionAgainstDisposeAsync()
    {
        // Repeated because it is a race: a single pass would usually take one interleaving and
        // miss the window between the guard and the field it guarded.
        for (int i = 0; i < 500; i++)
        {
            TaskCompletionSource completion = new();
            int refreshes = 0;

            IndexGrowthMonitor monitor = new(
                TimeSpan.FromMilliseconds(50),
                completion.Task,
                isComplete: () => true,
                refresh: () => Interlocked.Increment(ref refreshes));

            using ManualResetEventSlim ready = new();
            Task completer = Task.Run(() =>
            {
                ready.Wait();
                completion.SetResult();
            }, cancellationToken: TestContext.Current.CancellationToken);

            ready.Set();
            monitor.Dispose(); // races the completion continuation
            await completer;

            // Exactly one caller owns the teardown, so the final refresh happens at most once
            // however the two threads interleave. (At-most, not exactly: Dispose legitimately
            // wins the claim and cancels the pending final refresh.)
            Assert.InRange(Volatile.Read(ref refreshes), 0, 1);
        }
    }
}
