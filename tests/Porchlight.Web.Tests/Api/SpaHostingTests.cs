namespace Porchlight.Web.Tests.Api;

[Collection("porchlight")]
public class SpaHostingTests(PorchlightFixture f)
{
    [Theory]
    [InlineData("/")]
    [InlineData("/signin")]
    [InlineData("/register")]
    [InlineData("/rooms/abc/threads/def")]
    public async Task app_routes_serve_the_web_app_without_signing_in(string path)
    {
        var result = await f.Host.Scenario(s => { s.Get.Url(path); s.StatusCodeShouldBe(200); });
        (await result.ReadAsTextAsync()).ShouldContain("<div id=\"app\"></div>");
    }

    [Fact]
    public async Task static_assets_are_served()
    {
        await f.Host.Scenario(s => { s.Get.Url("/assets/app.js"); s.StatusCodeShouldBe(200); s.ContentShouldContain("porchlight"); });
    }

    [Theory]
    [InlineData("/api/does-not-exist")]
    [InlineData("/api")]
    [InlineData("/hubs/nope")]
    public async Task api_and_hub_paths_never_fall_back_to_the_app(string path)
    {
        var result = await f.Host.Scenario(s => { s.AsPerson(Guid.NewGuid()); s.Get.Url(path); s.IgnoreStatusCode(); });
        result.Context.Response.StatusCode.ShouldNotBe(200);
        (await result.ReadAsTextAsync()).ShouldNotContain("<div id=\"app\"></div>");
    }

    [Fact]
    public async Task missing_asset_is_not_the_app()
    {
        // No endpoint matches, so the fail-closed fallback policy answers (401 anonymous); never index.html.
        var result = await f.Host.Scenario(s => { s.Get.Url("/assets/missing.js"); s.IgnoreStatusCode(); });
        result.Context.Response.StatusCode.ShouldNotBe(200);
        (await result.ReadAsTextAsync()).ShouldNotContain("<div id=\"app\"></div>");
    }
}
