# Changelog

All notable changes to Snapshot Protocol will be documented here.

## [Unreleased]

### Added

- New .NET 10 protocol, Playwright, and CLI architecture.
- ZIP-first artifact generation and archive streaming APIs.
- Versioned browser-side Snapshot Protocol client.
- Route, casing, Netlify, ETag, and end-to-end validation foundations.

## [0.2.0]

### Added

- Optional route attribution for browser readiness signals, configurable archive compression, and bounded hosted-content validation.

### Fixed

- Preserve unrelated destination files during non-atomic extraction and retain a rollback path during staged replacement.
- Preserve meaningful HTML whitespace and CSS content, validate archive HTML metadata, and handle escaped routes consistently.
- Bound browser dispatch and response with a shared deadline, and reuse an archive per worker during parallel ZIP streaming.
- Validate CLI option values and arity, and make empty .NET test selections fail.
