using System.Text.Json;
using Meshstead.Sandbox.Protocol;
using Meshstead.Web.Preview;
using Shouldly;

namespace Meshstead.Web.Tests.Preview;

[Collection("meshstead")]
public class ScreenEndpointsSpecs(MeshsteadFixture f) : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task screen_endpoints_enforce_membership_start_desktop_and_issue_novnc_ticket()
    {
        var fam = await f.FamilyAsync();

        await f.Host.Scenario(s =>
        {
            s.Post.Json(new OpenScreenRequest("jules", ViewOnly: true))
                .ToUrl($"/api/threads/{fam.GThread}/screen");
            s.StatusCodeShouldBe(401);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Gus);
            s.Post.Json(new OpenScreenRequest("jules", ViewOnly: true))
                .ToUrl($"/api/threads/{fam.GThread}/screen");
            s.StatusCodeShouldBe(404);
        });

        var commands = new List<string>();
        f.Sandbox.BeforeCommand = (_, req) => { commands.Add(req.Command); return Task.CompletedTask; };

        var viewRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new OpenScreenRequest("jules", ViewOnly: true))
                .ToUrl($"/api/threads/{fam.GThread}/screen");
            s.StatusCodeShouldBe(200);
        });
        var opened = JsonSerializer.Deserialize<OpenScreenResponse>(await viewRes.ReadAsTextAsync(), Json)!;
        opened.Port.ShouldBe(6080);
        opened.ViewOnly.ShouldBeTrue();
        opened.Agent.ShouldBe("jules");
        opened.Url.ShouldContain("view_only%3D1");
        commands.ShouldContain("/usr/local/bin/meshstead-screen ensure");

        var ctrlRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new OpenScreenRequest(null, ViewOnly: false))
                .ToUrl($"/api/threads/{fam.GThread}/screen");
            s.StatusCodeShouldBe(200);
        });
        var controlled = JsonSerializer.Deserialize<OpenScreenResponse>(await ctrlRes.ReadAsTextAsync(), Json)!;
        controlled.ViewOnly.ShouldBeFalse();
        controlled.Url.ShouldContain("view_only%3D0");

        var stopRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Delete.Url($"/api/threads/{fam.GThread}/screen?agent=jules");
            s.StatusCodeShouldBe(200);
        });
        var stopped = JsonSerializer.Deserialize<StopScreenResponse>(await stopRes.ReadAsTextAsync(), Json)!;
        stopped.Stopped.ShouldBeTrue();
        stopped.Agent.ShouldBe("jules");
        commands.ShouldContain("/usr/local/bin/meshstead-screen stop");
    }
}
