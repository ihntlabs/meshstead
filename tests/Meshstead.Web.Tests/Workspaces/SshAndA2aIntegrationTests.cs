using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Connections;
using Meshstead.Messages;
using Meshstead.Sandbox.Protocol;
using Meshstead.Web.Admin;
using Meshstead.Web.Devices;
using Meshstead.Web.WorkspaceBindings;
using Meshstead.WorkspaceBindings;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.WorkspaceBindings;

[Collection("meshstead")]
public sealed class SshAndA2aIntegrationTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static (string KeyType, string KeyBase64) FakeHostKey()
    {
        var bytes = SHA256.HashData("meshstead-test-ssh-host-key"u8);
        return ("ssh-ed25519", Convert.ToBase64String(bytes));
    }

    private sealed class FakeSshHostProber(string host, int port, string keyType, string keyBase64, bool testOk = true) : ISshHostProber
    {
        public int TestCalls { get; private set; }

        public Task<ResolvedSshAddress> ResolveAndCheckAsync(
            Guid orgId, string h, int p, bool isPersonal, bool allowSelfHost, IReadOnlyList<string>? pinnedAddresses, CancellationToken ct) =>
            Task.FromResult(new ResolvedSshAddress(host, port, IPAddress.Parse("203.0.113.10"), IsInternalHost: false, ["203.0.113.10"]));

        public Task<SshHostProbeResult> ProbeAsync(
            Guid orgId, string h, int p, bool isPersonal, bool allowSelfHost, CancellationToken ct) =>
            Task.FromResult(new SshHostProbeResult(
                host,
                port,
                keyType,
                keyBase64,
                SshWorkspaceTarget.ComputeHostKeyFingerprint(keyBase64),
                IsInternalHost: false,
                ["203.0.113.10"]));

        public Task<SshConnectionTestResult> TestConnectionAsync(
            SshWorkspaceTarget target, string privateKeyPem, CancellationToken ct)
        {
            TestCalls++;
            privateKeyPem.ShouldContain("PRIVATE KEY");
            return Task.FromResult(testOk
                ? new SshConnectionTestResult(true, "Connected and root directory exists.", DateTimeOffset.UtcNow)
                : new SshConnectionTestResult(false, "Permission denied (publickey).", null));
        }
    }

    private sealed class FakeA2aClient(string baseUrl, string name = "Research Peer") : IA2aAgentClient
    {
        public int DiscoverCalls { get; private set; }
        public A2aDiscoveryRequest? LastDiscovery { get; private set; }

        public Task<A2aDiscoveredCard> DiscoverAsync(A2aDiscoveryRequest request, CancellationToken ct)
        {
            DiscoverCalls++;
            LastDiscovery = request;
            return Task.FromResult(new A2aDiscoveredCard(
                BaseUrl: baseUrl,
                RpcEndpointUrl: $"{baseUrl.TrimEnd('/')}/a2a/rpc",
                AgentCardUrl: $"{baseUrl.TrimEnd('/')}/.well-known/agent-card.json",
                Name: name,
                Description: "External research peer",
                ProtocolVersion: "1.0",
                StreamingSupported: true,
                IsInternalHost: false,
                ResolvedAddresses: ["203.0.113.42"],
                Skills: [new A2aSkillSummary("search", "Search docs", "Searches external corpus")]));
        }

        public Task<A2aTurnResult> SendTurnAsync(
            A2aTurnRequest request, Func<A2aTurnUpdate, CancellationToken, ValueTask> onUpdate, CancellationToken ct) =>
            Task.FromResult(new A2aTurnResult(true, "ok", "ctx-1", "task-1", "completed"));

        public Task CancelTaskAsync(A2aAgentConfig config, string taskId, A2aAuthCredentials? auth, CancellationToken ct) =>
            Task.CompletedTask;
    }

    [Fact]
    public async Task ssh_targets_probe_ssrf_refusal_crud_owner_isolation_and_binding_cascades()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var other = (await f.AddPersonAsync(admin, "Other")).PersonId;
        var outsider = (await f.AddPersonAsync(admin, "Outsider")).PersonId;
        var orgId = await f.OrgOfAsync(admin);
        await f.CreateAgentAsync(admin, "jules");

        var sharedAllowed = await f.CreateSharedRoomAsync(admin, "SSH Allowed", [member], ["jules"]);
        var sharedBlocked = await f.CreateSharedRoomAsync(admin, "SSH Blocked", [member], ["jules"]);
        var memberPrivate = await f.PrivateRoomAsync(member);

        // 1. Real prober refuses cloud metadata & loopback on BOTH admin and personal probes.
        var metaAdminProbe = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new ProbeSshTargetRequest("169.254.169.254", 22, AllowSelfHost: true)).ToUrl("/api/admin/ssh-targets/probe");
            s.StatusCodeShouldBe(400);
        });
        (await metaAdminProbe.ReadAsTextAsync()).ShouldContain("blocked");

        var loopbackPersonalProbe = await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Post.Json(new ProbePersonalSshTargetRequest("127.0.0.1", 22)).ToUrl("/api/me/ssh-targets/probe");
            s.StatusCodeShouldBe(400);
        });
        (await loopbackPersonalProbe.ReadAsTextAsync()).ShouldNotBeEmpty();

        // Non-admin refused on admin SSH routes.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Get.Url("/api/admin/ssh-targets");
            s.StatusCodeShouldBe(403);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Put.Json(new PutSshWorkspacesRequest(false)).ToUrl("/api/admin/ssh-workspaces");
            s.StatusCodeShouldBe(403);
        });

        // 2. Stubbed prober for CRUD + binding + cascade tests.
        var (keyType, keyBase64) = FakeHostKey();
        var fakeProber = new FakeSshHostProber("build.example.com", 2222, keyType, keyBase64);
        f.SshProberOverride = fakeProber;

        // Admin creates org-shared SSH target scoped ONLY to sharedAllowed.
        var orgProbeRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new ProbeSshTargetRequest("build.example.com", 2222)).ToUrl("/api/admin/ssh-targets/probe");
            s.StatusCodeShouldBe(200);
        });
        var orgProbe = (await orgProbeRes.ReadAsJsonAsync<SshHostProbeView>())!;
        orgProbe.Fingerprint.ShouldStartWith("SHA256:");

        var createOrgRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new CreateAdminSshTargetRequest(
                Name: "Team Build Box",
                Host: "build.example.com",
                Port: 2222,
                Username: "deploy",
                RootPath: "/srv/app",
                GenerateKey: true,
                PrivateKeyPem: null,
                PinnedHostKeyType: orgProbe.KeyType,
                PinnedHostKeyBase64: orgProbe.KeyBase64,
                AllowSelfHost: false,
                Scope: new WorkspaceHostScopeInput("SelectedRooms", [sharedAllowed]))).ToUrl("/api/admin/ssh-targets");
            s.StatusCodeShouldBe(200);
        });
        var orgTarget = (await createOrgRes.ReadAsJsonAsync<AdminSshTargetView>())!;
        orgTarget.PublicKeyLine.ShouldStartWith("ssh-ed25519 ");
        orgTarget.LastVerifiedAt.ShouldBeNull();

        // Test connection sets LastVerifiedAt.
        var testOrgRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Url($"/api/admin/ssh-targets/{orgTarget.Id}/test");
            s.StatusCodeShouldBe(200);
        });
        var testOrg = (await testOrgRes.ReadAsJsonAsync<SshTargetTestView>())!;
        testOrg.Ok.ShouldBeTrue();
        testOrg.VerifiedAt.ShouldNotBeNull();

        // List org targets shows it with LastVerifiedAt populated.
        var listOrgRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/admin/ssh-targets");
            s.StatusCodeShouldBe(200);
        });
        var listOrg = (await listOrgRes.ReadAsJsonAsync<AdminSshTargetsResponse>())!;
        listOrg.AllowSshWorkspaces.ShouldBeTrue();
        listOrg.AllowPersonalSshWorkspaces.ShouldBeTrue();
        listOrg.Targets.Single().Id.ShouldBe(orgTarget.Id);
        listOrg.Targets.Single().LastVerifiedAt.ShouldNotBeNull();

        // OrgSettingsView reflects both SSH switches.
        var orgSettingsRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/admin/org");
            s.StatusCodeShouldBe(200);
        });
        var orgSettings = (await orgSettingsRes.ReadAsJsonAsync<OrgSettingsView>())!;
        orgSettings.AllowSshWorkspaces.ShouldBeTrue();
        orgSettings.AllowPersonalSshWorkspaces.ShouldBeTrue();

        // 3. Shared room workspace binding authorization checks.
        // Non-admin member cannot bind shared room (403).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Put.Json(new PutRoomWorkspaceBindingRequest("ssh_host", SshTargetId: orgTarget.Id))
                .ToUrl($"/api/rooms/{sharedAllowed}/workspace-binding");
            s.StatusCodeShouldBe(403);
        });
        // Outsider gets 404.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(outsider);
            s.Put.Json(new PutRoomWorkspaceBindingRequest("ssh_host", SshTargetId: orgTarget.Id))
                .ToUrl($"/api/rooms/{sharedAllowed}/workspace-binding");
            s.StatusCodeShouldBe(404);
        });
        // Admin cannot bind unscoped shared room (403).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new PutRoomWorkspaceBindingRequest("ssh_host", SshTargetId: orgTarget.Id))
                .ToUrl($"/api/rooms/{sharedBlocked}/workspace-binding");
            s.StatusCodeShouldBe(403);
        });
        // Admin binds allowed shared room -> 200.
        var bindSharedRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new PutRoomWorkspaceBindingRequest("ssh_host", SshTargetId: orgTarget.Id))
                .ToUrl($"/api/rooms/{sharedAllowed}/workspace-binding");
            s.StatusCodeShouldBe(200);
        });
        var bindShared = (await bindSharedRes.ReadAsJsonAsync<RoomWorkspaceBindingView>())!;
        bindShared.TargetKind.ShouldBe("ssh_host");
        bindShared.SshTargetId.ShouldBe(orgTarget.Id);
        bindShared.SshTargetName.ShouldBe("Team Build Box");
        bindShared.SshDisplayHost.ShouldBe("deploy@build.example.com:2222:app");

        // Non-admin member GET on shared room sees bound safe display label, NEVER eligible org SSH host inventory!
        var memberGetSharedRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Get.Url($"/api/rooms/{sharedAllowed}/workspace-binding");
            s.StatusCodeShouldBe(200);
        });
        var memberGetShared = (await memberGetSharedRes.ReadAsJsonAsync<RoomWorkspaceBindingView>())!;
        memberGetShared.TargetKind.ShouldBe("ssh_host");
        memberGetShared.SshTargetName.ShouldBe("Team Build Box");
        (memberGetShared.EligibleSshTargets ?? []).ShouldBeEmpty();

        // 4. Personal SSH target CRUD + owner isolation (404 even for admin!).
        var createPersonalRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Post.Json(new CreatePersonalSshTargetRequest(
                Name: "My Dev VM",
                Host: "dev.example.com",
                Port: 22,
                Username: "alice",
                RootPath: "/home/alice/repo",
                GenerateKey: true,
                PrivateKeyPem: null,
                PinnedHostKeyType: keyType,
                PinnedHostKeyBase64: keyBase64)).ToUrl("/api/me/ssh-targets");
            s.StatusCodeShouldBe(200);
        });
        var personalTarget = (await createPersonalRes.ReadAsJsonAsync<PersonalSshTargetView>())!;

        // Other member AND admin both get 404 trying to test or delete member's personal SSH target.
        foreach (var intruder in new[] { other, admin })
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(intruder);
                s.Post.Url($"/api/me/ssh-targets/{personalTarget.Id}/test");
                s.StatusCodeShouldBe(404);
            });
            await f.Host.Scenario(s =>
            {
                s.AsPerson(intruder);
                s.Delete.Url($"/api/me/ssh-targets/{personalTarget.Id}");
                s.StatusCodeShouldBe(404);
            });
        }

        // Bind member's private 1:1 room to personal SSH target.
        var bindPersonalRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Put.Json(new PutRoomWorkspaceBindingRequest("ssh_host", SshTargetId: personalTarget.Id))
                .ToUrl($"/api/rooms/{memberPrivate}/workspace-binding");
            s.StatusCodeShouldBe(200);
        });
        (await bindPersonalRes.ReadAsJsonAsync<RoomWorkspaceBindingView>())!.SshTargetId.ShouldBe(personalTarget.Id);

        // 5. PUT /api/admin/personal-ssh-workspaces { false } cascades ONLY to personal p-* bindings, keeping shared r-* binding!
        var disablePersonalTracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Put.Json(new PutPersonalSshWorkspacesRequest(false)).ToUrl("/api/admin/personal-ssh-workspaces");
                s.StatusCodeShouldBe(200);
            });
        }));
        disablePersonalTracked.Sent.MessagesOf<OrgPersonalSshWorkspacesDisabled>().ShouldContain(m => m.OrgId == orgId);

        await using (var q = f.Query())
        {
            var bindingStore = new WorkspaceBindingStore(q);
            (await bindingStore.GetForRoomAsync(orgId, sharedAllowed, CancellationToken.None)).ShouldNotBeNull();
            (await bindingStore.GetAsync(orgId, WorkspaceKey.ForPerson(member, "jules"), CancellationToken.None)).ShouldBeNull();
        }

        // Re-enable personal SSH workspaces and re-bind private room for the org-wide kill-switch test.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new PutPersonalSshWorkspacesRequest(true)).ToUrl("/api/admin/personal-ssh-workspaces");
            s.StatusCodeShouldBe(200);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Put.Json(new PutRoomWorkspaceBindingRequest("ssh_host", SshTargetId: personalTarget.Id))
                .ToUrl($"/api/rooms/{memberPrivate}/workspace-binding");
            s.StatusCodeShouldBe(200);
        });

        // 6. PUT /api/admin/ssh-workspaces { false } removes ALL SshHost bindings (both shared and personal)!
        var disableAllTracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Put.Json(new PutSshWorkspacesRequest(false)).ToUrl("/api/admin/ssh-workspaces");
                s.StatusCodeShouldBe(200);
            });
        }));
        disableAllTracked.Sent.MessagesOf<OrgSshWorkspacesDisabled>().ShouldContain(m => m.OrgId == orgId);

        await using (var q = f.Query())
        {
            var bindingStore = new WorkspaceBindingStore(q);
            (await bindingStore.ListSshByOrgAsync(orgId, CancellationToken.None)).ShouldBeEmpty();
        }

        // 7. Scope update removes out-of-scope r-* binding.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new PutSshWorkspacesRequest(true)).ToUrl("/api/admin/ssh-workspaces");
            s.StatusCodeShouldBe(200);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new PutRoomWorkspaceBindingRequest("ssh_host", SshTargetId: orgTarget.Id))
                .ToUrl($"/api/rooms/{sharedAllowed}/workspace-binding");
            s.StatusCodeShouldBe(200);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new WorkspaceHostScopeInput("SelectedRooms", [sharedBlocked]))
                .ToUrl($"/api/admin/ssh-targets/{orgTarget.Id}/scope");
            s.StatusCodeShouldBe(200);
        });
        await using (var q = f.Query())
        {
            (await new WorkspaceBindingStore(q).GetForRoomAsync(orgId, sharedAllowed, CancellationToken.None)).ShouldBeNull();
        }

        // 8. Deactivating member deletes personal SSH target, its SecretBlob, and its binding!
        await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Put.Json(new PutRoomWorkspaceBindingRequest("ssh_host", SshTargetId: personalTarget.Id))
                .ToUrl($"/api/rooms/{memberPrivate}/workspace-binding");
            s.StatusCodeShouldBe(200);
        });
        Guid personalBlobId;
        await using (var q = f.Query())
        {
            personalBlobId = (await q.LoadAsync<SshWorkspaceTarget>(personalTarget.Id))!.SecretBlobId;
        }
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Url($"/api/admin/people/{member}/deactivate");
            s.StatusCodeShouldBe(204);
        });
        await using (var q = f.Query())
        {
            (await q.LoadAsync<SshWorkspaceTarget>(personalTarget.Id)).ShouldBeNull();
            (await q.LoadAsync<SecretBlob>(personalBlobId)).ShouldBeNull();
            (await new WorkspaceBindingStore(q).GetAsync(orgId, WorkspaceKey.ForPerson(member, "jules"), CancellationToken.None)).ShouldBeNull();
        }
    }

    [Fact]
    public async Task a2a_peer_endpoints_ssrf_auth_gate_crud_secret_hygiene_and_cleanup()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var orgId = await f.OrgOfAsync(admin);

        // 1. Non-admin is 403 on all A2A admin endpoints.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Post.Json(new DiscoverA2aAgentRequest("https://peer.example.com")).ToUrl("/api/admin/a2a-agents/discover");
            s.StatusCodeShouldBe(403);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Post.Json(new CreateA2aAgentRequest("peer-one", Url: "https://peer.example.com")).ToUrl("/api/admin/a2a-agents");
            s.StatusCodeShouldBe(403);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Put.Json(new UpdateA2aAgentRequest("Peer One", Url: "https://peer.example.com")).ToUrl("/api/admin/a2a-agents/peer-one");
            s.StatusCodeShouldBe(403);
        });

        // 2. Real A2aAgentClient refuses cloud metadata SSRF URL on discover!
        var ssrfRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new DiscoverA2aAgentRequest("http://169.254.169.254/latest/meta-data/", AllowInternalNetwork: true, AllowSelfHost: true))
                .ToUrl("/api/admin/a2a-agents/discover");
            s.StatusCodeShouldBe(400);
        });
        (await ssrfRes.ReadAsTextAsync()).ShouldNotBeEmpty();

        // 3. Create / list / update / delete ExternalA2a agent with fake client verifying secret custody.
        var fakeClient = new FakeA2aClient("https://peer.example.com");
        f.A2aClientOverride = fakeClient;

        var discRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new DiscoverA2aAgentRequest("https://peer.example.com")).ToUrl("/api/admin/a2a-agents/discover");
            s.StatusCodeShouldBe(200);
        });
        var disc = (await discRes.ReadAsJsonAsync<A2aDiscoveredCardView>())!;
        disc.Name.ShouldBe("Research Peer");
        disc.StreamingSupported.ShouldBeTrue();
        disc.Skills.Single().Id.ShouldBe("search");

        const string secretToken = "a2a-super-secret-bearer-token-xyz";
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new CreateA2aAgentRequest(
                Id: "peer-research",
                DisplayName: "Research Peer",
                Soul: "External specialist.",
                Role: "Research",
                Url: "https://peer.example.com",
                AuthScheme: "Bearer",
                AuthToken: secretToken)).ToUrl("/api/admin/a2a-agents");
            s.StatusCodeShouldBe(201);
        });

        // GET /api/agents shows Runtime=ExternalA2a, HasAuthToken=true, and NEVER leaks the raw token or SecretBlobId!
        var agentsRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/agents");
            s.StatusCodeShouldBe(200);
        });
        var agentsJson = await agentsRes.ReadAsTextAsync();
        agentsJson.ShouldNotContain(secretToken);
        agentsJson.ShouldNotContain("secretBlobId", Case.Insensitive);
        var agents = (await agentsRes.ReadAsJsonAsync<List<AgentView>>())!;
        var created = agents.Single(a => a.Id == "peer-research");
        created.Runtime.ShouldBe("ExternalA2a");
        created.A2a.ShouldNotBeNull();
        created.A2a!.HasAuthToken.ShouldBeTrue();
        created.A2a.AuthScheme.ShouldBe("Bearer");
        created.SkillReview.ShouldBe(false);
        created.Learns.ShouldBe(false);

        // Non-admin member sees A2A peer metadata with admin-only auth/network flags masked.
        var memberAgentsRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Get.Url("/api/agents");
            s.StatusCodeShouldBe(200);
        });
        var memberPeer = (await memberAgentsRes.ReadAsJsonAsync<List<AgentView>>())!.Single(a => a.Id == "peer-research");
        memberPeer.A2a.ShouldNotBeNull();
        memberPeer.A2a!.BaseUrl.ShouldBe("https://peer.example.com");
        memberPeer.A2a.AllowInternalNetwork.ShouldBeFalse();
        memberPeer.A2a.AllowSelfHost.ShouldBeFalse();
        memberPeer.A2a.AuthScheme.ShouldBe(A2aAuthSchemes.None);
        memberPeer.A2a.AuthHeaderName.ShouldBeNull();
        memberPeer.A2a.HasAuthToken.ShouldBeFalse();

        // Group-restricted ExternalA2a agent is hidden from non-group member on BOTH GET /api/agents and GET /v1/models.
        var restrictedGroupId = Guid.NewGuid();
        await using (var gs = f.Host.DocumentStore().LightweightSession())
        {
            gs.Store(new Meshstead.Orgs.OrgGroup
            {
                Id = restrictedGroupId,
                OrgId = orgId,
                Name = "Restricted A2A Group",
                Members = [admin],
            });
            await gs.SaveChangesAsync();
        }
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new CreateA2aAgentRequest(
                Id: "peer-restricted",
                DisplayName: "Restricted Peer",
                Url: "https://peer.example.com",
                GroupIds: [restrictedGroupId])).ToUrl("/api/admin/a2a-agents");
            s.StatusCodeShouldBe(201);
        });
        var memberAgentsAfterRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Get.Url("/api/agents");
            s.StatusCodeShouldBe(200);
        });
        (await memberAgentsAfterRes.ReadAsJsonAsync<List<AgentView>>())!.Select(a => a.Id).ShouldNotContain("peer-restricted");

        var memberModelsRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Get.Url("/v1/models");
            s.StatusCodeShouldBe(200);
        });
        (await memberModelsRes.ReadAsTextAsync()).ShouldNotContain("peer-restricted");

        // UpdateAgent blocks mutating native model/provider/tools AND enabling SkillReview/Learns on ExternalA2a agent!
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new UpdateAgent("Research Peer", "External", "openai", "gpt-5"))
                .ToUrl("/api/agents/peer-research");
            s.StatusCodeShouldBe(400);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new UpdateAgent("Research Peer", "External", "a2a", "external", SkillReview: true))
                .ToUrl("/api/agents/peer-research");
            s.StatusCodeShouldBe(400);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new UpdateAgent("Research Peer", "External", "a2a", "external", Learns: true))
                .ToUrl("/api/agents/peer-research");
            s.StatusCodeShouldBe(400);
        });

        // PUT /api/admin/a2a-agents/{id} preserves existing token when AuthToken is null & ClearAuthToken is false.
        Guid blobId;
        await using (var q = f.Query())
        {
            var def = (await q.LoadAsync<AgentDefinition>("peer-research"))!;
            blobId = def.A2a!.SecretBlobId!.Value;
            (await q.LoadAsync<SecretBlob>(blobId)).ShouldNotBeNull();
        }
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new UpdateA2aAgentRequest(
                DisplayName: "Research Peer v2",
                Soul: "Updated soul",
                Role: "Research",
                Url: "https://peer.example.com",
                AuthScheme: "Bearer")).ToUrl("/api/admin/a2a-agents/peer-research");
            s.StatusCodeShouldBe(204);
        });
        // Seed an A2A ExternalAgentSession (DeviceId = Guid.Empty) and verify DeleteAgent removes BOTH SecretBlob and session!
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(new ExternalAgentSession
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                OwnerPersonId = admin,
                ThreadId = Guid.NewGuid(),
                AgentId = "peer-research",
                DeviceId = Guid.Empty,
                A2aContextId = "ctx-keep-clean",
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            await s.SaveChangesAsync();
        }

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Delete.Url("/api/agents/peer-research");
            s.StatusCodeShouldBe(204);
        });

        await using (var q = f.Query())
        {
            (await q.LoadAsync<SecretBlob>(blobId)).ShouldBeNull();
            (await q.Query<ExternalAgentSession>().Where(x => x.OrgId == orgId && x.AgentId == "peer-research").ToListAsync()).ShouldBeEmpty();
        }
    }
}
