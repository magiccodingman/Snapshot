using Snapshot.Protocol.Build;
using Snapshot.Protocol.Paths;

namespace Snapshot.Protocol.Archive;

public sealed partial class SnapshotArchive
{
    public async Task ExtractToDirectoryAsync(
        string destinationDirectory,
        SnapshotExtractionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        ThrowIfDisposed();
        options ??= new SnapshotExtractionOptions();
        var destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationDirectory));
        var extractionRoot = options.Atomic ? destination + $".snapshot-{Guid.NewGuid():N}.partial" : destination;

        var paths = ValidateExtraction(options.TargetFilesystem);
        if (File.Exists(destination))
        {
            throw new IOException($"Destination is a file: {destination}");
        }

        if (options.Atomic)
        {
            if (destination.Equals(Path.GetPathRoot(destination), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Atomic extraction cannot replace a filesystem root.");
            if (Directory.Exists(destination) && !options.OverwriteExistingFiles)
                throw new IOException($"Destination directory already exists: {destination}");
            if (Directory.Exists(extractionRoot) || File.Exists(extractionRoot))
                throw new IOException($"Extraction staging path already exists: {extractionRoot}");
        }

        // Check every target before changing an existing directory. CreateNew below
        // also enforces the no-overwrite contract if a file appears after preflight.
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateExistingExtractionTarget(extractionRoot, GetSafeExtractionPath(extractionRoot, path), options.OverwriteExistingFiles);
        }

        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(extractionRoot);
        try
        {
            await foreach (var file in EnumerateFilesAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                var target = GetSafeExtractionPath(extractionRoot, file.Path);
                ValidateExistingExtractionTarget(extractionRoot, target, options.OverwriteExistingFiles);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                await using var input = await OpenFileAsync(file.Path, cancellationToken).ConfigureAwait(false);
                await using var output = new FileStream(target, options.OverwriteExistingFiles ? FileMode.Create : FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 128, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (options.Atomic)
            {
                PublishExtraction(extractionRoot, destination, options.OverwriteExistingFiles);
            }
        }
        catch
        {
            if (options.Atomic && Directory.Exists(extractionRoot))
            {
                Directory.Delete(extractionRoot, recursive: true);
            }

            throw;
        }
    }

    private static void PublishExtraction(string staging, string destination, bool overwrite)
    {
        if (!overwrite || !Directory.Exists(destination))
        {
            Directory.Move(staging, destination);
            return;
        }

        var backup = destination + $".snapshot-{Guid.NewGuid():N}.backup";
        Directory.Move(destination, backup);
        try
        {
            Directory.Move(staging, destination);
        }
        catch (Exception publicationError) when (publicationError is IOException or UnauthorizedAccessException)
        {
            RestoreExtractionBackup(backup, destination, publicationError);
            throw;
        }

        try
        {
            Directory.Delete(backup, recursive: true);
        }
        catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Extraction was published, but the previous destination could not be fully removed: {backup}",
                cleanupError);
        }
    }

    private static void RestoreExtractionBackup(string backup, string destination, Exception publicationError)
    {
        try
        {
            Directory.Move(backup, destination);
        }
        catch (Exception rollbackError) when (rollbackError is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Extraction publication and rollback failed. The previous destination is at: {backup}",
                new AggregateException(publicationError, rollbackError));
        }
    }

    private string[] ValidateExtraction(SnapshotTargetFilesystem targetFilesystem)
    {
        var paths = _archive.Entries
            .Where(static entry => !entry.FullName.EndsWith('/'))
            .Select(static entry =>
            {
                var normalized = SnapshotArchivePath.Normalize(entry.FullName);
                if (!normalized.Equals(entry.FullName, StringComparison.Ordinal))
                    throw new InvalidDataException($"Archive entry is not a canonical relative path: {entry.FullName}");
                return normalized;
            })
            .ToArray();

        var comparer = targetFilesystem == SnapshotTargetFilesystem.Windows
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        var duplicates = paths.GroupBy(static path => path, comparer).Where(static group => group.Count() > 1).ToArray();
        if (duplicates.Length > 0)
        {
            throw new InvalidDataException($"Archive contains paths that collide under {targetFilesystem} semantics: {string.Join(", ", duplicates.Select(static group => group.Key))}");
        }

        var files = paths.ToHashSet(comparer);
        foreach (var path in paths)
        {
            for (var separator = path.LastIndexOf('/'); separator >= 0; separator = path.LastIndexOf('/', separator - 1))
            {
                if (files.Contains(path[..separator]))
                    throw new InvalidDataException($"Archive path is both a file and a directory: {path[..separator]}");
            }
        }

        if (targetFilesystem == SnapshotTargetFilesystem.Windows)
        {
            foreach (var path in paths)
            {
                foreach (var segment in path.Split('/'))
                {
                    if (segment.IndexOfAny(['<', '>', ':', '"', '|', '?', '*']) >= 0 ||
                        segment.EndsWith(' ') ||
                        segment.EndsWith('.') ||
                        IsWindowsReservedName(segment))
                    {
                        throw new InvalidDataException($"Archive path is not safe for Windows extraction: {path}");
                    }
                }
            }
        }

        return paths;
    }

    private static void ValidateExistingExtractionTarget(string root, string target, bool overwrite)
    {
        var current = target;
        while (true)
        {
            FileAttributes? attributes;
            try { attributes = File.GetAttributes(current); }
            catch (FileNotFoundException) { attributes = null; }
            catch (DirectoryNotFoundException) { attributes = null; }

            if (attributes.HasValue)
            {
                if ((attributes.Value & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"Extraction cannot traverse an existing symbolic link or reparse point: {current}");
                var isDirectory = (attributes.Value & FileAttributes.Directory) != 0;
                if (current == target ? isDirectory || !overwrite : !isDirectory)
                    throw new IOException($"Extraction target already exists or conflicts with a directory: {current}");
            }

            if (current == root) break;
            current = Path.GetDirectoryName(current)!;
        }
    }


    private static bool IsWindowsReservedName(string segment)
    {
        var name = Path.GetFileNameWithoutExtension(segment).TrimEnd(' ', '.');
        return name.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
               (name.Length == 4 &&
                (name.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || name.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
                name[3] is >= '1' and <= '9');
    }

    private static string GetSafeExtractionPath(string root, string archivePath)
    {
        var relative = archivePath.Replace('/', Path.DirectorySeparatorChar);
        var target = Path.GetFullPath(Path.Combine(root, relative));
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!target.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Archive entry escapes the extraction root: {archivePath}");
        }

        return target;
    }
}
