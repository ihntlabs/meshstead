using System.Text.Json;
using Meshstead.Gifs;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Meshstead.Web.Admin;
using Meshstead.Web.Chat;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class KlipyGifsTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string TestKey = "klipy-test-app-key-987654321";

    [Fact]
    public async Task admin_can_configure_klipy_key_without_exposing_it_and_members_cannot_admin()
    {
        var fam = await f.FamilyAsync();

        // Non-admin gets 403 on admin endpoints.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/admin/gifs");
            s.StatusCodeShouldBe(403);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Put.Json(new { enabled = true, apiKey = TestKey }).ToUrl("/api/admin/gifs");
            s.StatusCodeShouldBe(403);
        });

        // Default is off without key.
        var initial = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/admin/gifs");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<GifAdminView>()!;
        initial.Enabled.ShouldBeFalse();
        initial.HasKey.ShouldBeFalse();
        initial.KeyLast4.ShouldBeNull();

        // Cannot enable without a key, or with a short key.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { enabled = true, apiKey = (string?)null }).ToUrl("/api/admin/gifs");
            s.StatusCodeShouldBe(400);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { enabled = true, apiKey = "short" }).ToUrl("/api/admin/gifs");
            s.StatusCodeShouldBe(400);
        });

        // Admin saves key and enables GIFs.
        var saveRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { enabled = true, apiKey = TestKey }).ToUrl("/api/admin/gifs");
            s.StatusCodeShouldBe(200);
        });
        var rawBody = await saveRes.ReadAsTextAsync();
        rawBody.ShouldNotContain(TestKey);
        var saved = (await saveRes.ReadAsJsonAsync<GifAdminView>())!;
        saved.Enabled.ShouldBeTrue();
        saved.HasKey.ShouldBeTrue();
        saved.KeyLast4.ShouldBe("4321");

        // Secret is encrypted in Marten and registered in GifKeySecret for scrubbing.
        await using var q = f.Query();
        var orgId = (await q.LoadAsync<Person>(fam.Jeff))!.OrgId;
        var stored = await q.LoadAsync<GifSetting>(orgId);
        stored.ShouldNotBeNull();
        stored.ProtectedKey.ShouldNotBeNullOrEmpty();
        stored.ProtectedKey.ShouldNotContain(TestKey);

        var knownSecrets = f.Host.Services.GetServices<IKnownSecrets>().OfType<GifKeySecret>().Single();
        var secrets = await knownSecrets.ListAsync(CancellationToken.None);
        secrets.ShouldContain(TestKey);

        // Turning off preserves the saved key.
        var off = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { enabled = false, apiKey = (string?)null }).ToUrl("/api/admin/gifs");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<GifAdminView>()!;
        off.Enabled.ShouldBeFalse();
        off.HasKey.ShouldBeTrue();
        off.KeyLast4.ShouldBe("4321");
    }

    [Fact]
    public async Task member_can_check_status_and_browse_trending_or_search_when_enabled()
    {
        var fam = await f.FamilyAsync();

        // Disabled by default: status is false, trending/search return 409.
        var statusOff = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/gifs/status");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<GifStatusView>()!;
        statusOff.Enabled.ShouldBeFalse();

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/gifs/trending");
            s.StatusCodeShouldBe(409);
        });

        // Enable as admin.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { enabled = true, apiKey = TestKey }).ToUrl("/api/admin/gifs");
            s.StatusCodeShouldBe(200);
        });

        var statusOn = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/gifs/status");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<GifStatusView>()!;
        statusOn.Enabled.ShouldBeTrue();

        // Trending passes decrypted key + caller's person id as customerId.
        var trending = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/gifs/trending?page=2&perPage=12");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<GifPage>()!;
        trending.Page.ShouldBe(2);
        trending.Items.ShouldHaveSingleItem().Url.ShouldBe("https://static.klipy.com/happy-dance.gif");
        f.Klipy.Calls.Last().ShouldBe(new KlipyCall("trending", TestKey, fam.Amanda.ToString(), null, 2, 12));

        // Blank search query is 400.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/gifs/search?q=%20%20");
            s.StatusCodeShouldBe(400);
        });

        // Search returns results.
        var search = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/gifs/search?q=thumbs+up");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<GifPage>()!;
        search.Items.ShouldHaveSingleItem().Id.ShouldBe("gif-2");
        f.Klipy.Calls.Last().ShouldBe(new KlipyCall("search", TestKey, fam.Amanda.ToString(), "thumbs up", 1, 24));

        // Upstream outage returns 502 without leaking the app key.
        f.Klipy.Unavailable = true;
        var err = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/gifs/trending");
            s.StatusCodeShouldBe(502);
        });
        (await err.ReadAsTextAsync()).ShouldNotContain(TestKey);
    }

    [Fact]
    public void klipy_parser_supports_v1_and_tenor_compat_and_filters_untrusted_urls()
    {
        using var v1Doc = JsonDocument.Parse("""
        {
          "data": {
            "has_next": true,
            "data": [
              {
                "id": "101",
                "title": "Cat Wave",
                "file": {
                  "hd": { "gif": { "url": "https://static.klipy.com/cat-hd.gif", "width": 480, "height": 360 } },
                  "sm": { "gif": { "url": "https://static.klipy.com/cat-sm.gif", "width": 200, "height": 150 } }
                }
              },
              {
                "id": "102",
                "title": "Untrusted Host",
                "file": {
                  "hd": { "gif": { "url": "https://evil.example/cat.gif", "width": 100, "height": 100 } }
                }
              },
              {
                "id": "103",
                "title": "Insecure Scheme",
                "file": {
                  "hd": { "gif": { "url": "http://static.klipy.com/cat.gif", "width": 100, "height": 100 } }
                }
              }
            ]
          }
        }
        """);
        var v1Page = KlipyClient.ParsePage(v1Doc.RootElement, 1);
        v1Page.HasNext.ShouldBeTrue();
        var item = v1Page.Items.ShouldHaveSingleItem();
        item.Id.ShouldBe("101");
        item.Title.ShouldBe("Cat Wave");
        item.Url.ShouldBe("https://static.klipy.com/cat-hd.gif");
        item.PreviewUrl.ShouldBe("https://static.klipy.com/cat-sm.gif");

        using var tenorDoc = JsonDocument.Parse("""
        {
          "has_next": false,
          "results": [
            {
              "id": "t1",
              "content_description": "High Five",
              "media_formats": {
                "gif": { "url": "https://media.klipy.com/hf.gif", "dims": [400, 225] },
                "tinygif": { "url": "https://media.klipy.com/hf-tiny.gif", "dims": [160, 90] }
              }
            }
          ]
        }
        """);
        var tenorPage = KlipyClient.ParsePage(tenorDoc.RootElement, 1);
        tenorPage.HasNext.ShouldBeFalse();
        var t = tenorPage.Items.ShouldHaveSingleItem();
        t.Id.ShouldBe("t1");
        t.Url.ShouldBe("https://media.klipy.com/hf.gif");
        t.PreviewUrl.ShouldBe("https://media.klipy.com/hf-tiny.gif");
        t.Width.ShouldBe(400);
        t.PreviewHeight.ShouldBe(90);
    }
}
