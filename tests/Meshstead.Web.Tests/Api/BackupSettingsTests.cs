using Microsoft.Extensions.Configuration;
using Wolverine;

namespace Meshstead.Web.Tests.Api;

/// <summary>The one retention number: read without throwing on what compose passes, and driving dead-letter expiry.</summary>
public class BackupSettingsTests
{
    private static BackupSettings Read(params (string Key, string? Value)[] values) =>
        BackupSettings.Read(new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>($"{BackupSettings.Section}:{v.Key}", v.Value)))
            .Build());

    [Fact]
    public void an_empty_off_box_value_is_no_off_box_copy()
    {
        // Compose passes an empty string when MESHSTEAD_BACKUP_OFFBOX is unset; reading it must not stop startup.
        Read(("OffBox", "")).OffBox.ShouldBeFalse();
        Read(("OffBox", "yes please")).OffBox.ShouldBeFalse();
        Read().OffBox.ShouldBeFalse();
        // Control: the value compose passes when it is set.
        Read(("OffBox", "true")).OffBox.ShouldBeTrue();
    }

    [Theory]
    [InlineData("true", "true", true)]
    [InlineData("", "true", true)]
    [InlineData("true", "", true)]
    [InlineData("", "", false)]
    [InlineData(null, null, false)]
    [InlineData(null, "true", true)]
    public void either_off_box_name_set_is_an_off_box_copy(string? current, string? legacy, bool expected)
    {
        // Compose passes "true" for each of MESHSTEAD_BACKUP_OFFBOX and the older PORCHLIGHT_BACKUP_OFFBOX, or an empty string;
        // both set must not read as one garbled value.
        Read(("OffBox", current), ("LegacyOffBox", legacy)).OffBox.ShouldBe(expected);
    }

    [Fact]
    public void days_default_to_fourteen_and_a_bad_number_stops_startup()
    {
        Read().Days.ShouldBe(14);
        Read(("Days", "")).Days.ShouldBe(14);
        Read(("Days", "30")).Days.ShouldBe(30);
        Should.Throw<InvalidOperationException>(() => Read(("Days", "two weeks")));
        Should.Throw<InvalidOperationException>(() => Read(("Days", "0")));
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("365", 365)]
    [InlineData("007", 7)]
    public void the_days_the_scripts_keep_are_accepted(string value, int days) => Read(("Days", value)).Days.ShouldBe(days);

    [Theory]
    [InlineData("366")]
    [InlineData("400")]
    [InlineData("1000")]
    [InlineData("+7")]
    [InlineData(" 7")]
    [InlineData("7 ")]
    [InlineData("-7")]
    [InlineData("7.0")]
    [InlineData("1,4")]
    [InlineData("99999999999")]
    [InlineData("0007")]
    public void days_the_scripts_refuse_stop_startup_as_other_bad_numbers_do(string value)
    {
        // With 400 the app used to start, and both scripts exited 2 every night, so no backup was made at all.
        Should.Throw<InvalidOperationException>(() => Read(("Days", value)));
    }
}

[Collection("meshstead")]
public class DeadLetterExpiryTests(MeshsteadFixture f)
{
    [Fact]
    public void dead_letters_expire_with_the_backups()
    {
        var durability = f.Host.Services.GetRequiredService<WolverineOptions>().Durability;
        durability.DeadLetterQueueExpirationEnabled.ShouldBeTrue();
        durability.DeadLetterQueueExpiration.ShouldBe(TimeSpan.FromDays(f.Host.Services.GetRequiredService<BackupSettings>().Days));
        f.Host.Services.GetRequiredService<BackupSettings>().Days.ShouldBe(14);
    }
}
