# ZIP compression policy benchmark

`SnapshotBuildRequest.CompressionLevel` selects the ZIP policy for every entry,
including source assets, generated pages, hosting files and the manifest. Its
default remains `SmallestSize`. The supported alternatives are `Optimal`,
`Fastest` and `NoCompression`. Compression does not change uncompressed entry
bytes or manifest hashes.

Run this small end-to-end build comparison from the repository root:

```sh
dotnet run --project eng/benchmarks/Snapshot.Compression.Benchmarks -c Release -- \
  /tmp/snapshot-compression-results.json 3
```

The first argument is the output JSON path and the optional second argument is
the number of repetitions. Choose a writable path appropriate to your OS.
Three controlled source sets each contain four 512-KiB payloads: repeated text,
seeded random bytes, and gzip-compressed seeded random bytes. Each also contains
a loader and produces a deterministic rendered route. A warmup is excluded, then
the four policies run in alternating order. Fixtures are deleted after the run.

The timer covers the complete build, including copy, compression, hashing, and
archive validation; a fixture renderer avoids a browser startup confound. Every
build must succeed, and manifest entries and hashes must match across modes.
The JSON records individual elapsed times, ZIP sizes, and payload counts. Manifest
creation timestamps vary between builds, so a few bytes of ZIP-size variation are
expected even when all content hashes match.

These inputs show the CPU/size tradeoff without deciding a default for every site.
Repeat with actual published WASM, JavaScript, images and data before choosing a
policy. No extension-based heuristic is enabled by this change.
