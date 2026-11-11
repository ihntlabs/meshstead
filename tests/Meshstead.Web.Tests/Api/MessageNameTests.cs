using System.Reflection;
using Meshstead.Messages;
using Meshstead.Turns;
using Wolverine.Attributes;
using Wolverine.Util;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// Durable and scheduled messages are stored by name. A message type's name must not change when the type
/// is renamed or moved, or messages already queued are stranded; so each carries an explicit, versioned alias.
/// </summary>
public class MessageNameTests
{
    [Theory]
    [InlineData(typeof(DecideNext), "meshstead.turn.decide.v1")]
    [InlineData(typeof(CompactThread), "meshstead.turn.compact.v1")]
    [InlineData(typeof(CheckTurn), "meshstead.turn.check.v1")]
    [InlineData(typeof(ResumeTurn), "meshstead.turn.resume.v1")]
    [InlineData(typeof(ExpireApproval), "meshstead.approval.expire.v1")]
    // RunTurn keeps the name messages already queued under it carry.
    [InlineData(typeof(RunTurn), "Meshstead.Turns.RunTurn")]
    public void new_messages_have_stable_names(Type type, string name) =>
        type.ToMessageTypeName().ShouldBe(name);

    [Fact]
    public void every_durable_message_type_carries_an_alias()
    {
        Assembly[] assemblies = [typeof(RunTurn).Assembly, typeof(Meshstead.Tools.ToolsModule).Assembly, typeof(IThreadMessage).Assembly];
        var durable = assemblies.SelectMany(a => a.GetTypes())
            .Where(t => t is { IsAbstract: false, IsInterface: false })
            .Where(t => typeof(IThreadMessage).IsAssignableFrom(t) || t == typeof(ExecuteTool))
            .Where(t => t != typeof(RunTurn))
            .ToList();
        // The guard would pass on an empty list.
        durable.ShouldContain(typeof(DecideNext));
        durable.ShouldContain(typeof(CompactThread));
        durable.ShouldContain(typeof(ExecuteTool));
        durable.ShouldContain(typeof(ResumeTurn));
        durable.ShouldContain(typeof(ExpireApproval));

        var missing = durable
            .Where(t => t.GetCustomAttribute<MessageIdentityAttribute>() is not { Alias: { } alias }
                        || !alias.StartsWith("meshstead.", StringComparison.Ordinal) || !alias.EndsWith(".v1", StringComparison.Ordinal))
            .Select(t => t.FullName)
            .ToList();
        missing.ShouldBeEmpty("These durable message types need [MessageIdentity(\"meshstead.<area>.<name>.v1\")]");
    }
}
