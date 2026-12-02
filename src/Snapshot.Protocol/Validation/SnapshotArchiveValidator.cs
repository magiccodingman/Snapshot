using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using Snapshot.Protocol.Archive;
using Snapshot.Protocol.Diagnostics;
using Snapshot.Protocol.Manifest;
using Snapshot.Protocol.Output;
using Snapshot.Protocol.Protocol;

namespace Snapshot.Protocol.Validation;

public sealed class SnapshotArchiveValidator
{
    public async Task<IReadOnlyList<SnapshotDiagnostic>> ValidateAsync(
        string artifactPath,
        SnapshotOutputPlan plan,
        SnapshotManifest manifest,
        CancellationToken cancellationToken)
    {
        var diagnostics = new List<SnapshotDiagnostic>();
        await using var archive = await SnapshotArchive.OpenAsync(artifactPath, cancellationToken).ConfigureAwait(false);

        diagnostics.AddRange(await archive.ValidateIntegrityAsync(cancellationToken).ConfigureAwait(false));

        foreach (var route in plan.CanonicalRoutes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = archive.TryGetFile(route.OutputPath.Value);
            if (file is null)
            {
                diagnostics.Add(new SnapshotDiagnostic(
                    SnapshotDiagnosticCodes.SnapshotInvalid,
                    SnapshotDiagnosticSeverity.Error,
                    "Canonical route output is missing from the archive.",
                    route.Path,
                    route.Source,
                    route.OutputPath.Value));
                continue;
            }

            var manifestEntry = manifest.Entries.FirstOrDefault(entry => entry.Path.Equals(route.OutputPath.Value, StringComparison.Ordinal));
            if (manifestEntry?.Kind != SnapshotManifestEntryKind.Snapshot)
            {
                continue;
            }

            var html = await archive.ReadTextAsync(route.OutputPath.Value, cancellationToken: cancellationToken).ConfigureAwait(false);
            var document = new HtmlParser().ParseDocument(html);
            // The page retains its application scripts. Their templates and comments
            // can mention protocol tags without containing any live HTML elements.
            if (document.QuerySelector(SnapshotProtocolConstants.ReadyElementName) is not null)
            {
                diagnostics.Add(new SnapshotDiagnostic(
                    SnapshotDiagnosticCodes.SnapshotInvalid,
                    SnapshotDiagnosticSeverity.Error,
                    $"Captured output still contains <{SnapshotProtocolConstants.ReadyElementName}>.",
                    route.Path,
                    OutputPath: route.OutputPath.Value));
            }

            var hasRouteMetadata = document.Head?.QuerySelectorAll("meta")
                .OfType<IHtmlMetaElement>()
                .Any(meta => string.Equals(meta.Name, SnapshotProtocolConstants.RouteMetaName, StringComparison.OrdinalIgnoreCase)) == true;
            if (!hasRouteMetadata)
            {
                diagnostics.Add(new SnapshotDiagnostic(
                    SnapshotDiagnosticCodes.SnapshotInvalid,
                    SnapshotDiagnosticSeverity.Error,
                    "Captured output is missing Snapshot Protocol route metadata.",
                    route.Path,
                    OutputPath: route.OutputPath.Value));
            }

            var hasCanonicalLink = document.Head?.QuerySelectorAll("link")
                .OfType<IHtmlLinkElement>()
                .Any(link => link.RelationList.Any(relation => string.Equals(relation, "canonical", StringComparison.OrdinalIgnoreCase))) == true;
            if (!hasCanonicalLink)
            {
                diagnostics.Add(new SnapshotDiagnostic(
                    SnapshotDiagnosticCodes.SnapshotMissingCanonical,
                    SnapshotDiagnosticSeverity.Warning,
                    "Captured output does not contain a canonical link.",
                    route.Path,
                    OutputPath: route.OutputPath.Value));
            }
        }

        return diagnostics;
    }
}
