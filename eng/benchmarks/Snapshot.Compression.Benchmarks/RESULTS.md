# Compression-policy experiment

Measured November 30, 2026 with .NET 10.0.15 on Debian 13 x64, nine reported
logical processors, warm local files, and three repetitions per case/policy.
Every case contains four 512-KiB source payloads, a small loader, and one generated
snapshot. Timings include the complete build and archive validation, with an
in-process renderer fixture. The allocation benchmark is a separate experiment.

| Source payload | ZIP policy | Median build | Median ZIP bytes |
| --- | --- | ---: | ---: |
| Repeated text | SmallestSize | 8.36 ms | 9,062 |
| Repeated text | Optimal | 4.95 ms | 16,239 |
| Repeated text | Fastest | 5.50 ms | 28,319 |
| Repeated text | NoCompression | 6.79 ms | 2,099,930 |
| Seeded random | SmallestSize | 55.47 ms | 2,099,386 |
| Seeded random | Optimal | 50.57 ms | 2,099,395 |
| Seeded random | Fastest | 38.91 ms | 2,213,786 |
| Seeded random | NoCompression | 7.86 ms | 2,099,931 |
| Gzip of seeded random | SmallestSize | 51.24 ms | 2,100,104 |
| Gzip of seeded random | Optimal | 45.38 ms | 2,100,123 |
| Gzip of seeded random | Fastest | 34.70 ms | 2,214,357 |
| Gzip of seeded random | NoCompression | 5.84 ms | 2,100,641 |

For the text fixture, SmallestSize provides a meaningful size benefit at a small
absolute build-time cost. For the random and precompressed fixtures, NoCompression
avoids most measured compression work for roughly 0.03% additional output compared
with SmallestSize. Fastest produced larger ZIPs than NoCompression for these two
fixtures on this runtime, so selecting the fastest-sounding name is not sufficient
to choose a sensible policy.

These are controlled workloads, not a reason to change the default for every site.
SmallestSize remains the default. The new option makes it possible to measure the
tradeoff on actual bundles and choose explicitly, without an unverified extension
heuristic. Network transfer time and storage costs are outside this timer.

All 36 builds succeeded, and their manifest entries and hashes were identical
across compression modes within each scenario. The independent archive regression
test also compares the decompressed bytes of source assets, generated snapshots,
aliases, gateways, hosting artifacts and the manifest (excluding its intentional
creation timestamp), and checks that NoCompression reaches every entry type.

- [Actual samples and runtime metadata](results/compression-policies.json)
- [Harness and reproduction instructions](README.md)
