# Testing

The solution includes:

- pure route/path/diagnostic tests;
- archive generation, streaming, and extraction tests;
- a real Blazor WebAssembly test site;
- a ZIP-backed HTTP test host;
- opt-in Playwright end-to-end tests;
- synthetic alias/load planning.

Run normal tests:

```bash
dotnet test Snapshot.sln
```

Run the real browser test after installing Chromium:

```bash
snapshot browser install --with-deps
SNAPSHOT_E2E=1 dotnet test tests/Snapshot.EndToEndTests
```

The test host can simulate case-sensitive lookup, Windows lookup, duplicate ETags, unique ETags, and absent ETags.

## Discovery must execute tests

All xUnit v3 test projects reference the VSTest adapter explicitly.
`eng/tests.runsettings` sets `RunConfiguration.TreatNoTestsAsError`; the shared
build props select it for local runs and CI passes it explicitly. A filter
selecting no tests must return a failing exit code. CI retains TRX results,
including on failure, so the executed count is reviewable.

The solution includes CLI argument tests, output namespace/escaping tests,
archive preservation/streaming/compression tests, hosted-content checks,
semantic-preservation tests, and browser transport tests that do not require
Chromium. The separate browser CI job exercises the real browser suite.
`client/npm test` includes jsdom-based visitor/executor behavior tests.

See [audit repairs and handoff](audit-repairs.md) for coverage, benchmark commands,
compatibility notes, and the follow-up checks requiring a real deployment.
