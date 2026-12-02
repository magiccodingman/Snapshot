# Hosting and ETags

A correct archive can still be served incorrectly.

The hosted-site validator requests every canonical snapshot route and records status, content type, length, ETag, cache control, and body SHA-256. It raises `HOST001` when divergent response bodies share an identical ETag.

This detector is provider-neutral. Remediation is not. Each hosting provider needs a dedicated implementation that reflects its actual configuration surface.

## Content verification

The CLI now defaults to matching generated route metadata and HTML media types.
See [CLI hosted content checks](cli.md#hosted-content-checks). Library callers can
pass `HostedSiteValidationOptions` to select Route, Html, ExactHash or StatusOnly
validation, request concurrency, and response byte limits. The original
`ValidateAsync(baseUri, manifest, cancellationToken)` overload preserves its
status/ETag contract. Results and diagnostics are sorted deterministically.

Netlify managed redirect blocks are replaced in place so updates preserve
first-match rule precedence. Generated URL tokens use escaped route paths.
The provider-specific effect of `ETag: ""` still needs a deployed Netlify test:
compare response headers and conditional GET behavior for distinct snapshots.
The validator continues to flag identical present ETags on different bodies.
