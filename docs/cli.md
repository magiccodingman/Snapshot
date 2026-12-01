# CLI reference

## .NET prerequisite

Snapshot currently targets .NET 10. Install the matching .NET SDK or runtime before installing and running the global tool:

```bash
dotnet --version
dotnet tool install --global Snapshot.Cli
```

The repository's authoritative shared target framework is defined in [`Directory.Build.props`](../Directory.Build.props). Project-specific requirements are defined in the corresponding `.csproj` files, and [`global.json`](../global.json) selects the SDK used to build the repository. Check those files if this documentation has not yet been updated for a newer target.

Main commands:

```text
snapshot build <source>
snapshot process <source.zip> <output.zip>
snapshot validate <artifact.zip>
snapshot validate-host <artifact.zip> <base-url>
snapshot inspect <artifact.zip>
snapshot extract <artifact.zip> <directory>
snapshot browser install
snapshot browser status
```

Run `snapshot help` for the complete option list. Important build overrides include output path, route inputs, discovery mode, case aliases, Windows target mode, concurrency, timeouts, retries, headed mode, custom browser executable, Netlify output, JSON reporting, and partial-artifact preservation.

The root gateway is enabled by default whenever `/` is discovered. Use `--no-root-gateway` to omit `/index/index.html` while preserving the original `/index.html` loader. See [Root gateway](root-gateway.md).

## Default processing

`snapshot build` automatically validates and safely compacts every generated route snapshot. The original source loader, redirects, gateways, and assets are not processed.

```text
--no-processing
    Disable the complete processing layer.

--no-minify
    Keep canonical and JSON validation, but disable every minifier.

--no-minify-html
    Disable conservative HTML compaction. Parsed text whitespace is preserved in every mode.

--keep-html-comments
    Preserve ordinary HTML comments.

--no-minify-inline-json
    Preserve formatting in inline JSON and JSON-LD.

--no-minify-inline-css
    Preserve formatting in inline <style> blocks.

--canonical-policy error|warning|off
    Control canonical URL enforcement. Default: error.
```

There is intentionally no JavaScript minification option. Snapshot processing does not alter JavaScript.

See [Safe processing](processing.md) for validation, fallback, and safety guarantees.

## Processing existing archives

```bash
snapshot process ./site.snapshot.zip ./site.processed.snapshot.zip
```

The command validates the source archive, processes only manifested snapshot pages, regenerates hashes and the manifest, validates the destination, and publishes it atomically. The same processing switches used by `build` are accepted by `process`.

## Argument parsing

Boolean switches do not consume positional arguments, so both
`snapshot build --netlify ./wwwroot` and
`snapshot process input.zip --no-minify output.zip` retain their paths.
Value options accept `--name value` or `--name=value`. Repeat `--route` for
multiple routes. Use `--` to stop option parsing when a positional path begins
with `--`. Unknown options, missing values, values attached to boolean switches,
and malformed/non-finite/non-positive timeouts are usage errors (exit 2).
Retries and concurrency must be positive integers; the alias limit may be zero.

## Compression

`snapshot build ./wwwroot --compression optimal` selects the ZIP compression
policy for assets, generated HTML, provider artifacts, and the manifest.
Accepted modes are `smallest` (the existing default), `optimal`, `fastest`, and
`none`. Decompressed contents and manifest hashes are independent of this choice.
Use the [compression benchmark](../eng/benchmarks/Snapshot.Compression.Benchmarks/README.md)
to compare elapsed time and output size on a representative corpus.

## Hosted content checks

`snapshot validate-host site.zip https://example.test --content-validation route`
now defaults to checking HTML content types and matching `snapshot:route`
metadata on generated snapshots. This detects common successful-HTTP SPA fallbacks.
Manually supplied canonical source pages require HTML but need not have generated
route metadata. `--content-validation hash` additionally offers exact artifact-byte
verification; hosting transformations can require the less strict `route` mode.
`html` checks status, content type and ETags; `status` retains the previous
status/ETag-only checks. `--host-concurrency` bounds requests (default 4).

The root snapshot is checked at `index/`; the original root loader is preserved.
A deployment base ending in a path (such as `/ipfs/<cid>/`) is respected. The
options-based library API also exposes the response-size limit (default 16 MiB).

## Extraction

With `--no-atomic`, existing directories are preserved and unrelated files are
retained. Without `--overwrite`, all target conflicts are checked before writing
and existing files are never replaced. Non-atomic I/O failures can leave files
already written. Default atomic extraction stages a new directory; explicit
`--overwrite` in that mode retains its whole-directory replacement contract.
