# Archive streaming benchmark

This harness exercises `SnapshotArchive.StreamFilesAsync` through its public API.
It verifies every entry length and total file/byte counts, records three samples
per mode by default, and reports elapsed time, process CPU time, managed allocation
churn, and GC collection counts. The output JSON includes environment details and
individual samples. Cumulative allocation is not peak resident memory.

From the repository root with the SDK selected by `global.json`:

```sh
dotnet run --project eng/benchmarks/Snapshot.Archive.Benchmarks -c Release -- \
  --output /tmp/snapshot-streaming-after.json --dops 1,2,4,8
```

The defaults cover 500/2,000/5,000 tiny stored entries, compressible and seeded
random 256 KiB entries, and a simulated sink that waits 1 ms per file. Fixtures
are created locally before timing, so these are warm-filesystem measurements.
The delay models waiting, not a network or disk performance guarantee. Fixture
files are deleted when the run completes or is cancelled. Choose a writable
results path appropriate to your OS.

For a before/after comparison, use the same harness, SDK, machine, case list and
parallelism values against two source checkouts. `SnapshotProtocolProject` lets
you select the baseline project without changing the harness:

```sh
dotnet build eng/benchmarks/Snapshot.Archive.Benchmarks -c Release \
  -p:SnapshotProtocolProject=/path/to/baseline/src/Snapshot.Protocol/Snapshot.Protocol.csproj \
  --artifacts-path /tmp/snapshot-before-build
dotnet /tmp/snapshot-before-build/bin/Snapshot.Archive.Benchmarks/release/Snapshot.Archive.Benchmarks.dll \
  --output /tmp/snapshot-streaming-before.json
```

Use a different artifacts directory for the repaired build. An unrepaired
5,000-entry parallel case can take tens of seconds per sample and allocate many
gigabytes cumulatively; use `--cases tiny-500` for an initial check. No wall-clock
threshold is part of the unit tests because timings vary across CI machines.
The regression suites separately check payload correctness, bounded concurrency,
partially consumed entries, cooperative cancellation, and handler failures.
