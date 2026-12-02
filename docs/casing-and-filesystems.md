# Casing and filesystems

Canonical casing is preserved exactly.

In case-sensitive mode, each segment produces a bounded meaningful family: original, first-letter lowercased, fully lowercase, first-letter uppercase over lowercase, and fully uppercase. Segment families are combined across the path. Arbitrary alternating-letter permutations are not generated.

There is no default alias-count limit. An optional maximum is available for constrained automation.

Missing route prefixes receive tiny `noindex,follow` gateway pages that link to known children and home. Existing source files always take precedence over snapshots, aliases, and gateways.

Windows target mode disables physical case aliases and checks canonical/source entries using case-insensitive path semantics and Windows filename rules.

Planning uses one output namespace for source files, canonical snapshots, gateways,
aliases, the manifest, and enabled provider artifacts. It includes parent directories
and applies the selected target's case comparison across all owners. A file cannot
also become a directory. Windows validation applies to source paths as well as
route-derived paths, even when a build runs on Linux.

Existing source pages win only at an exact canonical output path. Exact managed
manifest/provider files may be regenerated; a differently cased or nested path
that conflicts with those files is rejected. The configured alias cap is enforced
while enumerating variants, before an exhaustive product is materialized.
