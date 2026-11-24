using Meshstead.Sandbox.Protocol;

namespace Meshstead.Core.Tests.Git;

/// <summary>
/// The commit name and email a connection may carry (gh in the workspace, Task 1): one line of printable ASCII with no angle
/// bracket, bounded, and for an email one at-sign and no space. The core checks what a kind's check answered and the sandbox checks
/// it again before it becomes Git's own configuration, so both read it with this one rule.
/// </summary>
public sealed class CommitIdentityTests
{
    public static readonly TheoryData<string, string?, bool> Names = new()
    {
        { "a login", "octocat", true },
        { "words", "Octo Cat Jr.", true },
        { "the longest", new string('a', 100), true },
        { "the first and last printable characters", "a ~", true },
        { "null", null, false },
        { "empty", "", false },
        { "one over the longest", new string('a', 101), false },
        { "a line feed", "a\nb", false },
        { "a carriage return", "a\rb", false },
        { "an opening bracket", "a<b", false },
        { "a closing bracket", "a>b", false },
        { "a letter outside ASCII", "café", false },
        { "a tab", "a\tb", false },
        { "a delete character", "a\u007fb", false },
        { "a null character", "a\0b", false },
    };

    [Theory]
    [MemberData(nameof(Names))]
    public void a_commit_name_is_one_line_of_printable_ascii(string situation, string? name, bool usable) =>
        CommitIdentity.IsName(name).ShouldBe(usable, situation);

    public static readonly TheoryData<string, string?, bool> Emails = new()
    {
        { "a noreply address", "1+octocat@users.noreply.github.com", true },
        { "the longest", new string('a', 252) + "@b", true },
        { "null", null, false },
        { "empty", "", false },
        { "one over the longest", new string('a', 253) + "@b", false },
        { "a line feed", "a@b\n", false },
        { "an opening bracket", "a<@b", false },
        { "a closing bracket", "a@b>", false },
        { "a letter outside ASCII", "café@b", false },
        { "a tab", "a\t@b", false },
        { "a space", "a b@c", false },
        { "no at-sign", "octocat", false },
        { "two at-signs", "a@b@c", false },
    };

    [Theory]
    [MemberData(nameof(Emails))]
    public void a_commit_email_is_one_address_of_printable_ascii(string situation, string? email, bool usable) =>
        CommitIdentity.IsEmail(email).ShouldBe(usable, situation);

    [Fact]
    public void the_bounds_are_pinned()
    {
        CommitIdentity.MaxName.ShouldBe(100);
        CommitIdentity.MaxEmail.ShouldBe(254);
    }
}
