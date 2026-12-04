using Avalonia.Threading;

namespace Argonaut.Tests.Support;

/// <summary>Helpers for tests running on Avalonia's headless UI thread (<c>[AvaloniaFact]</c>).
/// Import with <c>using static</c>.</summary>
internal static class HeadlessUi
{
    /// <summary>
    /// Lets the UI thread catch up: waits <paramref name="milliseconds"/> for background work (an
    /// index scan, a load) to post its results, then runs every job the dispatcher has queued.
    /// The default suits a view's first layout; a test waiting on a slower scan passes more.
    /// </summary>
    public static async Task PumpAsync(int milliseconds = 30)
    {
        await Task.Delay(milliseconds, TestContext.Current.CancellationToken);
        Dispatcher.UIThread.RunJobs();
    }
}
