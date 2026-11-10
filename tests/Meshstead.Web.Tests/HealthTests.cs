namespace Meshstead.Web.Tests;

[Collection("meshstead")]
public class HealthTests(MeshsteadFixture f)
{
    [Fact] public async Task health_returns_ok() =>
        await f.Host.Scenario(s => { s.Get.Url("/health"); s.ContentShouldBe("ok"); s.StatusCodeShouldBe(200); });
}
