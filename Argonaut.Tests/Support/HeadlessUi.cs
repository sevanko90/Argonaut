using System.Runtime.CompilerServices;
using Avalonia.Threading;

namespace Argonaut.Tests.Support;

/// <summary>Helpers for the UI thread every test runs on (see AssemblyInfo.cs). Import with
/// <c>using static</c>.</summary>
internal static class HeadlessUi
{
    /// <summary>
    /// Lets the UI thread catch up: waits <paramref name="milliseconds"/> for background work (an
    /// index scan, a load) to post its results, then runs every job the dispatcher has queued.
    /// The default suits a view's first layout. A test waiting for something in particular uses
    /// <see cref="WaitUntilAsync"/>, which a slow machine cannot outlast.
    /// </summary>
    public static async Task PumpAsync(int milliseconds = 30)
    {
        await Task.Delay(milliseconds, TestContext.Current.CancellationToken);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// Runs the UI thread until <paramref name="condition"/> holds, returning as soon as it does.
    /// The generous limit costs nothing when the test passes; reaching it fails the test, naming
    /// the condition.
    /// </summary>
    public static async Task WaitUntilAsync(Func<bool> condition,
        [CallerArgumentExpression(nameof(condition))] string? description = null)
    {
        long deadline = Environment.TickCount64 + 30_000;
        while (true)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition())
                return;

            Assert.True(Environment.TickCount64 < deadline, $"Timed out waiting for {description}");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }
}
