using Snapshot.Protocol.Build;

namespace Snapshot.Protocol.Archive;

public sealed class SnapshotExtractionOptions
{
    public SnapshotTargetFilesystem TargetFilesystem { get; init; } = SnapshotTargetFilesystem.CaseSensitive;

    /// <summary>
    /// Allows replacing matching files in non-atomic mode. In atomic mode this
    /// permits replacing the complete destination directory with the staged archive.
    /// </summary>
    public bool OverwriteExistingFiles { get; init; }

    /// <summary>
    /// Extracts into a sibling staging directory before publication. Replacing
    /// an existing directory uses two moves, with a brief gap between them. The
    /// previous directory is restored if publication fails and rollback succeeds.
    /// Non-atomic
    /// mode adds files to the destination and preserves unrelated existing files;
    /// a failed non-atomic copy may leave files written before the failure.
    /// </summary>
    public bool Atomic { get; init; } = true;
}

public sealed class SnapshotStreamFilesOptions
{
    /// <summary>
    /// Maximum simultaneous handlers. Path-backed archives use one independent
    /// archive per worker; stream-backed archives are always read sequentially.
    /// </summary>
    public int DegreeOfParallelism { get; init; } = 1;
}
