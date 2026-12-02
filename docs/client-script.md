# Browser client

The npm package is `@magiccodingman/snapshot-protocol`.

The readable source is maintained in `client/src/snapshot-protocol.js`. Release automation produces an unminified distribution file, a conservatively minified file, and a source map.

## CDN usage

The minified npm build is the recommended browser client for most applications:

```html
<script
  id="snapshot-protocol"
  data-site-version="1"
  data-force-origin="false"
  src="https://cdn.jsdelivr.net/npm/@magiccodingman/snapshot-protocol@latest/dist/snapshot-protocol.min.js">
</script>
```

`@latest` follows the newest published npm release. Use an exact version when the deployed site must remain pinned until you deliberately update it:

```text
https://cdn.jsdelivr.net/npm/@magiccodingman/snapshot-protocol@0.1.0/dist/snapshot-protocol.min.js
```

The readable debugging build is available at the same URL with `snapshot-protocol.js` instead of `snapshot-protocol.min.js`. The source map is `snapshot-protocol.min.js.map`.

npm-backed jsDelivr URLs are preferred over a moving GitHub branch URL because each published npm version is an immutable release. The package also declares the minified build as its jsDelivr and UNPKG entry point, but the explicit `/dist/snapshot-protocol.min.js` path is retained in examples so the loaded artifact is obvious.

## Script attributes

- `data-site-version`: developer-controlled version used to invalidate stale snapshots.
- `data-force-origin`: when `true`, snapshot pages return through the root loader before hydration.
- `data-ready-timeout-ms`: optional default readiness timeout override.

The executor can override the timeout for an individual route.

## Readiness

Render `<snapshot-ready>` only after the page content and metadata are final. The client marks the current readiness signal consumed before soft navigation and waits for a fresh unprocessed signal.

When startup or navigation can render readiness for an earlier route after the browser URL has changed, set `data-snapshot-route` on the readiness element to the escaped pathname of the content it describes. For example, use `<snapshot-ready data-snapshot-route="/">` on the home component. The executor ignores a readiness element tagged for a different route. Derive the tag from the rendered route, independently of the browser URL and canonical link. Readiness elements without a route tag retain the existing behavior.

The client uses both a mutation observer and lightweight polling so framework rendering behavior cannot silently suppress readiness detection.

## Snapshot navigation and metadata

Generated `snapshot:route` metadata and `data-snapshot-route` contain the escaped URL pathname. Logical manifest paths remain decoded. The executor decodes each captured path segment exactly once for route identity, rejects malformed percent escapes and encoded separators, and navigates with an escaped pathname. A path such as `/a%23b%3Fc%25d` stays a path instead of becoming a fragment or query.

A synchronous client in the head waits for `DOMContentLoaded` before reading generated site-version metadata. Canonical route restoration and stale-version or force-origin recovery preserve the visitor's search parameters and fragment through the original loader. Query parameters remain visitor state; builds still do not create distinct snapshots for query-string routes.

The exact fresh readiness element selected for capture supplies the route metadata. All readiness wrappers, including consumed wrappers retained by an SPA, are removed from the snapshot copy. A consumed wrapper cannot supply metadata for a later route.

`npm test` includes DOM-based tests of generated head-script output, force-origin, query/fragment recovery, stale readiness, escaped paths, and invalid route inputs. The version-recovery URL test uses the unchanged client with a real jsdom DOM/history and an instrumented location boundary because jsdom does not implement full document navigation.
