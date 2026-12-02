# IPFS and URL paths

The ZIP can be streamed unchanged as one object or streamed entry-by-entry into UnixFS/IPFS. Archive paths use forward slashes and preserve canonical casing.

For ordinary root-hosted SPAs, use `<base href="/">` and root-relative assets. A relative reference such as `scripts/app.js` resolves beneath the current snapshot folder.

IPFS subdomain gateways and DNSLink provide a real origin root. Legacy `/ipfs/CID/...` path gateways cause `/asset` references to escape the CID prefix, so they are not recommended for application hosting.

## Logical paths and URL paths

`SnapshotRoute.Path` and manifest `Route` values are decoded logical paths.
`SnapshotRoute.UrlPath` percent-encodes each segment for navigation and generated
links. `SnapshotRoute.Parse` accepts HTTP(S) URLs or relative URL paths, validates
escapes and UTF-8, and decodes once. `SnapshotRoute.FromPath` accepts a known logical
path without interpreting `%`, `?`, or `#` a second time.

For example, `/a%23b%3Fc%25d` has logical path `/a#b?c%d` and archive filename
`a#b?c%d/index.html`. It remains `/a%23b%3Fc%25d` at URL boundaries. Encoded
separators, traversal segments, controls and malformed escapes are rejected.
Query-string-distinct build routes remain unsupported; visitor query parameters
and fragments are preserved by recovery/navigation.

Generated HTML route metadata uses the escaped URL pathname. Rebuild older
artifacts with inconsistently stored escaped routes instead of guessing whether
a manifest percent sequence should be decoded again. A literal `%20` in a
logical filename is distinct from a space.
