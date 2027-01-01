using System.Diagnostics;
using System.Globalization;
using Argonaut.Engine.Logging;
using Argonaut.Engine.Settings;
using Argonaut.Shell;
using Argonaut.Shell.Tabs;
using Argonaut.Tests.Support;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;

namespace Argonaut.Tests.Benchmarks;

/// <summary>
/// What having several large documents open costs, in the real window drawn off screen: memory with
/// them open and after closing them, how long indexing them together takes against one after the
/// other, how long the window is busy meanwhile, and how long showing another tab takes. Run with
/// <c>dotnet run -c Release --project Argonaut.Tests -- --tabs [--size-mib N] [FILE ...]</c>.
///
/// Each document is opened from a fresh copy. On APFS a copy shares the original's blocks but none
/// of its cached pages, so it is read from disk as a file opened for the first time is, and takes
/// no more space.
/// </summary>
public static class TabsBaseline
{
    private const int SmallTabs = 30;
    private const int SmallRounds = 3;
    private const int Switches = 60;

    public static int Run(string[] args)
    {
        int sizeMiB = 1024;
        var originals = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--size-mib")
                sizeMiB = int.Parse(args[++i], CultureInfo.InvariantCulture);
            else
                originals.Add(Path.GetFullPath(args[i]));
        }

        string directory = Path.Combine(Path.GetTempPath(), $"argonaut-tabs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string[] warmups = WriteDocuments(directory, "warmup", 4);
            if (originals.Count == 0)
            {
                Console.Error.WriteLine($"Writing documents of {sizeMiB} MiB…");
                originals.AddRange(WriteDocuments(directory, "document", sizeMiB));
            }

            AppBuilder.Configure(() => new App(NullDiagnosticLog.Instance)).UseSkia()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .WithInterFont().SetupWithoutStarting();
            new Measurement(directory).Report(originals, warmups);
            return 0;
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string[] WriteDocuments(string directory, string name, int sizeMiB)
    {
        (IndexMemoryBaseline.Kind Kind, string Extension)[] kinds =
        [
            (IndexMemoryBaseline.Kind.Text, "log"),
            (IndexMemoryBaseline.Kind.Csv, "csv"),
            (IndexMemoryBaseline.Kind.NdJson, "ndjson"),
            (IndexMemoryBaseline.Kind.JsonRecords, "json"),
            (IndexMemoryBaseline.Kind.Xml, "xml"),
        ];
        return kinds.AsParallel().AsOrdered().Select(kind =>
        {
            string path = Path.Combine(directory, $"{name}.{kind.Extension}");
            IndexMemoryBaseline.Write(kind.Kind, path, sizeMiB * 1024L * 1024L);
            return path;
        }).ToArray();
    }

    private sealed class Measurement
    {
        private readonly string directory;
        private readonly MainWindow window;
        private readonly MainWindowViewModel tabs;
        private int copies;
        private TimeSpan longestTurn;

        public Measurement(string directory)
        {
            this.directory = directory;
            this.window = new MainWindow(SettingsStore.InMemory(), TestSchemas.Catalog(), NullDiagnosticLog.Instance,
                launcher: new RecordingSystemLauncher()) { Width = 1400, Height = 900 };
            this.window.Show();
            this.tabs = (MainWindowViewModel)this.window.DataContext!;
        }

        public void Report(IReadOnlyList<string> documents, string[] warmups)
        {
            // Every view and index jitted before anything is measured.
            OpenTogether(Copies(warmups));
            ShowEachTab();
            CloseAll();
            long empty = Settled();

            foreach (string document in documents)
                Console.WriteLine($"{Path.GetExtension(document)}: {new FileInfo(document).Length / (double)(1L << 30):0.00} GiB");

            string[] first = Copies(documents);
            var watch = Stopwatch.StartNew();
            foreach (string path in first)
                OpenTogether([path]);
            Console.WriteLine($"Opened and indexed one after another: {watch.Elapsed.TotalSeconds:0.0} s; window busy at most {this.longestTurn.TotalMilliseconds:0} ms at a time");
            CloseAll();
            Console.WriteLine($"Kept after closing them: {Size(Settled() - empty)}");

            this.longestTurn = TimeSpan.Zero;
            string[] second = Copies(documents);
            watch.Restart();
            OpenTogether(second);
            Console.WriteLine($"Opened and indexed together: {watch.Elapsed.TotalSeconds:0.0} s; window busy at most {this.longestTurn.TotalMilliseconds:0} ms at a time");
            ShowEachTab();
            Console.WriteLine($"Kept with {this.tabs.Tabs.Count} tabs open: {Size(Settled() - empty)}");
            Console.WriteLine($"Showing another tab: {ShowingATab()}");
            CloseAll();
            Console.WriteLine($"Kept after closing them: {Size(Settled() - empty)}");

            // More than once, as a leak grows with every round and a cache does not.
            for (int round = 1; round <= SmallRounds; round++)
            {
                string[] small = Enumerable.Range(0, SmallTabs).SelectMany(i => Copies([warmups[i % warmups.Length]])).ToArray();
                OpenTogether(small);
                ShowEachTab();
                long kept = Settled() - empty;
                Console.WriteLine($"Round {round}, kept with {SmallTabs} tabs of 4 MiB: {Size(kept)}, {Size(kept / SmallTabs)} each");
                Console.WriteLine($"Round {round}, showing another of them: {ShowingATab()}");
                var closed = Watched();
                CloseAll();
                kept = Settled() - empty;
                Console.WriteLine($"Round {round}, kept after closing them: {Size(kept)}; not freed: {StillAlive(closed)}");
            }
        }

        /// <summary>The open tabs and their documents, held weakly.</summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private List<(string Name, WeakReference Reference)> Watched() =>
            this.tabs.Tabs.SelectMany(static tab => new object[] { tab, tab.CurrentDocument! })
                .Select(static part => (part.GetType().Name, new WeakReference(part))).ToList();

        private static string StillAlive(List<(string Name, WeakReference Reference)> closed)
        {
            string alive = string.Join(", ", closed.Where(static part => part.Reference.IsAlive)
                .GroupBy(static part => part.Name).Select(static group => $"{group.Count()} {group.Key}"));
            return alive.Length == 0 ? "none" : alive;
        }

        private string[] Copies(IEnumerable<string> documents) => documents.Select(path =>
        {
            string copy = Path.Combine(this.directory, $"copy-{this.copies++}{Path.GetExtension(path)}");
            File.Copy(path, copy);
            return copy;
        }).ToArray();

        private void OpenTogether(string[] paths)
        {
            var opening = this.window.OpenFilesAsync(paths);
            RunUntil(() => opening.IsCompleted && this.tabs.Tabs.All(static tab => tab.CurrentDocument?.IndexingTask.IsCompleted ?? true));
            if (this.tabs.Tabs.FirstOrDefault(static tab => tab.CurrentDocument is null or { IndexingTask.IsCompletedSuccessfully: false }) is { } failed)
                throw new InvalidOperationException($"{failed.Label} did not open.");
        }

        private void ShowEachTab()
        {
            for (int i = 0; i < this.tabs.Tabs.Count; i++)
            {
                this.tabs.CycleTab(1);
                RunFor(5);
            }
        }

        /// <summary>From asking for a tab to its frame drawn, every tab having been shown before.</summary>
        private string ShowingATab()
        {
            var times = new List<double>();
            for (int i = 0; i < Switches; i++)
            {
                var watch = Stopwatch.StartNew();
                this.tabs.CycleTab(1);
                Turn();
                times.Add(watch.Elapsed.TotalMilliseconds);
                RunFor(3);
            }

            times.Sort();
            return $"{times[times.Count / 2]:0.0} ms median, {times[^1]:0.0} ms at most";
        }

        private void CloseAll()
        {
            foreach (DocumentTabViewModel tab in this.tabs.Tabs.ToArray())
            {
                var closing = this.tabs.CloseTabAsync(tab);
                RunUntil(() => closing.IsCompleted);
            }

            RunFor(10);
        }

        private long Settled()
        {
            RunFor(10);
            return IndexMemoryBaseline.LiveHeap();
        }

        private void RunUntil(Func<bool> done)
        {
            while (!done())
            {
                Turn();
                Thread.Sleep(1);
            }

            RunFor(5);
        }

        private void RunFor(int turns)
        {
            for (int i = 0; i < turns; i++)
                Turn();
        }

        /// <summary>What the window does between two frames: everything waiting, then a frame.</summary>
        private void Turn()
        {
            var watch = Stopwatch.StartNew();
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            if (watch.Elapsed > this.longestTurn)
                this.longestTurn = watch.Elapsed;
        }

        private static string Size(long bytes) => $"{bytes / (1024.0 * 1024.0):0.0} MB";
    }
}
