using Snapshot.Protocol.Abstractions;

namespace Snapshot.Protocol.Archive;

public sealed partial class SnapshotArchive
{
    public ValueTask<Stream> OpenArtifactReadStreamAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_artifactPath is null)
        {
            throw new InvalidOperationException("The archive was opened from a stream and has no independently reopenable artifact path.");
        }

        Stream stream = new FileStream(_artifactPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 128, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return ValueTask.FromResult(stream);
    }

    public async Task CopyArtifactToAsync(Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        await using var input = await OpenArtifactReadStreamAsync(cancellationToken).ConfigureAwait(false);
        await input.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
    }

    public async Task StreamFilesAsync(
        Func<SnapshotFileStreamContext, ValueTask> handler,
        SnapshotStreamFilesOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        options ??= new SnapshotStreamFilesOptions();
        if (options.DegreeOfParallelism <= 1 || _artifactPath is null)
        {
            await foreach (var file in EnumerateFilesAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                await using var content = await OpenFileAsync(file.Path, cancellationToken).ConfigureAwait(false);
                await handler(new SnapshotFileStreamContext
                {
                    File = file,
                    Content = content,
                    CancellationToken = cancellationToken
                }).ConfigureAwait(false);
            }

            return;
        }

        var files = new List<SnapshotArchiveFile>();
        await foreach (var file in EnumerateFilesAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            files.Add(file);
        }

        // ZipArchive loads the entire central directory when an entry is first read.
        // Reopening it for every entry makes metadata work quadratic in the file count.
        // Each bounded worker owns an independent seek stream and reuses its archive.
        var workerCount = Math.Min(options.DegreeOfParallelism, files.Count);
        var nextFile = -1;
        await Parallel.ForAsync(
            0,
            workerCount,
            new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = options.DegreeOfParallelism },
            async (_, token) =>
            {
                await using var independent = await OpenAsync(_artifactPath, token).ConfigureAwait(false);
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var index = Interlocked.Increment(ref nextFile);
                    if (index >= files.Count) break;

                    var file = files[index];
                    await using var content = await independent.OpenFileAsync(file.Path, token).ConfigureAwait(false);
                    await handler(new SnapshotFileStreamContext
                    {
                        File = file,
                        Content = content,
                        CancellationToken = token
                    }).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
    }

    public async Task CopyToAsync(ISnapshotFileSink sink, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sink);
        await StreamFilesAsync(
            context => sink.WriteFileAsync(context.File, context.Content, context.CancellationToken),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}
