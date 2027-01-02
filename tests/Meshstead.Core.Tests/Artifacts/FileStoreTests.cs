using System.Runtime.Versioning;
using System.Security.Cryptography;
using Meshstead.Artifacts;

namespace Meshstead.Core.Tests.Artifacts;

public sealed class FileStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meshstead-store-" + Guid.NewGuid().ToString("N"));
    private readonly FileSystemArtifactFileStore _store;

    public FileStoreTests()
    {
        _store = new FileSystemArtifactFileStore(new ArtifactSettings { Root = _root });
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string ThreadFolder(Guid threadId) => Path.Combine(_root, threadId.ToString("N"));

    private static byte[] Random(int length) => RandomNumberGenerator.GetBytes(length);

    [Fact]
    public async Task bytes_come_back_exactly_with_their_size_and_hash()
    {
        var thread = Guid.NewGuid();
        var id = ArtifactIds.New();
        var bytes = Random(3 * 1024 * 1024);

        var stored = await _store.WriteAsync(thread, id, new MemoryStream(bytes), 26_214_400, CancellationToken.None);

        stored.ShouldNotBeNull();
        stored.Size.ShouldBe(bytes.Length);
        stored.Sha256.ShouldBe(Convert.ToHexStringLower(SHA256.HashData(bytes)));
        await using var read = await _store.OpenReadAsync(thread, id, CancellationToken.None);
        read.ShouldNotBeNull();
        using var copy = new MemoryStream();
        await read.CopyToAsync(copy);
        copy.ToArray().ShouldBe(bytes);
        // Kept whole: no partial beside it.
        Directory.GetFiles(ThreadFolder(thread)).ShouldBe([Path.Combine(ThreadFolder(thread), id)]);
    }

    [Fact]
    public async Task a_write_of_exactly_the_cap_is_kept()
    {
        var thread = Guid.NewGuid();
        var id = ArtifactIds.New();
        var bytes = Random(4096);

        var stored = await _store.WriteAsync(thread, id, new MemoryStream(bytes), 4096, CancellationToken.None);

        stored.ShouldNotBeNull();
        stored.Size.ShouldBe(4096);
        await using var read = await _store.OpenReadAsync(thread, id, CancellationToken.None);
        read.ShouldNotBeNull();
    }

    [Fact]
    public async Task a_write_one_byte_over_the_cap_keeps_nothing()
    {
        var thread = Guid.NewGuid();
        var id = ArtifactIds.New();

        var stored = await _store.WriteAsync(thread, id, new MemoryStream(Random(4097)), 4096, CancellationToken.None);

        stored.ShouldBeNull();
        Directory.GetFileSystemEntries(ThreadFolder(thread)).ShouldBeEmpty();
        (await _store.OpenReadAsync(thread, id, CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task a_cancelled_write_leaves_no_partial_file()
    {
        var thread = Guid.NewGuid();
        var id = ArtifactIds.New();
        using var cts = new CancellationTokenSource();
        var source = new StallingStream(1024);

        var write = _store.WriteAsync(thread, id, source, 26_214_400, cts.Token);
        // The first chunk has been read (and is in the partial) and the second read is now waiting.
        await source.Stalled.WaitAsync(TimeSpan.FromSeconds(10));
        File.Exists(Path.Combine(ThreadFolder(thread), id + ".partial")).ShouldBeTrue("the partial should exist while the write is in flight");
        cts.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(write);
        Directory.GetFileSystemEntries(ThreadFolder(thread)).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_source_that_throws_leaves_no_partial_file()
    {
        var thread = Guid.NewGuid();
        var id = ArtifactIds.New();

        await Should.ThrowAsync<IOException>(_store.WriteAsync(thread, id, new FailingStream(), 26_214_400, CancellationToken.None));

        Directory.GetFileSystemEntries(ThreadFolder(thread)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("..")]
    [InlineData("")]
    [InlineData("ABCDEF0123456789ABCDEF0123456789")]
    [InlineData("0123456789abcdef0123456789abcde")]
    [InlineData("0123456789abcdef0123456789abcdef\n")]
    public async Task a_bad_id_is_refused_before_any_path_is_built(string id)
    {
        var thread = Guid.NewGuid();

        await Should.ThrowAsync<ArgumentException>(async () => await _store.WriteAsync(thread, id, new MemoryStream([1]), 10, CancellationToken.None));
        await Should.ThrowAsync<ArgumentException>(async () => await _store.OpenReadAsync(thread, id, CancellationToken.None));
        await Should.ThrowAsync<ArgumentException>(async () => await _store.DeleteAsync(thread, id));
        // Nothing was created, not even the folder.
        Directory.Exists(_root).ShouldBeFalse();
    }

    [Fact]
    public async Task a_null_id_is_refused()
    {
        await Should.ThrowAsync<ArgumentException>(async () => await _store.OpenReadAsync(Guid.NewGuid(), null!, CancellationToken.None));
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public async Task files_are_readable_only_by_the_owner()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes");
        var thread = Guid.NewGuid();
        var id = ArtifactIds.New();

        await _store.WriteAsync(thread, id, new MemoryStream(Random(100)), 1000, CancellationToken.None);

        File.GetUnixFileMode(Path.Combine(ThreadFolder(thread), id)).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.GetUnixFileMode(ThreadFolder(thread)).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.GetUnixFileMode(_root).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Fact]
    public async Task an_absent_file_reads_as_null()
    {
        (await _store.OpenReadAsync(Guid.NewGuid(), ArtifactIds.New(), CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task deleting_a_file_removes_it_and_deleting_a_missing_one_is_quiet()
    {
        var thread = Guid.NewGuid();
        var kept = ArtifactIds.New();
        var gone = ArtifactIds.New();
        await _store.WriteAsync(thread, kept, new MemoryStream([1, 2, 3]), 100, CancellationToken.None);
        await _store.WriteAsync(thread, gone, new MemoryStream([4, 5, 6]), 100, CancellationToken.None);

        await _store.DeleteAsync(thread, gone);
        await _store.DeleteAsync(thread, gone);
        await _store.DeleteAsync(Guid.NewGuid(), ArtifactIds.New());

        (await _store.OpenReadAsync(thread, gone, CancellationToken.None)).ShouldBeNull();
        await using var control = await _store.OpenReadAsync(thread, kept, CancellationToken.None);
        control.ShouldNotBeNull();
    }

    [Fact]
    public async Task deleting_a_thread_removes_its_folder_and_nothing_else()
    {
        var doomed = Guid.NewGuid();
        var other = Guid.NewGuid();
        var doomedId = ArtifactIds.New();
        var otherId = ArtifactIds.New();
        await _store.WriteAsync(doomed, doomedId, new MemoryStream([1]), 100, CancellationToken.None);
        await _store.WriteAsync(doomed, ArtifactIds.New(), new MemoryStream([2]), 100, CancellationToken.None);
        await _store.WriteAsync(other, otherId, new MemoryStream([3]), 100, CancellationToken.None);

        await _store.DeleteThreadAsync(doomed);
        await _store.DeleteThreadAsync(Guid.NewGuid());

        Directory.Exists(ThreadFolder(doomed)).ShouldBeFalse();
        (await _store.OpenReadAsync(doomed, doomedId, CancellationToken.None)).ShouldBeNull();
        // Control: the other thread's file still reads.
        await using var control = await _store.OpenReadAsync(other, otherId, CancellationToken.None);
        control.ShouldNotBeNull();
    }

    [Fact]
    public async Task a_file_is_found_only_under_the_thread_that_wrote_it()
    {
        var thread = Guid.NewGuid();
        var id = ArtifactIds.New();
        await _store.WriteAsync(thread, id, new MemoryStream([1]), 100, CancellationToken.None);

        (await _store.OpenReadAsync(Guid.NewGuid(), id, CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public void the_defaults_are_the_documented_limits_and_are_valid()
    {
        var s = new ArtifactSettings();

        s.MaxFileBytes.ShouldBe(26_214_400);
        s.MaxFilesPerTurn.ShouldBe(10);
        s.MaxThreadBytes.ShouldBe(524_288_000);
        ArtifactSettings.Section.ShouldBe("Meshstead:Artifacts");
        Should.NotThrow(s.Validate);
        // The cap on the file limit is the sandbox's export cap, and exactly that is allowed.
        Should.NotThrow(new ArtifactSettings { MaxFileBytes = 104_857_600 }.Validate);
    }

    [Theory]
    [InlineData(nameof(ArtifactSettings.MaxFileBytes), 0L)]
    [InlineData(nameof(ArtifactSettings.MaxFileBytes), -1L)]
    [InlineData(nameof(ArtifactSettings.MaxFileBytes), 104_857_601L)]
    [InlineData(nameof(ArtifactSettings.MaxFilesPerTurn), 0L)]
    [InlineData(nameof(ArtifactSettings.MaxFilesPerTurn), -1L)]
    [InlineData(nameof(ArtifactSettings.MaxThreadBytes), 0L)]
    [InlineData(nameof(ArtifactSettings.MaxThreadBytes), -1L)]
    public void settings_out_of_range_refuse_to_start(string setting, long value)
    {
        var s = new ArtifactSettings();
        switch (setting)
        {
            case nameof(ArtifactSettings.MaxFileBytes): s.MaxFileBytes = value; break;
            case nameof(ArtifactSettings.MaxFilesPerTurn): s.MaxFilesPerTurn = (int)value; break;
            case nameof(ArtifactSettings.MaxThreadBytes): s.MaxThreadBytes = value; break;
        }

        var ex = Should.Throw<InvalidOperationException>(s.Validate);
        ex.Message.ShouldContain(setting);
    }

    [Fact]
    public async Task orphan_candidate_scan_returns_empty_when_root_missing()
    {
        var result = await _store.ListOrphanCandidateThreadsAsync(DateTimeOffset.UtcNow, CancellationToken.None);
        result.ShouldBeEmpty();
    }

    [Fact]
    public async Task orphan_candidate_scan_filters_by_guid_name_and_cutoff()
    {
        var oldThread = Guid.NewGuid();
        var freshThread = Guid.NewGuid();
        var oldDir = ThreadFolder(oldThread);
        var freshDir = ThreadFolder(freshThread);
        var junkDir = Path.Combine(_root, "not-a-guid");
        Directory.CreateDirectory(oldDir);
        Directory.CreateDirectory(freshDir);
        Directory.CreateDirectory(junkDir);

        var cutoff = DateTimeOffset.UtcNow.AddHours(-1);
        Directory.SetLastWriteTimeUtc(oldDir, cutoff.AddMinutes(-10).UtcDateTime);
        Directory.SetLastWriteTimeUtc(junkDir, cutoff.AddMinutes(-10).UtcDateTime);
        Directory.SetLastWriteTimeUtc(freshDir, cutoff.AddMinutes(10).UtcDateTime);

        var result = await _store.ListOrphanCandidateThreadsAsync(cutoff, CancellationToken.None);
        result.ShouldBe([oldThread]);
    }

    [Fact]
    public async Task orphan_candidate_scan_caps_at_200_entries()
    {
        var cutoff = DateTimeOffset.UtcNow.AddHours(-1);
        var oldTime = cutoff.AddMinutes(-10).UtcDateTime;
        for (var i = 0; i < 205; i++)
        {
            var dir = ThreadFolder(Guid.NewGuid());
            Directory.CreateDirectory(dir);
            Directory.SetLastWriteTimeUtc(dir, oldTime);
        }

        var result = await _store.ListOrphanCandidateThreadsAsync(cutoff, CancellationToken.None);
        result.Count.ShouldBe(200);
    }

    [Fact]
    public async Task artifact_file_store_default_orphan_scan_returns_empty()
    {
        IArtifactFileStore store = new StubArtifactFileStore();
        var result = await store.ListOrphanCandidateThreadsAsync(DateTimeOffset.UtcNow, CancellationToken.None);
        result.ShouldBeEmpty();
    }

    private sealed class StubArtifactFileStore : IArtifactFileStore
    {
        public Task<StoredFile?> WriteAsync(Guid threadId, string artifactId, Stream source, long maxBytes, CancellationToken ct) =>
            Task.FromResult<StoredFile?>(null);
        public Task<Stream?> OpenReadAsync(Guid threadId, string artifactId, CancellationToken ct) =>
            Task.FromResult<Stream?>(null);
        public Task DeleteAsync(Guid threadId, string artifactId) => Task.CompletedTask;
        public Task DeleteThreadAsync(Guid threadId) => Task.CompletedTask;
    }

    /// <summary>Gives one chunk, then waits (signalling that it is waiting) until the read is cancelled.</summary>
    private sealed class StallingStream(int firstChunk) : Stream
    {
        private bool _gave;
        private readonly TaskCompletionSource _stalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Stalled => _stalled.Task;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_gave)
            {
                _gave = true;
                var n = Math.Min(firstChunk, buffer.Length);
                buffer.Span[..n].Fill(7);
                return n;
            }

            _stalled.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Gives one chunk, then fails.</summary>
    private sealed class FailingStream : Stream
    {
        private bool _gave;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_gave)
            {
                throw new IOException("the source broke");
            }

            _gave = true;
            buffer.Span[..16].Fill(9);
            return ValueTask.FromResult(16);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
