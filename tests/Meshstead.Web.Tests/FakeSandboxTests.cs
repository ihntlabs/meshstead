using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;

namespace Meshstead.Web.Tests;

public class FakeSandboxTests
{
    [Fact]
    public async Task a_written_file_reads_back_in_the_same_workspace_only()
    {
        var sandbox = new FakeSandbox();
        await sandbox.WriteFileAsync("w1", "a.txt", new WriteFileRequest("hello"), default);

        (await sandbox.ReadFileAsync("w1", "a.txt", default))!.Text.ShouldBe("hello");
        (await sandbox.ReadFileAsync("w2", "a.txt", default)).ShouldBeNull();
    }

    [Fact]
    public async Task runs_are_recorded_with_their_workspace()
    {
        var sandbox = new FakeSandbox();
        await sandbox.RunAsync("w1", new RunRequest("ls", null, 10), default);
        await sandbox.RunAsync("w2", new RunRequest("pwd", null, 10), default);

        sandbox.Runs.Select(r => r.Workspace).ShouldBe(["w1", "w2"]);
        sandbox.Runs[0].Request.Command.ShouldBe("ls");
        sandbox.Runs[1].Request.Command.ShouldBe("pwd");
    }

    [Fact]
    public async Task the_first_call_with_a_checkpoint_id_copies_the_files_as_they_were()
    {
        var sandbox = new FakeSandbox();
        await sandbox.WriteFileAsync("w", "a.txt", new WriteFileRequest("A"), default);

        var first = await sandbox.WriteFileAsync("w", "b.txt", new WriteFileRequest("B", Checkpoint: "X"), default);
        first.Checkpoint.ShouldBe(CheckpointState.Created);
        var second = await sandbox.WriteFileAsync("w", "a.txt", new WriteFileRequest("A2", Checkpoint: "X"), default);
        second.Checkpoint.ShouldBe(CheckpointState.Existing);

        (await sandbox.RestoreAsync("w", "X", default)).ShouldBeTrue();
        (await sandbox.ReadFileAsync("w", "a.txt", default))!.Text.ShouldBe("A");
        (await sandbox.ReadFileAsync("w", "b.txt", default)).ShouldBeNull();
    }

    [Fact]
    public async Task restoring_an_unknown_checkpoint_is_false()
    {
        var sandbox = new FakeSandbox();

        (await sandbox.RestoreAsync("w", "X", default)).ShouldBeFalse();
    }

    [Fact]
    public async Task a_restore_keeps_the_state_before_it_for_a_redo()
    {
        var sandbox = new FakeSandbox();
        await sandbox.WriteFileAsync("w", "a.txt", new WriteFileRequest("A"), default);
        await sandbox.WriteFileAsync("w", "b.txt", new WriteFileRequest("B", Checkpoint: "X"), default);

        (await sandbox.RestoreAsync("w", "X", default)).ShouldBeTrue();
        (await sandbox.ReadFileAsync("w", "b.txt", default)).ShouldBeNull();

        (await sandbox.RestoreAsync("w", "undo-X", default)).ShouldBeTrue();
        (await sandbox.ReadFileAsync("w", "a.txt", default))!.Text.ShouldBe("A");
        (await sandbox.ReadFileAsync("w", "b.txt", default))!.Text.ShouldBe("B");
        (await sandbox.RestoreAsync("w", "undo-undo-X", default)).ShouldBeFalse();
    }

    [Fact]
    public async Task down_makes_every_call_throw_unavailable()
    {
        var sandbox = new FakeSandbox();
        sandbox.Down = true;

        var ex = await sandbox.RunAsync("w", new RunRequest("ls", null, 1), default)
            .ShouldThrowAsync<SandboxUnavailableException>();
        ex.Message.ShouldBe("The sandbox can't be reached.");
        await sandbox.ReadFileAsync("w", "a.txt", default).ShouldThrowAsync<SandboxUnavailableException>();
        await sandbox.WriteFileAsync("w", "a.txt", new WriteFileRequest("A"), default).ShouldThrowAsync<SandboxUnavailableException>();
        await sandbox.ListAsync("w", ".", default).ShouldThrowAsync<SandboxUnavailableException>();
        await sandbox.RestoreAsync("w", "X", default).ShouldThrowAsync<SandboxUnavailableException>();
        await sandbox.StatusAsync(default).ShouldThrowAsync<SandboxUnavailableException>();
    }

    [Fact]
    public async Task reset_clears_everything()
    {
        var sandbox = new FakeSandbox();
        await sandbox.WriteFileAsync("w", "a.txt", new WriteFileRequest("A", Checkpoint: "X"), default);
        await sandbox.RunAsync("w", new RunRequest("ls", null, 1), default);
        await sandbox.RestoreAsync("w", "X", default);
        sandbox.Down = true;
        sandbox.CheckpointsFail = true;
        sandbox.CheckpointsBusy = true;
        sandbox.OnRead = (workspace, path) => Task.CompletedTask;
        sandbox.OnRun = (workspace, request) => new RunResult(1, "out", "err", RunEnd.Exited, false);

        sandbox.Reset();

        sandbox.Files.ShouldBeEmpty();
        sandbox.Checkpoints.ShouldBeEmpty();
        sandbox.Runs.ShouldBeEmpty();
        sandbox.Restores.ShouldBeEmpty();
        sandbox.Down.ShouldBeFalse();
        sandbox.CheckpointsFail.ShouldBeFalse();
        sandbox.CheckpointsBusy.ShouldBeFalse();
        sandbox.OnRead.ShouldBeNull();
        (await sandbox.RunAsync("w", new RunRequest("ls", null, 1), default)).ExitCode.ShouldBe(0);
    }

    [Fact]
    public async Task a_binary_write_of_the_same_size_moves_the_fake_manifest()
    {
        // The manifest's times stand in for real mtimes: they must move when the bytes change, whatever the size says.
        var sandbox = new FakeSandbox();
        sandbox.Bytes["w"] = new() { ["b.bin"] = [1, 2, 3] };
        var before = await sandbox.ManifestAsync("w", default);

        sandbox.Bytes["w"]["b.bin"] = [9, 8, 3];
        var after = await sandbox.ManifestAsync("w", default);

        before.ShouldNotBeNull();
        after.ShouldNotBeNull();
        after.Entries.ShouldHaveSingleItem().ShouldNotBe(before.Entries.ShouldHaveSingleItem());
        after.Entries.ShouldHaveSingleItem().Size.ShouldBe(3);
    }

    [Fact]
    public async Task a_path_marked_cut_reads_with_the_size_given_and_its_text_cut()
    {
        var sandbox = new FakeSandbox();
        await sandbox.WriteFileAsync("w", "big.log", new WriteFileRequest("start"), default);
        sandbox.MarkCut("w", "big.log", 5_000_000);

        var read = (await sandbox.ReadFileAsync("w", "big.log", default))!;
        sandbox.Reset();
        await sandbox.WriteFileAsync("w", "big.log", new WriteFileRequest("start"), default);
        var after = (await sandbox.ReadFileAsync("w", "big.log", default))!;

        (read.Text, read.Size, read.Cut).ShouldBe(("start", 5_000_000L, true));
        (after.Size, after.Cut).ShouldBe((5L, false));
    }

    [Fact]
    public async Task the_fake_refuses_a_link_and_exports_text_and_bytes()
    {
        var sandbox = new FakeSandbox();
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0, 255 };
        // Bytes, Files and Links are keyed by the path from the workspace's root, as the export's path is.
        sandbox.Bytes["w"] = new() { ["outputs/chart.png"] = png, ["outputs/sub/real.bin"] = [7] };
        sandbox.Files["w"] = new() { ["outputs/notes.md"] = "caf\u00e9", ["elsewhere.txt"] = "not an output" };
        sandbox.Links.Add(("w", "outputs/shortcut"));

        await using (var chart = (await sandbox.ExportAsync("w", "outputs/chart.png", 1000, default)).ShouldNotBeNull())
        {
            chart.Size.ShouldBe(6);
            (await ReadAll(chart.Content)).ShouldBe(png);
        }
        await using (var notes = (await sandbox.ExportAsync("w", "outputs/notes.md", 1000, default)).ShouldNotBeNull())
        {
            // UTF-8 bytes, not characters.
            notes.Size.ShouldBe(5);
            (await ReadAll(notes.Content)).ShouldBe("caf\u00e9"u8.ToArray());
        }
        await using (var nested = (await sandbox.ExportAsync("w", "outputs/sub/real.bin", 1000, default)).ShouldNotBeNull())
            (await ReadAll(nested.Content)).ShouldBe([7]);

        // As the real route answers: a link is refused, not followed, and says so as the client would.
        var link = await Should.ThrowAsync<SandboxUnavailableException>(() => sandbox.ExportAsync("w", "outputs/shortcut", 1000, default));
        link.Message.ShouldBe($"{SandboxClient.Refused} {ExportProblems.IsALink}");
        var tooBig = await Should.ThrowAsync<SandboxUnavailableException>(() => sandbox.ExportAsync("w", "outputs/chart.png", 5, default));
        tooBig.Message.ShouldBe($"{SandboxClient.Refused} {ExportProblems.TooLarge}");

        // A file outside outputs/ is exported too: the path is the whole path from the workspace's root.
        await using (var elsewhere = (await sandbox.ExportAsync("w", "elsewhere.txt", 1000, default)).ShouldNotBeNull())
            (await ReadAll(elsewhere.Content)).ShouldBe("not an output"u8.ToArray());

        // Nothing there: another path, another workspace, and the same name at the root (no folder is put in front of it).
        (await sandbox.ExportAsync("w", "outputs/missing.png", 1000, default)).ShouldBeNull();
        (await sandbox.ExportAsync("other", "outputs/chart.png", 1000, default)).ShouldBeNull();
        (await sandbox.ExportAsync("w", "chart.png", 1000, default)).ShouldBeNull();
    }

    [Fact]
    public async Task the_fake_checks_an_export_as_the_real_route_does()
    {
        var sandbox = new FakeSandbox();
        sandbox.Bytes["w"] = new() { ["outputs/sub/real.bin"] = [7], ["outputs/linked/inside.bin"] = [8] };
        sandbox.Files["w"] = new() { ["outputs/notes.md"] = "hi" };
        sandbox.Links.Add(("w", "outputs/linked"));

        async Task<string> Refused(string path, long max = 1000) =>
            (await Should.ThrowAsync<SandboxUnavailableException>(() => sandbox.ExportAsync("w", path, max, default))).Message;
        string Said(string title) => $"{SandboxClient.Refused} {title}";

        // The most: 1 to the sandbox's cap, with the sandbox's own title.
        (await Refused("outputs/notes.md", 0)).ShouldBe(Said(ExportProblems.BadMax));
        (await Refused("outputs/notes.md", -1)).ShouldBe(Said(ExportProblems.BadMax));
        (await Refused("outputs/notes.md", SandboxLimits.MaxExportBytes + 1L)).ShouldBe(Said(ExportProblems.BadMax));
        await using (await sandbox.ExportAsync("w", "outputs/notes.md", SandboxLimits.MaxExportBytes, default)) { }
        await using (await sandbox.ExportAsync("w", "outputs/notes.md", 2, default)) { }

        // The path, by SandboxPath's rules: not empty, not above or outside the workspace, no dash, no backslash.
        foreach (var bad in new[] { "../x", "/etc/passwd", "~/x", "a\\b", "-rf", "sub/../../x", new string('a', 513) })
        {
            SandboxPath.TryNormalize(bad, out _, out var why).ShouldBeFalse(bad);
            (await Refused(bad)).ShouldBe(Said(why));
        }
        // Empty, "." and a folder are not files.
        foreach (var notFile in new[] { "", " ", ".", "./", "outputs/sub", "outputs/sub/", "outputs" })
            (await Refused(notFile)).ShouldBe(Said(ExportProblems.NotAFile), $"'{notFile}'");

        // An unnormalised path finds the same file as its normal form.
        await using (var export = (await sandbox.ExportAsync("w", "./outputs/sub//real.bin", 1000, default)).ShouldNotBeNull())
            (await ReadAll(export.Content)).ShouldBe([7]);

        // A link anywhere on the way is refused: a folder that is a link too, not only a file, and the first segment too.
        (await Refused("outputs/linked/inside.bin")).ShouldBe(Said(ExportProblems.IsALink));
        (await Refused("outputs/linked")).ShouldBe(Said(ExportProblems.IsALink));
        sandbox.Links.Add(("w", "outputs"));
        (await Refused("outputs/notes.md")).ShouldBe(Said(ExportProblems.IsALink));
    }

    [Fact]
    public async Task an_export_can_be_wrapped_to_fail_partway_and_reset_clears_it()
    {
        var sandbox = new FakeSandbox();
        sandbox.Bytes["w"] = new() { ["outputs/a.bin"] = [1, 2, 3] };
        sandbox.WrapExport = inner => new FailsAfterOneByte(inner);

        await using (var export = (await sandbox.ExportAsync("w", "outputs/a.bin", 1000, default)).ShouldNotBeNull())
        {
            export.Size.ShouldBe(3);
            await Should.ThrowAsync<IOException>(() => ReadAll(export.Content));
        }

        sandbox.Reset();
        sandbox.Bytes["w"] = new() { ["outputs/a.bin"] = [1, 2, 3] };
        await using var again = (await sandbox.ExportAsync("w", "outputs/a.bin", 1000, default)).ShouldNotBeNull();
        (await ReadAll(again.Content)).ShouldBe([1, 2, 3]);
    }

    [Fact]
    public async Task an_export_follows_down_and_use()
    {
        var sandbox = new FakeSandbox();
        sandbox.Bytes["w"] = new() { ["outputs/a.bin"] = [1] };
        sandbox.Down = true;
        (await Should.ThrowAsync<SandboxUnavailableException>(() => sandbox.ExportAsync("w", "outputs/a.bin", 1000, default)))
            .Message.ShouldBe(FakeSandbox.Unavailable);
        sandbox.Down = false;

        var real = new FakeSandbox();
        real.Bytes["w"] = new() { ["outputs/a.bin"] = [9, 9] };
        sandbox.Use(real);
        await using var export = (await sandbox.ExportAsync("w", "outputs/a.bin", 1000, default)).ShouldNotBeNull();
        (await ReadAll(export.Content)).ShouldBe([9, 9]);
    }

    private static async Task<byte[]> ReadAll(Stream stream)
    {
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        return copy.ToArray();
    }

    private sealed class FailsAfterOneByte(Stream inner) : Stream
    {
        private bool _gaveOne;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_gaveOne) throw new IOException("The connection dropped.");
            _gaveOne = true;
            return await inner.ReadAsync(buffer[..1], ct);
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
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }
}
