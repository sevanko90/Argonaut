# Indexing benchmarks

What indexing costs for each kind of document - speed, allocation, peak memory, what the finished
index keeps, and whether anything is left behind once it is released - measured run after run, so
an improvement or a regression shows up against what came before. Newest run first.

Small documents are where a fixed per-session cost shows: see
[index-fixed-cost.md](index-fixed-cost.md) for the 1, 16 and 256 MiB runs, what they found and the
fix. A run should record a 1 MiB point as well as 1 GiB, so a fixed cost stays visible.

## Running it

```sh
dotnet build -c Release Argonaut.Tests/Argonaut.Tests.csproj
dotnet run -c Release --no-build --project Argonaut.Tests -- --index-memory --size-mib 1024 --out result.md
```

`--size-mib` sets each document's size (default 256; the runs below use 1024). The harness is
`Argonaut.Tests/Benchmarks/IndexMemoryBaseline.cs`: it writes deterministic documents, and runs
each in fresh processes so the peak working set belongs to that document alone. Each process
indexes a small document of the same kind first, then opens, indexes and releases the real one
three times, and its speed is the median cycle.

A whole process can run slow, so each document runs in three processes (`--processes N` changes
that; 1 gives a quick look) and the table shows the median process with the *Speed range* across
them. A change inside that range is noise. Memory is the same from process to process. A 1024 MiB
run takes about 75 seconds.

To add a run: a new section at the top of [Runs](#runs) with the date, the commit, what changed
and the harness's table, and a row at the top of each table in [Trend](#trend). Compare on the
same machine; a new machine starts a new baseline.

## Documents

- **Text**: log lines, 60-200 bytes, every 5,000th 40 KB.
- **Csv**: 12 columns, quoted text with commas and doubled quotes.
- **NdJson**: one record per line, nested object and array.
- **JsonRecords**: one root array of records (JsonShape.RecordArray).
- **JsonTokenDense**: one root array of short numbers (JsonShape.TokenDenseArray).
- **JsonRecordsWithHashes**: as JSON records, indexed the way a diff indexes.
- **Xml**: one root of CityGML-like records: namespaces, attributes, nested geometry.

## Columns

*Peak heap*, *Index kept* and *Left after release* are managed heap above the baseline taken
before indexing - kept is after a full collection with the index still open, left after release
is after closing it and collecting again (what a leak would show as). Both are read from the full
collection's own record of the heap (`GC.GetGCMemoryInfo`), not `GC.GetTotalMemory`, which on
.NET 10 on macOS counts small-object-heap survivors twice. *Peak working set* is the
whole process and includes the file's mapped pages, clean and free to reclaim on macOS.

Speed is warm-cache: each document is indexed straight after being written, so its pages are in
the OS page cache; a cold open from disk is bounded by the disk instead. The peak working set is
roughly the file for every kind, since the scan touches every byte - the managed heap columns are
the app's own memory.

## Trend

1 GiB documents, Apple M5.

Index kept:

| Run | Text | Csv | NdJson | JsonRecords | JsonTokenDense | JsonRecordsWithHashes | Xml |
|---|---:|---:|---:|---:|---:|---:|---:|
| 2026-12-04 `a0292b6` .NET 11 | 2.4 MB | 258.2 KB | 258.2 KB | 401.6 KB | 401.6 KB | 404.0 KB | 1.0 MB |
| 2026-10-31 `2e54969` segments sized in bytes | 2.4 MB | 257.7 KB | 257.9 KB | 401.4 KB | 401.3 KB | 404.5 KB | 1.0 MB |
| 2026-10-28 `c335c87` XML view | 2.5 MB | 259.2 KB | 259.0 KB | 777.0 KB | 776.8 KB | 781.5 KB | 1.6 MB |
| 2026-10-10 `2f5aaeb` UI spike check | 2.5 MB | 259.2 KB | 259.2 KB | 776.8 KB | 776.8 KB | 781.5 KB | - |
| 2026-09-26 `07f5cf5` sparse line index | 2.5 MB | 259.2 KB | 259.0 KB | 776.8 KB | 777.3 KB | 781.6 KB | - |
| 2026-09-26 `7b3e5e3` baseline | 2.5 MB | 98.0 MB | 95.7 MB | 777.0 KB | 776.8 KB | 781.5 KB | - |

Speed:

| Run | Text | Csv | NdJson | JsonRecords | JsonTokenDense | JsonRecordsWithHashes | Xml |
|---|---:|---:|---:|---:|---:|---:|---:|
| 2026-12-04 `a0292b6` .NET 11 | 6,318 MiB/s | 8,815 MiB/s | 8,914 MiB/s | 634 MiB/s | 466 MiB/s | 509 MiB/s | 955 MiB/s |
| 2026-10-31 `2e54969` segments sized in bytes | 6,254 MiB/s | 8,784 MiB/s | 9,095 MiB/s | 567 MiB/s | 442 MiB/s | 478 MiB/s | 902 MiB/s |
| 2026-10-28 `c335c87` XML view | 6,302 MiB/s | 9,029 MiB/s | 9,126 MiB/s | 565 MiB/s | 433 MiB/s | 469 MiB/s | 908 MiB/s |
| 2026-10-10 `2f5aaeb` UI spike check | 6,340 MiB/s | 9,086 MiB/s | 9,109 MiB/s | 563 MiB/s | 429 MiB/s | 472 MiB/s | - |
| 2026-09-26 `07f5cf5` sparse line index | 5,864 MiB/s | 8,066 MiB/s | 8,098 MiB/s | 565 MiB/s | 420 MiB/s | 473 MiB/s | - |
| 2026-09-26 `7b3e5e3` baseline | 5,701 MiB/s | 7,559 MiB/s | 7,771 MiB/s | 563 MiB/s | 435 MiB/s | 477 MiB/s | - |

## Runs

### 2026-12-04 - .NET 11 (`a0292b6`)

The same code retargeted from .NET 10 to .NET 11, nothing else changed. `main` (`ec2ce9f`) on
.NET 10.0.15 ran back to back with it on the same machine, as the comparison.

- Machine: Apple M5, 32 GB, 10 cores
- Runtime: .NET 11.0.0, macOS 27.2.1, Workstation GC
- 3 processes per document.

**1 GiB:**

| Document | Indexer | Items | Time | Speed | Speed range | Allocated | Alloc / byte | GCs (0/1/2) | Peak heap | Peak working set | Index kept | Left after release (1st / last) |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Text | RawSegmentIndex (wrap 160) | 9,996,610 | 162 ms | 6,318 MiB/s | 6,305-6,332 | 2.4 MB | 0.0023 | 0/0/0 | 2.4 MB | 1.05 GB | 2.4 MB | 232 B / 464 B |
| Csv | FileOffsetIndex | 6,414,338 | 116 ms | 8,815 MiB/s | 8,789-8,867 | 267.2 KB | 0.0003 | 0/0/0 | 297.2 KB | 1.05 GB | 258.2 KB | 232 B / 464 B |
| NdJson | FileOffsetIndex | 6,262,785 | 115 ms | 8,914 MiB/s | 8,907-8,944 | 267.3 KB | 0.0003 | 0/0/0 | 297.2 KB | 1.05 GB | 258.2 KB | 232 B / 464 B |
| JsonRecords | JsonSparseIndex | 16,370 | 1,616 ms | 634 MiB/s | 628-634 | 403.7 KB | 0.0004 | 0/0/0 | 438.0 KB | 1.06 GB | 401.6 KB | 232 B / 464 B |
| JsonTokenDense | JsonSparseIndex | 16,384 | 2,200 ms | 466 MiB/s | 464-466 | 403.7 KB | 0.0004 | 0/0/0 | 438.0 KB | 1.06 GB | 401.6 KB | 232 B / 464 B |
| JsonRecordsWithHashes | JsonSparseIndex + content hashes | 16,371 | 2,010 ms | 509 MiB/s | 504-510 | 408.1 KB | 0.0004 | 0/0/0 | 446.1 KB | 1.06 GB | 404.0 KB | 232 B / 464 B |
| Xml | XmlSparseIndex | 16,302 | 1,073 ms | 955 MiB/s | 950-967 | 1.1 MB | 0.0010 | 0/0/0 | 1.1 MB | 1.06 GB | 1.0 MB | 232 B / 464 B |

**1 MiB:**

| Document | Indexer | Items | Time | Speed | Speed range | Allocated | Alloc / byte | GCs (0/1/2) | Peak heap | Peak working set | Index kept | Left after release (1st / last) |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Text | RawSegmentIndex (wrap 160) | 9,816 | 0 ms | 2,094 MiB/s | 2,019-2,105 | 18.8 KB | 0.0183 | 0/0/0 | 48.5 KB | 50.3 MB | 17.7 KB | 232 B / 464 B |
| Csv | FileOffsetIndex | 8,194 | 0 ms | 6,458 MiB/s | 5,909-6,607 | 18.9 KB | 0.0144 | 0/0/0 | 48.5 KB | 51.5 MB | 17.9 KB | 232 B / 464 B |
| NdJson | FileOffsetIndex | 8,193 | 0 ms | 6,579 MiB/s | 6,330-6,690 | 18.9 KB | 0.0140 | 0/0/0 | 48.5 KB | 51.4 MB | 17.8 KB | 232 B / 464 B |
| JsonRecords | JsonSparseIndex | 16 | 3 ms | 301 MiB/s | 301-302 | 30.7 KB | 0.0300 | 0/0/0 | 56.5 KB | 61.1 MB | 28.8 KB | 232 B / 464 B |
| JsonTokenDense | JsonSparseIndex | 16 | 5 ms | 189 MiB/s | 188-190 | 30.7 KB | 0.0300 | 0/0/0 | 56.5 KB | 61.3 MB | 28.7 KB | 232 B / 464 B |
| JsonRecordsWithHashes | JsonSparseIndex + content hashes | 17 | 5 ms | 219 MiB/s | 218-221 | 35.1 KB | 0.0343 | 0/0/0 | 64.6 KB | 62.3 MB | 31.1 KB | 232 B / 464 B |
| Xml | XmlSparseIndex | 16 | 5 ms | 203 MiB/s | 203-204 | 101.5 KB | 0.0988 | 0/0/0 | 128.8 KB | 55.2 MB | 74.6 KB | 232 B / 464 B |

**.NET 10.0.15 on `ec2ce9f`, the same hour, 1 GiB:**

| Document | Indexer | Items | Time | Speed | Speed range | Allocated | Alloc / byte | GCs (0/1/2) | Peak heap | Peak working set | Index kept | Left after release (1st / last) |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Text | RawSegmentIndex (wrap 160) | 9,996,610 | 167 ms | 6,147 MiB/s | 6,145-6,169 | 2.4 MB | 0.0023 | 0/0/0 | 2.4 MB | 1.05 GB | 2.4 MB | 232 B / 464 B |
| Csv | FileOffsetIndex | 6,414,338 | 117 ms | 8,783 MiB/s | 8,774-8,810 | 267.3 KB | 0.0003 | 0/0/0 | 296.9 KB | 1.05 GB | 258.0 KB | 232 B / 464 B |
| NdJson | FileOffsetIndex | 6,262,785 | 114 ms | 8,949 MiB/s | 8,928-8,965 | 267.3 KB | 0.0003 | 0/0/0 | 296.9 KB | 1.05 GB | 257.9 KB | 232 B / 464 B |
| JsonRecords | JsonSparseIndex | 16,370 | 1,799 ms | 569 MiB/s | 568-570 | 403.7 KB | 0.0004 | 0/0/0 | 437.7 KB | 1.06 GB | 401.3 KB | 232 B / 464 B |
| JsonTokenDense | JsonSparseIndex | 16,384 | 2,314 ms | 442 MiB/s | 434-443 | 403.4 KB | 0.0004 | 0/0/0 | 437.7 KB | 1.06 GB | 401.3 KB | 232 B / 464 B |
| JsonRecordsWithHashes | JsonSparseIndex + content hashes | 16,371 | 2,136 ms | 479 MiB/s | 476-481 | 408.2 KB | 0.0004 | 0/0/0 | 437.7 KB | 1.06 GB | 403.7 KB | 232 B / 464 B |
| Xml | XmlSparseIndex | 16,302 | 1,125 ms | 910 MiB/s | 904-920 | 1.1 MB | 0.0010 | 0/0/0 | 1.1 MB | 1.05 GB | 1.0 MB | 232 B / 464 B |

- **JSON and XML index faster with no code change**: records 569 → 634 MiB/s (+11%), with
  content hashes 479 → 509 (+6%), token-dense 442 → 466 (+5%), XML 910 → 955 (+5%), each
  outside the other's speed range. Text 6,147 → 6,318 (+3%). CSV and NDJSON are unchanged.
- **Allocation, index kept and what is left after release are unchanged** to within a few
  hundred bytes.
- **Baseline heap before indexing fell from about 96 KB to 34 KB**; the baseline working set
  rose about 2 MB. Both are the runtime's own start-up, not the indexers.
- At 1 MiB the differences sit inside the speed ranges, except XML (190 → 203 MiB/s) and JSON
  with hashes (203 → 219).

### 2026-10-31 - segments sized in bytes (`2e54969`)

`SegmentedAppendLog<T>` segments went from 8,192 items to about 16 KiB, so an index session's
first append no longer buys up to 384 KiB per log on the large object heap
([index-fixed-cost.md](index-fixed-cost.md)). The harness changed with it: the peak sampler no
longer counts its own allocation, and *Index kept* / *Left after release* read the collection's
record of the heap instead of `GC.GetTotalMemory`.

- Machine: Apple M5, 32 GB, 10 cores
- Runtime: .NET 10.0.5, macOS 27.0.1, Workstation GC
- 3 processes per document.

**1 GiB:**

| Document | Indexer | Items | Time | Speed | Speed range | Allocated | Alloc / byte | GCs (0/1/2) | Peak heap | Peak working set | Index kept | Left after release (1st / last) |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Text | RawSegmentIndex (wrap 160) | 9,996,610 | 164 ms | 6,254 MiB/s | 6,225-6,294 | 2.4 MB | 0.0023 | 0/0/0 | 2.4 MB | 1.05 GB | 2.4 MB | 232 B / 464 B |
| Csv | FileOffsetIndex | 6,414,338 | 117 ms | 8,784 MiB/s | 8,782-8,931 | 267.3 KB | 0.0003 | 0/0/0 | 296.9 KB | 1.05 GB | 257.7 KB | 232 B / 464 B |
| NdJson | FileOffsetIndex | 6,262,785 | 113 ms | 9,095 MiB/s | 8,943-9,095 | 267.3 KB | 0.0003 | 0/0/0 | 296.9 KB | 1.05 GB | 257.9 KB | 232 B / 464 B |
| JsonRecords | JsonSparseIndex | 16,370 | 1,805 ms | 567 MiB/s | 566-568 | 403.7 KB | 0.0004 | 0/0/0 | 437.7 KB | 1.06 GB | 401.4 KB | 232 B / 464 B |
| JsonTokenDense | JsonSparseIndex | 16,384 | 2,319 ms | 442 MiB/s | 437-448 | 403.4 KB | 0.0004 | 0/0/0 | 437.7 KB | 1.06 GB | 401.3 KB | 232 B / 464 B |
| JsonRecordsWithHashes | JsonSparseIndex + content hashes | 16,371 | 2,143 ms | 478 MiB/s | 474-478 | 408.9 KB | 0.0004 | 0/0/0 | 453.8 KB | 1.06 GB | 404.5 KB | 440 B / 1.3 KB |
| Xml | XmlSparseIndex | 16,302 | 1,136 ms | 902 MiB/s | 901-920 | 1.1 MB | 0.0010 | 0/0/0 | 1.1 MB | 1.05 GB | 1.0 MB | 232 B / 464 B |

**1 MiB** (where the fixed cost showed; the 2026-10-31 analysis measured 583 KB allocated for
JSON and 862 KB for XML here before the change):

| Document | Indexer | Items | Time | Speed | Speed range | Allocated | Alloc / byte | GCs (0/1/2) | Peak heap | Peak working set | Index kept | Left after release (1st / last) |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Text | RawSegmentIndex (wrap 160) | 9,816 | 0 ms | 2,088 MiB/s | 2,068-2,172 | 18.8 KB | 0.0184 | 0/0/0 | 48.2 KB | 47.3 MB | 17.4 KB | 232 B / 464 B |
| Csv | FileOffsetIndex | 8,194 | 0 ms | 6,587 MiB/s | 6,235-6,590 | 19.0 KB | 0.0144 | 0/0/0 | 48.2 KB | 48.5 MB | 17.5 KB | 232 B / 464 B |
| NdJson | FileOffsetIndex | 8,193 | 0 ms | 6,252 MiB/s | 6,170-6,287 | 19.0 KB | 0.0141 | 0/0/0 | 48.2 KB | 48.5 MB | 17.5 KB | 232 B / 464 B |
| JsonRecords | JsonSparseIndex | 16 | 3 ms | 300 MiB/s | 295-300 | 30.7 KB | 0.0300 | 0/0/0 | 56.2 KB | 58.1 MB | 28.5 KB | 232 B / 464 B |
| JsonTokenDense | JsonSparseIndex | 16 | 5 ms | 186 MiB/s | 185-187 | 30.4 KB | 0.0297 | 0/0/0 | 56.2 KB | 57.6 MB | 28.4 KB | 232 B / 464 B |
| JsonRecordsWithHashes | JsonSparseIndex + content hashes | 17 | 5 ms | 202 MiB/s | 202-204 | 35.2 KB | 0.0344 | 0/0/0 | 56.2 KB | 58.1 MB | 30.8 KB | 232 B / 464 B |
| Xml | XmlSparseIndex | 16 | 5 ms | 192 MiB/s | 191-194 | 101.5 KB | 0.0989 | 0/0/0 | 128.5 KB | 51.7 MB | 74.3 KB | 232 B / 464 B |

- **Index kept at 1 GiB: JSON 777 → 401 KB, XML 1.6 → 1.0 MB**; CSV, NDJSON and Text unchanged,
  their segments were already full. At 1 MiB: JSON 28 KB, XML 74 KB, CSV/NDJSON/Text 17.5 KB.
  These match the expectations in index-fixed-cost.md and the Linux VM run below to within a
  few KB.
- **Speed: unchanged** for Text, JSON and XML, all inside or above the previous run's ranges.
  CSV (8,784, range 8,782-8,931) and NDJSON (9,095) read 1-3% under the previous ranges; an
  earlier pass the same hour measured CSV at 8,985 (8,959-9,047), so treat it as the machine.
- **`GC.GetTotalMemory` double-counted.** With every segment now under the large object
  threshold, the first pass of this run reported *Index kept* at twice *Allocated* (JSON 802.5 KB
  kept against 403.7 KB allocated). A 20-line program reproduces it on this runtime: 401 KB of
  live 16 KB arrays reads as an 802 KB `GetTotalMemory` delta while `GC.GetGCMemoryInfo` reports
  401 KB. Earlier runs' *Index kept* was right for CSV, NDJSON, Text and JSON, whose segments were
  all on the large object heap; XML's 1.6 MB included its two small `long` logs counted twice.

### 2026-10-31 - segments sized in bytes (cloud Linux VM, new baseline)

`SegmentedAppendLog<T>` segments went from 8,192 items to about 16 KiB, so an index session's
first append no longer buys up to 384 KiB per log on the large object heap
([index-fixed-cost.md](index-fixed-cost.md)). Measured before and after on a different machine
from every run below, so it is its own baseline and is not in the M5 trend tables.

- Machine: X64, 4 cores (cloud VM)
- Runtime: .NET 10.0.14, Ubuntu 24.04.5 LTS, Workstation GC
- 3 processes per document.

**1 MiB, before** (the fixed cost dominates):

| Document | Indexer | Items | Time | Speed | Speed range | Allocated | Alloc / byte | GCs (0/1/2) | Peak heap | Peak working set | Index kept | Left after release (1st / last) |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Text | RawSegmentIndex (wrap 160) | 9,816 | 1 ms | 718 MiB/s | 519-721 | 141.6 KB | 0.1381 | 0/0/0 | 168.8 KB | 39.9 MB | 129.4 KB | 208 B / 440 B |
| Csv | FileOffsetIndex | 8,194 | 1 ms | 1,756 MiB/s | 1,467-2,257 | 138.8 KB | 0.1054 | 0/0/0 | 168.8 KB | 40.2 MB | 129.5 KB | 208 B / 440 B |
| NdJson | FileOffsetIndex | 8,193 | 1 ms | 1,929 MiB/s | 1,686-1,941 | 139.0 KB | 0.1030 | 0/0/0 | 160.8 KB | 40.3 MB | 129.6 KB | 208 B / 440 B |
| JsonRecords | JsonSparseIndex | 16 | 10 ms | 99 MiB/s | 67-117 | 613.9 KB | 0.5995 | 0/0/0 | 648.9 KB | 46.9 MB | 580.4 KB | 208 B / 440 B |
| JsonTokenDense | JsonSparseIndex | 16 | 17 ms | 59 MiB/s | 56-74 | 631.6 KB | 0.6168 | 0/0/0 | 656.9 KB | 46.7 MB | 580.4 KB | 208 B / 440 B |
| JsonRecordsWithHashes | JsonSparseIndex + content hashes | 17 | 17 ms | 60 MiB/s | 59-81 | 636.0 KB | 0.6211 | 0/0/0 | 665.0 KB | 46.9 MB | 582.8 KB | 208 B / 440 B |
| Xml | XmlSparseIndex | 16 | 13 ms | 78 MiB/s | 57-88 | 901.8 KB | 0.8780 | 0/0/0 | 928.9 KB | 43.8 MB | 834.1 KB | 208 B / 440 B |

**1 MiB, after:**

| Document | Indexer | Items | Time | Speed | Speed range | Allocated | Alloc / byte | GCs (0/1/2) | Peak heap | Peak working set | Index kept | Left after release (1st / last) |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Text | RawSegmentIndex (wrap 160) | 9,816 | 2 ms | 622 MiB/s | 617-761 | 29.6 KB | 0.0289 | 0/0/0 | 56.8 KB | 39.9 MB | 17.4 KB | 208 B / 440 B |
| Csv | FileOffsetIndex | 8,194 | 1 ms | 1,728 MiB/s | 1,481-1,787 | 26.8 KB | 0.0203 | 0/0/0 | 48.8 KB | 40.3 MB | 17.6 KB | 208 B / 440 B |
| NdJson | FileOffsetIndex | 8,193 | 1 ms | 1,801 MiB/s | 1,776-1,826 | 26.8 KB | 0.0198 | 0/0/0 | 48.8 KB | 40.5 MB | 17.5 KB | 208 B / 440 B |
| JsonRecords | JsonSparseIndex | 16 | 12 ms | 84 MiB/s | 83-88 | 64.8 KB | 0.0633 | 0/0/0 | 96.9 KB | 46.7 MB | 28.3 KB | 208 B / 440 B |
| JsonTokenDense | JsonSparseIndex | 16 | 19 ms | 52 MiB/s | 48-81 | 85.5 KB | 0.0835 | 0/0/0 | 110.9 KB | 46.5 MB | 28.4 KB | 240 B / 472 B |
| JsonRecordsWithHashes | JsonSparseIndex + content hashes | 17 | 19 ms | 52 MiB/s | 44-70 | 90.0 KB | 0.0878 | 0/0/0 | 113.0 KB | 46.8 MB | 30.8 KB | 208 B / 440 B |
| Xml | XmlSparseIndex | 16 | 12 ms | 80 MiB/s | 69-85 | 135.9 KB | 0.1323 | 0/0/0 | 169.0 KB | 44.1 MB | 74.3 KB | 208 B / 440 B |

**1 GiB, before:**

| Document | Indexer | Items | Time | Speed | Speed range | Allocated | Alloc / byte | GCs (0/1/2) | Peak heap | Peak working set | Index kept | Left after release (1st / last) |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Text | RawSegmentIndex (wrap 160) | 9,996,610 | 409 ms | 2,507 MiB/s | 2,241-2,524 | 3.5 MB | 0.0035 | 0/0/0 | 3.8 MB | 1.05 GB | 2.5 MB | 208 B / 3.4 KB |
| Csv | FileOffsetIndex | 6,414,338 | 306 ms | 3,345 MiB/s | 3,216-3,355 | 1.0 MB | 0.0010 | 0/0/0 | 1.1 MB | 1.04 GB | 257.5 KB | 208 B / 440 B |
| NdJson | FileOffsetIndex | 6,262,785 | 302 ms | 3,396 MiB/s | 3,357-3,413 | 1.0 MB | 0.0010 | 0/0/0 | 1.1 MB | 1.04 GB | 257.4 KB | 208 B / 440 B |
| JsonRecords | JsonSparseIndex | 16,370 | 2,925 ms | 350 MiB/s | 315-356 | 8.0 MB | 0.0078 | 0/0/0 | 9.3 MB | 1.06 GB | 772.5 KB | 208 B / 440 B |
| JsonTokenDense | JsonSparseIndex | 16,384 | 5,524 ms | 185 MiB/s | 179-192 | 14.5 MB | 0.0142 | 0/0/0 | 15.9 MB | 1.06 GB | 772.5 KB | 208 B / 440 B |
| JsonRecordsWithHashes | JsonSparseIndex + content hashes | 16,371 | 4,901 ms | 209 MiB/s | 207-219 | 13.0 MB | 0.0127 | 0/0/0 | 15.1 MB | 1.06 GB | 777.8 KB | 3.2 KB / 3.4 KB |
| Xml | XmlSparseIndex | 16,302 | 1,872 ms | 547 MiB/s | 497-551 | 6.2 MB | 0.0060 | 0/0/0 | 7.3 MB | 1.05 GB | 1.4 MB | 208 B / 440 B |

**1 GiB, after:**

| Document | Indexer | Items | Time | Speed | Speed range | Allocated | Alloc / byte | GCs (0/1/2) | Peak heap | Peak working set | Index kept | Left after release (1st / last) |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Text | RawSegmentIndex (wrap 160) | 9,996,610 | 447 ms | 2,291 MiB/s | 2,240-2,421 | 3.5 MB | 0.0034 | 0/0/0 | 3.8 MB | 1.05 GB | 2.4 MB | 208 B / 440 B |
| Csv | FileOffsetIndex | 6,414,338 | 306 ms | 3,341 MiB/s | 3,316-3,463 | 1.0 MB | 0.0010 | 0/0/0 | 1.1 MB | 1.04 GB | 257.8 KB | 208 B / 440 B |
| NdJson | FileOffsetIndex | 6,262,785 | 310 ms | 3,302 MiB/s | 3,070-3,384 | 1.0 MB | 0.0010 | 0/0/0 | 1.2 MB | 1.04 GB | 260.9 KB | 208 B / 3.4 KB |
| JsonRecords | JsonSparseIndex | 16,370 | 3,355 ms | 305 MiB/s | 283-346 | 8.7 MB | 0.0085 | 0/0/0 | 9.7 MB | 1.06 GB | 409.1 KB | 208 B / 440 B |
| JsonTokenDense | JsonSparseIndex | 16,384 | 4,884 ms | 210 MiB/s | 196-216 | 12.6 MB | 0.0123 | 0/0/0 | 13.7 MB | 1.06 GB | 404.3 KB | 3.2 KB / 3.4 KB |
| JsonRecordsWithHashes | JsonSparseIndex + content hashes | 16,371 | 4,559 ms | 225 MiB/s | 222-250 | 11.9 MB | 0.0116 | 0/0/0 | 13.7 MB | 1.06 GB | 406.6 KB | 3.2 KB / 3.4 KB |
| Xml | XmlSparseIndex | 16,302 | 1,972 ms | 519 MiB/s | 480-535 | 6.0 MB | 0.0059 | 0/0/0 | 7.0 MB | 1.05 GB | 1.0 MB | 3.2 KB / 3.4 KB |

- **Index kept at 1 MiB: 580 → 28 KB (JSON), 834 → 74 KB (XML), 130 → 18 KB (CSV, NDJSON,
  Text).** At 1 GiB JSON 773 → 409 KB and XML 1.4 → 1.0 MB; CSV, NDJSON and Text unchanged, their
  segments were already full.
- **Speed: within noise**, in both directions.
- **The 1 GiB *Allocated* column above is inflated on this machine** by the harness's own
  sampler: reading `Environment.WorkingSet` every millisecond allocates ~3 KB a call on Linux
  (~2.5 MB/s). Fixed in the same change (working set every 50 ms, sampler's own allocation
  subtracted); re-run after it, 1 GiB *Allocated* is Text 2.4 MB, Csv/NdJson 267.3 KB,
  JsonRecords 403.4 KB, Xml 1.1 MB - matching *Index kept*. *Index kept* above is unaffected.

### 2026-10-28 - XML view (`c335c87`)

The XML tree view's index joins the harness: `XmlSparseIndex` over one root of CityGML-like
records. It indexes and checks the document's structure in one pass at 908 MiB/s, faster than
JSON's sparse index (whose speed is set by its separate validation pass), with allocation that
does not grow with the file. It keeps 1.6 MB per GiB: the sparse containers and checkpoints, plus
the same-name sibling counts snapshotted at each checkpoint for XPath numbering. The other
documents are unchanged within their ranges; step 1 of the XML work moved tree-view code but no
indexer.

| Document | Indexer | Items | Time | Speed | Speed range | Allocated | Alloc / byte | GCs (0/1/2) | Peak heap | Peak working set | Index kept | Left after release (1st / last) |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Text | RawSegmentIndex (wrap 160) | 9,996,610 | 163 ms | 6,302 MiB/s | 6,194-6,305 | 2.5 MB | 0.0024 | 0/0/0 | 2.5 MB | 1.05 GB | 2.5 MB | 488 B / 952 B |
| Csv | FileOffsetIndex | 6,414,338 | 113 ms | 9,029 MiB/s | 9,019-9,030 | 267.0 KB | 0.0003 | 0/0/0 | 296.8 KB | 1.05 GB | 259.2 KB | 488 B / 952 B |
| NdJson | FileOffsetIndex | 6,262,785 | 112 ms | 9,126 MiB/s | 9,111-9,151 | 267.0 KB | 0.0003 | 0/0/0 | 296.8 KB | 1.05 GB | 259.0 KB | 488 B / 952 B |
| JsonRecords | JsonSparseIndex | 16,370 | 1,812 ms | 565 MiB/s | 560-567 | 774.8 KB | 0.0007 | 0/0/0 | 800.8 KB | 1.06 GB | 777.0 KB | 488 B / 952 B |
| JsonTokenDense | JsonSparseIndex | 16,384 | 2,366 ms | 433 MiB/s | 402-434 | 774.4 KB | 0.0007 | 0/0/0 | 800.8 KB | 1.06 GB | 776.8 KB | 488 B / 952 B |
| JsonRecordsWithHashes | JsonSparseIndex + content hashes | 16,371 | 2,181 ms | 469 MiB/s | 469-476 | 779.2 KB | 0.0007 | 0/0/0 | 800.8 KB | 1.06 GB | 781.5 KB | 488 B / 952 B |
| Xml | XmlSparseIndex | 16,302 | 1,128 ms | 908 MiB/s | 902-915 | 1.5 MB | 0.0014 | 0/0/0 | 1.5 MB | 1.05 GB | 1.6 MB | 488 B / 952 B |

### 2026-10-10 - UI spike check (`2f5aaeb`)

A check after the UI chrome spike (icons, tree hints, expanders, search pills), which changed
drawing and view models but no indexer.

- Machine: Apple M5, 32 GB, 10 cores
- Runtime: .NET 10.0.5, macOS 27.0.1, Workstation GC
- 3 processes per document.

| Document | Indexer | Items | Time | Speed | Speed range | Allocated | Alloc / byte | GCs (0/1/2) | Peak heap | Peak working set | Index kept | Left after release (1st / last) |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Text | RawSegmentIndex (wrap 160) | 9,996,610 | 162 ms | 6,340 MiB/s | 6,195-6,348 | 2.5 MB | 0.0024 | 0/0/0 | 2.5 MB | 1.05 GB | 2.5 MB | 488 B / 952 B |
| Csv | FileOffsetIndex | 6,414,338 | 113 ms | 9,086 MiB/s | 9,023-9,118 | 266.8 KB | 0.0003 | 0/0/0 | 296.8 KB | 1.05 GB | 259.2 KB | 488 B / 952 B |
| NdJson | FileOffsetIndex | 6,262,785 | 112 ms | 9,109 MiB/s | 9,085-9,192 | 266.8 KB | 0.0003 | 0/0/0 | 296.8 KB | 1.05 GB | 259.2 KB | 488 B / 952 B |
| JsonRecords | JsonSparseIndex | 16,370 | 1,818 ms | 563 MiB/s | 559-564 | 774.6 KB | 0.0007 | 0/0/0 | 800.8 KB | 1.06 GB | 776.8 KB | 488 B / 952 B |
| JsonTokenDense | JsonSparseIndex | 16,384 | 2,386 ms | 429 MiB/s | 422-429 | 774.3 KB | 0.0007 | 0/0/0 | 800.8 KB | 1.06 GB | 776.8 KB | 488 B / 952 B |
| JsonRecordsWithHashes | JsonSparseIndex + content hashes | 16,371 | 2,168 ms | 472 MiB/s | 471-484 | 779.0 KB | 0.0007 | 0/0/0 | 800.8 KB | 1.06 GB | 781.5 KB | 488 B / 952 B |

- **Memory: identical.** Allocation, peak heap, index kept and what is left after release match
  the previous run to the byte, give or take a few hundred bytes of noise.
- **JSON speed: unchanged**, inside the previous ranges.
- **Text, CSV and NDJSON read 8-13% faster** with no change to their indexers. The macOS point
  release is the only other difference; treat it as the machine, not the code.

### 2026-09-26 - sparse line index (`07f5cf5`)

The CSV and NDJSON line index went from a span per line to an anchor every 64 KB or 1024 lines.

- Machine: Apple M5, 32 GB, 10 cores
- Runtime: .NET 10.0.5, macOS 27.0.0, Workstation GC
- 3 processes per document.

| Document | Indexer | Items | Time | Speed | Speed range | Allocated | Alloc / byte | GCs (0/1/2) | Peak heap | Peak working set | Index kept | Left after release (1st / last) |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Text | RawSegmentIndex (wrap 160) | 9,996,610 | 175 ms | 5,864 MiB/s | 5,786-5,900 | 2.5 MB | 0.0024 | 0/0/0 | 2.5 MB | 1.05 GB | 2.5 MB | 488 B / 952 B |
| Csv | FileOffsetIndex | 6,414,338 | 127 ms | 8,066 MiB/s | 8,030-8,131 | 266.8 KB | 0.0003 | 0/0/0 | 296.8 KB | 1.05 GB | 259.2 KB | 488 B / 952 B |
| NdJson | FileOffsetIndex | 6,262,785 | 126 ms | 8,098 MiB/s | 8,088-8,137 | 266.8 KB | 0.0003 | 0/0/0 | 296.8 KB | 1.05 GB | 259.0 KB | 488 B / 952 B |
| JsonRecords | JsonSparseIndex | 16,370 | 1,812 ms | 565 MiB/s | 561-566 | 774.6 KB | 0.0007 | 0/0/0 | 800.8 KB | 1.06 GB | 776.8 KB | 488 B / 952 B |
| JsonTokenDense | JsonSparseIndex | 16,384 | 2,440 ms | 420 MiB/s | 419-434 | 774.6 KB | 0.0007 | 0/0/0 | 816.7 KB | 1.05 GB | 777.3 KB | 488 B / 2.7 KB |
| JsonRecordsWithHashes | JsonSparseIndex + content hashes | 16,371 | 2,165 ms | 473 MiB/s | 464-475 | 779.0 KB | 0.0007 | 0/0/0 | 800.8 KB | 1.06 GB | 781.6 KB | 488 B / 952 B |

- **CSV and NDJSON: 98 MB → 259 KB kept**, allocation down by the same, and the three gen-2
  collections are gone. Speed reads about 6% up, but the baseline was a single process with no
  range, so treat it as unchanged. *Items* is still the line count.
- **Peak working set 1.14 GB → 1.05 GB** for CSV and NDJSON: the per-line list was the only thing
  above the mapped file.
- Text and JSON: unchanged within noise.

### 2026-09-26 - baseline (`7b3e5e3`)

The first run of the harness, after the JSON view moved to the sparse index.

- Machine: Apple M5, 32 GB, 10 cores
- Runtime: .NET 10.0.5, macOS 27.0.0, Workstation GC

| Document | Indexer | Items | Time | Speed | Allocated | Alloc / byte | GCs (0/1/2) | Peak heap | Peak working set | Index kept | Left after release (1st / last) |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Text | RawSegmentIndex (wrap 160) | 9,996,610 | 180 ms | 5,701 MiB/s | 2.5 MB | 0.0024 | 0/0/0 | 2.5 MB | 1.05 GB | 2.5 MB | -7.6 KB / -7.1 KB |
| Csv | FileOffsetIndex | 6,414,338 | 135 ms | 7,559 MiB/s | 98.0 MB | 0.0957 | 3/3/3 | 98.1 MB | 1.14 GB | 98.0 MB | 488 B / 952 B |
| NdJson | FileOffsetIndex | 6,262,785 | 132 ms | 7,771 MiB/s | 95.7 MB | 0.0934 | 3/3/3 | 95.7 MB | 1.14 GB | 95.7 MB | 488 B / 952 B |
| JsonRecords | JsonSparseIndex | 16,370 | 1,818 ms | 563 MiB/s | 774.6 KB | 0.0007 | 0/0/0 | 800.8 KB | 1.05 GB | 777.0 KB | 488 B / 952 B |
| JsonTokenDense | JsonSparseIndex | 16,384 | 2,352 ms | 435 MiB/s | 774.3 KB | 0.0007 | 0/0/0 | 800.8 KB | 1.05 GB | 776.8 KB | 488 B / 952 B |
| JsonRecordsWithHashes | JsonSparseIndex + content hashes | 16,371 | 2,147 ms | 477 MiB/s | 779.0 KB | 0.0007 | 0/0/0 | 800.8 KB | 1.06 GB | 781.5 KB | 488 B / 952 B |

- **Lines cost 16 bytes each.** CSV and NDJSON kept a `FileLineSpan` per line (~96 MB for 6.3M
  lines), which was all of their allocation; the three gen-2 collections were most likely that
  list growing on the large object heap.
- **The JSON index is 0.0007 bytes per file byte** - under 1 MB for a gigabyte, whatever the
  shape. Speed is what shape changes: token-dense JSON is the slowest, and content hashes (what a
  diff indexes with) cost about 18% over the plain index. JSON runs its structural scan and
  validation side by side, so its time is the slower of the two.
- **Nothing is left behind.** After release and a full collection the heap is back to its baseline
  within a kilobyte; the few hundred bytes that grow per cycle are the harness's own, identical
  for every indexer. The text case reads slightly negative because its baseline caught some
  warm-up garbage.
- **Against the July profile** (a 1 GB file, dense token index): JSON allocated 2.82 GB then and
  775 KB now; the raw index was ~1 GB/s then, measured differently and on a different machine.
