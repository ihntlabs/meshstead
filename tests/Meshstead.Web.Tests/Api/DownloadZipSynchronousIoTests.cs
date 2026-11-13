using System.IO.Compression;
using System.Text;
using Meshstead.Artifacts;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Web.Lifecycle;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The zip is written to Kestrel's response body, which refuses a synchronous write unless the request has allowed it: and closing a
/// <see cref="ZipArchive"/> entry writes the entry's last bytes (its data descriptor, a deflate block's end, an empty entry's header)
/// synchronously, stored or compressed alike. Alba's response body is a <see cref="MemoryStream"/>, which allows that, so the other
/// download tests could not see a browser's download fail: these run <see cref="DownloadZip.Result"/> against a body that, like Kestrel's,
/// throws on a synchronous write.
/// </summary>
public class DownloadZipSynchronousIoTests
{
    private const string Key = "room:strict";
    private static readonly byte[] WorkspaceZip = [.. Enumerable.Range(0, 5000).Select(i => (byte)(i * 7 % 251))];
    private static readonly byte[] BigFile = [.. Enumerable.Range(0, 300_000).Select(i => (byte)((i * i) % 253))];

    /// <summary>Kestrel's rule: a synchronous Write or Flush throws unless <see cref="IHttpBodyControlFeature.AllowSynchronousIO"/> is true now.</summary>
    private sealed class StrictBody(Func<bool> allowSync) : Stream
    {
        private readonly MemoryStream _bytes = new();
        public byte[] Bytes => _bytes.ToArray();

        private void Refuse()
        {
            if (!allowSync()) throw new InvalidOperationException("Synchronous operations are disallowed. Call WriteAsync or set AllowSynchronousIO to true instead.");
        }

        public override void Write(byte[] buffer, int offset, int count) { Refuse(); _bytes.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Refuse(); _bytes.Write(buffer); }
        public override void Flush() => Refuse();
        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => _bytes.WriteAsync(buffer, ct);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => _bytes.WriteAsync(buffer, offset, count, ct);
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class BodyControl : IHttpBodyControlFeature
    {
        public bool AllowSynchronousIO { get; set; }
    }

    private sealed class AbortProbe : IHttpRequestLifetimeFeature
    {
        public int Aborts;
        public CancellationToken RequestAborted { get; set; }
        public void Abort() => Aborts++;
    }

    private sealed class Failures : ILogger
    {
        public readonly List<string> Errors = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error) Errors.Add(formatter(state, exception));
        }
    }

    private sealed class InMemoryFiles(Dictionary<string, byte[]> bytes) : IArtifactFileStore
    {
        public Task<Stream?> OpenReadAsync(Guid threadId, string artifactId, CancellationToken ct) =>
            Task.FromResult<Stream?>(bytes.TryGetValue(artifactId, out var b) ? new MemoryStream(b, writable: false) : null);
        public Task<StoredFile?> WriteAsync(Guid threadId, string artifactId, Stream source, long maxBytes, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteAsync(Guid threadId, string artifactId) => throw new NotSupportedException();
        public Task DeleteThreadAsync(Guid threadId) => throw new NotSupportedException();
    }

    private static Dictionary<string, byte[]> Entries(byte[] zip)
    {
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        return archive.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var s = e.Open();
            using var copy = new MemoryStream();
            s.CopyTo(copy);
            return copy.ToArray();
        });
    }

    /// <summary>What the sandbox does when the workspace's zip is asked for.</summary>
    public enum Sandbox { Zips, TooLarge, Unreachable }

    private static async Task<(Dictionary<string, byte[]> Entries, int Aborts, List<string> Errors)> RunAsync(bool withWorkspace, bool withFiles,
        Sandbox sandboxDoes = Sandbox.Zips, bool emptyFile = false)
    {
        var sandbox = new FakeSandbox();
        sandbox.Zips[Key] = WorkspaceZip;
        if (sandboxDoes == Sandbox.TooLarge) sandbox.Usage[Key] = new(1, SandboxLimits.MaxZipBytes + 1, false);
        if (sandboxDoes == Sandbox.Unreachable) sandbox.Down = true;
        var thread = Guid.NewGuid();
        var chats = withFiles
            ? new[] { new DownloadZip.Chat("First", [
                new ChatArtifact { Id = "a1", ThreadId = thread, Title = "big.bin" },
                new ChatArtifact { Id = "a2", ThreadId = thread, Title = "notes.txt" },
                ..emptyFile ? new[] { new ChatArtifact { Id = "a3", ThreadId = thread, Title = "empty.txt" } } : []]) }
            : [new DownloadZip.Chat("First", [])];
        var lists = withFiles ? new[] { new SharedList { Name = "Groceries", Items = [new ListItem { Text = "milk" }] } } : [];
        var plan = new DownloadZip.Plan(chats, lists, withWorkspace ? new Workspace(Key, Scope.Room(new RoomId(Guid.NewGuid()))) : null);
        var files = new InMemoryFiles(new() { ["a1"] = BigFile, ["a2"] = Encoding.UTF8.GetBytes("some notes"), ["a3"] = [] });

        var control = new BodyControl();
        var body = new StrictBody(() => control.AllowSynchronousIO);
        var probe = new AbortProbe();
        var http = new DefaultHttpContext();
        http.Features.Set<IHttpBodyControlFeature>(control);
        http.Features.Set<IHttpRequestLifetimeFeature>(probe);
        http.Response.Body = body;
        var failures = new Failures();

        await new DownloadZip.Result(plan, "chat.zip", sandbox, files, TimeProvider.System, failures).ExecuteAsync(http);

        return probe.Aborts == 0 ? (Entries(body.Bytes), 0, failures.Errors) : ([], probe.Aborts, failures.Errors);
    }

    [Fact]
    public void the_strict_body_refuses_a_synchronous_write_as_kestrel_does()
    {
        // The control for the tests below: were this body lenient, they could not fail on the bug.
        var allowed = false;
        var body = new StrictBody(() => allowed);
        Should.Throw<InvalidOperationException>(() => body.Write([1, 2, 3], 0, 3));
        Should.Throw<InvalidOperationException>(() => body.Write(new ReadOnlySpan<byte>([1])));
        Should.Throw<InvalidOperationException>(() => body.Flush());
        allowed = true;
        body.Write([1, 2, 3], 0, 3);
        body.Bytes.ShouldBe([1, 2, 3]);
    }

    [Fact]
    public async Task a_zip_with_the_workspace_is_written_whole_to_a_body_that_refuses_synchronous_writes()
    {
        var (entries, aborts, errors) = await RunAsync(withWorkspace: true, withFiles: true);

        errors.ShouldBeEmpty();
        aborts.ShouldBe(0, "the download was aborted partway: closing an entry wrote synchronously");
        entries.Keys.Order(StringComparer.Ordinal).ShouldBe(["chats/01 First/big.bin", "chats/01 First/notes.txt", "lists/Groceries.md", "workspace.zip"]);
        entries["workspace.zip"].ShouldBe(WorkspaceZip);
        entries["chats/01 First/big.bin"].ShouldBe(BigFile);
        Encoding.UTF8.GetString(entries["chats/01 First/notes.txt"]).ShouldBe("some notes");
        Encoding.UTF8.GetString(entries["lists/Groceries.md"]).ShouldBe("# Groceries\n- [ ] milk\n");
    }

    [Fact]
    public async Task a_zip_without_the_workspace_is_written_whole_to_a_body_that_refuses_synchronous_writes()
    {
        // Compressed entries close synchronously as well: a chat that has files but no workspace in it failed the same way.
        var (entries, aborts, errors) = await RunAsync(withWorkspace: false, withFiles: true);

        errors.ShouldBeEmpty();
        aborts.ShouldBe(0);
        entries.Keys.Order(StringComparer.Ordinal).ShouldBe(["chats/01 First/big.bin", "chats/01 First/notes.txt", "lists/Groceries.md"]);
        entries["chats/01 First/big.bin"].ShouldBe(BigFile);
    }

    [Fact]
    public async Task a_zip_with_only_the_workspace_and_a_zip_with_nothing_in_it_are_written_whole()
    {
        var (workspaceOnly, aborts, errors) = await RunAsync(withWorkspace: true, withFiles: false);
        errors.ShouldBeEmpty();
        aborts.ShouldBe(0);
        workspaceOnly.Keys.ShouldBe(["workspace.zip"]);
        workspaceOnly["workspace.zip"].ShouldBe(WorkspaceZip);

        var (nothing, nothingAborts, nothingErrors) = await RunAsync(withWorkspace: false, withFiles: false);
        nothingErrors.ShouldBeEmpty();
        nothingAborts.ShouldBe(0);
        nothing.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(Sandbox.TooLarge, DownloadZip.TooLargeText)]
    [InlineData(Sandbox.Unreachable, DownloadZip.UnreachedText)]
    public async Task the_workspace_not_included_note_is_written_whole_to_a_body_that_refuses_synchronous_writes(Sandbox sandboxDoes, string note)
    {
        // A workspace the sandbox will not or cannot give becomes a text entry, which closes synchronously like any other.
        var (entries, aborts, errors) = await RunAsync(withWorkspace: true, withFiles: true, sandboxDoes);

        errors.ShouldBeEmpty();
        aborts.ShouldBe(0, "the download was aborted partway: closing the note's entry wrote synchronously");
        entries.Keys.Order(StringComparer.Ordinal).ShouldBe(["WORKSPACE-NOT-INCLUDED.txt", "chats/01 First/big.bin", "chats/01 First/notes.txt", "lists/Groceries.md"]);
        Encoding.UTF8.GetString(entries[DownloadZip.NotIncludedEntry]).ShouldBe(note);
        entries["chats/01 First/big.bin"].ShouldBe(BigFile);
    }

    [Fact]
    public async Task a_zero_byte_file_is_written_whole_to_a_body_that_refuses_synchronous_writes()
    {
        // An empty entry's local header is written synchronously when it closes, though it has no content.
        var (entries, aborts, errors) = await RunAsync(withWorkspace: true, withFiles: true, emptyFile: true);

        errors.ShouldBeEmpty();
        aborts.ShouldBe(0, "the download was aborted partway: closing an empty entry wrote synchronously");
        entries.Keys.Order(StringComparer.Ordinal).ShouldBe(["chats/01 First/big.bin", "chats/01 First/empty.txt", "chats/01 First/notes.txt", "lists/Groceries.md", "workspace.zip"]);
        entries["chats/01 First/empty.txt"].ShouldBeEmpty();
        entries["workspace.zip"].ShouldBe(WorkspaceZip);
    }
}
