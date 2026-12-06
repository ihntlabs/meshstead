using Meshstead.Voice;
using Microsoft.Extensions.Configuration;

namespace Meshstead.Core.Tests.Voice;

public class VoiceDefaultsTests
{
    [Fact]
    public void Read_loads_configuration_and_ToString_omits_secrets()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Meshstead:Voice:SttEnabled"] = "true",
                ["Meshstead:Voice:SttKind"] = "elevenlabs",
                ["Meshstead:Voice:SttModel"] = "scribe_v1",
                ["Meshstead:Voice:TtsEnabled"] = "true",
                ["Meshstead:Voice:TtsKind"] = "elevenlabs",
                ["Meshstead:Voice:TtsModel"] = "eleven_turbo_v2_5",
                ["Meshstead:Voice:TtsVoice"] = "BVA1oNX6xZt6o7QaUwxr",
                ["Meshstead:Voice:ElevenLabsApiKey"] = "sk_el_secret_value_12345",
            })
            .Build();

        var defaults = VoiceDefaults.Read(config);

        defaults.HasAnyConfig.ShouldBeTrue();
        defaults.SttEnabled.ShouldBeTrue();
        defaults.TtsEnabled.ShouldBeTrue();
        defaults.EffectiveApiKey(VoiceProviderKinds.ElevenLabs, isTts: false).ShouldBe("sk_el_secret_value_12345");
        defaults.EffectiveApiKey(VoiceProviderKinds.ElevenLabs, isTts: true).ShouldBe("sk_el_secret_value_12345");
        defaults.EffectiveApiKey(VoiceProviderKinds.OpenAiCustom, isTts: true).ShouldBeNull();
        defaults.AllApiKeys().ShouldBe(["sk_el_secret_value_12345"]);
        defaults.ToString().ShouldNotContain("sk_el_secret_value_12345");
    }
}
