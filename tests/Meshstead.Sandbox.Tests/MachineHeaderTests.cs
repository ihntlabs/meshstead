using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Tests;

/// <summary>The machine header's text: exactly <c>n=0</c> or <c>n=1</c>, the same text the container label keeps.</summary>
public class MachineHeaderTests
{
    [Fact]
    public void the_name_and_the_two_values_are_pinned()
    {
        MachineHeader.Name.ShouldBe("Meshstead-Machine");
        MachineHeader.Format(false).ShouldBe("n=0");
        MachineHeader.Format(true).ShouldBe("n=1");
        SealFlags.MachineLabel.ShouldBe("meshstead.machine");
    }

    [Theory]
    [InlineData("n=0", true, false)]
    [InlineData("n=1", true, true)]
    [InlineData("n=2", false, false)]
    [InlineData("n=", false, false)]
    [InlineData("n=11", false, false)]
    [InlineData("n=1\n", false, false)]
    [InlineData(" n=1", false, false)]
    [InlineData("N=1", false, false)]
    [InlineData("", false, false)]
    [InlineData(null, false, false)]
    public void only_n_0_and_n_1_parse(string? value, bool valid, bool containers)
    {
        MachineHeader.TryParse(value, out var parsed).ShouldBe(valid);
        parsed.ShouldBe(containers);
        if (valid) MachineHeader.Format(parsed).ShouldBe(value);
    }
}
