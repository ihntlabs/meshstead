namespace Porchlight.Web.Tests;

[Collection("porchlight")]
public class HealthTests(PorchlightFixture f)
{
    [Fact] public async Task health_returns_ok() =>
        await f.Host.Scenario(s => { s.Get.Url("/health"); s.ContentShouldBe("ok"); s.StatusCodeShouldBe(200); });
}
