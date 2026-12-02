namespace Snapshot.Processing;

public enum SnapshotCanonicalPolicy
{
    Error,
    Warning,
    Disabled
}

public sealed class SnapshotProcessingOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Enables conservative HTML serialization and verification. Parsed text nodes
    /// are preserved exactly because their whitespace can be significant under CSS.
    /// </summary>
    public bool MinifyHtml { get; set; } = true;

    public bool RemoveHtmlComments { get; set; } = true;

    public bool MinifyInlineJson { get; set; } = true;

    public bool ValidateInlineJson { get; set; } = true;

    public bool MinifyInlineCss { get; set; } = true;

    public SnapshotCanonicalPolicy CanonicalPolicy { get; set; } = SnapshotCanonicalPolicy.Error;
}
