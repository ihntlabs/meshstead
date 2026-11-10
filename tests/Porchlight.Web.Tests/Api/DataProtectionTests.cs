using Microsoft.AspNetCore.DataProtection;

namespace Porchlight.Web.Tests.Api;

[Collection("porchlight")]
public class DataProtectionTests(PorchlightFixture f)
{
    /// <summary>Sign-in cookies must survive a restart of a read-only container, so keys live in the data volume.</summary>
    [Fact]
    public void data_protection_keys_persist_in_the_data_dir()
    {
        var protector = f.Host.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("test");
        protector.Unprotect(protector.Protect("hello")).ShouldBe("hello");

        var keys = Path.Combine(f.DataDir, "keys");
        Directory.Exists(keys).ShouldBeTrue();
        Directory.GetFiles(keys, "key-*.xml").ShouldNotBeEmpty();
    }
}
