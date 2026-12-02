using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using NUglify;
using NUglify.Css;
using Snapshot.Protocol.Diagnostics;
using Snapshot.Protocol.Processing;

namespace Snapshot.Processing;

internal sealed class InlineCssSnapshotProcessor : ISnapshotProcessor
{
    private const string BlazorEmptyRenderMarker = "<!--!-->";
    private static readonly Regex SplitHeadingSelectorRegex = new(
        @"(^|[\s>+~,])h\s+([1-6])(?=\s*(?:[.#:\[>+~,{]))",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private readonly ISnapshotProcessor _inner;
    private readonly ConcurrentDictionary<string, byte> _reportedFallbacks = new(StringComparer.Ordinal);
    private readonly HtmlParser _parser = new();

    public InlineCssSnapshotProcessor(ISnapshotProcessor inner)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    public async ValueTask<SnapshotProcessingResult> ProcessAsync(
        SnapshotProcessingContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(context);

        var document = _parser.ParseDocument(context.Html);
        if (document.DocumentElement is null)
        {
            return await _inner.ProcessAsync(context, cancellationToken).ConfigureAwait(false);
        }

        var diagnostics = new List<SnapshotDiagnostic>();
        var changed = false;
        var index = 0;

        foreach (var style in document.QuerySelectorAll("style"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            index++;

            var originalSource = style.TextContent;
            if (string.IsNullOrWhiteSpace(originalSource))
            {
                continue;
            }

            var (source, removedMarkers) = RemoveBlazorRenderMarkers(originalSource);
            var result = Minify(source, context.Route.Path, index, string.Empty);
            var repairedHeadingSelectors = 0;
            var appendedClosingBrace = false;

            if (Failed(result))
            {
                var repairedSource = RepairSplitHeadingSelectors(source, out repairedHeadingSelectors);
                if (repairedHeadingSelectors > 0)
                {
                    var repairedResult = Minify(repairedSource, context.Route.Path, index, "-heading-repaired");
                    if (!Failed(repairedResult))
                    {
                        source = repairedSource;
                        result = repairedResult;
                    }
                    else if (removedMarkers > 0 &&
                             HasOnlyUnexpectedEndOfFileErrors(repairedResult) &&
                             TryAppendSingleMissingClosingBrace(repairedSource, out var completedSource))
                    {
                        var completedResult = Minify(completedSource, context.Route.Path, index, "-brace-repaired");
                        if (!Failed(completedResult))
                        {
                            source = completedSource;
                            result = completedResult;
                            appendedClosingBrace = true;
                        }
                    }
                }
            }

            if (Failed(result))
            {
                if (removedMarkers > 0)
                {
                    style.TextContent = source;
                    changed = true;
                }

                if (ShouldReportFallback(source, "source"))
                {
                    diagnostics.Add(CreatePreservedDiagnostic(
                        context,
                        index,
                        "NUglify rejected the CSS",
                        result.Errors.Select(static error => error.ToString()),
                        removedMarkers));
                }

                continue;
            }

            var verification = Minify(result.Code, context.Route.Path, index, "-verification");
            if (verification.HasErrors)
            {
                if (removedMarkers > 0 || repairedHeadingSelectors > 0 || appendedClosingBrace)
                {
                    style.TextContent = source;
                    changed = true;
                }

                if (ShouldReportFallback(source, "verification"))
                {
                    diagnostics.Add(CreatePreservedDiagnostic(
                        context,
                        index,
                        "the minified CSS failed NUglify's verification pass",
                        verification.Errors.Select(static error => error.ToString()),
                        removedMarkers));
                }

                continue;
            }

            if (!result.Code.Equals(originalSource, StringComparison.Ordinal))
            {
                style.TextContent = result.Code;
                changed = true;
            }
        }

        var normalizedHtml = changed ? SerializeDocument(document) : context.Html;
        var processed = await _inner.ProcessAsync(
            context with { Html = normalizedHtml },
            cancellationToken).ConfigureAwait(false);

        if (diagnostics.Count == 0)
        {
            return processed with
            {
                OriginalUtf8Length = Encoding.UTF8.GetByteCount(context.Html)
            };
        }

        return processed with
        {
            Diagnostics = diagnostics.Concat(processed.Diagnostics).ToArray(),
            OriginalUtf8Length = Encoding.UTF8.GetByteCount(context.Html)
        };
    }

    private static UglifyResult Minify(string source, string route, int index, string suffix) =>
        Uglify.Css(source, $"{route}#style-{index}{suffix}", CreateSafeCssSettings());

    private static bool Failed(UglifyResult result) => result.HasErrors || string.IsNullOrEmpty(result.Code);

    private static bool HasOnlyUnexpectedEndOfFileErrors(UglifyResult result)
    {
        var errors = result.Errors
            .Select(static error => error.ToString())
            .Where(static error => !string.IsNullOrWhiteSpace(error))
            .ToArray();

        return errors.Length > 0 && errors.All(static error =>
            error.Contains("Unexpected end of file", StringComparison.OrdinalIgnoreCase));
    }

    private bool ShouldReportFallback(string source, string stage)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        return _reportedFallbacks.TryAdd($"{stage}:{hash}", 0);
    }

    private static (string Source, int RemovedMarkers) RemoveBlazorRenderMarkers(string source)
    {
        var locations = FindRepairLocations(source);
        if (locations.MarkerOffsets.Count == 0)
        {
            return (source, 0);
        }

        var result = new StringBuilder(source.Length);
        var previous = 0;
        foreach (var offset in locations.MarkerOffsets)
        {
            result.Append(source, previous, offset - previous);
            previous = offset + BlazorEmptyRenderMarker.Length;
        }

        result.Append(source, previous, source.Length - previous);
        return (result.ToString(), locations.MarkerOffsets.Count);
    }

    private static string RepairSplitHeadingSelectors(string source, out int repairedSelectors)
    {
        var count = 0;
        var locations = FindRepairLocations(source);
        var repaired = SplitHeadingSelectorRegex.Replace(source, match =>
        {
            // A parser failure elsewhere in the stylesheet is not permission to
            // rewrite matching text inside a string, comment, URL or declaration.
            var headingStart = match.Index + match.Groups[1].Length;
            for (var index = headingStart; index < match.Index + match.Length; index++)
            {
                if (!locations.SelectorCharacters[index])
                {
                    return match.Value;
                }
            }

            count++;
            return $"{match.Groups[1].Value}h{match.Groups[2].Value}";
        });
        repairedSelectors = count;
        return repaired;
    }

    private static CssRepairLocations FindRepairLocations(string source)
    {
        var markers = new List<int>();
        var selectors = new bool[source.Length];
        var blocks = new Stack<bool>();
        var inRuleList = true;
        var atRuleBoundary = true;
        var inSelector = false;
        var nextBlockIsRuleList = false;
        var parentheses = 0;
        var brackets = 0;

        for (var index = 0; index < source.Length; index++)
        {
            var character = source[index];
            if (character == '/' && index + 1 < source.Length && source[index + 1] == '*')
            {
                var end = source.IndexOf("*/", index + 2, StringComparison.Ordinal);
                index = end < 0 ? source.Length : end + 1;
                continue;
            }

            if (character is '\'' or '"')
            {
                var quote = character;
                while (++index < source.Length)
                {
                    if (source[index] == '\\')
                    {
                        index++;
                    }
                    else if (source[index] == quote)
                    {
                        break;
                    }
                }

                continue;
            }

            if (inRuleList && atRuleBoundary && parentheses == 0 && brackets == 0 &&
                source.AsSpan(index).StartsWith(BlazorEmptyRenderMarker, StringComparison.Ordinal))
            {
                // Recognize only the empty Blazor marker between rules. Inside a
                // declaration/custom property, string, URL or selector it is data.
                markers.Add(index);
                index += BlazorEmptyRenderMarker.Length - 1;
                continue;
            }

            if (character is not (' ' or '\t' or '\r' or '\n' or '\f') &&
                inRuleList && atRuleBoundary && parentheses == 0 && brackets == 0)
            {
                inSelector = character != '@';
                nextBlockIsRuleList = character == '@' && IsRuleListAtRule(source, index + 1);
                atRuleBoundary = false;
            }

            if (character == '\\')
            {
                index++;
                continue;
            }

            if (character == '(')
            {
                parentheses++;
                continue;
            }

            if (character == ')')
            {
                parentheses = Math.Max(0, parentheses - 1);
                continue;
            }

            if (character == '[')
            {
                brackets++;
                continue;
            }

            if (character == ']')
            {
                brackets = Math.Max(0, brackets - 1);
                continue;
            }

            if (parentheses > 0 || brackets > 0)
            {
                continue;
            }

            if (character == '{')
            {
                blocks.Push(inRuleList);
                inRuleList = nextBlockIsRuleList;
                atRuleBoundary = inRuleList;
                inSelector = false;
                nextBlockIsRuleList = false;
                continue;
            }

            if (character == '}')
            {
                inRuleList = blocks.Count == 0 || blocks.Pop();
                atRuleBoundary = inRuleList;
                inSelector = false;
                nextBlockIsRuleList = false;
                continue;
            }

            if (character == ';' && inRuleList)
            {
                atRuleBoundary = true;
                inSelector = false;
                nextBlockIsRuleList = false;
                continue;
            }

            selectors[index] = inRuleList && inSelector;
        }

        return new CssRepairLocations(markers, selectors);
    }

    private static bool IsRuleListAtRule(string source, int start)
    {
        var end = start;
        while (end < source.Length && (char.IsAsciiLetter(source[end]) || source[end] == '-'))
        {
            end++;
        }

        // Unknown at-rules are preserved conservatively. This is a narrow repair
        // scanner, not an attempt to infer the grammar of future CSS extensions.
        return source[start..end].ToLowerInvariant() is
            "media" or "supports" or "container" or "layer" or "scope" or
            "document" or "-moz-document" or "starting-style" or
            "keyframes" or "-webkit-keyframes";
    }

    private sealed record CssRepairLocations(IReadOnlyList<int> MarkerOffsets, bool[] SelectorCharacters);

    private static bool TryAppendSingleMissingClosingBrace(string source, out string completedSource)
    {
        var depth = 0;
        var inComment = false;
        var quote = '\0';
        var escaped = false;

        for (var index = 0; index < source.Length; index++)
        {
            var character = source[index];
            var next = index + 1 < source.Length ? source[index + 1] : '\0';

            if (inComment)
            {
                if (character == '*' && next == '/')
                {
                    inComment = false;
                    index++;
                }

                continue;
            }

            if (quote != '\0')
            {
                if (escaped)
                {
                    escaped = false;
                    continue;
                }

                if (character == '\\')
                {
                    escaped = true;
                    continue;
                }

                if (character == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (character == '/' && next == '*')
            {
                inComment = true;
                index++;
                continue;
            }

            if (character is '\'' or '"')
            {
                quote = character;
                continue;
            }

            if (character == '\\')
            {
                index++;
                continue;
            }

            if (character == '{')
            {
                depth++;
                continue;
            }

            if (character == '}')
            {
                depth--;
                if (depth < 0)
                {
                    completedSource = source;
                    return false;
                }
            }
        }

        if (inComment || quote != '\0' || depth != 1)
        {
            completedSource = source;
            return false;
        }

        completedSource = source.TrimEnd() + Environment.NewLine + '}';
        return true;
    }

    private static SnapshotDiagnostic CreatePreservedDiagnostic(
        SnapshotProcessingContext context,
        int index,
        string reason,
        IEnumerable<string?> errors,
        int removedMarkers)
    {
        var details = errors
            .Where(static error => !string.IsNullOrWhiteSpace(error))
            .Select(static error => error!.Trim())
            .Distinct(StringComparer.Ordinal)
            .Take(3)
            .ToArray();
        var parserDetail = details.Length == 0
            ? "No parser detail was returned."
            : string.Join(" | ", details);
        var markerDetail = removedMarkers == 0
            ? "The original CSS was preserved."
            : $"Snapshot removed {removedMarkers} empty Blazor render marker(s) before validation; the remaining CSS was preserved.";

        return new SnapshotDiagnostic(
            SnapshotDiagnosticCodes.InlineCssPreserved,
            SnapshotDiagnosticSeverity.Info,
            $"Inline CSS block {index} was not minified because {reason}. {parserDetail} {markerDetail}",
            context.Route.Path,
            context.Route.Source,
            context.Route.OutputPath.Value,
            "This is a safe minification fallback and does not fail the build. Correct genuinely invalid CSS in the application source.");
    }

    private static CssSettings CreateSafeCssSettings() => new()
    {
        ColorNames = CssColor.NoSwap,
        CommentMode = CssComment.Important,
        MinifyExpressions = false,
        RemoveEmptyBlocks = false,
        FixIE8Fonts = false,
        DecodeEscapes = false,
        AbbreviateHexColor = false,
        TermSemicolons = true
    };

    private static string SerializeDocument(IDocument document)
    {
        var root = document.DocumentElement ?? throw new InvalidDataException("The parsed snapshot did not contain a document element.");
        var doctype = document.Doctype?.Name ?? "html";
        return $"<!doctype {doctype}>\n{root.OuterHtml}";
    }
}
