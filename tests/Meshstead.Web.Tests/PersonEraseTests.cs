using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Meshstead.Agent.Boards;
using Meshstead.ApiKeys;
using Meshstead.Apps;
using Meshstead.Artifacts;
using Meshstead.Auth;
using Meshstead.Boards;
using Meshstead.Channels;
using Meshstead.Connections;
using Meshstead.Devices;
using Meshstead.Egress;
using Meshstead.Identity;
using Meshstead.Jobs;
using Meshstead.Knowledge;
using Meshstead.Memories;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Web.Lifecycle;
using Meshstead.Web.Setup;
using Meshstead.Web.Tests.Api;
using Meshstead.WorkspaceBindings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests;

[Collection("meshstead")]
public class PersonEraseTests(MeshsteadFixture f) : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<(int Status, string Body, ITrackedSession Tracked)> EraseAsync(Guid callerId, Guid personId)
    {
        IScenarioResult? result = null;
        var tracked = await f.Host.TrackActivity()
            .Timeout(Wait)
            .DoNotAssertOnExceptionsDetected()
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                result = await f.Host.Scenario(s =>
                {
                    s.AsPerson(callerId);
                    s.Post.Url($"/api/admin/people/{personId}/erase");
                    s.IgnoreStatusCode();
                });
            }));
        return (result!.Context.Response.StatusCode, await result.ReadAsTextAsync(), tracked);
    }

    private async Task DeactivateAsync(Guid adminId, Guid personId)
    {
        await f.Host.TrackActivity()
            .Timeout(Wait)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(adminId);
                    s.Post.Url($"/api/admin/people/{personId}/deactivate");
                    s.StatusCodeShouldBe(204);
                });
            }));
    }

    [Fact]
    public async Task preconditions_enforce_404_missing_and_cross_org_403_non_admin_and_409_self_active_or_no_admin()
    {
        var setup = await f.SetupOrgAsync("Admin");
        var admin = setup.PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;

        // 403 non-admin
        var nonAdminRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Post.Url($"/api/admin/people/{admin}/erase");
            s.IgnoreStatusCode();
        });
        nonAdminRes.Context.Response.StatusCode.ShouldBe(403);

        // 404 missing person
        (await EraseAsync(admin, Guid.NewGuid())).Status.ShouldBe(404);

        // 404 cross-org person (and cross-org existing PersonErasure)
        var crossOrgId = Guid.NewGuid();
        var crossPersonId = Guid.NewGuid();
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Store(new Organization { Id = crossOrgId, Name = "Other Org" });
            session.Store(new Person
            {
                Id = crossPersonId,
                OrgId = crossOrgId,
                DisplayName = "Stranger",
                Role = OrgRole.Member,
                DisabledAt = DateTimeOffset.UtcNow,
            });
            session.Store(new PersonErasure
            {
                Id = crossPersonId,
                OrgId = crossOrgId,
                RequestedBy = Guid.NewGuid(),
                RequestedAt = DateTimeOffset.UtcNow,
            });
            await session.SaveChangesAsync();
        }
        (await EraseAsync(admin, crossPersonId)).Status.ShouldBe(404);

        // 409 self-erase
        var selfErase = await EraseAsync(admin, admin);
        selfErase.Status.ShouldBe(409);
        selfErase.Body.ShouldContain(ErasePersonEndpoint.SelfEraseTitle);

        // 409 active (not yet deactivated) member
        var activeErase = await EraseAsync(admin, member);
        activeErase.Status.ShouldBe(409);
        activeErase.Body.ShouldContain(ErasePersonEndpoint.DeactivateFirstTitle);

        // 409 when no active admin remains in the organization (check via Validate directly since auth middleware blocks disabled callers)
        var noAdminAsk = new PersonEraseAsk(
            member,
            Existing: null,
            ExistingCrossOrg: false,
            Target: new Person
            {
                Id = member,
                OrgId = await f.OrgOfAsync(admin),
                DisplayName = "Member",
                Role = OrgRole.Member,
                DisabledAt = DateTimeOffset.UtcNow,
            },
            ActiveAdmins: 0,
            Counts: PersonEraseCounts.Zero);
        var callerPerson = new Person { Id = admin, OrgId = noAdminAsk.Target!.OrgId, Role = OrgRole.Admin };
        var problem = ErasePersonEndpoint.Validate(noAdminAsk, callerPerson);
        problem.Status.ShouldBe(409);
        problem.Title.ShouldBe(ErasePersonEndpoint.NoActiveAdminTitle);
    }

    [Fact]
    public async Task erase_is_idempotent_202_and_records_single_audit_and_erasure_document()
    {
        var setup = await f.SetupOrgAsync("Admin");
        var admin = setup.PersonId;
        var orgId = await f.OrgOfAsync(admin);
        var member = (await f.AddPersonAsync(admin, "Taylor")).PersonId;

        await DeactivateAsync(admin, member);

        var first = await EraseAsync(admin, member);
        first.Status.ShouldBe(202, first.Body);
        var firstAccepted = JsonSerializer.Deserialize<PersonErasureAccepted>(
            first.Body,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        firstAccepted.PersonId.ShouldBe(member);

        var second = await EraseAsync(admin, member);
        second.Status.ShouldBe(202, second.Body);
        var secondAccepted = JsonSerializer.Deserialize<PersonErasureAccepted>(
            second.Body,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        secondAccepted.PersonId.ShouldBe(member);
        secondAccepted.RequestedAt.ShouldBe(firstAccepted.RequestedAt);
        secondAccepted.CompletedAt.ShouldNotBeNull();

        await using var q = f.Query();
        var erasures = await q.Query<PersonErasure>().Where(e => e.OrgId == orgId && e.Id == member).ToListAsync();
        erasures.Count.ShouldBe(1);
        erasures[0].CompletedAt.ShouldNotBeNull();

        var audits = await q.Query<OrgAudit>()
            .Where(a => a.OrgId == orgId && a.Kind == OrgAuditKind.PersonErased && a.Subject == member)
            .ToListAsync();
        audits.Count.ShouldBe(1);
        audits[0].Actor.ShouldBe(admin);
    }

    [Fact]
    public async Task full_end_to_end_erasure_purges_personal_data_and_identity_passkeys_while_anonymizing_shared_history()
    {
        var setup = await f.SetupOrgAsync("Admin");
        var admin = setup.PersonId;
        var orgId = await f.OrgOfAsync(admin);
        var target = (await f.AddPersonAsync(admin, "Casey Rivera")).PersonId;
        var teammate = (await f.AddPersonAsync(admin, "Alex Teammate")).PersonId;
        var alreadyErasedPeer = (await f.AddPersonAsync(admin, "Old Former")).PersonId;
        var unopenedDmPeer = (await f.AddPersonAsync(admin, "Unopened Peer")).PersonId;

        await f.CreateAgentAsync(admin, id: "jules", displayName: "Jules");
        await f.CreateAgentAsync(admin, id: "coder", displayName: "Coder");

        // Erase alreadyErasedPeer first so the Direct room between target and alreadyErasedPeer has all participants erased.
        var bothErasedDirectRoomRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(target);
            s.Post.Url($"/api/people/{alreadyErasedPeer}/direct-room");
            s.StatusCodeShouldBe(200);
        });
        var bothErasedDirectRoomId = (await bothErasedDirectRoomRes.ReadAsJsonAsync<RoomRef>())!.RoomId;
        var bothErasedDirectThreadId = await f.StartThreadAsync(target, bothErasedDirectRoomId, "Old DM");
        await f.SeedMessageAsync(bothErasedDirectThreadId, target, "Secret DM between two leaving members");

        await DeactivateAsync(admin, alreadyErasedPeer);
        (await EraseAsync(admin, alreadyErasedPeer)).Status.ShouldBe(202);

        // Surviving teammate Direct room with target.
        var survivingDirectRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(target);
            s.Post.Url($"/api/people/{teammate}/direct-room");
            s.StatusCodeShouldBe(200);
        });
        var survivingDirectRoomId = (await survivingDirectRes.ReadAsJsonAsync<RoomRef>())!.RoomId;
        var survivingDirectThreadId = await f.StartThreadAsync(target, survivingDirectRoomId, "Project DM");
        await f.SeedMessageAsync(survivingDirectThreadId, target, "Shared 1:1 message for Alex");

        // 2 Private 1:1 rooms for target with messages, files, memories, and learned memories.
        var privRoom1 = await f.PrivateRoomAsync(target, "jules");
        var privThread1 = await f.StartThreadAsync(target, privRoom1, "Private chat 1");
        var privMsg1 = await f.SeedMessageAsync(privThread1, target, "Private diary entry 1");

        var privRoom2 = await f.PrivateRoomAsync(target, "coder");
        var privThread2 = await f.StartThreadAsync(target, privRoom2, "Private chat 2");
        await f.SeedMessageAsync(privThread2, target, "Private diary entry 2");

        var fileStore = f.Host.Services.GetRequiredService<IArtifactFileStore>();
        var privArtifactId = ArtifactIds.New();
        await using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("private file bytes")))
            await fileStore.WriteAsync(privThread1, privArtifactId, ms, 1024, CancellationToken.None);

        // Shared room owned by target, containing target and teammate.
        var sharedRoomId = await f.CreateSharedRoomAsync(target, "Engineering", [target, teammate], ["jules"]);
        var sharedThreadId = await f.StartThreadAsync(target, sharedRoomId, "Architecture");
        var sharedMsgId = await f.SeedMessageAsync(sharedThreadId, target, "Proposal from Casey in shared room");
        await f.SeedMessageAsync(sharedThreadId, teammate, "Looks good!");

        // Identity login (password + passkey).
        await PasswordLogins.CreateAsync(f, target, "casey.rivera", "correct horse battery staple");
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>();
            var identityUser = (await users.FindByIdAsync(target.ToString())).ShouldNotBeNull();
            (await users.AddOrUpdatePasskeyAsync(identityUser, AuthCallerTests.FakePasskey())).Succeeded.ShouldBeTrue();
        }

        // Seed rich personal + shared Marten documents.
        var now = DateTimeOffset.UtcNow;
        var personScope = Scope.Person(new PersonId(target)).ToString();
        var sharedRoomScope = Scope.Room(new RoomId(sharedRoomId)).ToString();
        var rawApiKey = "msk_testkey_0123456789abcdef0123456789abcdef";
        var apiKeyId = Guid.NewGuid();
        var personalAppId = Guid.NewGuid();
        var sharedAppId = Guid.NewGuid();
        var personalColId = Guid.NewGuid();
        var personalDocId = Guid.NewGuid();
        var personalChunkId = Guid.NewGuid();
        var personalBoardId = Guid.NewGuid();
        var personalCardId = Guid.NewGuid();
        var sharedBoardId = Guid.NewGuid();
        var sharedInProgressCardId = Guid.NewGuid();
        var sharedDoneCardId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var ruleId = StandingApprovals.IdFor(target, "bash", personScope, "npm test");
        var secretBlobId = Guid.NewGuid();
        var userSecretId = Guid.NewGuid();
        var channelAccountId = Guid.NewGuid();
        var personalDeviceId = Guid.NewGuid();
        var lanBridgeDeviceId = Guid.NewGuid();
        var orgGroupId = Guid.NewGuid();
        var aboutLearnedId = Guid.NewGuid();
        var privateLearnedId = Guid.NewGuid();
        var privateNoteId = Guid.NewGuid();
        var providerCallId = Guid.NewGuid();

        var appBundleArtifactId = ArtifactIds.New();
        var sharedAppArtifactId = ArtifactIds.New();
        var personScopedSharedThreadArtifactId = ArtifactIds.New();
        await using (var appStream = new MemoryStream(Encoding.UTF8.GetBytes("<html>personal app</html>")))
            await fileStore.WriteAsync(personalAppId, appBundleArtifactId, appStream, 1024, CancellationToken.None);
        await using (var chatFileStream = new MemoryStream(Encoding.UTF8.GetBytes("private attachment in shared thread")))
            await fileStore.WriteAsync(sharedThreadId, personScopedSharedThreadArtifactId, chatFileStream, 1024, CancellationToken.None);

        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var personDoc = (await session.LoadAsync<Person>(target)).ShouldNotBeNull();
            personDoc.TimeZone = "Europe/London";
            personDoc.Units = UnitPreference.Metric;
            personDoc.Email = "casey@example.com";
            personDoc.EmailVerifiedAt = now;
            personDoc.PendingEmail = "casey-new@example.com";
            personDoc.EmailDigestEnabled = true;
            personDoc.Location = "Portland, OR";
            personDoc.About = "Principal engineer";
            personDoc.HasLogin = true;
            session.Store(personDoc);

            session.Store(new ExternalLoginLink
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                PersonId = target,
                Issuer = "https://idp.example.com",
                Subject = "oidc-sub-casey",
                Email = "casey@example.com",
                DisplayName = "Casey Rivera",
                LinkedAt = now,
            });
            session.Store(new PersonalApiKey
            {
                Id = apiKeyId,
                OrgId = orgId,
                PersonId = target,
                Name = "CLI key",
                KeyPrefix = "msk_test",
                KeyHash = ApiKeyCrypto.Hash(rawApiKey),
                Scopes = [ApiKeyScopes.Chat],
                CreatedAt = now,
            });
            session.Store(new UserSession
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                PersonId = target,
                CreatedAt = now,
                LastSeenAt = now,
                ExpiresAt = now.AddDays(7),
            });

            session.Store(new Memory
            {
                Id = privateNoteId,
                OrgId = orgId,
                Scope = personScope,
                Text = "Casey prefers dark roast coffee",
                SavedBy = target,
                Agent = "jules",
                At = now,
                ThreadId = privThread1,
            });
            session.Store(new LearnedMemory
            {
                Id = privateLearnedId,
                OrgId = orgId,
                Agent = "jules",
                Home = personScope,
                About = target,
                Text = "Private learned fact",
                Sources = [privMsg1],
                ThreadId = privThread1,
                At = now,
            });
            session.Store(new LearnedMemory
            {
                Id = aboutLearnedId,
                OrgId = orgId,
                Agent = "jules",
                Home = sharedRoomScope,
                About = target,
                Text = "People card fact about Casey in shared room",
                Sources = [sharedMsgId],
                ThreadId = sharedThreadId,
                At = now,
            });

            session.Store(new MeshsteadApp
            {
                Id = personalAppId,
                OrgId = orgId,
                Slug = "casey-budget",
                Name = "Casey Budget",
                ScopeKind = AppScopeKind.Personal,
                OwnerPersonId = target,
                CurrentVersion = 1,
                CurrentArtifactId = appBundleArtifactId,
                CreatedAt = now,
                UpdatedAt = now,
            });
            session.Store(new AppStateDocument
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                AppId = personalAppId,
                Key = "prefs",
                ValueJson = "{\"secret\":true}",
                UpdatedBy = target,
                UpdatedAt = now,
            });
            session.Store(new AppFileDocument
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                AppId = personalAppId,
                ArtifactId = appBundleArtifactId,
                FileName = "budget.csv",
                ContentType = "text/csv",
                SizeBytes = 25,
                UploadedBy = target,
                CreatedAt = now,
            });

            session.Store(new MeshsteadApp
            {
                Id = sharedAppId,
                OrgId = orgId,
                Slug = "team-dashboard",
                Name = "Team Dashboard",
                ScopeKind = AppScopeKind.Org,
                OwnerPersonId = target,
                CurrentVersion = 1,
                CurrentArtifactId = sharedAppArtifactId,
                CreatedAt = now,
                UpdatedAt = now,
            });
            session.Store(new ChatArtifact
            {
                Id = personScopedSharedThreadArtifactId,
                ThreadId = sharedThreadId,
                TurnId = Guid.NewGuid(),
                Title = "private-report.txt",
                MediaType = "text/plain",
                Size = 35,
                Display = "text",
                Scope = personScope,
                At = now,
            });

            session.Store(new KnowledgeCollection
            {
                Id = personalColId,
                OrgId = orgId,
                Slug = "casey-notes",
                Name = "Casey Notes",
                ScopeKind = KnowledgeScopeKind.Personal,
                OwnerPersonId = target,
                Source = new KnowledgeSourceConfig { Kind = KnowledgeSourceKind.Git, GitRepoUrl = "https://example.com/repo.git" },
                CreatedBy = target,
                CreatedAt = now,
                UpdatedAt = now,
            });
            session.Store(new KnowledgeDocument
            {
                Id = personalDocId,
                OrgId = orgId,
                CollectionId = personalColId,
                Path = "notes.md",
                Title = "Notes",
                Content = "Private knowledge",
                ContentHash = "abc",
                UpdatedBy = target,
                UpdatedAt = now,
            });
            session.Store(new KnowledgeChunk
            {
                Id = personalChunkId,
                OrgId = orgId,
                CollectionId = personalColId,
                DocumentId = personalDocId,
                DocumentPath = "notes.md",
                DocumentTitle = "Notes",
                ChunkIndex = 0,
                Text = "Private knowledge",
            });

            session.Store(new WorkBoard
            {
                Id = personalBoardId,
                OrgId = orgId,
                Name = "Casey Personal Board",
                NameKey = "casey personal board",
                LiveNameKey = "casey personal board",
                Scope = personScope,
                CreatedByKind = "Person",
                CreatedById = target.ToString(),
                CreatedByName = "Casey Rivera",
                CreatedAt = now,
                UpdatedAt = now,
            });
            session.Store(new WorkCard
            {
                Id = personalCardId,
                OrgId = orgId,
                BoardId = personalBoardId,
                Number = 1,
                Title = "Personal task",
                Column = CardColumn.Ready,
                CreatedByKind = "Person",
                CreatedById = target.ToString(),
                CreatedByName = "Casey Rivera",
                CreatedAt = now,
                UpdatedAt = now,
            });
            session.Store(new CardWorkflowSaga
            {
                Id = personalCardId,
                OrgId = orgId,
                BoardId = personalBoardId,
                TriggerPersonId = target,
                StartedAt = now,
            });

            session.Store(new WorkBoard
            {
                Id = sharedBoardId,
                OrgId = orgId,
                Name = "Team Roadmap",
                NameKey = "team roadmap",
                LiveNameKey = "team roadmap",
                Scope = Scope.Org(new OrgId(orgId)).ToString(),
                CreatedByKind = "Person",
                CreatedById = target.ToString(),
                CreatedByName = "Casey Rivera",
                CreatedAt = now,
                UpdatedAt = now,
            });
            var inProgressCard = new WorkCard
            {
                Id = sharedInProgressCardId,
                OrgId = orgId,
                BoardId = sharedBoardId,
                Number = 1,
                Title = "Active feature",
                Column = CardColumn.InProgress,
                Assignee = new CardAssignee(AssigneeKind.Person, target.ToString(), "Casey Rivera"),
                CreatedByKind = "Person",
                CreatedById = target.ToString(),
                CreatedByName = "Casey Rivera",
                CreatedAt = now,
                UpdatedAt = now,
                Comments =
                [
                    new CardComment
                    {
                        Id = Guid.NewGuid(),
                        AuthorKind = "Person",
                        AuthorId = target.ToString(),
                        AuthorName = "Casey Rivera",
                        Body = "Working on this now",
                        CreatedAt = now,
                    },
                ],
            };
            inProgressCard.RecordAudit("created", CardActor.Person(target, "Casey Rivera"), "Created #1", now);
            session.Store(inProgressCard);

            session.Store(new WorkCard
            {
                Id = sharedDoneCardId,
                OrgId = orgId,
                BoardId = sharedBoardId,
                Number = 2,
                Title = "Shipped feature",
                Column = CardColumn.Done,
                Assignee = new CardAssignee(AssigneeKind.Person, target.ToString(), "Casey Rivera"),
                CreatedByKind = "Person",
                CreatedById = teammate.ToString(),
                CreatedByName = "Alex Teammate",
                CreatedAt = now,
                UpdatedAt = now,
            });

            session.Store(new Job
            {
                Id = jobId,
                OrgId = orgId,
                Owner = target,
                Agent = "jules",
                Name = "Morning brief",
                Instruction = "Summarize calendar",
                State = JobState.On,
                NextRunAt = now.AddHours(1),
            });
            session.Store(new JobInboxState
            {
                Id = target,
                OrgId = orgId,
                UpdatedAt = now,
            });
            session.Store(new PersonChatOrganization
            {
                Id = target,
                PersonId = target,
                OrgId = orgId,
                Folders = [new PersonRoomFolder { Id = Guid.NewGuid(), Name = "Work", CreatedAt = now }],
                PinnedRooms = new Dictionary<Guid, DateTimeOffset> { [sharedRoomId] = now },
                UpdatedAt = now,
            });

            session.Events.StartStream<StandingApprovalRule>(
                ruleId,
                new StandingApprovalCreated(ruleId, orgId, target, "bash", personScope, "npm test", "npm test", privThread1, Guid.NewGuid(), "c1", now, Guid.NewGuid()));

            session.Store(new SecretBlob
            {
                Id = secretBlobId,
                OrgId = orgId,
                Owner = target,
                CreatedAt = now,
            });
            session.Store(new UserSecret
            {
                Id = userSecretId,
                OrgId = orgId,
                Owner = target,
                Name = "MY_TOKEN",
                SecretBlobId = secretBlobId,
                UpdatedAt = now,
            });

            session.Store(new UserDevice
            {
                Id = personalDeviceId,
                OrgId = orgId,
                PersonId = target,
                Kind = NodeDeviceKind.Personal,
                Name = "Casey Laptop",
                TokenHash = "hash-personal-device",
                TokenPrefix = "msn_pers",
                CreatedAt = now,
            });
            session.Store(new UserDevice
            {
                Id = lanBridgeDeviceId,
                OrgId = orgId,
                PersonId = target,
                Kind = NodeDeviceKind.LanBridge,
                Name = "Office LAN Bridge",
                TokenHash = "hash-lan-bridge",
                TokenPrefix = "msn_brid",
                BridgeScope = new LanBridgeScope(),
                CreatedAt = now,
            });

            session.Store(new ChannelAccount
            {
                Id = channelAccountId,
                OrgId = orgId,
                PersonId = target,
                ChannelId = "telegram",
                ExternalUserId = "casey-ext",
                LinkedAt = now,
            });

            session.Store(new OrgGroup
            {
                Id = orgGroupId,
                OrgId = orgId,
                Name = "Platform",
                Slug = "platform",
                Members = [target, teammate],
                Managers = [target],
                ExternalMembers = [target],
                CreatedAt = now,
                UpdatedAt = now,
            });

            session.Store(new ProviderCallRecord
            {
                Id = providerCallId,
                OrgId = orgId,
                ThreadId = sharedThreadId,
                TurnId = Guid.NewGuid(),
                PersonId = target,
                PersonResolved = true,
                Agent = "jules",
                Purpose = "turn",
                Provider = "openai",
                Model = "gpt-4o",
                InputTokens = 10_000,
                OutputTokens = 2_000,
                At = now,
            });

            await session.SaveChangesAsync();
        }

        // Step 1: Deactivate target (Leaving ChannelAccount, personal rooms, memories, apps, boards, Identity user intact until Erase).
        await DeactivateAsync(admin, target);

        // Step 2: Execute permanent ErasePerson workflow and drain all cascaded Wolverine messages.
        var erase = await EraseAsync(admin, target);
        erase.Status.ShouldBe(202, erase.Body);

        // Verify PersonErasure completed and recorded summary counts.
        await using (var q = f.Query())
        {
            var erasure = (await q.LoadAsync<PersonErasure>(target)).ShouldNotBeNull();
            erasure.CompletedAt.ShouldNotBeNull();
            erasure.PrivateRooms.ShouldBe(2);
            erasure.PersonalApps.ShouldBe(1);
            erasure.PersonalKnowledgeCollections.ShouldBe(1);
            erasure.PersonalBoards.ShouldBe(1);
            erasure.Jobs.ShouldBe(1);
            erasure.StandingApprovals.ShouldBe(1);
            erasure.Memories.ShouldBeGreaterThanOrEqualTo(3);
            erasure.ErasedRoomIds.ShouldContain(privRoom1);
            erasure.ErasedRoomIds.ShouldContain(privRoom2);
            erasure.ErasedRoomIds.ShouldContain(bothErasedDirectRoomId);

            // 1. Person tombstone scrubbed of all PII.
            var tombstone = (await q.LoadAsync<Person>(target)).ShouldNotBeNull();
            tombstone.DisplayName.ShouldBe(Person.ErasedDisplayName);
            tombstone.TimeZone.ShouldBe("America/New_York");
            tombstone.Units.ShouldBe(UnitPreference.Auto);
            tombstone.Email.ShouldBeNull();
            tombstone.EmailVerifiedAt.ShouldBeNull();
            tombstone.PendingEmail.ShouldBeNull();
            tombstone.EmailDigestEnabled.ShouldBeFalse();
            tombstone.Location.ShouldBeNull();
            tombstone.About.ShouldBeNull();
            tombstone.HasLogin.ShouldBeFalse();
            tombstone.DisabledAt.ShouldNotBeNull();
            tombstone.ErasedAt.ShouldNotBeNull();
            tombstone.IsErased.ShouldBeTrue();
            tombstone.IsActive.ShouldBeFalse();

            // 2. Private rooms, all-erased Direct room, threads, messages, personal apps/knowledge/boards/memories/jobs/approvals/secrets/devices/channels ALL GONE.
            (await q.LoadAsync<Room>(privRoom1)).ShouldBeNull();
            (await q.LoadAsync<Room>(privRoom2)).ShouldBeNull();
            (await q.LoadAsync<ConversationThread>(privThread1)).ShouldBeNull();
            (await q.LoadAsync<ConversationThread>(privThread2)).ShouldBeNull();
            (await q.Query<MessageRecord>().CountAsync(m => m.ThreadId == privThread1 || m.ThreadId == privThread2)).ShouldBe(0);

            (await q.LoadAsync<Room>(bothErasedDirectRoomId)).ShouldBeNull();
            (await q.LoadAsync<ConversationThread>(bothErasedDirectThreadId)).ShouldBeNull();
            (await q.Query<MessageRecord>().CountAsync(m => m.ThreadId == bothErasedDirectThreadId)).ShouldBe(0);

            (await q.LoadAsync<MeshsteadApp>(personalAppId)).ShouldBeNull();
            (await q.Query<AppStateDocument>().CountAsync(d => d.AppId == personalAppId)).ShouldBe(0);
            (await q.Query<AppFileDocument>().CountAsync(d => d.AppId == personalAppId)).ShouldBe(0);

            (await q.LoadAsync<KnowledgeCollection>(personalColId)).ShouldBeNull();
            (await q.LoadAsync<KnowledgeDocument>(personalDocId)).ShouldBeNull();
            (await q.LoadAsync<KnowledgeChunk>(personalChunkId)).ShouldBeNull();

            (await q.LoadAsync<WorkBoard>(personalBoardId)).ShouldBeNull();
            (await q.LoadAsync<WorkCard>(personalCardId)).ShouldBeNull();
            (await q.LoadAsync<CardWorkflowSaga>(personalCardId)).ShouldBeNull();

            (await q.LoadAsync<Memory>(privateNoteId)).ShouldBeNull();
            (await q.LoadAsync<LearnedMemory>(privateLearnedId)).ShouldBeNull();
            (await q.LoadAsync<LearnedMemory>(aboutLearnedId)).ShouldBeNull();

            (await q.LoadAsync<Job>(jobId)).ShouldBeNull();
            (await q.LoadAsync<JobInboxState>(target)).ShouldBeNull();
            (await q.LoadAsync<PersonChatOrganization>(target)).ShouldBeNull();
            (await q.LoadAsync<StandingApprovalRule>(ruleId)).ShouldBeNull();
            (await q.Events.FetchStreamStateAsync(ruleId)).ShouldBeNull();

            (await q.LoadAsync<UserSecret>(userSecretId)).ShouldBeNull();
            (await q.LoadAsync<SecretBlob>(secretBlobId)).ShouldBeNull();
            (await q.LoadAsync<UserDevice>(personalDeviceId)).ShouldBeNull();
            (await q.LoadAsync<ChannelAccount>(channelAccountId)).ShouldBeNull();
            (await q.LoadAsync<PersonalApiKey>(apiKeyId)).ShouldBeNull();
            (await q.Query<UserSession>().CountAsync(s => s.PersonId == target)).ShouldBe(0);
            (await q.Query<ExternalLoginLink>().CountAsync(l => l.PersonId == target)).ShouldBe(0);

            // Org-wide LanBridge device SURVIVES!
            var lanBridge = (await q.LoadAsync<UserDevice>(lanBridgeDeviceId)).ShouldNotBeNull();
            lanBridge.Kind.ShouldBe(NodeDeviceKind.LanBridge);
            lanBridge.RevokedAt.ShouldBeNull();

            // 3. Shared room membership removed, ownership transferred, OrgGroup scrubbed.
            var sharedRoom = (await q.LoadAsync<Room>(sharedRoomId)).ShouldNotBeNull();
            sharedRoom.People.ShouldNotContain(target);
            sharedRoom.Owner.ShouldNotBe(target);
            sharedRoom.Owner.ShouldNotBeNull();

            var group = (await q.LoadAsync<OrgGroup>(orgGroupId)).ShouldNotBeNull();
            group.Members.ShouldBe([teammate]);
            group.Managers.ShouldBeEmpty();
            group.ExternalMembers.ShouldBeEmpty();

            // Surviving teammate's Direct room stays readable and archived.
            var survivingDirect = (await q.LoadAsync<Room>(survivingDirectRoomId)).ShouldNotBeNull();
            survivingDirect.ArchivedAt.ShouldNotBeNull();

            // 4. Shared WorkBoard & WorkCard author/assignee/comment/audit names scrubbed to "Deleted user".
            var sharedBoard = (await q.LoadAsync<WorkBoard>(sharedBoardId)).ShouldNotBeNull();
            sharedBoard.CreatedByName.ShouldBe(Person.ErasedDisplayName);

            var activeSharedCard = (await q.LoadAsync<WorkCard>(sharedInProgressCardId)).ShouldNotBeNull();
            activeSharedCard.CreatedByName.ShouldBe(Person.ErasedDisplayName);
            activeSharedCard.Assignee.ShouldBeNull("non-terminal card assignment is cleared when assignee is erased");
            activeSharedCard.Comments.Single().AuthorName.ShouldBe(Person.ErasedDisplayName);
            activeSharedCard.AuditTrail.Single().ActorName.ShouldBe(Person.ErasedDisplayName);

            var doneSharedCard = (await q.LoadAsync<WorkCard>(sharedDoneCardId)).ShouldNotBeNull();
            doneSharedCard.Assignee.ShouldNotBeNull().DisplayName.ShouldBe(Person.ErasedDisplayName);
        }

        // Backing files in IArtifactFileStore for private thread, person-scoped chat artifact, & personal app bundle are deleted.
        (await fileStore.OpenReadAsync(privThread1, privArtifactId, CancellationToken.None)).ShouldBeNull();
        (await fileStore.OpenReadAsync(sharedThreadId, personScopedSharedThreadArtifactId, CancellationToken.None)).ShouldBeNull();
        (await fileStore.OpenReadAsync(personalAppId, appBundleArtifactId, CancellationToken.None)).ShouldBeNull();

        // ASP.NET Identity AspNetUsers + AspNetUserPasskeys rows are deleted.
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var identityDb = scope.ServiceProvider.GetRequiredService<IdentityDb>();
            (await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.CountAsync(identityDb.Users, u => u.Id == target)).ShouldBe(0);
            (await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.CountAsync(identityDb.UserPasskeys, k => k.UserId == target)).ShouldBe(0);
        }

        // Shared room messages render for surviving teammate with authorName == "Deleted user".
        var sharedMsgs = await f.MessagesAsync(teammate, sharedThreadId);
        var erasedAuthorMsg = sharedMsgs.Single(m => m.GetProperty("messageId").GetString() == sharedMsgId.ToString());
        erasedAuthorMsg.GetProperty("authorName").GetString().ShouldBe(Person.ErasedDisplayName);

        // Surviving teammate's room directory shows the Direct room titled "Deleted user".
        var roomsRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(teammate);
            s.Get.Url("/api/rooms");
            s.StatusCodeShouldBe(200);
        });
        using (var roomsJson = JsonDocument.Parse(await roomsRes.ReadAsTextAsync()))
        {
            var dmJson = roomsJson.RootElement.EnumerateArray()
                .Single(r => r.GetProperty("id").GetString() == survivingDirectRoomId.ToString());
            dmJson.GetProperty("name").GetString().ShouldBe(Person.ErasedDisplayName);
            dmJson.GetProperty("archivedAt").ValueKind.ShouldBe(JsonValueKind.String);
        }

        // Shared MeshsteadApp displays ownerName == "Deleted user".
        var appsRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(teammate);
            s.Get.Url("/api/apps");
            s.StatusCodeShouldBe(200);
        });
        (await appsRes.ReadAsTextAsync()).ShouldContain($"\"ownerName\":\"{Person.ErasedDisplayName}\"");

        // ProviderCallRecord cost summary preserves org spend and displays "Deleted user".
        var costRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/admin/cost-summary?days=30");
            s.StatusCodeShouldBe(200);
        });
        var costBody = await costRes.ReadAsTextAsync();
        costBody.ShouldContain(Person.ErasedDisplayName);

        // 5. Auth, admin mutation, direct-room, and recovery refusals for erased account.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Url($"/api/admin/people/{target}/reactivate");
            s.StatusCodeShouldBe(409);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Url($"/api/admin/people/{target}/deactivate");
            s.StatusCodeShouldBe(409);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new { role = "Admin" }).ToUrl($"/api/admin/people/{target}/role");
            s.StatusCodeShouldBe(409);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new { email = "new@example.com" }).ToUrl($"/api/admin/people/{target}/email");
            s.StatusCodeShouldBe(409);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { sendEmail = false }).ToUrl($"/api/people/{target}/invite");
            s.StatusCodeShouldBe(409);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(unopenedDmPeer);
            s.Post.Url($"/api/people/{target}/direct-room");
            s.StatusCodeShouldBe(409);
        });
        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.Post.Json(new { name = "casey.rivera", password = "correct horse battery staple" }).ToUrl("/api/auth/password/signin");
            s.StatusCodeShouldBe(401);
        });
        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {rawApiKey}");
            s.Get.Url("/v1/models");
            s.StatusCodeShouldBe(401);
        });
        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.Post.Json(new { emailOrName = "casey.rivera" }).ToUrl("/api/auth/recovery/request");
            s.StatusCodeShouldBe(200);
        });
        await using (var q2 = f.Query())
            (await q2.Query<Invite>().CountAsync(i => i.PersonId == target)).ShouldBe(0);

        var cmdOutput = new StringWriter();
        var recoveryCmd = new RecoveryInviteCommand
        {
            Services = f.Host.Services,
            Configuration = f.Host.Services.GetRequiredService<IConfiguration>(),
            Output = cmdOutput,
        };
        (await recoveryCmd.Execute(new RecoveryInviteInput { Target = target.ToString() })).ShouldBeFalse();
        cmdOutput.ToString().ShouldContain("erased");
    }

    [Fact]
    public async Task preserves_shared_room_workspace_host_binding_and_defers_custom_bank_mapping_removal_until_sweep()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var hindsightUrl = $"http://127.0.0.1:{port}";
        var deleteBankCalls = new List<string>();
        var deleteDocCalls = new List<(string Bank, string DocId)>();
        var webBuilder = WebApplication.CreateBuilder();
        webBuilder.WebHost.UseUrls(hindsightUrl);
        await using var hindsightApp = webBuilder.Build();
        hindsightApp.MapGet("/health", () => Results.Ok());
        hindsightApp.MapDelete("/v1/default/banks/{bank}", (HttpContext ctx) =>
        {
            var bank = Uri.UnescapeDataString(ctx.Request.RouteValues["bank"]?.ToString() ?? "");
            lock (deleteBankCalls) deleteBankCalls.Add(bank);
            return Results.Ok();
        });
        hindsightApp.MapDelete("/v1/default/banks/{bank}/documents/{docId}", (HttpContext ctx) =>
        {
            var bank = Uri.UnescapeDataString(ctx.Request.RouteValues["bank"]?.ToString() ?? "");
            var docId = Uri.UnescapeDataString(ctx.Request.RouteValues["docId"]?.ToString() ?? "");
            lock (deleteDocCalls) deleteDocCalls.Add((bank, docId));
            return Results.Ok();
        });
        await hindsightApp.StartAsync();

        try
        {
            var setup = await f.SetupOrgAsync("Primary Admin");
            var primaryAdmin = setup.PersonId;
            var orgId = await f.OrgOfAsync(primaryAdmin);
            var adminToErase = (await f.AddPersonAsync(primaryAdmin, "Binding Admin", OrgRole.Admin)).PersonId;
            var teammate = (await f.AddPersonAsync(primaryAdmin, "Teammate")).PersonId;

            await f.Host.Scenario(s =>
            {
                s.AsPerson(primaryAdmin);
                s.Put.Json(new
                {
                    providerKind = "Hindsight",
                    baseUrl = hindsightUrl,
                    bankPrefix = "mesh",
                    apiKey = "hindsight-test-secret",
                    mode = "Augment",
                    timeoutSeconds = 3,
                }).ToUrl("/api/admin/memory-provider");
                s.StatusCodeShouldBe(204);
            });

            await f.CreateAgentAsync(primaryAdmin, id: "jules", displayName: "Jules");
            var privRoom = await f.PrivateRoomAsync(adminToErase, "jules");
            var sharedRoomId = await f.CreateSharedRoomAsync(adminToErase, "Platform Shared", [primaryAdmin, adminToErase, teammate], ["jules"]);
            var sharedWsKey = WorkspaceKey.ForRoom(sharedRoomId);
            var personalWsKey = WorkspaceKey.ForPerson(adminToErase, "jules");

            var workspaceHostId = Guid.NewGuid();
            var personalDeviceId = Guid.NewGuid();
            var sharedBindingId = Guid.NewGuid();
            var personalBindingId = Guid.NewGuid();
            var sharedGrantId = Guid.NewGuid();
            var privateNoteId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;

            await using (var session = f.Host.DocumentStore().LightweightSession())
            {
                session.Store(new UserDevice
                {
                    Id = workspaceHostId,
                    OrgId = orgId,
                    PersonId = adminToErase,
                    Kind = NodeDeviceKind.WorkspaceHost,
                    Name = "Shared Build Host",
                    TokenHash = "hash-ws-host",
                    TokenPrefix = "msn_host",
                    CreatedAt = now,
                });
                session.Store(new UserDevice
                {
                    Id = personalDeviceId,
                    OrgId = orgId,
                    PersonId = adminToErase,
                    Kind = NodeDeviceKind.Personal,
                    Name = "Admin Personal Laptop",
                    TokenHash = "hash-admin-laptop",
                    TokenPrefix = "msn_pers",
                    CreatedAt = now,
                });

                // Shared-room WorkspaceBinding created by adminToErase (OwnerPersonId == adminToErase, RoomId == sharedRoomId).
                session.Store(new WorkspaceBinding
                {
                    Id = sharedBindingId,
                    OrgId = orgId,
                    WorkspaceKey = sharedWsKey,
                    TargetKind = WorkspaceTargetKind.NodeWorktree,
                    OwnerPersonId = adminToErase,
                    RoomId = sharedRoomId,
                    DeviceId = workspaceHostId,
                    RootAlias = "repo",
                    CreatedAt = now,
                    UpdatedAt = now,
                });
                session.Store(new WorkspaceEgressGrant
                {
                    Id = sharedGrantId,
                    OrgId = orgId,
                    WorkspaceKey = sharedWsKey,
                    HostPattern = "registry.npmjs.org",
                    GrantedBy = adminToErase,
                    GrantedAt = now,
                });

                // Personal WorkspaceBinding owned by adminToErase (RoomId == null).
                session.Store(new WorkspaceBinding
                {
                    Id = personalBindingId,
                    OrgId = orgId,
                    WorkspaceKey = personalWsKey,
                    TargetKind = WorkspaceTargetKind.NodeWorktree,
                    OwnerPersonId = adminToErase,
                    RoomId = null,
                    DeviceId = personalDeviceId,
                    RootAlias = "personal",
                    CreatedAt = now,
                    UpdatedAt = now,
                });

                // Custom private BankMapping pointing adminToErase's private scope to a shared/custom Hindsight bank.
                var extCfg = (await session.LoadAsync<ExternalMemoryConfig>(orgId)).ShouldNotBeNull();
                extCfg.BankMappings.Add(new ExternalMemoryBankMapping
                {
                    Id = "bm-admin-private",
                    TargetKind = "private",
                    TargetId = adminToErase,
                    BankId = "shared-exec-vault",
                    ReadOnly = false,
                });
                session.Store(extCfg);

                session.Store(new Memory
                {
                    Id = privateNoteId,
                    OrgId = orgId,
                    Scope = Scope.Person(new PersonId(adminToErase)).ToString(),
                    Text = "Custom bank private note",
                    SavedBy = adminToErase,
                    Agent = "jules",
                    At = now,
                });

                await session.SaveChangesAsync();
            }

            await DeactivateAsync(primaryAdmin, adminToErase);

            // Re-seed a lingering personal p-* binding after deactivation (which already revoked personalDeviceId)
            // so ErasePersonHandler's own personal-binding cleanup path is exercised directly alongside the surviving shared binding.
            await using (var preEraseSession = f.Host.DocumentStore().LightweightSession())
            {
                preEraseSession.Store(new WorkspaceBinding
                {
                    Id = Guid.NewGuid(),
                    OrgId = orgId,
                    WorkspaceKey = personalWsKey,
                    TargetKind = WorkspaceTargetKind.NodeWorktree,
                    OwnerPersonId = adminToErase,
                    RoomId = null,
                    DeviceId = personalDeviceId,
                    RootAlias = "personal",
                    CreatedAt = now,
                    UpdatedAt = now,
                });
                await preEraseSession.SaveChangesAsync();
            }

            var erase = await EraseAsync(primaryAdmin, adminToErase);
            erase.Status.ShouldBe(202, erase.Body);

            // P0 assertions: shared-room WorkspaceBinding, WorkspaceHost, and WorkspaceEgressGrant survive untouched!
            erase.Tracked.Sent.MessagesOf<CleanupNodeWorkspace>()
                .Any(m => m.WorkspaceKey == sharedWsKey)
                .ShouldBeFalse("shared room WorkspaceHost binding must not receive CleanupNodeWorkspace");
            erase.Tracked.Sent.MessagesOf<RemoveWorkspace>()
                .Any(m => m.Workspace == sharedWsKey)
                .ShouldBeFalse("shared room workspace must not receive RemoveWorkspace");

            // Meanwhile, the personal p-* binding WAS cleaned up and removed.
            erase.Tracked.Sent.MessagesOf<CleanupNodeWorkspace>()
                .Any(m => m.WorkspaceKey == personalWsKey)
                .ShouldBeTrue();
            erase.Tracked.Sent.MessagesOf<RemoveWorkspace>()
                .Any(m => m.Workspace == personalWsKey)
                .ShouldBeTrue();

            await using (var q = f.Query())
            {
                var bindingStore = new WorkspaceBindingStore(q);
                var survivingSharedBinding = await bindingStore.GetForRoomAsync(orgId, sharedRoomId, CancellationToken.None);
                survivingSharedBinding.ShouldNotBeNull();
                survivingSharedBinding.Id.ShouldBe(sharedBindingId);
                survivingSharedBinding.DeviceId.ShouldBe(workspaceHostId);

                (await bindingStore.GetAsync(orgId, personalWsKey, CancellationToken.None)).ShouldBeNull();
                (await q.LoadAsync<UserDevice>(workspaceHostId)).ShouldNotBeNull();
                (await q.LoadAsync<WorkspaceEgressGrant>(sharedGrantId)).ShouldNotBeNull();

                // Pass 1 keeps BankMappings so post-commit ForgetExternalMemory resolves the custom bank.
                var cfgAfterPass1 = (await q.LoadAsync<ExternalMemoryConfig>(orgId)).ShouldNotBeNull();
                cfgAfterPass1.BankMappings.Any(bm => bm.TargetId == adminToErase).ShouldBeTrue();
                (await q.LoadAsync<Room>(privRoom)).ShouldBeNull();
            }

            // P1.2 assertion: ForgetExternalMemory deleted the individual document from the mapped custom bank and NEVER whole-deleted any bank.
            deleteBankCalls.ShouldBeEmpty();
            deleteDocCalls.ShouldContain(("shared-exec-vault", ExternalMemoryDocumentId.ForNote(privateNoteId)));

            // P1.3 assertion: seed a late room-scoped Memory for privRoom AFTER privRoom's Room doc was already deleted,
            // then run the delayed sweep pass and verify both ErasedRoomIds cleanup and deferred BankMappings removal!
            var lateRoomMemoryId = Guid.NewGuid();
            await using (var session = f.Host.DocumentStore().LightweightSession())
            {
                session.Store(new Memory
                {
                    Id = lateRoomMemoryId,
                    OrgId = orgId,
                    Scope = Scope.Room(new RoomId(privRoom)).ToString(),
                    Text = "Late arriving memory from finishing tool step",
                    SavedBy = adminToErase,
                    Agent = "jules",
                    At = DateTimeOffset.UtcNow,
                });
                await session.SaveChangesAsync();
            }

            await f.Host.TrackActivity()
                .Timeout(Wait)
                .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(ctx => ctx.InvokeAsync(new ErasePerson(adminToErase))));

            await using (var qSweep = f.Query())
            {
                (await qSweep.LoadAsync<Memory>(lateRoomMemoryId)).ShouldBeNull("persisted ErasedRoomIds must sweep late room-scoped rows after Room deletion");
                var cfgAfterSweep = (await qSweep.LoadAsync<ExternalMemoryConfig>(orgId)).ShouldNotBeNull();
                cfgAfterSweep.BankMappings.Any(bm => bm.TargetId == adminToErase).ShouldBeFalse("delayed sweep must remove stale private BankMappings");
            }
        }
        finally
        {
            await hindsightApp.StopAsync();
        }
    }
}
