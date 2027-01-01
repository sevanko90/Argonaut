using BenchmarkDotNet.Running;

namespace Argonaut.Tests.Benchmarks;

// The test project's entry point. xUnit v3 test projects are executables, so Main is shared:
//   `-- --benchmark --filter *`   the BenchmarkDotNet suites;
//   `-- --index-memory ...`       the indexing speed and memory baseline (IndexMemoryBaseline);
//   `-- --tabs ...`               several large documents open in tabs (TabsBaseline);
//   anything else                 xUnit's in-process console runner, which is also what
//                                 `dotnet test` reaches through the VSTest adapter.
public static class BenchmarkProgram
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--index-memory")
            return IndexMemoryBaseline.Run(args[1..]);

        if (args.Length > 0 && args[0] == "--tabs")
            return TabsBaseline.Run(args[1..]);

        if (args.Length > 0 && args[0] == "--benchmark")
        {
            BenchmarkSwitcher.FromAssembly(typeof(BenchmarkProgram).Assembly).Run(args[1..]);
            return 0;
        }

        return await Xunit.Runner.InProc.SystemConsole.ConsoleRunner.Run(args);
    }
}
