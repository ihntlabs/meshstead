using System.Net;
using Meshstead.Devices;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.WorkspaceBindings;

namespace Meshstead.Core.Tests.Ssh;

public sealed class SshWorkspaceTargetTests
{
    private static readonly Guid OrgId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OwnerId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid OtherPersonId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid SharedRoomId = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid UnlistedRoomId = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly Guid ThreadId = Guid.Parse("66666666-6666-6666-6666-666666666666");
    private static readonly Guid TurnId = Guid.Parse("77777777-7777-7777-7777-777777777777");
    private static readonly AgentId TestAgent = new("codex");

    private sealed class FakeHostResolver(Dictionary<string, IPAddress[]> map) : IHostResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) =>
            Task.FromResult(map.TryGetValue(host, out var ips) ? ips : []);
    }

    private static TurnContext MakeTurn(
        Guid roomId,
        Guid speakerId,
        params Initiator[] initiators) =>
        new(
            new OrgId(OrgId),
            new RoomId(roomId),
            new ThreadId(ThreadId),
            new PersonId(speakerId),
            new HashSet<PersonId> { new(speakerId) },
            TestAgent,
            ActingAgent: null,
            initiators.Length > 0 ? initiators : [new Initiator(InitiatorKind.Person, speakerId.ToString("D"))],
            new TurnId(TurnId));

    private static Room MakePrivateRoom(Guid ownerId) =>
        new()
        {
            Id = Room.PrivateRoomId(new PersonId(ownerId), TestAgent),
            OrgId = OrgId,
            Kind = RoomKind.Private,
            People = [ownerId],
            Agents = [TestAgent.Value],
        };

    private static Room MakeSharedRoom(Guid roomId, params Guid[] members) =>
        new()
        {
            Id = roomId,
            OrgId = OrgId,
            Kind = RoomKind.Shared,
            People = [.. members],
            Agents = [TestAgent.Value],
        };

    private static SshWorkspaceTarget MakeTarget(Guid? ownerPersonId, WorkspaceHostScope? scope = null) =>
        new()
        {
            Id = Guid.NewGuid(),
            OrgId = OrgId,
            OwnerPersonId = ownerPersonId,
            Name = "build-box",
            Host = "box.example.com",
            Port = 22,
            Username = "deploy",
            RootPath = "/home/deploy/app",
            PinnedHostKeyType = "ssh-ed25519",
            PinnedHostKeyBase64 = Convert.ToBase64String(new byte[32]),
            PinnedHostKeyFingerprint = SshWorkspaceTarget.ComputeHostKeyFingerprint(Convert.ToBase64String(new byte[32])),
            HostScope = scope,
        };

    [Theory]
    [InlineData("deploy", true)]
    [InlineData("dev_user-1.0", true)]
    [InlineData("-oProxyCommand=id", false)]
    [InlineData("-root", false)]
    [InlineData("", false)]
    [InlineData("user name", false)]
    [InlineData("user;whoami", false)]
    [InlineData("user@host", false)]
    [InlineData("user/path", false)]
    public void Username_Validation_Blocks_Option_Injection(string username, bool expected)
    {
        SshWorkspaceTarget.IsValidUsername(username).ShouldBe(expected);
    }

    [Theory]
    [InlineData("build.example.com", true)]
    [InlineData("10.0.0.5", true)]
    [InlineData("203.0.113.10", true)]
    [InlineData("-oProxyCommand=id", false)]
    [InlineData("-evil.com", false)]
    [InlineData("user@example.com", false)]
    [InlineData("example.com:22", false)]
    [InlineData("example.com/path", false)]
    [InlineData("example com", false)]
    [InlineData("::1", false)]
    [InlineData("[::1]", false)]
    [InlineData("", false)]
    public void Host_Validation_Blocks_Option_Injection_And_Delimiters(string host, bool expected)
    {
        SshWorkspaceTarget.IsValidHost(host).ShouldBe(expected);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(22, true)]
    [InlineData(65535, true)]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    [InlineData(65536, false)]
    public void Port_Validation(int port, bool expected)
    {
        SshWorkspaceTarget.IsValidPort(port).ShouldBe(expected);
    }

    [Theory]
    [InlineData("/home/dev/project", true)]
    [InlineData("/srv/app-1_test.dir", true)]
    [InlineData("/", false)]
    [InlineData("///", false)]
    [InlineData("relative/path", false)]
    [InlineData("/home/dev/../etc", false)]
    [InlineData("/home/dev/./app", false)]
    [InlineData("/home//app", false)]
    [InlineData("/home/dev/'quoted'", false)]
    [InlineData("/home/dev/$(id)", false)]
    [InlineData("/home/dev/space dir", false)]
    [InlineData("/home/dev\n/etc", false)]
    public void RootPath_Validation(string rootPath, bool expected)
    {
        SshWorkspaceTarget.IsValidRootPath(rootPath).ShouldBe(expected);
    }

    [Theory]
    [InlineData("src/app.ts", false, true)]
    [InlineData("./src/app.ts", false, true)]
    [InlineData(".", true, true)]
    [InlineData("", true, true)]
    [InlineData(".", false, false)]
    [InlineData("/etc/passwd", true, false)]
    [InlineData("../secret", true, false)]
    [InlineData("src/../../etc/passwd", true, false)]
    [InlineData("src\\win\\file", true, false)]
    [InlineData("src/bad\0file", true, false)]
    public void RelativePath_Validation(string path, bool allowRoot, bool expected)
    {
        SshWorkspaceTarget.TryNormalizeRelativePath(path, allowRoot, out _, out _).ShouldBe(expected);
    }

    [Fact]
    public void Personal_Target_Wall1_Enforces_Owner_PrivateRoom_And_Interactive_Only()
    {
        var org = new Organization { Id = OrgId, AllowSshWorkspaces = true, AllowPersonalSshWorkspaces = true };
        var target = MakeTarget(OwnerId);
        var privateRoom = MakePrivateRoom(OwnerId);
        var sharedRoom = MakeSharedRoom(SharedRoomId, OwnerId, OtherPersonId);

        // Happy path: owner, Private 1:1, direct human turn
        SshWorkspaceTargetAccess.IsTurnAllowed(target, org, MakeTurn(privateRoom.Id, OwnerId), privateRoom).ShouldBeTrue();
        SshWorkspaceTargetAccess.IsViewerAllowed(target, org, OwnerId, privateRoom).ShouldBeTrue();

        // Org kill-switch off
        org.AllowSshWorkspaces = false;
        SshWorkspaceTargetAccess.IsTurnAllowed(target, org, MakeTurn(privateRoom.Id, OwnerId), privateRoom).ShouldBeFalse();
        org.AllowSshWorkspaces = true;

        // Personal kill-switch off
        org.AllowPersonalSshWorkspaces = false;
        SshWorkspaceTargetAccess.IsTurnAllowed(target, org, MakeTurn(privateRoom.Id, OwnerId), privateRoom).ShouldBeFalse();
        org.AllowPersonalSshWorkspaces = true;

        // Inactive owner
        SshWorkspaceTargetAccess.IsTurnAllowed(target, org, MakeTurn(privateRoom.Id, OwnerId), privateRoom, ownerIsActive: false).ShouldBeFalse();

        // Other user
        SshWorkspaceTargetAccess.IsTurnAllowed(target, org, MakeTurn(privateRoom.Id, OtherPersonId), privateRoom).ShouldBeFalse();
        SshWorkspaceTargetAccess.IsViewerAllowed(target, org, OtherPersonId, privateRoom).ShouldBeFalse();

        // Shared room denied
        SshWorkspaceTargetAccess.IsTurnAllowed(target, org, MakeTurn(sharedRoom.Id, OwnerId), sharedRoom).ShouldBeFalse();

        // Job / BoardCard / Subagent denied
        SshWorkspaceTargetAccess.IsTurnAllowed(
            target, org, MakeTurn(privateRoom.Id, OwnerId, new Initiator(InitiatorKind.Job, "job-1")), privateRoom).ShouldBeFalse();
        SshWorkspaceTargetAccess.IsTurnAllowed(
            target, org, MakeTurn(privateRoom.Id, OwnerId, new Initiator(InitiatorKind.BoardCard, "card-1")), privateRoom).ShouldBeFalse();
        SshWorkspaceTargetAccess.IsTurnAllowed(
            target, org, MakeTurn(privateRoom.Id, OwnerId), privateRoom, parentSubagentRunId: Guid.NewGuid()).ShouldBeFalse();
        SshWorkspaceTargetAccess.IsTurnAllowed(
            target, org, MakeTurn(privateRoom.Id, OwnerId), privateRoom, delegationDepth: 1).ShouldBeFalse();
    }

    [Fact]
    public void Org_Target_Wall1_Enforces_SharedRoom_Scope_And_Blocks_PrivateRooms()
    {
        var org = new Organization { Id = OrgId, AllowSshWorkspaces = true, AllowPersonalSshWorkspaces = false };
        var scope = new WorkspaceHostScope
        {
            RoomScope = LanBridgeRoomScopeMode.SelectedRooms,
            AllowedRoomIds = [SharedRoomId],
            AllowScheduledJobs = false,
            AllowSubagents = false,
        };
        var target = MakeTarget(ownerPersonId: null, scope: scope);
        var privateRoom = MakePrivateRoom(OwnerId);
        var allowedRoom = MakeSharedRoom(SharedRoomId, OwnerId);
        var unlistedRoom = MakeSharedRoom(UnlistedRoomId, OwnerId);

        // Allowed even when AllowPersonalSshWorkspaces == false
        SshWorkspaceTargetAccess.IsTurnAllowed(target, org, MakeTurn(allowedRoom.Id, OwnerId), allowedRoom).ShouldBeTrue();
        SshWorkspaceTargetAccess.IsViewerAllowed(target, org, OwnerId, allowedRoom).ShouldBeTrue();
        SshWorkspaceTargetAccess.IsViewerAllowed(target, org, OtherPersonId, allowedRoom).ShouldBeFalse();

        // Private room always denied
        SshWorkspaceTargetAccess.IsTurnAllowed(target, org, MakeTurn(privateRoom.Id, OwnerId), privateRoom).ShouldBeFalse();

        // Unlisted room denied
        SshWorkspaceTargetAccess.IsTurnAllowed(target, org, MakeTurn(unlistedRoom.Id, OwnerId), unlistedRoom).ShouldBeFalse();

        // Job / Subagent denied when scope disables them
        SshWorkspaceTargetAccess.IsTurnAllowed(
            target, org, MakeTurn(allowedRoom.Id, OwnerId, new Initiator(InitiatorKind.Job, "job-1")), allowedRoom).ShouldBeFalse();
        SshWorkspaceTargetAccess.IsTurnAllowed(
            target, org, MakeTurn(allowedRoom.Id, OwnerId), allowedRoom, delegationDepth: 1).ShouldBeFalse();
    }

    [Theory]
    [InlineData("169.254.169.254")]
    [InlineData("100.100.100.200")]
    [InlineData("168.63.129.16")]
    [InlineData("127.0.0.1")]
    [InlineData("172.18.0.5")]
    public async Task Prober_Unconditionally_Blocks_Floor_Addresses(string blockedIp)
    {
        var floor = new GuardFloor(
            subnets: [(IPAddress.Parse("172.18.0.0"), 16)],
            hostAddresses: new HashSet<IPAddress> { IPAddress.Parse("10.0.0.11") });

        var resolver = new FakeHostResolver(new() { ["bad.example.com"] = [IPAddress.Parse(blockedIp)] });
        var prober = new SshHostProber(resolver, floor, (_, _, _, _) => Task.FromResult<InternalDestination?>(null), allowLoopbackForTests: false);

        var ex = await Should.ThrowAsync<FetchRefusedException>(() =>
            prober.ResolveAndCheckAsync(OrgId, "bad.example.com", 22, isPersonal: false, allowSelfHost: true, pinnedAddresses: null, CancellationToken.None));
        ex.Floor.ShouldBeTrue();
    }

    [Fact]
    public async Task Prober_Blocks_Unlisted_Lan_For_Personal_And_Allows_Admin_Approved_Destination()
    {
        var floor = new GuardFloor([], new HashSet<IPAddress>());
        var lanIp = IPAddress.Parse("192.168.1.50");
        var resolver = new FakeHostResolver(new() { ["nas.home.lan"] = [lanIp] });

        // No InternalDestination -> blocked for personal target
        var proberDenied = new SshHostProber(resolver, floor, (_, _, _, _) => Task.FromResult<InternalDestination?>(null), allowLoopbackForTests: false);
        await Should.ThrowAsync<FetchRefusedException>(() =>
            proberDenied.ResolveAndCheckAsync(OrgId, "nas.home.lan", 22, isPersonal: true, allowSelfHost: false, pinnedAddresses: null, CancellationToken.None));

        // Approved InternalDestination matching exact IP -> allowed
        var approved = new InternalDestination
        {
            Id = Guid.NewGuid(),
            OrgId = OrgId,
            Host = "nas.home.lan",
            Port = 22,
            Addresses = ["192.168.1.50"],
        };
        var proberAllowed = new SshHostProber(resolver, floor, (_, _, _, _) => Task.FromResult<InternalDestination?>(approved), allowLoopbackForTests: false);
        var resolved = await proberAllowed.ResolveAndCheckAsync(OrgId, "nas.home.lan", 22, isPersonal: true, allowSelfHost: false, pinnedAddresses: null, CancellationToken.None);
        resolved.DialAddress.ShouldBe(lanIp);
        resolved.IsInternalHost.ShouldBeTrue();

        // DNS rebinding away from approved address -> blocked
        var reboundResolver = new FakeHostResolver(new() { ["nas.home.lan"] = [IPAddress.Parse("192.168.1.99")] });
        var proberRebound = new SshHostProber(reboundResolver, floor, (_, _, _, _) => Task.FromResult<InternalDestination?>(approved), allowLoopbackForTests: false);
        await Should.ThrowAsync<FetchRefusedException>(() =>
            proberRebound.ResolveAndCheckAsync(OrgId, "nas.home.lan", 22, isPersonal: true, allowSelfHost: false, pinnedAddresses: null, CancellationToken.None));
    }

    [Fact]
    public async Task Prober_Blocks_Mixed_And_DnsRebinding_For_Org_Targets()
    {
        var floor = GuardFloor.None;

        var mixedResolver = new FakeHostResolver(new()
        {
            ["mixed.example.com"] = [IPAddress.Parse("93.184.216.34"), IPAddress.Parse("10.0.0.5")],
        });
        var mixedProber = new SshHostProber(mixedResolver, floor, (_, _, _, _) => Task.FromResult<InternalDestination?>(null));
        await Should.ThrowAsync<FetchRefusedException>(() =>
            mixedProber.ResolveAndCheckAsync(OrgId, "mixed.example.com", 22, isPersonal: false, allowSelfHost: false, pinnedAddresses: null, CancellationToken.None));

        var internalResolver = new FakeHostResolver(new() { ["git.corp.local"] = [IPAddress.Parse("10.0.0.20")] });
        var internalProber = new SshHostProber(internalResolver, floor, (_, _, _, _) => Task.FromResult<InternalDestination?>(null));

        // Matching pin succeeds
        var ok = await internalProber.ResolveAndCheckAsync(
            OrgId, "git.corp.local", 22, isPersonal: false, allowSelfHost: false, pinnedAddresses: ["10.0.0.20"], CancellationToken.None);
        ok.DialAddress.ShouldBe(IPAddress.Parse("10.0.0.20"));

        // Mismatched pin (DNS rebinding) blocked
        await Should.ThrowAsync<FetchRefusedException>(() =>
            internalProber.ResolveAndCheckAsync(
                OrgId, "git.corp.local", 22, isPersonal: false, allowSelfHost: false, pinnedAddresses: ["10.0.0.19"], CancellationToken.None));
    }

    [Fact]
    public async Task LocalSshAgentSocket_Writes_Zero_Private_Key_Bytes_And_Cleans_Up()
    {
        var (privPem, pubLine) = SshKeyGen.GenerateEd25519("test-zero-disk");
        SshSignerKey.TryParse(privPem, "test", out var signer).ShouldBeTrue();
        signer.ShouldNotBeNull();

        var hostKeyB64 = Convert.ToBase64String(new byte[32]);
        string dirPath;
        await using (var agent = await LocalSshAgentSocket.CreateAsync(signer, "ssh-ed25519", hostKeyB64))
        {
            dirPath = agent.DirectoryPath;
            Directory.Exists(dirPath).ShouldBeTrue();

            var files = Directory.GetFileSystemEntries(dirPath).Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            files.ShouldBe(["agent.sock", "id.pub", "known_hosts"]);

            var idPubContent = await File.ReadAllTextAsync(agent.PublicKeyPath);
            idPubContent.Trim().ShouldBe(pubLine);
            idPubContent.ShouldNotContain("PRIVATE KEY");

            var knownHostsContent = await File.ReadAllTextAsync(agent.KnownHostsPath);
            knownHostsContent.ShouldStartWith($"{LocalSshAgentSocket.HostKeyAlias} ssh-ed25519 {hostKeyB64}");
            knownHostsContent.ShouldNotContain("PRIVATE KEY");

            if (OperatingSystem.IsLinux())
            {
                File.GetUnixFileMode(dirPath).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                File.GetUnixFileMode(agent.KnownHostsPath).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
                File.GetUnixFileMode(agent.PublicKeyPath).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
                File.GetUnixFileMode(agent.SocketPath).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }

        signer.IsDisposed.ShouldBeTrue();
        Directory.Exists(dirPath).ShouldBeFalse();
    }

    [Fact]
    public async Task RoutingSandboxClient_Enforces_SshHost_Wall1_And_Routes_Authorized_Calls()
    {
        var org = new Organization { Id = OrgId, AllowSshWorkspaces = true, AllowPersonalSshWorkspaces = true };
        var privateRoom = MakePrivateRoom(OwnerId);
        var target = MakeTarget(OwnerId);
        var binding = new WorkspaceBinding
        {
            Id = Guid.NewGuid(),
            OrgId = OrgId,
            WorkspaceKey = WorkspaceKey.ForPerson(OwnerId, TestAgent.Value),
            TargetKind = WorkspaceTargetKind.SshHost,
            OwnerPersonId = OwnerId,
            SshTargetId = target.Id,
        };

        var sshCalls = new List<string>();
        var fakeSsh = new FakeSshSandboxClient(sshCalls);
        var routing = new RoutingSandboxClient(
            new NoSandboxClient(),
            NullNodeBridge.Instance,
            (_, _) => Task.FromResult<WorkspaceBinding?>(binding),
            fakeSsh,
            (_, _) => Task.FromResult<SshWorkspaceTargetContext?>(new SshWorkspaceTargetContext(target, org, privateRoom, OwnerIsActive: true)));

        // No ambient execution context -> refused
        await Should.ThrowAsync<SandboxBadRequestException>(() =>
            routing.RunAsync(binding.WorkspaceKey, new RunRequest("echo hi", null, 10), CancellationToken.None));

        // Authorized interactive owner turn -> routed to SSH client
        using (WorkspaceExecutionContext.PushTurn(MakeTurn(privateRoom.Id, OwnerId)))
        {
            var res = await routing.RunAsync(binding.WorkspaceKey, new RunRequest("echo hi", null, 10), CancellationToken.None);
            res.Stdout.ShouldBe("ssh-ok");
            sshCalls.ShouldContain("Run");

            // Restore refused for SSH targets
            await Should.ThrowAsync<SandboxBadRequestException>(() =>
                routing.RestoreAsync(binding.WorkspaceKey, "ckpt-1", CancellationToken.None));
        }

        // Wrong speaker -> refused
        using (WorkspaceExecutionContext.PushTurn(MakeTurn(privateRoom.Id, OtherPersonId)))
        {
            await Should.ThrowAsync<SandboxBadRequestException>(() =>
                routing.RunAsync(binding.WorkspaceKey, new RunRequest("echo hi", null, 10), CancellationToken.None));
        }

        // Viewer access allowed for owner, denied for other person
        using (WorkspaceExecutionContext.PushViewer(OwnerId))
        {
            (await routing.ReadFileAsync(binding.WorkspaceKey, "a.txt", CancellationToken.None)).ShouldNotBeNull();
        }
        using (WorkspaceExecutionContext.PushViewer(OtherPersonId))
        {
            await Should.ThrowAsync<SandboxBadRequestException>(() =>
                routing.ReadFileAsync(binding.WorkspaceKey, "a.txt", CancellationToken.None));
        }

        // DeleteWorkspaceAsync routes cleanly through LifecycleCleanup
        await routing.DeleteWorkspaceAsync(binding.WorkspaceKey, CancellationToken.None);
        sshCalls.ShouldContain("DeleteWorkspace");
    }

    [Fact]
    public async Task RoutingSandboxClient_Rejects_CrossRoom_Turn_And_BindingKind_Mismatch()
    {
        var org = new Organization { Id = OrgId, AllowSshWorkspaces = true, AllowPersonalSshWorkspaces = true };
        var privateRoom = MakePrivateRoom(OwnerId);
        var sharedRoomA = MakeSharedRoom(SharedRoomId, OwnerId);
        var sharedRoomB = MakeSharedRoom(UnlistedRoomId, OwnerId);

        // Personal target bound to p-{owner}-{agent}, invoked by a turn running in SharedRoomA
        var personalTarget = MakeTarget(OwnerId);
        var personalBinding = new WorkspaceBinding
        {
            Id = Guid.NewGuid(),
            OrgId = OrgId,
            WorkspaceKey = WorkspaceKey.ForPerson(OwnerId, TestAgent.Value),
            TargetKind = WorkspaceTargetKind.SshHost,
            OwnerPersonId = OwnerId,
            RoomId = null,
            SshTargetId = personalTarget.Id,
        };

        var calls = new List<string>();
        var personalRouting = new RoutingSandboxClient(
            new NoSandboxClient(),
            NullNodeBridge.Instance,
            (_, _) => Task.FromResult<WorkspaceBinding?>(personalBinding),
            new FakeSshSandboxClient(calls),
            (_, _) => Task.FromResult<SshWorkspaceTargetContext?>(new SshWorkspaceTargetContext(personalTarget, org, privateRoom, OwnerIsActive: true)));

        // Direct SshWorkspaceTargetAccess check: ctx.Room = SharedRoomA != privateRoom.Id
        SshWorkspaceTargetAccess.IsTurnAllowed(personalTarget, org, MakeTurn(sharedRoomA.Id, OwnerId), privateRoom).ShouldBeFalse();
        SshWorkspaceTargetAccess.RefusalReasonForTurn(personalTarget, org, MakeTurn(sharedRoomA.Id, OwnerId), privateRoom).ShouldNotBeNull();

        using (WorkspaceExecutionContext.PushTurn(MakeTurn(sharedRoomA.Id, OwnerId)))
        {
            await Should.ThrowAsync<SandboxBadRequestException>(() =>
                personalRouting.RunAsync(personalBinding.WorkspaceKey, new RunRequest("id", null, 10), CancellationToken.None));
        }
        calls.ShouldBeEmpty();

        // Org target bound to r-{sharedRoomB}, invoked by a turn running in sharedRoomA
        var orgTarget = MakeTarget(ownerPersonId: null, scope: new WorkspaceHostScope { RoomScope = LanBridgeRoomScopeMode.AllOrgRooms });
        var orgBindingB = new WorkspaceBinding
        {
            Id = Guid.NewGuid(),
            OrgId = OrgId,
            WorkspaceKey = WorkspaceKey.ForRoom(sharedRoomB.Id),
            TargetKind = WorkspaceTargetKind.SshHost,
            OwnerPersonId = OwnerId,
            RoomId = sharedRoomB.Id,
            SshTargetId = orgTarget.Id,
        };

        var orgRouting = new RoutingSandboxClient(
            new NoSandboxClient(),
            NullNodeBridge.Instance,
            (_, _) => Task.FromResult<WorkspaceBinding?>(orgBindingB),
            new FakeSshSandboxClient(calls),
            (_, _) => Task.FromResult<SshWorkspaceTargetContext?>(new SshWorkspaceTargetContext(orgTarget, org, sharedRoomB, OwnerIsActive: true)));

        SshWorkspaceTargetAccess.IsTurnAllowed(orgTarget, org, MakeTurn(sharedRoomA.Id, OwnerId), sharedRoomB).ShouldBeFalse();
        SshWorkspaceTargetAccess.RefusalReasonForTurn(orgTarget, org, MakeTurn(sharedRoomA.Id, OwnerId), sharedRoomB).ShouldNotBeNull();

        using (WorkspaceExecutionContext.PushTurn(MakeTurn(sharedRoomA.Id, OwnerId)))
        {
            await Should.ThrowAsync<SandboxBadRequestException>(() =>
                orgRouting.RunAsync(orgBindingB.WorkspaceKey, new RunRequest("id", null, 10), CancellationToken.None));
        }
        calls.ShouldBeEmpty();

        // Binding-kind mismatch: personal target with non-null RoomId
        var mismatchedPersonalBinding = new WorkspaceBinding
        {
            Id = Guid.NewGuid(),
            OrgId = OrgId,
            WorkspaceKey = WorkspaceKey.ForRoom(sharedRoomA.Id),
            TargetKind = WorkspaceTargetKind.SshHost,
            OwnerPersonId = OwnerId,
            RoomId = sharedRoomA.Id,
            SshTargetId = personalTarget.Id,
        };
        var mismatchedPersonalRouting = new RoutingSandboxClient(
            new NoSandboxClient(),
            NullNodeBridge.Instance,
            (_, _) => Task.FromResult<WorkspaceBinding?>(mismatchedPersonalBinding),
            new FakeSshSandboxClient(calls),
            (_, _) => Task.FromResult<SshWorkspaceTargetContext?>(new SshWorkspaceTargetContext(personalTarget, org, privateRoom, OwnerIsActive: true)));

        using (WorkspaceExecutionContext.PushTurn(MakeTurn(privateRoom.Id, OwnerId)))
        {
            await Should.ThrowAsync<SandboxBadRequestException>(() =>
                mismatchedPersonalRouting.RunAsync(mismatchedPersonalBinding.WorkspaceKey, new RunRequest("id", null, 10), CancellationToken.None));
        }

        // Binding-kind mismatch: org target with null RoomId
        var mismatchedOrgBinding = new WorkspaceBinding
        {
            Id = Guid.NewGuid(),
            OrgId = OrgId,
            WorkspaceKey = WorkspaceKey.ForPerson(OwnerId, TestAgent.Value),
            TargetKind = WorkspaceTargetKind.SshHost,
            OwnerPersonId = OwnerId,
            RoomId = null,
            SshTargetId = orgTarget.Id,
        };
        var mismatchedOrgRouting = new RoutingSandboxClient(
            new NoSandboxClient(),
            NullNodeBridge.Instance,
            (_, _) => Task.FromResult<WorkspaceBinding?>(mismatchedOrgBinding),
            new FakeSshSandboxClient(calls),
            (_, _) => Task.FromResult<SshWorkspaceTargetContext?>(new SshWorkspaceTargetContext(orgTarget, org, sharedRoomA, OwnerIsActive: true)));

        using (WorkspaceExecutionContext.PushTurn(MakeTurn(sharedRoomA.Id, OwnerId)))
        {
            await Should.ThrowAsync<SandboxBadRequestException>(() =>
                mismatchedOrgRouting.RunAsync(mismatchedOrgBinding.WorkspaceKey, new RunRequest("id", null, 10), CancellationToken.None));
        }
        calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task RoutingSandboxClient_Restricts_Viewer_And_ProcessPoll_To_Least_Privilege()
    {
        var org = new Organization { Id = OrgId, AllowSshWorkspaces = true, AllowPersonalSshWorkspaces = true };
        var privateRoom = MakePrivateRoom(OwnerId);
        var target = MakeTarget(OwnerId);
        var binding = new WorkspaceBinding
        {
            Id = Guid.NewGuid(),
            OrgId = OrgId,
            WorkspaceKey = WorkspaceKey.ForPerson(OwnerId, TestAgent.Value),
            TargetKind = WorkspaceTargetKind.SshHost,
            OwnerPersonId = OwnerId,
            SshTargetId = target.Id,
        };

        var calls = new List<string>();
        var routing = new RoutingSandboxClient(
            new NoSandboxClient(),
            NullNodeBridge.Instance,
            (_, _) => Task.FromResult<WorkspaceBinding?>(binding),
            new FakeSshSandboxClient(calls),
            (_, _) => Task.FromResult<SshWorkspaceTargetContext?>(new SshWorkspaceTargetContext(target, org, privateRoom, OwnerIsActive: true)));

        // Viewer: read-only operations succeed, mutating/exec/process-control ops MUST fail
        using (WorkspaceExecutionContext.PushViewer(OwnerId))
        {
            (await routing.ReadFileAsync(binding.WorkspaceKey, "a.txt", CancellationToken.None)).ShouldNotBeNull();
            (await routing.ListAsync(binding.WorkspaceKey, ".", CancellationToken.None)).ShouldNotBeNull();
            (await routing.SearchFilesAsync(binding.WorkspaceKey, new SearchFilesRequest(".", "x"), CancellationToken.None)).ShouldNotBeNull();
            (await routing.UsageAsync(binding.WorkspaceKey, CancellationToken.None)).ShouldNotBeNull();

            await Should.ThrowAsync<SandboxBadRequestException>(() =>
                routing.RunAsync(binding.WorkspaceKey, new RunRequest("id", null, 10), CancellationToken.None));
            await Should.ThrowAsync<SandboxBadRequestException>(() =>
                routing.WriteFileAsync(binding.WorkspaceKey, "a.txt", new WriteFileRequest("x"), CancellationToken.None));
            await Should.ThrowAsync<SandboxBadRequestException>(() =>
                routing.EditFileAsync(binding.WorkspaceKey, "a.txt", new EditFileRequest("a", "b"), CancellationToken.None));
            await Should.ThrowAsync<SandboxBadRequestException>(() =>
                routing.StartProcessAsync(binding.WorkspaceKey, new StartProcessRequest("sleep 1"), CancellationToken.None));
            await Should.ThrowAsync<SandboxBadRequestException>(() =>
                routing.SendProcessInputAsync(binding.WorkspaceKey, "abc", new ProcessInputRequest("x"), CancellationToken.None));
            await Should.ThrowAsync<SandboxBadRequestException>(() =>
                routing.KillProcessAsync(binding.WorkspaceKey, "abc", CancellationToken.None));
        }

        // BackgroundProcessPoll: list/get succeed, exec/write/read/kill MUST fail
        using (WorkspaceExecutionContext.PushBackgroundProcessPoll())
        {
            (await routing.ListProcessesAsync(binding.WorkspaceKey, CancellationToken.None)).ShouldNotBeNull();
            (await routing.GetProcessAsync(binding.WorkspaceKey, "abc", 10, CancellationToken.None)).ShouldBeNull();

            await Should.ThrowAsync<SandboxBadRequestException>(() =>
                routing.RunAsync(binding.WorkspaceKey, new RunRequest("id", null, 10), CancellationToken.None));
            await Should.ThrowAsync<SandboxBadRequestException>(() =>
                routing.WriteFileAsync(binding.WorkspaceKey, "a.txt", new WriteFileRequest("x"), CancellationToken.None));
            await Should.ThrowAsync<SandboxBadRequestException>(() =>
                routing.ReadFileAsync(binding.WorkspaceKey, "a.txt", CancellationToken.None));
            await Should.ThrowAsync<SandboxBadRequestException>(() =>
                routing.KillProcessAsync(binding.WorkspaceKey, "abc", CancellationToken.None));
        }
    }

    [Fact]
    public void StartProcess_Script_Sets_Umask077_And_Chmods_State_Dir_0700()
    {
        var script = SshRemoteScripts.StartProcess("/srv/app", "/tmp/ms-ssh-procs-abcd1234", "proc1", "echo hi", null, "2026-01-01T00:00:00Z");
        script.ShouldContain("umask 077");
        script.ShouldContain("chmod 700 -- \"$STATE\" \"$STATE/$PROC_ID\"");
    }

    private sealed class FakeSshSandboxClient(List<string> calls) : ISshWorkspaceSandboxClient
    {
        public Task<RunResult> RunAsync(SshWorkspaceTarget target, WorkspaceBinding binding, RunRequest request, CancellationToken ct)
        {
            calls.Add("Run");
            return Task.FromResult(new RunResult(0, "ssh-ok", "", RunEnd.Exited, false));
        }
        public Task<FileContent?> ReadFileAsync(SshWorkspaceTarget target, WorkspaceBinding binding, string path, CancellationToken ct)
        {
            calls.Add("Read");
            return Task.FromResult<FileContent?>(new FileContent("hi", 2, false, false));
        }
        public Task<WriteFileResult> WriteFileAsync(SshWorkspaceTarget target, WorkspaceBinding binding, string path, WriteFileRequest request, CancellationToken ct) =>
            Task.FromResult(new WriteFileResult(CheckpointState.None));
        public Task<EditFileResult> EditFileAsync(SshWorkspaceTarget target, WorkspaceBinding binding, string path, EditFileRequest request, CancellationToken ct) =>
            Task.FromResult(new EditFileResult(EditFileOutcome.Applied, 1));
        public Task<FileListing?> ListAsync(SshWorkspaceTarget target, WorkspaceBinding binding, string path, CancellationToken ct) =>
            Task.FromResult<FileListing?>(new FileListing([], false));
        public Task<SearchFilesResult> SearchFilesAsync(SshWorkspaceTarget target, WorkspaceBinding binding, SearchFilesRequest request, CancellationToken ct) =>
            Task.FromResult(new SearchFilesResult([], false, "ssh"));
        public Task<SandboxExport?> ExportAsync(SshWorkspaceTarget target, WorkspaceBinding binding, string path, long maxBytes, CancellationToken ct) =>
            Task.FromResult<SandboxExport?>(null);
        public Task<SandboxZip> ZipAsync(SshWorkspaceTarget target, WorkspaceBinding binding, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<WorkspaceUsage> UsageAsync(SshWorkspaceTarget target, WorkspaceBinding binding, CancellationToken ct) =>
            Task.FromResult(new WorkspaceUsage(0, 0, false));
        public Task<SandboxStatus> StatusAsync(CancellationToken ct) =>
            Task.FromResult(new SandboxStatus("ssh", true, [], SandboxProtocol.Current));
        public Task<bool> RestoreAsync(SshWorkspaceTarget target, WorkspaceBinding binding, string checkpoint, bool replaceCopy, CancellationToken ct) =>
            Task.FromResult(false);
        public Task<StartProcessResult> StartProcessAsync(SshWorkspaceTarget target, WorkspaceBinding binding, StartProcessRequest request, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<ProcessListResult> ListProcessesAsync(SshWorkspaceTarget target, WorkspaceBinding binding, CancellationToken ct) =>
            Task.FromResult(new ProcessListResult([]));
        public Task<ProcessLogsResult?> GetProcessAsync(SshWorkspaceTarget target, WorkspaceBinding binding, string id, int tailLines, CancellationToken ct) =>
            Task.FromResult<ProcessLogsResult?>(null);
        public Task<bool> SendProcessInputAsync(SshWorkspaceTarget target, WorkspaceBinding binding, string id, ProcessInputRequest request, CancellationToken ct) =>
            Task.FromResult(false);
        public Task<BackgroundProcessInfo?> KillProcessAsync(SshWorkspaceTarget target, WorkspaceBinding binding, string id, CancellationToken ct) =>
            Task.FromResult<BackgroundProcessInfo?>(null);
        public Task StopAsync(SshWorkspaceTarget target, WorkspaceBinding binding, CancellationToken ct)
        {
            calls.Add("Stop");
            return Task.CompletedTask;
        }
        public Task DeleteWorkspaceAsync(SshWorkspaceTarget target, WorkspaceBinding binding, CancellationToken ct)
        {
            calls.Add("DeleteWorkspace");
            return Task.CompletedTask;
        }
        public Task<Stream> OpenTcpAsync(SshWorkspaceTarget target, WorkspaceBinding binding, int port, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
