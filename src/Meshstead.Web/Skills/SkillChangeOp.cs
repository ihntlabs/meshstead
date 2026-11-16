using Marten;
using Meshstead.Skills;
using Wolverine.Marten;

namespace Meshstead.Web.Skills;

/// <summary>
/// A <see cref="SkillChange"/> (Core's, which knows no Wolverine) as the Marten operation an endpoint returns: Wolverine stages it
/// in the session that loaded the documents and commits it with the endpoint's one commit.
/// </summary>
public sealed class SkillChangeOp(SkillChange change) : IMartenOp
{
    public SkillChange Change => change;

    public void Execute(IDocumentSession session) => change.Apply(session);
}
