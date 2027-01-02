using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Meshstead.Agents;
using Meshstead.ApiKeys;
using Meshstead.Apps;
using Meshstead.Artifacts;
using Meshstead.Boards;
using Meshstead.Channels;
using Meshstead.Connections;
using Meshstead.Devices;
using Meshstead.Jobs;
using Meshstead.Knowledge;
using Meshstead.MailCalendar;
using Meshstead.Mcp;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Skills;
using Meshstead.Tools.Mcp;
using Meshstead.Web.Lifecycle;
using Meshstead.WorkspaceBindings;

using static Meshstead.Web.Tests.SkillTestData;

namespace Meshstead.Web.Tests.Lifecycle;

[Collection("meshstead")]
public class DownloadMyDataTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<(int Status, string ContentType, string CacheControl, string NoSniff, string Disposition, byte[] Body)> GetExportAsync(Guid? personId)
    {
        var r = await f.Host.Scenario(s =>
        {
            if (personId is { } pid) s.AsPerson(pid);
            s.Get.Url("/api/me/data-export");
            s.IgnoreStatusCode();
        });
        var body = r.Context.Response.Body;
        if (body.CanSeek) body.Position = 0;
        using var copy = new MemoryStream();
        await body.CopyToAsync(copy);
        var headers = r.Context.Response.Headers;
        return (
            r.Status(),
            headers.ContentType.ToString(),
            headers.CacheControl.ToString(),
            headers.XContentTypeOptions.ToString(),
            headers.ContentDisposition.ToString(),
            copy.ToArray());
    }

    private static Dictionary<string, byte[]> ReadZipEntries(byte[] zipBytes)
    {
        using var archive = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
        return archive.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var s = e.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }, StringComparer.Ordinal);
    }

    private static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    private async Task<Guid> SeedOffRecordMessageAsync(Guid threadId, Guid author, string text, string? scope = null, Guid? turnId = null)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        var thread = (await session.LoadAsync<ConversationThread>(threadId))!;
        var id = Guid.NewGuid();
        session.Events.Append(threadId, new MessagePosted(
            id, threadId, thread.RoomId, thread.OrgId, AuthorKind.Person, author.ToString(), text,
            scope ?? $"room:{thread.RoomId}", DateTimeOffset.UtcNow, turnId, OffRecord: true));
        await session.SaveChangesAsync();
        return id;
    }

    [Fact]
    public async Task personal_data_export_includes_all_caller_categories_and_excludes_secrets_off_record_and_others()
    {
        // Org A: Alice (caller) and Bob (teammate).
        var orgASetup = await f.SetupOrgAsync("Alice Admin");
        var alice = orgASetup.PersonId;
        var orgAId = await f.OrgOfAsync(alice);
        var bob = (await f.AddPersonAsync(alice, "Bob Coworker")).PersonId;
        await f.CreateAgentAsync(alice, id: "jules", displayName: "Jules");

        // Org B: Carol (separate organization).
        var orgBId = Guid.NewGuid();
        var carol = Guid.NewGuid();
        var carolRoomId = Guid.NewGuid();
        var carolThreadId = Guid.NewGuid();
        var carolMarker = "CAROL-ORGB-PRIVATE-9911";

        var bobPrivateMarker = "BOB-PRIVATE-DIARY-7722";
        var bobSharedMarker = "BOB-SHARED-COWORKER-MSG-8833";
        var bobSharedAttachmentMarker = "BOB-SHARED-ATTACHMENT-8844";
        var bobSharedArtifactMarker = "BOB-SHARED-ARTIFACT-8855";
        var bobPersonalMemoryMarker = "BOB-PERSONAL-MEMORY-7733";
        var bobPersonalBoardMarker = "BOB-PERSONAL-BOARD-7744";
        var bobSharedBoardCommentMarker = "BOB-SHARED-BOARD-COMMENT-7755";
        var bobDeviceMarker = "BOB-LAPTOP-7766";
        var bobSkillMarker = "bob-secret-skill";
        var bobAppMarker = "bob-private-app";
        var bobKnowledgeMarker = "BOB-KNOWLEDGE-DOC-7777";
        var orgBridgeMarker = "ORG-LAN-BRIDGE-DO-NOT-EXPORT";
        var orgAppMarker = "ORG-SHARED-DASHBOARD-APP";
        var sharedBindingMarker = "r-shared-binding-alias";

        var aliceOffRecordPrivateMarker = "ALICE-OFFRECORD-PRIVATE-6611";
        var aliceOffRecordDirectMarker = "ALICE-OFFRECORD-DIRECT-6622";
        var aliceOffRecordSharedMarker = "ALICE-OFFRECORD-SHARED-6633";
        var aliceOffRecordArtifactMarker = "ALICE-OFFRECORD-ARTIFACT-6644";
        var bobSharedRoomLearnedMarker = "BOB-SHARED-LEARNED-ABOUT-BOB-5544";
        var aliceSharedRoomLearnedAboutAlice = "Alice prefers async RFC reviews in shared rooms";

        // Planted secret strings that MUST NEVER appear anywhere in the exported zip.
        var secretMailCalPassword = "SECRET-MAILCAL-PW-X9K2M7Q4";
        var secretMailCalRefresh = "SECRET-MAILCAL-REFRESH-Z3P8N5R1";
        var secretConnectionToken = "SECRET-CONN-TOKEN-V4L9T2W6";
        var secretVaultValue = "SECRET-VAULT-VALUE-H7C3D8F2";
        var secretApiKeyRaw = "msk_secret_apikey_value_Q1W2E3R4T5Y6";
        var secretMcpOAuth = "SECRET-MCP-OAUTH-ACCESS-B6N4M8K2";
        var secretSshKeyMarker = "SECRET-SSH-PRIVATE-KEY-P9R5V1X7";
        var secretKnowledgeToken = "SECRET-KNOWLEDGE-AUTH-G2H8J4L6";
        var secretKnowledgeWebhook = "SECRET-KNOWLEDGE-WEBHOOK-C5V7B9N1";
        var secretKnowledgeSourceUrlPassword = "SECRET-SOURCEURL-PASS-M3K9L2";
        var secretDeviceTokenHash = "SECRET-DEVICE-TOKENHASH-A1S2D3F4G5";
        var secretDeviceTokenPrefix = "mnd_SECRETPREFIX99";
        var secretA2aToken = "SECRET-A2A-BEARER-U8I4O2P6";

        var now = DateTimeOffset.UtcNow;
        var aliceScope = Scope.Person(new PersonId(alice)).ToString();
        var bobScope = Scope.Person(new PersonId(bob)).ToString();

        // Private rooms for Alice & Bob.
        var alicePrivateRoom = await f.PrivateRoomAsync(alice, "jules");
        var alicePrivateThread = await f.StartThreadAsync(alice, alicePrivateRoom, "Alice Private Chat");
        var alicePrivateMsgId = await f.SeedMessageAsync(alicePrivateThread, alice, "Alice private message visible");
        var offRecordTurnId = Guid.NewGuid();
        var offRecordTriggerMsgId = await SeedOffRecordMessageAsync(alicePrivateThread, alice, aliceOffRecordPrivateMarker);
        await f.SeedFileAsync(alicePrivateThread, aliceScope, SeedFile.Text("Alice private artifact content", "alice-notes.txt"));

        var bobPrivateRoom = await f.PrivateRoomAsync(bob, "jules");
        var bobPrivateThread = await f.StartThreadAsync(bob, bobPrivateRoom, "Bob Private Chat");
        await f.SeedMessageAsync(bobPrivateThread, bob, bobPrivateMarker);

        // Direct room between Alice and Bob.
        var directRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(alice);
            s.Post.Url($"/api/people/{bob}/direct-room");
            s.StatusCodeShouldBe(200);
        });
        var directRoomId = (await directRes.ReadAsJsonAsync<RoomRef>())!.RoomId;
        var directThreadId = await f.StartThreadAsync(alice, directRoomId, "Alice and Bob DM");
        await f.SeedMessageAsync(directThreadId, alice, "Direct chat hello from Alice");
        await f.SeedMessageAsync(directThreadId, bob, "Direct chat reply from Bob");
        await SeedOffRecordMessageAsync(directThreadId, alice, aliceOffRecordDirectMarker);

        // Shared room between Alice and Bob.
        var sharedRoomId = await f.CreateSharedRoomAsync(alice, "Engineering Room", [alice, bob], ["jules"]);
        var sharedThreadId = await f.StartThreadAsync(alice, sharedRoomId, "Shared Architecture");
        var aliceSharedMsgId = await f.SeedMessageAsync(sharedThreadId, alice, "Alice authored shared room message");
        var bobSharedMsgId = await f.SeedMessageAsync(sharedThreadId, bob, bobSharedMarker);
        await SeedOffRecordMessageAsync(sharedThreadId, alice, aliceOffRecordSharedMarker);

        // Seed attachments and artifacts via file store + Marten.
        var fileStore = f.Host.Services.GetRequiredService<IArtifactFileStore>();
        var alicePrivateAttId = ArtifactIds.New();
        var aliceOffRecordArtId = ArtifactIds.New();
        var aliceSharedAttId = ArtifactIds.New();
        var bobSharedAttId = ArtifactIds.New();
        var aliceSharedPersonalArtId = ArtifactIds.New();
        var bobSharedRoomArtId = ArtifactIds.New();
        var aliceAppId = Guid.NewGuid();
        var aliceAppBundleId = ArtifactIds.New();
        var aliceAppFileArtifactId = ArtifactIds.New();
        var bobAppId = Guid.NewGuid();
        var bobAppBundleId = ArtifactIds.New();
        var orgAppId = Guid.NewGuid();
        var orgAppBundleId = ArtifactIds.New();

        await using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("Alice private attachment bytes")))
            await fileStore.WriteAsync(alicePrivateThread, alicePrivateAttId, ms, 1024, CancellationToken.None);
        await using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(aliceOffRecordArtifactMarker)))
            await fileStore.WriteAsync(alicePrivateThread, aliceOffRecordArtId, ms, 1024, CancellationToken.None);
        await using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("Alice shared attachment bytes")))
            await fileStore.WriteAsync(sharedThreadId, aliceSharedAttId, ms, 1024, CancellationToken.None);
        await using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(bobSharedAttachmentMarker)))
            await fileStore.WriteAsync(sharedThreadId, bobSharedAttId, ms, 1024, CancellationToken.None);
        await using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("Alice personal artifact in shared room")))
            await fileStore.WriteAsync(sharedThreadId, aliceSharedPersonalArtId, ms, 1024, CancellationToken.None);
        await using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(bobSharedArtifactMarker)))
            await fileStore.WriteAsync(sharedThreadId, bobSharedRoomArtId, ms, 1024, CancellationToken.None);
        await using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("<html><body>Alice Personal App HTML</body></html>")))
            await fileStore.WriteAsync(aliceAppId, aliceAppBundleId, ms, 1024, CancellationToken.None);
        await using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("col1,col2\n1,2\n")))
            await fileStore.WriteAsync(aliceAppId, aliceAppFileArtifactId, ms, 1024, CancellationToken.None);
        await using (var ms = new MemoryStream(Encoding.UTF8.GetBytes($"<html>{bobAppMarker}</html>")))
            await fileStore.WriteAsync(bobAppId, bobAppBundleId, ms, 1024, CancellationToken.None);
        await using (var ms = new MemoryStream(Encoding.UTF8.GetBytes($"<html>{orgAppMarker}</html>")))
            await fileStore.WriteAsync(orgAppId, orgAppBundleId, ms, 1024, CancellationToken.None);

        // Seed lists via helper.
        await f.SeedListAsync(orgAId, aliceScope, "Alice Groceries", alice, "oat milk", "coffee beans");
        await f.SeedListAsync(orgAId, bobScope, "Bob Private List", bob, "bob secret item");

        // Seed skills via helper (with extra file on Alice's private skill).
        var aliceSkill = await f.SeedSkillAsync(
            orgAId,
            "jules",
            ReachOf(alicePrivateRoom),
            "alice-deploy-checklist",
            "1. Run tests.\n2. Ship.",
            privateTo: alice);
        await f.SeedSkillAsync(
            orgAId,
            "jules",
            ReachOf(bobPrivateRoom),
            bobSkillMarker,
            "Bob's private instructions",
            privateTo: bob);

        // Seed secret-bearing personal records through their owning stores.
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var mailCalStore = scope.ServiceProvider.GetRequiredService<MailCalAccountStore>();
            await mailCalStore.SaveAsync(
                new OrgId(orgAId),
                new PersonId(alice),
                "work-mail",
                MailCalAccountKind.Imap,
                "alice@example.com",
                "imap.example.com:993",
                useTls: true,
                smtpEndpoint: "smtp.example.com:465",
                smtpUseTls: true,
                defaultCalendarId: null,
                new MailCalSecretPayload(Password: secretMailCalPassword, RefreshToken: secretMailCalRefresh),
                now,
                CancellationToken.None);

            var userSecrets = scope.ServiceProvider.GetRequiredService<UserSecretStore>();
            await userSecrets.SaveAsync(
                new OrgId(orgAId),
                new PersonId(alice),
                "prod_api_key",
                UserSecretKind.Token,
                "Production API token",
                username: null,
                value: secretVaultValue,
                now,
                CancellationToken.None);

            var connections = scope.ServiceProvider.GetRequiredService<ConnectionStore>();
            var githubKind = scope.ServiceProvider.GetRequiredService<IEnumerable<IConnectionKind>>()
                .First(k => string.Equals(k.Id, "github", StringComparison.OrdinalIgnoreCase));
            await connections.SaveAsync(
                new OrgId(orgAId),
                new PersonId(alice),
                githubKind,
                "alice-gh",
                [],
                secretConnectionToken,
                commitName: null,
                commitEmail: null,
                CancellationToken.None);

            var mcpTokens = scope.ServiceProvider.GetRequiredService<McpOAuthTokenStore>();
            var mcpServer = new McpServer
            {
                Id = Guid.NewGuid(),
                OrgId = orgAId,
                Slug = "linear",
                Name = "Linear",
                Transport = McpTransportKind.Http,
                Url = "https://mcp.linear.app",
                AuthKind = McpAuthKind.OAuth,
                Enabled = true,
                UpdatedAt = now,
            };
            var mcpOps = await mcpTokens.PrepareReplacementAsync(
                new OrgId(orgAId),
                new PersonId(alice),
                mcpServer,
                new McpOAuthTokenPayload(secretMcpOAuth, "refresh-" + secretMcpOAuth, now.AddHours(1)),
                grantedScopes: "read",
                now,
                CancellationToken.None);
            await using (var mcpSession = f.Host.DocumentStore().LightweightSession())
            {
                mcpSession.Store(mcpServer);
                foreach (var op in mcpOps) op.Execute(mcpSession);
                await mcpSession.SaveChangesAsync();
            }

            var sshStore = scope.ServiceProvider.GetRequiredService<SshWorkspaceTargetStore>();
            var sshTarget = new SshWorkspaceTarget
            {
                Id = Guid.NewGuid(),
                OrgId = orgAId,
                OwnerPersonId = alice,
                Name = "Alice Dev Box",
                Host = "dev.example.com",
                Port = 2222,
                Username = "alice",
                RootPath = "/home/alice/repo",
                SecretBlobId = Guid.NewGuid(),
                PublicKeyLine = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIAbCdEf alice@dev",
                PinnedHostKeyType = "ssh-ed25519",
                PinnedHostKeyBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef")),
                PinnedHostKeyFingerprint = "SHA256:aliceHostFingerprint",
                CreatedAt = now,
                UpdatedAt = now,
            };
            var sshBlob = sshStore.SealKey(sshTarget, $"-----BEGIN OPENSSH PRIVATE KEY-----\n{secretSshKeyMarker}\n-----END OPENSSH PRIVATE KEY-----", now);
            await using var sshSession = f.Host.DocumentStore().LightweightSession();
            sshSession.Store(sshTarget);
            sshSession.Store(sshBlob);
            await sshSession.SaveChangesAsync();
        }

        var alicePersonalBoardId = Guid.NewGuid();
        var alicePersonalCardId = Guid.NewGuid();
        var sharedBoardId = Guid.NewGuid();
        var sharedCardId = Guid.NewGuid();
        var bobPersonalBoardId = Guid.NewGuid();
        var aliceColId = Guid.NewGuid();
        var bobColId = Guid.NewGuid();
        var aliceDeviceId = Guid.NewGuid();
        var aliceRevokedDeviceId = Guid.NewGuid();
        var a2aSecretBlobId = Guid.NewGuid();

        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            // Enrich Alice's profile.
            var aliceDoc = (await session.LoadAsync<Person>(alice))!;
            aliceDoc.Email = "alice@example.com";
            aliceDoc.EmailVerifiedAt = now;
            aliceDoc.EmailDigestEnabled = true;
            aliceDoc.TimeZone = "America/Chicago";
            aliceDoc.Location = "Chicago, IL";
            aliceDoc.Units = UnitPreference.Metric;
            aliceDoc.About = "Staff platform engineer";
            session.Store(aliceDoc);

            // Attach an extra file to Alice's private skill current version.
            var aliceSkillVer = (await session.LoadAsync<SkillVersion>(aliceSkill.CurrentVersion))!;
            aliceSkillVer.Files.Add(new SkillFile("references/guide.md", "# Deploy Guide\nCheck green CI."));
            session.Store(aliceSkillVer);

            // Org B (Carol).
            session.Store(new Organization { Id = orgBId, Name = "Org B" });
            session.Store(new Person { Id = carol, OrgId = orgBId, DisplayName = carolMarker, Email = "carol@orgb.example", Role = OrgRole.Admin });
            session.Store(new Room { Id = carolRoomId, OrgId = orgBId, Kind = RoomKind.Private, Name = "Carol Room", People = [carol], Agents = ["jules"] });
            session.Store(new ConversationThread { Id = carolThreadId, OrgId = orgBId, RoomId = carolRoomId, Title = carolMarker, StartedAt = now });
            session.Store(new Memory { Id = Guid.NewGuid(), OrgId = orgBId, Scope = Scope.Person(new PersonId(carol)).ToString(), Text = carolMarker, SavedBy = carol, Agent = "jules", At = now });

            // Planted PersonalApiKey for Alice (never exported).
            session.Store(new PersonalApiKey
            {
                Id = Guid.NewGuid(),
                OrgId = orgAId,
                PersonId = alice,
                Name = "Alice CLI Key",
                KeyPrefix = "msk_secr",
                KeyHash = ApiKeyCrypto.Hash(secretApiKeyRaw),
                Scopes = [ApiKeyScopes.Chat],
                CreatedAt = now,
            });

            // Chat attachments (Alice private, Alice shared, Bob shared) & ChatArtifacts in shared thread.
            session.Store(new ChatAttachment
            {
                Id = alicePrivateAttId,
                ThreadId = alicePrivateThread,
                RoomId = alicePrivateRoom,
                OrgId = orgAId,
                UploadedBy = alice,
                MessageId = alicePrivateMsgId,
                FileName = "private-diagram.txt",
                FileExtension = "txt",
                MediaType = "text/plain",
                Kind = AttachmentKind.File,
                Size = 30,
                Sha256 = "sha-priv",
                Scope = aliceScope,
                CreatedAt = now,
            });
            session.Store(new ChatAttachment
            {
                Id = aliceSharedAttId,
                ThreadId = sharedThreadId,
                RoomId = sharedRoomId,
                OrgId = orgAId,
                UploadedBy = alice,
                MessageId = aliceSharedMsgId,
                FileName = "alice-shared-spec.txt",
                FileExtension = "txt",
                MediaType = "text/plain",
                Kind = AttachmentKind.File,
                Size = 29,
                Sha256 = "sha-alice-shared",
                Scope = Scope.Room(new RoomId(sharedRoomId)).ToString(),
                CreatedAt = now,
            });
            session.Store(new ChatAttachment
            {
                Id = bobSharedAttId,
                ThreadId = sharedThreadId,
                RoomId = sharedRoomId,
                OrgId = orgAId,
                UploadedBy = bob,
                MessageId = bobSharedMsgId,
                FileName = "bob-shared-file.txt",
                FileExtension = "txt",
                MediaType = "text/plain",
                Kind = AttachmentKind.File,
                Size = 29,
                Sha256 = "sha-bob-shared",
                Scope = Scope.Room(new RoomId(sharedRoomId)).ToString(),
                CreatedAt = now,
            });
            session.Store(new ChatArtifact
            {
                Id = aliceOffRecordArtId,
                ThreadId = alicePrivateThread,
                TurnId = offRecordTurnId,
                Seq = 9,
                Title = "off-record-artifact",
                FileExtension = "txt",
                MediaType = "text/plain",
                Size = 35,
                Display = "text",
                Scope = aliceScope,
                At = now,
            });
            session.Store(new TurnRecord
            {
                Id = offRecordTurnId,
                ThreadId = alicePrivateThread,
                Agent = "jules",
                TriggerMessageId = offRecordTriggerMsgId,
            });
            session.Store(new ChatArtifact
            {
                Id = aliceSharedPersonalArtId,
                ThreadId = sharedThreadId,
                TurnId = Guid.NewGuid(),
                Seq = 10,
                Title = "alice-private-in-shared",
                FileExtension = "txt",
                MediaType = "text/plain",
                Size = 38,
                Display = "text",
                Scope = aliceScope,
                At = now,
            });
            session.Store(new ChatArtifact
            {
                Id = bobSharedRoomArtId,
                ThreadId = sharedThreadId,
                TurnId = Guid.NewGuid(),
                Seq = 11,
                Title = "bob-room-artifact",
                FileExtension = "txt",
                MediaType = "text/plain",
                Size = 30,
                Display = "text",
                Scope = Scope.Room(new RoomId(sharedRoomId)).ToString(),
                At = now,
            });

            // Memories & LearnedMemories (including shared-room learned memories about Alice vs Bob).
            var sharedRoomScope = Scope.Room(new RoomId(sharedRoomId)).ToString();
            session.Store(new Memory { Id = Guid.NewGuid(), OrgId = orgAId, Scope = aliceScope, Text = "Alice drinks green tea", SavedBy = alice, Agent = "jules", AllAgents = true, At = now, ThreadId = alicePrivateThread });
            session.Store(new Memory { Id = Guid.NewGuid(), OrgId = orgAId, Scope = bobScope, Text = bobPersonalMemoryMarker, SavedBy = bob, Agent = "jules", At = now, ThreadId = bobPrivateThread });
            session.Store(new LearnedMemory { Id = Guid.NewGuid(), OrgId = orgAId, Agent = "jules", Home = aliceScope, ThreadId = alicePrivateThread, Text = "Alice prefers concise PR reviews", Sources = [alicePrivateMsgId], About = alice, At = now });
            session.Store(new LearnedMemory { Id = Guid.NewGuid(), OrgId = orgAId, Agent = "jules", Home = sharedRoomScope, ThreadId = sharedThreadId, Text = aliceSharedRoomLearnedAboutAlice, Sources = [aliceSharedMsgId], About = alice, At = now });
            session.Store(new LearnedMemory { Id = Guid.NewGuid(), OrgId = orgAId, Agent = "jules", Home = sharedRoomScope, ThreadId = sharedThreadId, Text = bobSharedRoomLearnedMarker, Sources = [bobSharedMsgId], About = bob, At = now });
            session.Store(new LearnedMemory { Id = Guid.NewGuid(), OrgId = orgAId, Agent = "jules", Home = bobScope, ThreadId = bobPrivateThread, Text = "Bob private learned memory", Sources = [Guid.NewGuid()], About = bob, At = now });

            // Jobs.
            session.Store(new Job
            {
                Id = Guid.NewGuid(),
                OrgId = orgAId,
                Owner = alice,
                Agent = "jules",
                Name = "Alice Morning Brief",
                Schedule = new JobSchedule("0 8 * * 1-5", null),
                TimeZone = "America/Chicago",
                Instruction = "Summarize unread alerts",
                Secrets = ["prod_api_key"],
            });
            session.Store(new Job
            {
                Id = Guid.NewGuid(),
                OrgId = orgAId,
                Owner = bob,
                Agent = "jules",
                Name = "Bob Secret Job",
                Schedule = new JobSchedule("0 9 * * *", null),
                TimeZone = "UTC",
                Instruction = "Bob job instruction",
            });

            // Personal App + State + File (Alice), Bob's Personal App, Org-wide App.
            session.Store(new MeshsteadApp
            {
                Id = aliceAppId,
                OrgId = orgAId,
                Slug = "alice-tracker",
                Name = "Alice Tracker",
                Description = "Personal habit tracker",
                ScopeKind = AppScopeKind.Personal,
                OwnerPersonId = alice,
                CurrentVersion = 2,
                CurrentArtifactId = aliceAppBundleId,
                BundleBytes = 49,
                CreatedAt = now,
                UpdatedAt = now,
            });
            session.Store(new AppStateDocument
            {
                Id = Guid.NewGuid(),
                OrgId = orgAId,
                AppId = aliceAppId,
                Key = "streak",
                ValueJson = "{\"days\":14}",
                UpdatedBy = alice,
                UpdatedAt = now,
            });
            session.Store(new AppFileDocument
            {
                Id = Guid.NewGuid(),
                OrgId = orgAId,
                AppId = aliceAppId,
                ArtifactId = aliceAppFileArtifactId,
                FileName = "habits.csv",
                ContentType = "text/csv",
                SizeBytes = 14,
                Sha256 = "sha-habits",
                UploadedBy = alice,
                CreatedAt = now,
            });
            session.Store(new MeshsteadApp
            {
                Id = bobAppId,
                OrgId = orgAId,
                Slug = bobAppMarker,
                Name = "Bob Private App",
                ScopeKind = AppScopeKind.Personal,
                OwnerPersonId = bob,
                CurrentVersion = 1,
                CurrentArtifactId = bobAppBundleId,
                CreatedAt = now,
                UpdatedAt = now,
            });
            session.Store(new MeshsteadApp
            {
                Id = orgAppId,
                OrgId = orgAId,
                Slug = "org-dashboard",
                Name = orgAppMarker,
                ScopeKind = AppScopeKind.Org,
                OwnerPersonId = alice,
                CurrentVersion = 1,
                CurrentArtifactId = orgAppBundleId,
                CreatedAt = now,
                UpdatedAt = now,
            });

            // Knowledge Collections & Documents (with planted EncryptedAuthToken & traversal-attempt path).
            session.Store(new KnowledgeCollection
            {
                Id = aliceColId,
                OrgId = orgAId,
                Slug = "alice-kb",
                Name = "Alice Personal Notes",
                Description = "My runbooks",
                ScopeKind = KnowledgeScopeKind.Personal,
                OwnerPersonId = alice,
                Source = new KnowledgeSourceConfig
                {
                    Kind = KnowledgeSourceKind.Git,
                    GitRepoUrl = "https://git.example.com/alice/notes.git",
                    GitBranch = "main",
                    EncryptedAuthToken = secretKnowledgeToken,
                    EncryptedWebhookSecret = secretKnowledgeWebhook,
                },
                DocumentCount = 1,
                CreatedBy = alice,
                CreatedAt = now,
                UpdatedAt = now,
            });
            session.Store(new KnowledgeDocument
            {
                Id = Guid.NewGuid(),
                OrgId = orgAId,
                CollectionId = aliceColId,
                Path = "runbooks/deploy.md",
                Title = "Deploy Runbook",
                SourceUrl = $"https://alice:{secretKnowledgeSourceUrlPassword}@docs.example.com/runbooks/deploy",
                Content = "# Deploy Runbook\nVerify checksums before release.",
                ContentHash = "hash1",
                Tags = ["ops"],
                ByteCount = 50,
                UpdatedBy = alice,
                UpdatedAt = now,
            });
            session.Store(new KnowledgeCollection
            {
                Id = bobColId,
                OrgId = orgAId,
                Slug = "bob-kb",
                Name = bobKnowledgeMarker,
                ScopeKind = KnowledgeScopeKind.Personal,
                OwnerPersonId = bob,
                CreatedBy = bob,
                CreatedAt = now,
                UpdatedAt = now,
            });
            session.Store(new KnowledgeDocument
            {
                Id = Guid.NewGuid(),
                OrgId = orgAId,
                CollectionId = bobColId,
                Path = "secret.md",
                Title = "Bob Doc",
                Content = bobKnowledgeMarker,
                ContentHash = "hash2",
                UpdatedBy = bob,
                UpdatedAt = now,
            });

            // Personal & Shared Boards, Cards, Comments.
            session.Store(new WorkBoard
            {
                Id = alicePersonalBoardId,
                OrgId = orgAId,
                Name = "Alice Roadmap",
                NameKey = "alice roadmap",
                LiveNameKey = "alice roadmap",
                Scope = aliceScope,
                CreatedByKind = "Person",
                CreatedById = alice.ToString(),
                CreatedByName = "Alice Admin",
                CreatedAt = now,
                UpdatedAt = now,
            });
            session.Store(new WorkCard
            {
                Id = alicePersonalCardId,
                OrgId = orgAId,
                BoardId = alicePersonalBoardId,
                Number = 1,
                Title = "Ship personal export",
                Description = "Implement D12 cleanly",
                Column = CardColumn.InProgress,
                Priority = CardPriority.High,
                CreatedByKind = "Person",
                CreatedById = alice.ToString(),
                CreatedByName = "Alice Admin",
                CreatedAt = now,
                UpdatedAt = now,
            });
            session.Store(new WorkCardCommentRecord
            {
                Id = Guid.NewGuid(),
                OrgId = orgAId,
                BoardId = alicePersonalBoardId,
                CardId = alicePersonalCardId,
                AuthorKind = "Person",
                AuthorId = alice.ToString(),
                AuthorName = "Alice Admin",
                Body = "Alice personal card note",
                CreatedAt = now,
            });
            session.Store(new WorkBoard
            {
                Id = sharedBoardId,
                OrgId = orgAId,
                Name = "Shared Team Board",
                NameKey = "shared team board",
                LiveNameKey = "shared team board",
                Scope = Scope.Org(new OrgId(orgAId)).ToString(),
                CreatedByKind = "Person",
                CreatedById = alice.ToString(),
                CreatedByName = "Alice Admin",
                CreatedAt = now,
                UpdatedAt = now,
            });
            session.Store(new WorkCard
            {
                Id = sharedCardId,
                OrgId = orgAId,
                BoardId = sharedBoardId,
                Number = 1,
                Title = "Shared Team Card",
                Column = CardColumn.Ready,
                CreatedByKind = "Person",
                CreatedById = bob.ToString(),
                CreatedByName = "Bob Coworker",
                CreatedAt = now,
                UpdatedAt = now,
            });
            session.Store(new WorkCardCommentRecord
            {
                Id = Guid.NewGuid(),
                OrgId = orgAId,
                BoardId = sharedBoardId,
                CardId = sharedCardId,
                AuthorKind = "Person",
                AuthorId = alice.ToString(),
                AuthorName = "Alice Admin",
                Body = "Alice comment on shared team board",
                CreatedAt = now,
            });
            session.Store(new WorkCardCommentRecord
            {
                Id = Guid.NewGuid(),
                OrgId = orgAId,
                BoardId = sharedBoardId,
                CardId = sharedCardId,
                AuthorKind = "Person",
                AuthorId = bob.ToString(),
                AuthorName = "Bob Coworker",
                Body = bobSharedBoardCommentMarker,
                CreatedAt = now,
            });
            session.Store(new WorkBoard
            {
                Id = bobPersonalBoardId,
                OrgId = orgAId,
                Name = bobPersonalBoardMarker,
                NameKey = bobPersonalBoardMarker.ToLowerInvariant(),
                LiveNameKey = bobPersonalBoardMarker.ToLowerInvariant(),
                Scope = bobScope,
                CreatedByKind = "Person",
                CreatedById = bob.ToString(),
                CreatedByName = "Bob Coworker",
                CreatedAt = now,
                UpdatedAt = now,
            });

            // Devices (Alice active personal, Alice revoked personal, Org LanBridge, Bob personal).
            session.Store(new UserDevice
            {
                Id = aliceDeviceId,
                OrgId = orgAId,
                PersonId = alice,
                Kind = NodeDeviceKind.Personal,
                Name = "Alice MacBook Pro",
                Os = "darwin",
                Arch = "arm64",
                ClientVersion = "1.2.3",
                TokenHash = secretDeviceTokenHash,
                TokenPrefix = secretDeviceTokenPrefix,
                CreatedAt = now.AddDays(-5),
                LastSeenAt = now,
            });
            session.Store(new UserDevice
            {
                Id = aliceRevokedDeviceId,
                OrgId = orgAId,
                PersonId = alice,
                Kind = NodeDeviceKind.Personal,
                Name = "Alice Old Laptop",
                Os = "linux",
                Arch = "x64",
                TokenHash = secretDeviceTokenHash + "-old",
                TokenPrefix = secretDeviceTokenPrefix,
                CreatedAt = now.AddDays(-30),
                RevokedAt = now.AddDays(-2),
            });
            session.Store(new UserDevice
            {
                Id = Guid.NewGuid(),
                OrgId = orgAId,
                PersonId = alice,
                Kind = NodeDeviceKind.LanBridge,
                Name = orgBridgeMarker,
                TokenHash = "bridge-hash",
                CreatedAt = now,
            });
            session.Store(new UserDevice
            {
                Id = Guid.NewGuid(),
                OrgId = orgAId,
                PersonId = bob,
                Kind = NodeDeviceKind.Personal,
                Name = bobDeviceMarker,
                TokenHash = "bob-hash",
                CreatedAt = now,
            });

            // Linked channel account.
            session.Store(new ChannelAccount
            {
                Id = Guid.NewGuid(),
                OrgId = orgAId,
                PersonId = alice,
                ChannelId = "telegram",
                ExternalUserId = "tg-alice-42",
                ExternalSpaceId = "tg-chat-42",
                ExternalDisplay = "@alice_tg",
                LinkedAt = now,
            });

            // Notification preferences.
            session.Store(new RoomNotificationPref
            {
                Id = RoomNotificationPref.IdFor(alice, sharedRoomId),
                PersonId = alice,
                RoomId = sharedRoomId,
                Level = NotificationLevel.MentionsOnly,
            });
            session.Store(new ThreadNotificationPref
            {
                Id = ThreadNotificationPref.IdFor(alice, sharedThreadId),
                PersonId = alice,
                ThreadId = sharedThreadId,
                RoomId = sharedRoomId,
                Level = NotificationLevel.Muted,
                MutedUntil = now.AddHours(4),
            });

            // Standing approval rule.
            var ruleId = StandingApprovals.IdFor(alice, "web_fetch", aliceScope, "composed-urls:host:docs.example.com");
            session.Store(new StandingApprovalRule
            {
                Id = ruleId,
                Handle = Guid.NewGuid(),
                OrgId = orgAId,
                Owner = alice,
                Tool = "web_fetch",
                Target = aliceScope,
                Key = "composed-urls:host:docs.example.com",
                Label = "Allow docs.example.com",
                CreatedAt = now,
            });

            // Workspace bindings (Alice personal + shared-room binding stamped with Alice as owner — shared MUST be excluded).
            session.Store(new WorkspaceBinding
            {
                Id = Guid.NewGuid(),
                OrgId = orgAId,
                WorkspaceKey = WorkspaceKey.ForPerson(alice, "jules"),
                TargetKind = WorkspaceTargetKind.NodeWorktree,
                OwnerPersonId = alice,
                RoomId = null,
                DeviceId = aliceDeviceId,
                RootAlias = "meshstead-repo",
                WorktreeBranch = "main",
                CreatedAt = now,
                UpdatedAt = now,
            });
            session.Store(new WorkspaceBinding
            {
                Id = Guid.NewGuid(),
                OrgId = orgAId,
                WorkspaceKey = WorkspaceKey.ForRoom(sharedRoomId),
                TargetKind = WorkspaceTargetKind.NodeWorktree,
                OwnerPersonId = alice,
                RoomId = sharedRoomId,
                DeviceId = Guid.NewGuid(),
                RootAlias = sharedBindingMarker,
                CreatedAt = now,
                UpdatedAt = now,
            });

            // Personal ExternalAcp agent for Alice + org ExternalA2a agent with secret blob (excluded).
            session.Store(new AgentDefinition
            {
                Id = "alice-claude-code",
                OrgId = orgAId,
                DisplayName = "Alice Local Claude",
                Soul = "Help with local workspace tasks.",
                Runtime = AgentRuntimeKind.ExternalAcp,
                OwnerPersonId = alice,
                External = new ExternalAgentConfig(aliceDeviceId, "Alice MacBook Pro", "claude-code", "claude"),
            });
            session.Store(new AgentDefinition
            {
                Id = "org-a2a-peer",
                OrgId = orgAId,
                DisplayName = "Org A2A Peer",
                Runtime = AgentRuntimeKind.ExternalA2a,
                OwnerPersonId = null,
                A2a = new A2aAgentConfig(
                    "https://a2a.example.com",
                    "https://a2a.example.com/rpc",
                    "https://a2a.example.com/.well-known/agent.json",
                    false,
                    false,
                    [],
                    a2aSecretBlobId,
                    "bearer",
                    "Authorization",
                    "Org A2A Peer",
                    null,
                    "1.0",
                    true,
                    [],
                    now),
            });
            session.Store(new SecretBlob
            {
                Id = a2aSecretBlobId,
                OrgId = orgAId,
                Owner = alice,
                CreatedAt = now,
                WrapNonce = [1, 2, 3],
                WrappedDek = [4, 5, 6],
                PayloadNonce = [7, 8, 9],
                Payload = Encoding.UTF8.GetBytes(secretA2aToken),
            });

            await session.SaveChangesAsync();
        }

        // Execute GET /api/me/data-export as Alice.
        var (status, contentType, cacheControl, noSniff, disposition, zipBytes) = await GetExportAsync(alice);

        status.ShouldBe(200);
        contentType.ShouldBe("application/zip");
        cacheControl.ShouldBe("private, no-store");
        noSniff.ShouldBe("nosniff");
        disposition.ShouldStartWith("attachment");
        disposition.ShouldContain("meshstead-my-data-");
        disposition.ShouldContain(".zip");

        var entries = ReadZipEntries(zipBytes);

        // Core metadata & profile.
        entries.ShouldContainKey("manifest.json");
        entries.ShouldContainKey("README.txt");
        var readmeText = Text(entries["README.txt"]);
        readmeText.ShouldContain("app-dbs/<appId>/data.db");
        readmeText.ShouldContain("already left");
        entries.ShouldContainKey("profile.json");
        var manifest = JsonDocument.Parse(entries["manifest.json"]).RootElement;
        manifest.GetProperty("formatVersion").GetInt32().ShouldBe(1);
        manifest.GetProperty("personId").GetGuid().ShouldBe(alice);
        manifest.GetProperty("orgId").GetGuid().ShouldBe(orgAId);

        var profileText = Text(entries["profile.json"]);
        profileText.ShouldContain("Alice Admin");
        profileText.ShouldContain("alice@example.com");
        profileText.ShouldContain("Chicago, IL");
        profileText.ShouldContain("Staff platform engineer");

        // Private & direct transcripts + attachments + artifacts.
        var privateTranscriptKey = entries.Keys.Single(k => k.StartsWith("chats/private/", StringComparison.Ordinal) && k.EndsWith("transcript.md", StringComparison.Ordinal));
        Text(entries[privateTranscriptKey]).ShouldContain("Alice private message visible");
        entries.Keys.ShouldContain(k => k.StartsWith("chats/private/", StringComparison.Ordinal) && k.EndsWith("alice-notes.txt", StringComparison.Ordinal));
        entries.Keys.ShouldContain(k => k.StartsWith("chats/private/", StringComparison.Ordinal) && k.Contains("/attachments/", StringComparison.Ordinal) && k.EndsWith("private-diagram.txt", StringComparison.Ordinal));

        var directTranscriptKey = entries.Keys.Single(k => k.StartsWith("chats/direct/", StringComparison.Ordinal) && k.EndsWith("transcript.md", StringComparison.Ordinal));
        Text(entries[directTranscriptKey]).ShouldContain("Direct chat hello from Alice");
        Text(entries[directTranscriptKey]).ShouldContain("Direct chat reply from Bob");

        // Shared room: ONLY Alice's authored message + attachment + personal-scope artifact.
        entries.ShouldContainKey("chats/shared-my-messages.json");
        var sharedMsgsText = Text(entries["chats/shared-my-messages.json"]);
        sharedMsgsText.ShouldContain("Alice authored shared room message");
        entries.Keys.ShouldContain(k => k.StartsWith("chats/shared-my-attachments/", StringComparison.Ordinal) && k.EndsWith("alice-shared-spec.txt", StringComparison.Ordinal));
        entries.ShouldContainKey("chats/shared-my-artifacts.json");
        entries.Keys.ShouldContain(k => k.StartsWith("chats/shared-my-artifacts/", StringComparison.Ordinal) && k.EndsWith("alice-private-in-shared.txt", StringComparison.Ordinal));

        // Memories & learned memories (personal home + shared-room About=Alice included; About=Bob excluded).
        Text(entries["memories/memories.json"]).ShouldContain("Alice drinks green tea");
        var learnedText = Text(entries["memories/learned-memories.json"]);
        learnedText.ShouldContain("Alice prefers concise PR reviews");
        learnedText.ShouldContain(aliceSharedRoomLearnedAboutAlice);

        // Personal lists (JSON + Markdown).
        Text(entries["lists/lists.json"]).ShouldContain("Alice Groceries");
        entries.ShouldContainKey("lists/Alice Groceries.md");
        Text(entries["lists/Alice Groceries.md"]).ShouldContain("oat milk");

        // Private skills (JSON + SKILL.md + extra file).
        Text(entries["skills/skills.json"]).ShouldContain("alice-deploy-checklist");
        entries.ShouldContainKey("skills/alice-deploy-checklist/SKILL.md");
        entries.ShouldContainKey("skills/alice-deploy-checklist/references/guide.md");
        Text(entries["skills/alice-deploy-checklist/references/guide.md"]).ShouldContain("Check green CI.");

        // Jobs.
        Text(entries["jobs/jobs.json"]).ShouldContain("Alice Morning Brief");

        // Personal app + index.html + state.json + file.
        Text(entries["apps/apps.json"]).ShouldContain("alice-tracker");
        entries.ShouldContainKey("apps/alice-tracker/index.html");
        Text(entries["apps/alice-tracker/index.html"]).ShouldContain("Alice Personal App HTML");
        Text(entries["apps/alice-tracker/state.json"]).ShouldContain("streak");
        entries.ShouldContainKey("apps/alice-tracker/files/habits.csv");

        // Personal knowledge collection + documents.json + document text (SourceUrl userinfo scrubbed).
        Text(entries["knowledge/collections.json"]).ShouldContain("alice-kb");
        var kbDocsJson = Text(entries["knowledge/alice-kb/documents.json"]);
        kbDocsJson.ShouldContain("Deploy Runbook");
        kbDocsJson.ShouldContain("https://docs.example.com/runbooks/deploy");
        entries.ShouldContainKey("knowledge/alice-kb/documents/runbooks/deploy.md");
        Text(entries["knowledge/alice-kb/documents/runbooks/deploy.md"]).ShouldContain("Verify checksums before release.");

        // Boards: personal board + cards + comments AND Alice's shared board comment.
        var personalBoardsText = Text(entries["boards/personal-boards.json"]);
        personalBoardsText.ShouldContain("Alice Roadmap");
        personalBoardsText.ShouldContain("Ship personal export");
        personalBoardsText.ShouldContain("Alice personal card note");
        Text(entries["boards/my-shared-board-comments.json"]).ShouldContain("Alice comment on shared team board");

        // Devices (active + revoked personal only), channels, mail/cal metadata, SSH target metadata, bindings, personal agent, standing approvals, prefs, rooms.
        var devicesText = Text(entries["devices/personal-devices.json"]);
        devicesText.ShouldContain("Alice MacBook Pro");
        devicesText.ShouldContain("Alice Old Laptop");
        Text(entries["channels/linked-accounts.json"]).ShouldContain("@alice_tg");
        Text(entries["integrations/mail-calendar-accounts.json"]).ShouldContain("work-mail");
        Text(entries["workspaces/ssh-targets.json"]).ShouldContain("Alice Dev Box");
        Text(entries["workspaces/bindings.json"]).ShouldContain("meshstead-repo");
        Text(entries["agents/personal-agents.json"]).ShouldContain("Alice Local Claude");
        Text(entries["approvals/standing-approvals.json"]).ShouldContain("Allow docs.example.com");
        Text(entries["preferences/room-notifications.json"]).ShouldContain("MentionsOnly");
        Text(entries["preferences/thread-notifications.json"]).ShouldContain("Muted");
        Text(entries["rooms/rooms.json"]).ShouldContain("Engineering Room");

        // 100% ABSENCE check across EVERY zip entry name, decoded text, AND raw archive bytes.
        var fullSurface = new StringBuilder();
        foreach (var (name, bytes) in entries)
        {
            fullSurface.AppendLine(name);
            fullSurface.AppendLine(Text(bytes));
        }
        fullSurface.AppendLine(Encoding.Latin1.GetString(zipBytes));
        var everything = fullSurface.ToString();

        string[] forbidden =
        [
            // Other users & orgs.
            carolMarker,
            "carol@orgb.example",
            bobPrivateMarker,
            bobSharedMarker,
            bobSharedAttachmentMarker,
            bobSharedArtifactMarker,
            bobPersonalMemoryMarker,
            bobPersonalBoardMarker,
            bobSharedBoardCommentMarker,
            bobDeviceMarker,
            bobSkillMarker,
            bobAppMarker,
            bobKnowledgeMarker,
            "Bob Private List",
            "Bob Secret Job",
            "Bob private learned memory",
            bobSharedRoomLearnedMarker,
            // Org-wide resources not owned personally.
            orgBridgeMarker,
            orgAppMarker,
            sharedBindingMarker,
            "Org A2A Peer",
            // Off-the-record messages & artifacts.
            aliceOffRecordPrivateMarker,
            aliceOffRecordDirectMarker,
            aliceOffRecordSharedMarker,
            aliceOffRecordArtifactMarker,
            "off-record-artifact",
            // Planted secrets.
            secretMailCalPassword,
            secretMailCalRefresh,
            secretConnectionToken,
            secretVaultValue,
            secretApiKeyRaw,
            secretMcpOAuth,
            secretSshKeyMarker,
            secretKnowledgeToken,
            secretKnowledgeWebhook,
            secretKnowledgeSourceUrlPassword,
            secretDeviceTokenHash,
            secretDeviceTokenPrefix,
            secretA2aToken,
        ];

        foreach (var needle in forbidden)
            everything.ShouldNotContain(needle, Case.Insensitive, $"Export must never contain '{needle}'.");
    }

    [Fact]
    public async Task anonymous_disabled_and_erased_callers_are_refused()
    {
        var setup = await f.SetupOrgAsync("Admin");
        var admin = setup.PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;

        // Anonymous -> 401.
        var anon = await GetExportAsync(personId: null);
        anon.Status.ShouldBe(401);

        // Defense-in-depth Validate rejects DisabledAt and ErasedAt directly.
        var disabledProblem = DownloadMyDataEndpoint.Validate(new Person
        {
            Id = member,
            OrgId = await f.OrgOfAsync(admin),
            DisabledAt = DateTimeOffset.UtcNow,
        });
        disabledProblem.Status.ShouldBe(403);

        var erasedProblem = DownloadMyDataEndpoint.Validate(new Person
        {
            Id = member,
            OrgId = await f.OrgOfAsync(admin),
            ErasedAt = DateTimeOffset.UtcNow,
        });
        erasedProblem.Status.ShouldBe(403);

        // Deactivated person over HTTP is refused before any export runs.
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var m = (await session.LoadAsync<Person>(member))!;
            m.DisabledAt = DateTimeOffset.UtcNow;
            session.Store(m);
            await session.SaveChangesAsync();
        }
        var disabledHttp = await GetExportAsync(member);
        disabledHttp.Status.ShouldBeOneOf(401, 403);
    }

    [Fact]
    public async Task data_export_is_rate_limited_to_five_requests_per_minute_per_person()
    {
        var setup = await f.SetupOrgAsync("RateLimit Admin");
        var freshUser = (await f.AddPersonAsync(setup.PersonId, "RateLimit Member")).PersonId;

        for (var i = 0; i < 5; i++)
        {
            var res = await GetExportAsync(freshUser);
            res.Status.ShouldBe(200, $"Expected request #{i + 1} to succeed.");
        }

        var sixth = await GetExportAsync(freshUser);
        sixth.Status.ShouldBe(429);
    }

    [Fact]
    public async Task chat_organization_export_includes_live_and_archived_accessible_and_excludes_stale_or_foreign()
    {
        var alice = (await f.SetupOrgAsync("Alice Export")).PersonId;
        var bob = (await f.AddPersonAsync(alice, "Bob Export")).PersonId;
        var orgId = await f.OrgOfAsync(alice);
        await f.CreateAgentAsync(alice);

        var activeRoom = await f.CreateSharedRoomAsync(alice, "Active Room", [bob], ["jules"]);
        var activeThread = await f.StartThreadAsync(alice, activeRoom, "Open thread");
        var archivedRoom = await f.CreateSharedRoomAsync(alice, "Archived Room", [bob], ["jules"]);
        var archivedThread = await f.StartThreadAsync(alice, archivedRoom, "Open in archived");
        var leftRoom = await f.CreateSharedRoomAsync(bob, "Left Room", [], ["jules"]);
        var closedThread = await f.StartThreadAsync(alice, activeRoom, "Closed thread");

        var now = DateTimeOffset.UtcNow;
        var aliceFolderId = Guid.NewGuid();
        var bobFolderId = Guid.NewGuid();
        var deletedRoomId = Guid.NewGuid();
        var danglingFolderId = Guid.NewGuid();

        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var archived = (await session.LoadAsync<Room>(archivedRoom))!;
            archived.ArchivedAt = now;
            session.Store(archived);

            var closed = (await session.LoadAsync<ConversationThread>(closedThread))!;
            closed.ClosedAt = now;
            session.Store(closed);

            session.Store(new PersonChatOrganization
            {
                Id = alice,
                PersonId = alice,
                OrgId = orgId,
                Folders = [new PersonRoomFolder { Id = aliceFolderId, Name = "Work", CreatedAt = now }],
                PinnedRooms = new Dictionary<Guid, DateTimeOffset>
                {
                    [activeRoom] = now.AddMinutes(-5),
                    [archivedRoom] = now.AddMinutes(-4),
                    [leftRoom] = now.AddMinutes(-3),
                    [deletedRoomId] = now.AddMinutes(-2),
                },
                PinnedThreads = new Dictionary<Guid, DateTimeOffset>
                {
                    [activeThread] = now.AddMinutes(-5),
                    [archivedThread] = now.AddMinutes(-4),
                    [closedThread] = now.AddMinutes(-3),
                },
                RoomFolders = new Dictionary<Guid, Guid>
                {
                    [activeRoom] = aliceFolderId,
                    [archivedRoom] = aliceFolderId,
                    [leftRoom] = aliceFolderId,
                    [deletedRoomId] = aliceFolderId,
                },
                UpdatedAt = now,
            });
            session.Store(new PersonChatOrganization
            {
                Id = bob,
                PersonId = bob,
                OrgId = orgId,
                Folders = [new PersonRoomFolder { Id = bobFolderId, Name = "Bob Secret Folder", CreatedAt = now }],
                UpdatedAt = now,
            });
            await session.SaveChangesAsync();
        }

        // Also seed a dangling folder reference in RoomFolders on a second room to ensure export drops it.
        var extraRoom = await f.CreateSharedRoomAsync(alice, "Extra Room", [bob], ["jules"]);
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var aliceOrg = (await session.LoadAsync<PersonChatOrganization>(alice))!;
            aliceOrg.RoomFolders[extraRoom] = danglingFolderId;
            session.Store(aliceOrg);
            await session.SaveChangesAsync();
        }

        var export = await GetExportAsync(alice);
        export.Status.ShouldBe(200);
        var entries = ReadZipEntries(export.Body);
        var chatOrgJson = Text(entries["preferences/chat-organization.json"]);
        using var doc = JsonDocument.Parse(chatOrgJson);
        var root = doc.RootElement;

        root.GetProperty("folders").EnumerateArray().Select(f => f.GetProperty("name").GetString())
            .ShouldBe(["Work"]);
        root.GetProperty("pinnedRooms").EnumerateArray().Select(r => r.GetProperty("roomId").GetGuid())
            .ShouldBe([activeRoom, archivedRoom]);
        root.GetProperty("pinnedThreads").EnumerateArray().Select(t => t.GetProperty("threadId").GetGuid())
            .ShouldBe([activeThread, archivedThread]);
        root.GetProperty("roomFolders").EnumerateArray().Select(rf => rf.GetProperty("roomId").GetGuid())
            .ShouldBe([activeRoom, archivedRoom], ignoreOrder: true);
        chatOrgJson.ShouldNotContain("Bob Secret Folder");
    }

    [Fact]
    public async Task concurrent_export_for_same_person_is_refused_with_429_and_missing_files_produce_notice()
    {
        var setup = await f.SetupOrgAsync("Concurrency Admin");
        var person = (await f.AddPersonAsync(setup.PersonId, "Concurrency Member")).PersonId;
        var orgId = await f.OrgOfAsync(person);

        // Simulate an in-flight export for this person: a second concurrent request gets 429 immediately.
        PersonalDataExport.TryBeginExport(person).ShouldBeTrue();
        try
        {
            var blocked = await GetExportAsync(person);
            blocked.Status.ShouldBe(429);
            Text(blocked.Body).ShouldContain(PersonalDataExport.ExportInProgressTitle);
        }
        finally
        {
            PersonalDataExport.EndExport(person);
        }

        // Seed a personal app referencing a missing artifact blob to verify MISSING-FILES.txt is written cleanly.
        var missingAppId = Guid.NewGuid();
        var missingArtifactId = ArtifactIds.New();
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Store(new MeshsteadApp
            {
                Id = missingAppId,
                OrgId = orgId,
                Slug = "missing-blob-app",
                Name = "Missing Blob App",
                ScopeKind = AppScopeKind.Personal,
                OwnerPersonId = person,
                CurrentVersion = 1,
                CurrentArtifactId = missingArtifactId,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            await session.SaveChangesAsync();
        }

        var ok = await GetExportAsync(person);
        ok.Status.ShouldBe(200);
        var entries = ReadZipEntries(ok.Body);
        entries.ShouldContainKey(PersonalDataExport.MissingFilesEntry);
        Text(entries[PersonalDataExport.MissingFilesEntry]).ShouldContain("apps/missing-blob-app/index.html");
    }
}
