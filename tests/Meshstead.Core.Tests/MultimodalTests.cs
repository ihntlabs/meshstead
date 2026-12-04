using System.Net;
using System.Text;
using System.Text.Json;
using Meshstead.Agents;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Providers.Anthropic;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Turns;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshstead.Core.Tests;

public class MultimodalTests
{
    private static readonly byte[] PngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52];
    private static readonly byte[] JpegBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F'];
    private static readonly byte[] Mp3Bytes = [0x49, 0x44, 0x33, 0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
    private static readonly byte[] WavBytes = [.. "RIFF"u8, 0x24, 0x00, 0x00, 0x00, .. "WAVE"u8, .. "fmt "u8];
    private static readonly byte[] OggBytes = [.. "OggS"u8, 0x00, 0x02, 0x00, 0x00];
    private static readonly byte[] PdfBytes = [.. "%PDF-1.7\n"u8];

    [Fact]
    public async Task Policy_accepts_safe_images_audio_pdf_and_text_and_normalizes_aliases()
    {
        var cases = new (byte[] Bytes, string? Mime, string FileName, string ExpectedMime, AttachmentKind ExpectedKind)[]
        {
            (PngBytes, "image/png", "photo.png", "image/png", AttachmentKind.Image),
            (JpegBytes, "image/jpg", "photo.jpg", "image/jpeg", AttachmentKind.Image),
            (Mp3Bytes, "audio/mp3", "clip.mp3", "audio/mpeg", AttachmentKind.Audio),
            (WavBytes, "audio/x-wav", "clip.wav", "audio/wav", AttachmentKind.Audio),
            (OggBytes, "audio/ogg", "clip.ogg", "audio/ogg", AttachmentKind.Audio),
            (PdfBytes, "application/pdf", "doc.pdf", "application/pdf", AttachmentKind.File),
            ("hello world\n"u8.ToArray(), "text/plain; charset=utf-8", "notes.txt", "text/plain", AttachmentKind.File),
            ("# Heading\n"u8.ToArray(), "text/markdown", "readme.md", "text/markdown", AttachmentKind.File),
            ("{\"ok\":true}"u8.ToArray(), "application/json", "data.json", "application/json", AttachmentKind.File),
            ("{\"a\":1}\n{\"b\":2}\n"u8.ToArray(), "application/octet-stream", "events.jsonl", "text/plain", AttachmentKind.File),
            ("print('hi')"u8.ToArray(), "application/octet-stream", "script.py", "text/plain", AttachmentKind.File),
        };

        foreach (var (bytes, mime, name, expectedMime, expectedKind) in cases)
        {
            await using var ms = new MemoryStream(bytes);
            var (att, err) = await ChatAttachmentPolicy.ValidateAsync(ms, mime, name, bytes.Length, CancellationToken.None);
            err.ShouldBeNull($"failed for {name} ({mime})");
            att.ShouldNotBeNull();
            att.MediaType.ShouldBe(expectedMime);
            att.Kind.ShouldBe(expectedKind);
        }
    }

    [Fact]
    public async Task Policy_rejects_disallowed_active_and_spoofed_files()
    {
        var cases = new (byte[] Bytes, string? Mime, string FileName)[]
        {
            ("<svg xmlns='http://www.w3.org/2000/svg'/>"u8.ToArray(), "image/svg+xml", "bad.svg"),
            ("<html><script>alert(1)</script></html>"u8.ToArray(), "text/html", "page.html"),
            ("alert(1)"u8.ToArray(), "application/javascript", "app.js"),
            ([0x4D, 0x5A, 0x90, 0x00], "application/x-msdownload", "evil.exe"),
            ([0x7F, (byte)'E', (byte)'L', (byte)'F'], "application/octet-stream", "binary.bin"),
            ("<html>not a png</html>"u8.ToArray(), "image/png", "spoof.png"),
            ("not pdf"u8.ToArray(), "application/pdf", "spoof.pdf"),
            ("not valid json"u8.ToArray(), "application/json", "bad.json"),
            ([0xFF, 0xFE, 0x00, 0x01], "text/plain", "nul.txt"),
            ([], "text/plain", "empty.txt"),
        };

        foreach (var (bytes, mime, name) in cases)
        {
            await using var ms = new MemoryStream(bytes);
            var (att, err) = await ChatAttachmentPolicy.ValidateAsync(ms, mime, name, bytes.Length, CancellationToken.None);
            att.ShouldBeNull($"should reject {name} ({mime})");
            err.ShouldNotBeNullOrWhiteSpace();
        }
    }

    [Fact]
    public void ArtifactSettings_validates_upload_and_prompt_caps()
    {
        Should.Throw<InvalidOperationException>(() => new ArtifactSettings { MaxUploadBytes = 0 }.Validate());
        Should.Throw<InvalidOperationException>(() => new ArtifactSettings { MaxUploadBytes = 30_000_000, MaxFileBytes = 25_000_000 }.Validate());
        Should.Throw<InvalidOperationException>(() => new ArtifactSettings { MaxAttachmentsPerMessage = 0 }.Validate());
        Should.Throw<InvalidOperationException>(() => new ArtifactSettings { MaxPromptAttachmentBytes = 0 }.Validate());
        Should.Throw<InvalidOperationException>(() => new ArtifactSettings { MaxPromptAttachments = 0 }.Validate());
        Should.NotThrow(() => new ArtifactSettings().Validate());
    }

    [Fact]
    public void AttachmentAuthority_enforces_room_membership_draft_ownership_and_visibility()
    {
        var orgId = new OrgId(Guid.NewGuid());
        var jeff = new PersonId(Guid.NewGuid());
        var amanda = new PersonId(Guid.NewGuid());
        var outsider = new PersonId(Guid.NewGuid());
        var roomId = new RoomId(Guid.NewGuid());
        var threadId = Guid.NewGuid();

        var room = new Room
        {
            Id = roomId.Value,
            OrgId = orgId.Value,
            Kind = RoomKind.Shared,
            People = [jeff.Value, amanda.Value],
            Agents = ["jules"],
        };
        var thread = new ConversationThread { Id = threadId, RoomId = roomId.Value, OrgId = orgId.Value };
        var org = new OrgSnapshot(
            orgId,
            new Dictionary<PersonId, OrgRole> { [jeff] = OrgRole.Admin, [amanda] = OrgRole.Member, [outsider] = OrgRole.Member },
            new Dictionary<RoomId, IReadOnlySet<PersonId>> { [roomId] = new HashSet<PersonId> { jeff, amanda } });

        var draft = new ChatAttachment
        {
            Id = ArtifactIds.New(),
            ThreadId = threadId,
            RoomId = roomId.Value,
            OrgId = orgId.Value,
            UploadedBy = jeff.Value,
            MessageId = null,
            FileName = "img.png",
            MediaType = "image/png",
            Kind = AttachmentKind.Image,
            Size = PngBytes.Length,
            Sha256 = "0".PadLeft(64, 'a'),
            Scope = Scope.Room(roomId).ToString(),
        };

        AttachmentAuthority.CanUpload(jeff, room, org).ShouldBeTrue();
        AttachmentAuthority.CanUpload(outsider, room, org).ShouldBeFalse();

        // Draft owned by Jeff: only Jeff can attach or read or delete it before it is posted.
        AttachmentAuthority.CanAttach(jeff, draft, thread, room, org).ShouldBeTrue();
        AttachmentAuthority.CanAttach(amanda, draft, thread, room, org).ShouldBeFalse();
        AttachmentAuthority.CanRead(jeff, draft, thread, room, org).ShouldBeTrue();
        AttachmentAuthority.CanRead(amanda, draft, thread, room, org).ShouldBeFalse();
        AttachmentAuthority.CanDeleteDraft(jeff, draft, thread, room, org).ShouldBeTrue();
        AttachmentAuthority.CanDeleteDraft(amanda, draft, thread, room, org).ShouldBeFalse();

        // Once posted, Amanda in the room can read it, and neither can re-attach or delete it.
        draft.MessageId = Guid.NewGuid();
        AttachmentAuthority.CanRead(amanda, draft, thread, room, org).ShouldBeTrue();
        AttachmentAuthority.CanRead(outsider, draft, thread, room, org).ShouldBeFalse();
        AttachmentAuthority.CanAttach(jeff, draft, thread, room, org).ShouldBeFalse();
        AttachmentAuthority.CanDeleteDraft(jeff, draft, thread, room, org).ShouldBeFalse();

        // Archived room rejects uploads and attaching.
        var archived = new Room
        {
            Id = roomId.Value,
            OrgId = orgId.Value,
            Kind = RoomKind.Shared,
            People = [jeff.Value, amanda.Value],
            ArchivedAt = DateTimeOffset.UtcNow,
        };
        AttachmentAuthority.CanUpload(jeff, archived, org).ShouldBeFalse();
    }

    [Fact]
    public void PromptBuilder_and_PromptHistory_wire_DataContent_and_bound_older_attachments()
    {
        var jeff = new PersonId(Guid.NewGuid());
        var room = new RoomId(Guid.NewGuid());
        var thread = new ThreadId(Guid.NewGuid());
        var ctx = new TurnContext(new OrgId(Guid.NewGuid()), room, thread, jeff, new HashSet<PersonId> { jeff },
            new AgentId("jules"), null, [new Initiator(InitiatorKind.Person, jeff.ToString())], new TurnId(Guid.NewGuid()));
        var agent = new AgentDefinition { Id = "jules", DisplayName = "Jules", Provider = "anthropic", Model = "claude-sonnet-4-20250514" };
        var names = new Dictionary<PersonId, string> { [jeff] = "Jeff" };

        var oldAtt = new MessageAttachment(ArtifactIds.New(), "old.png", "image/png", AttachmentKind.Image, 800, "a".PadLeft(64, 'a'));
        var newAtt = new MessageAttachment(ArtifactIds.New(), "new.png", "image/png", AttachmentKind.Image, 800, "b".PadLeft(64, 'b'));
        var oldMsg = new MessageRecord
        {
            Id = Guid.NewGuid(),
            ThreadId = thread.Value,
            RoomId = room.Value,
            AuthorKind = AuthorKind.Person,
            AuthorId = jeff.Value.ToString(),
            Text = "earlier image",
            Scope = $"room:{room}",
            Version = 1,
            Attachments = [oldAtt],
        };
        var trigger = new MessageRecord
        {
            Id = Guid.NewGuid(),
            ThreadId = thread.Value,
            RoomId = room.Value,
            AuthorKind = AuthorKind.Person,
            AuthorId = jeff.Value.ToString(),
            Text = "latest image",
            Scope = $"room:{room}",
            Version = 2,
            Attachments = [newAtt],
        };

        var arranged = PromptHistory.Arrange([oldMsg, trigger], trigger);
        // Budget allows only 1 inline attachment (900 bytes < 1600 bytes): newest wins.
        var selected = PromptHistory.SelectInlineAttachments(arranged, maxAttachments: 5, maxTotalBytes: 900);
        selected.ShouldBe([newAtt.AttachmentId]);

        var loaded = new Dictionary<string, PromptAttachment>
        {
            [newAtt.AttachmentId] = new(newAtt.AttachmentId, newAtt.FileName, newAtt.MediaType, newAtt.Kind, newAtt.Size, PngBytes),
        };
        var prompt = PromptBuilder.Build(ctx, agent, names, arranged, attachments: loaded);

        var oldUserMsg = prompt[1];
        oldUserMsg.Contents.OfType<DataContent>().ShouldBeEmpty();
        oldUserMsg.Text.ShouldContain("Attachment omitted to save context space: old.png");

        var newUserMsg = prompt[2];
        var dc = newUserMsg.Contents.OfType<DataContent>().ShouldHaveSingleItem();
        dc.MediaType.ShouldBe("image/png");
        dc.Name.ShouldBe("new.png");
        dc.Data.ToArray().ShouldBe(PngBytes);
    }

    [Fact]
    public void ToolOutputPruner_and_Compaction_bound_old_attachments()
    {
        var m1 = new ChatMessage(ChatRole.User, [new TextContent("one"), new DataContent(new byte[3_000], "image/png") { Name = "one.png" }]);
        var m2 = new ChatMessage(ChatRole.User, [new TextContent("two"), new DataContent(new byte[3_000], "image/png") { Name = "two.png" }]);
        var m3 = new ChatMessage(ChatRole.User, [new TextContent("three"), new DataContent(new byte[3_000], "image/png") { Name = "three.png" }]);
        var tail = new ChatMessage(ChatRole.System, "tail");
        var prompt = new List<ChatMessage> { m1, m2, m3, tail };

        var pruned = ToolOutputPruner.PruneAttachments(prompt, keepRecentAttachments: 2, maxAttachmentBytes: 6_000);
        pruned.PrunedAttachments.ShouldBe(1);
        pruned.SavedBytes.ShouldBe(3_000);
        pruned.Messages[0].Contents.OfType<DataContent>().ShouldBeEmpty();
        pruned.Messages[0].Text.ShouldContain(ToolOutputPruner.ClearedAttachmentPrefix);
        pruned.Messages[1].Contents.OfType<DataContent>().Count().ShouldBe(1);
        pruned.Messages[2].Contents.OfType<DataContent>().Count().ShouldBe(1);
        // Original unmutated
        m1.Contents.OfType<DataContent>().Count().ShouldBe(1);

        // Compaction token estimates count DataContent and attachment records, and Lines summarizes attachments.
        CompactionInput.Tokens([m3]).ShouldBeGreaterThan(500);
        var att = new MessageAttachment(ArtifactIds.New(), "scan.pdf", "application/pdf", AttachmentKind.File, 4_000, "c".PadLeft(64, 'c'));
        var rec = new MessageRecord
        {
            Id = Guid.NewGuid(),
            AuthorKind = AuthorKind.Person,
            AuthorId = Guid.NewGuid().ToString(),
            Text = "see attached",
            Version = 1,
            Attachments = [att],
        };
        var entry = new PromptEntry(rec, null);
        CompactionInput.Tokens(entry).ShouldBeGreaterThan(CompactionPolicy.Estimate(rec.Text) + 4);
        var lines = CompactionInput.Lines([entry], 1, null, _ => "Jeff", "Jules", 10_000);
        lines.ShouldContain("[Attached: scan.pdf (application/pdf,");
    }

    [Fact]
    public async Task AnthropicChatClient_emits_native_image_and_document_blocks_and_handles_text_and_audio()
    {
        var responseJson = """
            {"id":"msg_mm","type":"message","role":"assistant","model":"claude-sonnet-4-20250514","content":[{"type":"text","text":"Saw it."}],"stop_reason":"end_turn","usage":{"input_tokens":100,"output_tokens":5}}
            """;
        var fake = new CaptureAnthropicHandler(responseJson);
        var client = new AnthropicChatClient("claude-sonnet-4-20250514", "sk-ant-secret", http: new HttpClient(fake));

        var userMsg = new ChatMessage(ChatRole.User,
        [
            new TextContent("Check these"),
            new DataContent(PngBytes, "image/png") { Name = "shot.png" },
            new DataContent(PdfBytes, "application/pdf") { Name = "spec.pdf" },
            new DataContent("hello from txt"u8.ToArray(), "text/plain") { Name = "note.txt" },
            new DataContent(Mp3Bytes, "audio/mpeg") { Name = "voice.mp3" },
        ]);

        await client.GetResponseAsync([userMsg]);

        var content = fake.LastBody!.RootElement.GetProperty("messages")[0].GetProperty("content").EnumerateArray().ToList();
        content[0].GetProperty("type").GetString().ShouldBe("text");
        content[1].GetProperty("type").GetString().ShouldBe("image");
        content[1].GetProperty("source").GetProperty("type").GetString().ShouldBe("base64");
        content[1].GetProperty("source").GetProperty("media_type").GetString().ShouldBe("image/png");
        content[1].GetProperty("source").GetProperty("data").GetString().ShouldBe(Convert.ToBase64String(PngBytes));

        content[2].GetProperty("type").GetString().ShouldBe("document");
        content[2].GetProperty("source").GetProperty("media_type").GetString().ShouldBe("application/pdf");
        content[2].GetProperty("source").GetProperty("data").GetString().ShouldBe(Convert.ToBase64String(PdfBytes));

        content[3].GetProperty("type").GetString().ShouldBe("text");
        content[3].GetProperty("text").GetString()!.ShouldContain("hello from txt");

        content[4].GetProperty("type").GetString().ShouldBe("text");
        content[4].GetProperty("text").GetString()!.ShouldContain("voice.mp3");
    }

    [Fact]
    public async Task MultimodalContentChatClient_and_SecretScrubbingChatClient_handle_DataContent_cleanly()
    {
        var captured = new RecordingChatClient();
        var multimodal = new MultimodalContentChatClient(captured, supportsAudio: true);
        const string secret = "sk-secret-token-1234567890abcdef";
        var scrubbing = SecretScrubbingChatClient.Wrap(multimodal, [new FixedSecrets(secret)], NullLogger.Instance);

        var msg = new ChatMessage(ChatRole.User,
        [
            new DataContent(PngBytes, "image/png") { Name = "ok.png" },
            new DataContent(Mp3Bytes, "audio/mpeg") { Name = "ok.mp3" },
            new DataContent(OggBytes, "audio/ogg") { Name = "fallback.ogg" },
            new DataContent(Encoding.UTF8.GetBytes($"apiKey={secret}"), "text/plain") { Name = "secret.txt" },
        ]);

        await scrubbing.GetResponseAsync([msg]);

        var sent = captured.Sent!.Single().Contents;
        sent[0].ShouldBeOfType<DataContent>().MediaType.ShouldBe("image/png");
        sent[1].ShouldBeOfType<DataContent>().MediaType.ShouldBe("audio/mpeg");
        sent[2].ShouldBeOfType<TextContent>().Text.ShouldContain("audio format not supported");
        var txt = sent[3].ShouldBeOfType<TextContent>().Text;
        txt.ShouldNotContain(secret);
        txt.ShouldContain(SecretForms.Removed);
    }

    [Fact]
    public async Task OpenAiCompatibleClientFactory_wires_multimodal_adapter_for_openai_and_chatgpt()
    {
        var handler = new OpenAiCaptureHandler();
        var configured = new Dictionary<string, ProviderSettings>
        {
            ["oa"] = new(ProviderKinds.OpenAiCompatible, "https://api.example.test/v1", "k-12345"),
        };
        var factory = new OpenAiCompatibleClientFactory(new ProviderDirectory(configured, null!, null!), new HttpClient(handler));
        var client = await factory.CreateAsync(new AgentDefinition { Id = "a", DisplayName = "A", Provider = "oa", Model = "gpt-4o" }, CancellationToken.None);

        var msg = new ChatMessage(ChatRole.User,
        [
            new TextContent("describe"),
            new DataContent(PngBytes, "image/png") { Name = "img.png" },
            new DataContent("txt body"u8.ToArray(), "text/plain") { Name = "readme.txt" },
        ]);
        await client.GetResponseAsync([msg]);

        var body = handler.LastBody!.RootElement;
        var userContent = body.GetProperty("messages")[0].GetProperty("content").EnumerateArray().ToList();
        userContent.Any(p => p.GetProperty("type").GetString() == "image_url").ShouldBeTrue();
        userContent.Any(p => p.GetProperty("type").GetString() == "text" && p.GetProperty("text").GetString()!.Contains("txt body")).ShouldBeTrue();
    }

    private sealed class FixedSecrets(string s) : IKnownSecrets
    {
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([s]);
    }

    private sealed class RecordingChatClient : IChatClient
    {
        public List<ChatMessage>? Sent { get; private set; }
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Sent = [.. messages];
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class CaptureAnthropicHandler(string responseJson) : HttpMessageHandler
    {
        public JsonDocument? LastBody { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var raw = await request.Content!.ReadAsStringAsync(cancellationToken);
            LastBody = JsonDocument.Parse(raw);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class OpenAiCaptureHandler : HttpMessageHandler
    {
        public JsonDocument? LastBody { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var raw = await request.Content!.ReadAsStringAsync(cancellationToken);
            LastBody = JsonDocument.Parse(raw);
            const string ok = """{"id":"chatcmpl-1","object":"chat.completion","created":1,"model":"gpt-4o","choices":[{"index":0,"message":{"role":"assistant","content":"saw it"},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":2,"total_tokens":12}}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ok, Encoding.UTF8, "application/json") };
        }
    }
}
