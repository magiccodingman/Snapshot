using System.IO.Compression;
using Snapshot.Protocol.Archive;
using Snapshot.Protocol.Build;
using Xunit;

namespace Snapshot.Archive.Tests;

public sealed class ExtractionSafetyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "snapshot-extraction-tests", Guid.NewGuid().ToString("N"));

    public ExtractionSafetyTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task Non_atomic_no_overwrite_preserves_existing_files_and_preflights_all_targets()
    {
        var destination = CreateDestination();
        await File.WriteAllTextAsync(Path.Combine(destination, "index.html"), "original index");
        await File.WriteAllTextAsync(Path.Combine(destination, "sentinel.txt"), "unrelated file");
        await using var archive = await CreateArchiveAsync(("aaa-new.txt", "new"), ("index.html", "replacement"));

        await Assert.ThrowsAsync<IOException>(() => archive.ExtractToDirectoryAsync(destination,
            new SnapshotExtractionOptions { Atomic = false, OverwriteExistingFiles = false }));

        Assert.Equal("original index", await File.ReadAllTextAsync(Path.Combine(destination, "index.html")));
        Assert.Equal("unrelated file", await File.ReadAllTextAsync(Path.Combine(destination, "sentinel.txt")));
        Assert.False(File.Exists(Path.Combine(destination, "aaa-new.txt")));
    }

    [Fact]
    public async Task Non_atomic_overwrite_replaces_only_archive_targets()
    {
        var destination = CreateDestination();
        await File.WriteAllTextAsync(Path.Combine(destination, "index.html"), "original");
        await File.WriteAllTextAsync(Path.Combine(destination, "sentinel.txt"), "keep me");
        await using var archive = await CreateArchiveAsync(("index.html", "replacement"), ("nested/new.txt", "new"));

        await archive.ExtractToDirectoryAsync(destination + Path.DirectorySeparatorChar,
            new SnapshotExtractionOptions { Atomic = false, OverwriteExistingFiles = true });

        Assert.Equal("replacement", await File.ReadAllTextAsync(Path.Combine(destination, "index.html")));
        Assert.Equal("keep me", await File.ReadAllTextAsync(Path.Combine(destination, "sentinel.txt")));
        Assert.Equal("new", await File.ReadAllTextAsync(Path.Combine(destination, "nested/new.txt")));
    }

    [Fact]
    public async Task Non_atomic_no_overwrite_can_add_files_to_existing_directory()
    {
        var destination = CreateDestination();
        await File.WriteAllTextAsync(Path.Combine(destination, "sentinel.txt"), "keep me");
        await using var archive = await CreateArchiveAsync(("new.txt", "new"));

        await archive.ExtractToDirectoryAsync(destination, new SnapshotExtractionOptions { Atomic = false });

        Assert.Equal("keep me", await File.ReadAllTextAsync(Path.Combine(destination, "sentinel.txt")));
        Assert.Equal("new", await File.ReadAllTextAsync(Path.Combine(destination, "new.txt")));
    }

    [Fact]
    public async Task Atomic_no_overwrite_rejects_existing_destination_without_staging()
    {
        var destination = CreateDestination();
        await File.WriteAllTextAsync(Path.Combine(destination, "sentinel.txt"), "keep me");
        await using var archive = await CreateArchiveAsync(("new.txt", "new"));

        await Assert.ThrowsAsync<IOException>(() => archive.ExtractToDirectoryAsync(destination));

        Assert.Equal("keep me", await File.ReadAllTextAsync(Path.Combine(destination, "sentinel.txt")));
        Assert.False(File.Exists(Path.Combine(destination, "new.txt")));
        Assert.Empty(Directory.GetDirectories(_root, "*.partial"));
    }

    [Fact]
    public async Task Atomic_extraction_publishes_to_destination_with_trailing_separator()
    {
        var destination = Path.Combine(_root, "new-destination") + Path.DirectorySeparatorChar;
        await using var archive = await CreateArchiveAsync(("index.html", "snapshot"));

        await archive.ExtractToDirectoryAsync(destination);

        Assert.Equal("snapshot", await File.ReadAllTextAsync(Path.Combine(destination, "index.html")));
        Assert.Empty(Directory.GetDirectories(_root, "*.partial"));
    }

    [Fact]
    public async Task Atomic_overwrite_replaces_the_destination_and_removes_the_backup()
    {
        var destination = CreateDestination();
        await File.WriteAllTextAsync(Path.Combine(destination, "sentinel.txt"), "old output");
        await using var archive = await CreateArchiveAsync(("nested/index.html", "snapshot"));

        await archive.ExtractToDirectoryAsync(destination,
            new SnapshotExtractionOptions { OverwriteExistingFiles = true });

        Assert.Equal("snapshot", await File.ReadAllTextAsync(Path.Combine(destination, "nested/index.html")));
        Assert.False(File.Exists(Path.Combine(destination, "sentinel.txt")));
        Assert.Single(Directory.GetDirectories(_root));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Already_cancelled_extraction_never_changes_destination(bool atomic)
    {
        var destination = CreateDestination();
        await File.WriteAllTextAsync(Path.Combine(destination, "sentinel.txt"), "keep me");
        await using var archive = await CreateArchiveAsync(("new.txt", "new"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => archive.ExtractToDirectoryAsync(destination,
            new SnapshotExtractionOptions { Atomic = atomic, OverwriteExistingFiles = true }, cancellation.Token));

        Assert.Equal("keep me", await File.ReadAllTextAsync(Path.Combine(destination, "sentinel.txt")));
        Assert.False(File.Exists(Path.Combine(destination, "new.txt")));
        Assert.Empty(Directory.GetDirectories(_root, "*.partial"));
    }

    [Fact]
    public async Task Non_atomic_extraction_rejects_existing_parent_file_before_writing()
    {
        var destination = CreateDestination();
        await File.WriteAllTextAsync(Path.Combine(destination, "products"), "existing file");
        await using var archive = await CreateArchiveAsync(("aaa-new.txt", "new"), ("products/item.txt", "item"));

        await Assert.ThrowsAsync<IOException>(() => archive.ExtractToDirectoryAsync(destination,
            new SnapshotExtractionOptions { Atomic = false, OverwriteExistingFiles = true }));

        Assert.False(File.Exists(Path.Combine(destination, "aaa-new.txt")));
        Assert.Equal("existing file", await File.ReadAllTextAsync(Path.Combine(destination, "products")));
    }

    [Theory]
    [InlineData(SnapshotTargetFilesystem.CaseSensitive, "products", "products/item.txt")]
    [InlineData(SnapshotTargetFilesystem.Windows, "Products", "products/item.txt")]
    public async Task Archive_file_directory_conflict_is_rejected_before_creating_destination(
        SnapshotTargetFilesystem targetFilesystem, string file, string child)
    {
        var destination = Path.Combine(_root, "new-destination");
        await using var archive = await CreateArchiveAsync((file, "file"), (child, "child"));

        await Assert.ThrowsAsync<InvalidDataException>(() => archive.ExtractToDirectoryAsync(destination,
            new SnapshotExtractionOptions { Atomic = false, TargetFilesystem = targetFilesystem }));

        Assert.False(Directory.Exists(destination));
    }

    [Theory]
    [InlineData("/absolute.txt")]
    [InlineData("nested\\file.txt")]
    [InlineData("nested//file.txt")]
    public async Task Non_canonical_archive_path_is_rejected_before_creating_destination(string entry)
    {
        var destination = Path.Combine(_root, "new-destination");
        await using var archive = await CreateArchiveAsync(("aaa-new.txt", "new"), (entry, "invalid path"));

        await Assert.ThrowsAsync<InvalidDataException>(() => archive.ExtractToDirectoryAsync(destination,
            new SnapshotExtractionOptions { Atomic = false }));

        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public async Task Non_atomic_extraction_does_not_follow_existing_symbolic_link()
    {
        // Creating links requires privileges or Developer Mode on Windows. The
        // Windows-target namespace contract is covered independently above.
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Symbolic-link creation requires optional Windows privileges.");
        var destination = CreateDestination();
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "keep.txt"), "outside content");
        Directory.CreateSymbolicLink(Path.Combine(destination, "linked"), outside);
        await using var archive = await CreateArchiveAsync(("aaa-new.txt", "new"), ("linked/keep.txt", "replacement"));

        await Assert.ThrowsAsync<IOException>(() => archive.ExtractToDirectoryAsync(destination,
            new SnapshotExtractionOptions { Atomic = false, OverwriteExistingFiles = true }));

        Assert.False(File.Exists(Path.Combine(destination, "aaa-new.txt")));
        Assert.Equal("outside content", await File.ReadAllTextAsync(Path.Combine(outside, "keep.txt")));
    }

    private string CreateDestination()
    {
        var destination = Path.Combine(_root, "destination");
        Directory.CreateDirectory(destination);
        return destination;
    }

    private async Task<SnapshotArchive> CreateArchiveAsync(params (string Path, string Content)[] files)
    {
        var path = Path.Combine(_root, "input.zip");
        using (var stream = File.Create(path))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            foreach (var file in files)
            {
                using var writer = new StreamWriter(zip.CreateEntry(file.Path).Open());
                writer.Write(file.Content);
            }
        }
        return await SnapshotArchive.OpenAsync(path);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
