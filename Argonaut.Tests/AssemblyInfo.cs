using Avalonia.Headless.XUnit;

// Every test runs on Avalonia's headless UI thread, plain [Fact] and [Theory] included, as the
// app's own code does: what a test awaits resumes on that thread. Without one, those continuations
// run on pool threads beside the test - a view model reading its mapping while the test closes it,
// which ends the process rather than failing a test. UiThreadTests checks this is in force.
[assembly: AvaloniaTestFramework]

// One test at a time: they share the one UI thread, and process-wide state besides (ToastService,
// ProgressBoard.Shared, heap measurements).
[assembly: CollectionBehavior(DisableTestParallelization = true)]
