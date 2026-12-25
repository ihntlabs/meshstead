using System.Net;
using System.Text.Json;
using Meshstead.Orgs;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Web.Admin;
using Meshstead.Web.Preview;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Meshstead.Web.Tests.Api;

/// <summary>The sandbox's state for an admin: set up, reachable, image present — never its address or its token.</summary>
[Collection("meshstead")]
public class AdminSandboxTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed record Sandbox(bool Configured, bool Reachable, bool ImagePresent, IReadOnlyList<string> Warnings, string? Problem,
        NetworkState Network, MachineState? Machine = null, string? Isolation = null, string? IsolationReason = null, RunningState? Machines = null,
        OriginState? Origin = null);

    private sealed record OriginState(string PublicUrl, bool IsHttps, bool PreviewEnabled, bool PreviewWildcard, string? PreviewOrigin);

    private sealed record RunningState(int Count, int ReservedMemoryMb);

    private sealed record MachineState(int MemoryMb, int TotalMemoryMb, bool ImageHasContainers, bool ContainersSupported);

    private sealed record NetworkState(bool On, DateTimeOffset? Since, string? ByName);

    private async Task<Sandbox> SandboxAsync(Guid person)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url("/api/admin/sandbox"); });
        return JsonSerializer.Deserialize<Sandbox>(await r.ReadAsTextAsync(), Web)!;
    }

    [Fact]
    public async Task an_admin_sees_connected()
    {
        var fam = await f.FamilyAsync();
        var view = await SandboxAsync(fam.Jeff);
        view.Configured.ShouldBeTrue();
        view.Reachable.ShouldBeTrue();
        view.ImagePresent.ShouldBeTrue();
        view.Warnings.ShouldBeEmpty();
        view.Problem.ShouldBeNull();
        view.Origin.ShouldNotBeNull();
        view.Origin!.PublicUrl.ShouldBe("https://meshstead.test");
        view.Origin.IsHttps.ShouldBeTrue();
        view.Origin.PreviewEnabled.ShouldBeTrue();
        view.Origin.PreviewWildcard.ShouldBeTrue();
        view.Origin.PreviewOrigin.ShouldBe("https://*.preview.meshstead.test");
    }

    /// <summary>
    /// With no address of the machine in the guard's floor the view says so, once, kept after the sandbox's own warnings, and whether or
    /// not the sandbox answers; with the address set (the test host's, which <see cref="an_admin_sees_connected"/> reads) it says nothing,
    /// and an org with no sandbox set up is not told about a sandbox. The endpoint is called with the floor of the case, since the host's
    /// is fixed at start: its own services are the host's (a real session, the stored person), only the floor differs.
    /// </summary>
    [Fact]
    public async Task the_sandbox_view_warns_when_the_host_addresses_are_unset()
    {
        var fam = await f.FamilyAsync();
        var unset = new GuardFloor([], new HashSet<IPAddress>());
        var set = new GuardFloor([], new HashSet<IPAddress> { IPAddress.Parse("192.168.1.20") });
        var configured = Options.Create(new SandboxOptions { Url = "http://sandbox.test" });
        await using var session = f.Host.DocumentStore().QuerySession();
        var caller = await session.LoadAsync<Person>(fam.Jeff) ?? throw new InvalidOperationException("The family's admin is stored.");
        var publicUrl = f.Host.Services.GetRequiredService<PublicUrl>();
        var previewUrl = f.Host.Services.GetRequiredService<PreviewUrl>();
        Task<SandboxView> Ask(GuardFloor floor, IOptions<SandboxOptions>? options = null) =>
            AdminSandboxEndpoint.Get(caller, options ?? configured, f.Sandbox, floor, session, publicUrl, previewUrl, CancellationToken.None);

        (await Ask(unset)).Warnings.ShouldBe([AdminSandboxEndpoint.HostAddressesUnset]);
        (await Ask(set)).Warnings.ShouldBeEmpty();
        (await Ask(unset, Options.Create(new SandboxOptions()))).Warnings.ShouldBeEmpty();

        f.Sandbox.Warnings = ["The workspace network folder is mode 0755."];
        (await Ask(unset)).Warnings.ShouldBe(["The workspace network folder is mode 0755.", AdminSandboxEndpoint.HostAddressesUnset]);
        (await Ask(set)).Warnings.ShouldBe(["The workspace network folder is mode 0755."]);

        f.Sandbox.Down = true;
        var down = await Ask(unset);
        down.Reachable.ShouldBeFalse();
        down.Warnings.ShouldBe([AdminSandboxEndpoint.HostAddressesUnset]);
    }

    [Fact]
    public async Task a_member_is_refused()
    {
        var fam = await f.FamilyAsync();
        await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Get.Url("/api/admin/sandbox"); s.StatusCodeShouldBe(403); });
    }

    [Fact]
    public async Task a_sandbox_that_is_down_is_reported_not_thrown()
    {
        var fam = await f.FamilyAsync();
        f.Sandbox.Down = true;

        var view = await SandboxAsync(fam.Jeff);
        view.Configured.ShouldBeTrue();
        view.Reachable.ShouldBeFalse();
        view.ImagePresent.ShouldBeFalse();
        view.Warnings.ShouldBeEmpty();
        view.Problem.ShouldBe("The sandbox can't be reached.");
    }

    [Fact]
    public async Task the_answer_never_carries_the_address_or_the_token()
    {
        var fam = await f.FamilyAsync();
        var r = await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Get.Url("/api/admin/sandbox"); });
        var body = await r.ReadAsTextAsync();

        body.ShouldNotContain("sandbox.test");
        body.ShouldNotContain("test-sandbox-token");
    }

    /// <summary>
    /// The view says whether the org's workspace network is on, and since when and by whom it was last turned on or off: nothing for an
    /// org that never had it touched, and the admin's display name and the time of the latest change after that. Answered while the
    /// sandbox is down too (the switch is the org's).
    /// </summary>
    [Fact]
    public async Task the_sandbox_view_says_whether_network_is_on()
    {
        var admin = (await f.SetupOrgAsync("Admin Person")).PersonId;
        async Task PutAsync(bool on) =>
            await f.Host.Scenario(s => { s.AsPerson(admin); s.Put.Json(new { on }).ToUrl("/api/admin/workspace-network"); s.StatusCodeShouldBe(204); });

        (await SandboxAsync(admin)).Network.ShouldBe(new NetworkState(true, null, null));

        var offAt = f.Clock.GetUtcNow();
        await PutAsync(false);
        f.Sandbox.Down = true;
        var off = (await SandboxAsync(admin)).Network;
        off.On.ShouldBeFalse();
        off.ByName.ShouldBe("Admin Person");
        off.Since.ShouldNotBeNull().ShouldBeInRange(offAt, f.Clock.GetUtcNow());

        f.Clock.Advance(TimeSpan.FromMinutes(5));
        var onAt = f.Clock.GetUtcNow();
        await PutAsync(true);
        var on = (await SandboxAsync(admin)).Network;
        on.On.ShouldBeTrue();
        on.ByName.ShouldBe("Admin Person");
        on.Since.ShouldNotBeNull().ShouldBeInRange(onAt, f.Clock.GetUtcNow());
    }

    /// <summary>
    /// The view carries what the sandbox says about its machines: each machine's memory, the sum all running machines may use (0: none), whether
    /// the runtime image has the containers label, and whether the sandbox's protocol honours the container flag (the checkbox's reasons). Nothing
    /// when the sandbox is not set up, cannot be reached, or is one that sends none (from before it).
    /// </summary>
    [Fact]
    public async Task the_view_carries_machine_info()
    {
        var admin = (await f.SetupOrgAsync("Admin Person")).PersonId;

        (await SandboxAsync(admin)).Machine.ShouldBe(new MachineState(2048, 0, true, true));

        f.Sandbox.Machine = new MachineInfo(4096, 16384, 5L * 1024 * 1024 * 1024, ImageHasContainers: false);
        (await SandboxAsync(admin)).Machine.ShouldBe(new MachineState(4096, 16384, false, true));

        f.Sandbox.Protocol = UpdateAgentEndpoint.ContainersProtocol - 1;
        (await SandboxAsync(admin)).Machine.ShouldBe(new MachineState(4096, 16384, false, false));

        f.Sandbox.Machine = null;
        (await SandboxAsync(admin)).Machine.ShouldBeNull();

        f.Sandbox.Machine = FakeSandbox.CurrentMachine;
        f.Sandbox.Protocol = SandboxProtocol.Current;
        f.Sandbox.Down = true;
        (await SandboxAsync(admin)).Machine.ShouldBeNull();

        // The disk threshold is the sandbox's own warning, in Warnings: the view does not repeat it as a field.
        var r = await f.Host.Scenario(s => { s.AsPerson(admin); s.Get.Url("/api/admin/sandbox"); });
        var body = await r.ReadAsTextAsync();
        body.ShouldNotContain("diskWarn", Case.Insensitive);
    }

    /// <summary>An org with no sandbox set up has no machine info to show.</summary>
    [Fact]
    public async Task an_unconfigured_sandbox_has_no_machine_info()
    {
        var fam = await f.FamilyAsync();
        await using var session = f.Host.DocumentStore().QuerySession();
        var caller = await session.LoadAsync<Person>(fam.Jeff) ?? throw new InvalidOperationException("The family's admin is stored.");
        var floor = new GuardFloor([], new HashSet<IPAddress> { IPAddress.Parse("192.168.1.20") });

        var view = await AdminSandboxEndpoint.Get(
            caller,
            Options.Create(new SandboxOptions()),
            f.Sandbox,
            floor,
            session,
            f.Host.Services.GetRequiredService<PublicUrl>(),
            f.Host.Services.GetRequiredService<PreviewUrl>(),
            CancellationToken.None);

        view.Configured.ShouldBeFalse();
        view.Machine.ShouldBeNull();
    }

    /// <summary>
    /// The view says what the sandbox's machines are (<c>containers</c> or <c>microvm</c>), the one sentence behind it, and how many run now with
    /// the memory reserved for them. A sandbox from before protocol 4 says none of it; neither does one that cannot be reached; and a word the
    /// page does not know (a newer sandbox's) is not passed on, nor its reason.
    /// </summary>
    /// <summary>
    /// "Update it to download, archive or delete workspaces" is for a sandbox from before protocol 2, which has none of those routes. Later
    /// protocols (3, the machine header; 4, the isolation fields) added nothing the core needs, so those sandboxes are not told they are old.
    /// </summary>
    [Fact]
    public async Task only_a_sandbox_from_before_the_lifecycle_routes_is_told_it_is_older()
    {
        var admin = (await f.SetupOrgAsync("Admin Person")).PersonId;

        f.Sandbox.Protocol = SandboxClient.LifecycleProtocol - 1;
        (await SandboxAsync(admin)).Warnings.ShouldBe([SandboxClient.LifecycleUnsupported]);

        foreach (var protocol in new[] { SandboxClient.LifecycleProtocol, SandboxClient.LifecycleProtocol + 1, SandboxProtocol.Current })
        {
            f.Sandbox.Protocol = protocol;
            (await SandboxAsync(admin)).Warnings.ShouldBeEmpty($"a protocol-{protocol} sandbox was called older than the core");
        }
        SandboxClient.LifecycleProtocol.ShouldBe(2, "the lifecycle routes came with protocol 2");
    }

    [Fact]
    public async Task the_view_names_the_isolation_the_reason_and_the_machines()
    {
        var admin = (await f.SetupOrgAsync("Admin Person")).PersonId;

        var before = await SandboxAsync(admin);
        (before.Isolation, before.IsolationReason, before.Machines).ShouldBe((null, null, null));

        const string Reason = "microVMs are not set up on this computer. Run deploy/setup.sh, which sets them up where this computer supports KVM.";
        (f.Sandbox.Isolation, f.Sandbox.IsolationReason, f.Sandbox.Machines) = (SandboxIsolation.Containers, Reason, new RunningMachines(2, 4096));
        var containers = await SandboxAsync(admin);
        (containers.Isolation, containers.IsolationReason, containers.Machines).ShouldBe(("containers", Reason, new RunningState(2, 4096)));

        (f.Sandbox.Isolation, f.Sandbox.IsolationReason) = (SandboxIsolation.MicroVm, "Every microVM check passed on this computer.");
        var vm = await SandboxAsync(admin);
        (vm.Isolation, vm.IsolationReason).ShouldBe(("microvm", "Every microVM check passed on this computer."));

        (f.Sandbox.Isolation, f.Sandbox.IsolationReason) = ("kata", "something newer");
        var unknown = await SandboxAsync(admin);
        (unknown.Isolation, unknown.IsolationReason).ShouldBe((null, null));

        f.Sandbox.Isolation = SandboxIsolation.MicroVm;
        f.Sandbox.Down = true;
        var down = await SandboxAsync(admin);
        (down.Isolation, down.IsolationReason, down.Machines).ShouldBe((null, null, null));
    }
}
