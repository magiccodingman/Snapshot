# Archive worker reuse: measured results

Measured November 30, 2026 against baseline commit
`3229584a368372ff4fed6486d502cf6ded28d809` and the bounded-worker repair.
Both runs used this harness, .NET 10.0.15, Debian 13 x64, nine reported logical
processors, workstation GC, locally created fixtures, and three repetitions.
These are warm-filesystem microbenchmarks on a shared host. Elapsed times vary
with host load; cumulative allocation exposes the repeated-metadata cost more
directly. Allocation totals are not peak memory.

## Four simultaneous handlers

| Scenario | Before median | After median | Before allocated | After allocated |
| --- | ---: | ---: | ---: | ---: |
| 500 × 64-byte stored entries | 126.17 ms | 2.42 ms | 231.61 MiB | 2.52 MiB |
| 2,000 × 64-byte stored entries | 3,470.39 ms | 13.58 ms | 2,963.71 MiB | 8.22 MiB |
| 5,000 × 64-byte stored entries | 19,898.67 ms | 41.83 ms | 17,357.36 MiB | 19.45 MiB |
| 64 × 256-KiB compressible entries | 2.87 ms | 0.92 ms | 11.14 MiB | 0.90 MiB |
| 64 × 256-KiB seeded-random entries | 6.11 ms | 3.09 ms | 11.20 MiB | 0.94 MiB |
| 200 × 4-KiB entries, 1-ms handler delay | 204.17 ms | 200.72 ms | 53.77 MiB | 1.52 MiB |

The largest tiny-file case reduces measured elapsed time by approximately 476×
and managed allocation by approximately 893×. The implementation changes archive
construction from once per entry to once per worker. It does not decompress the
whole archive when locating a single entry: the avoided work is central-directory
metadata loading and the associated allocation.

The sequential path is unchanged. It is still suitable for tiny entries and cheap
handlers; parallelism is not universally faster. In the repaired run, the
5,000-entry sequential median was 34.49 ms and 5.44 MiB, versus 41.83 ms and
19.45 MiB for four workers. The artificial delayed-sink case benefits from
parallel waiting in both versions; worker reuse mainly removes its extra allocation.

## Evidence and follow-up

- [Baseline samples](results/before-3229584.json): 36 samples, DOP 1 and 4.
- [Repaired samples](results/after-worker-reuse.json): 72 samples, DOP 1, 2, 4 and 8.
- [Reproduction commands](README.md): the baseline project can be selected without changing the harness.

Every sample verifies each entry length and the total file and byte counts.
The JSON retains the measured samples and runtime metadata; machine-specific
absolute assembly locations were shortened to a filename. Source-file hashes
identify the streaming implementation used for each run.

Before choosing deployment defaults, repeat with representative production ZIPs,
the intended compression mix, and real upload/file sinks. Preserve the existing
default of one handler until that workload-specific measurement supports changing it.
