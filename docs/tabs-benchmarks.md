# Tabs benchmarks

What having several large documents open costs: memory with them open and after closing them, how
long indexing them together takes, how long the window is busy meanwhile, and how long showing
another tab takes.

## Running it

```sh
dotnet build -c Release Argonaut.Tests/Argonaut.Tests.csproj
dotnet run -c Release --no-build --project Argonaut.Tests -- --tabs [--size-mib N] [FILE ...]
```

With no files it writes one document each of text, CSV, NDJSON, JSON and XML, of `--size-mib`
(default 1024). The harness is `Argonaut.Tests/Benchmarks/TabsBaseline.cs`. It drives the real window,
drawn off screen, and opens each document from a fresh copy, so none of it is in the page cache.
*Window busy* is the longest the UI thread went without being able to draw a frame.

Memory is managed heap after a full collection, above what the window held with nothing open and
every kind of view already used once. The rounds of 30 small documents are there to find leaks: what
is kept after closing them must not grow from one round to the next. Two closed tabs are still
referenced after each round, always two; their documents are closed.

## Result

Apple M5, 32 GB, 2027-01-01. Text 4.00 GiB, CSV 1.00, NDJSON 3.15, JSON 4.00, XML 0.49: 12.6 GiB.

| | |
|---|---:|
| Opened and indexed one after another | 9.4 s |
| Opened and indexed together | 6.8 s |
| Window busy, at most, while indexing together | 17 ms |
| Kept with the five open | 24.7 MB |
| Showing another tab, median | 2.0 ms |
| Showing another tab, at most | 5.5 ms |
| Kept with 30 tabs of 4 MiB, each | 2.6 MB |
| Kept after closing those, rounds 1, 2 and 3 | 20.9, 21.1, 21.1 MB |

So background tabs index as soon as they open and nothing is evicted: indexing together is faster
than in turn, and an idle tab costs a few megabytes.
