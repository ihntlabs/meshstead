using Marten;
using Meshstead.Boards;
using Meshstead.Messages;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Boards;

public sealed record AcceptanceCriterionInput(Guid? Id, string Text, bool Checked);

public sealed record UpdateCard(
    string? Title = null,
    string? Description = null,
    CardPriority? Priority = null,
    IReadOnlyList<string>? Labels = null,
    IReadOnlyList<string>? AcceptanceCriteria = null,
    IReadOnlyList<AcceptanceCriterionInput>? Criteria = null,
    IReadOnlyList<string>? CheckCriteria = null,
    IReadOnlyList<string>? UncheckCriteria = null);

public static class UpdateCardEndpoint
{
    public sealed record LoadedUpdate(WorkCard Card, IReadOnlyList<WorkCardCommentRecord> Comments);

    public static async Task<(ProblemDetails, LoadedUpdate?)> LoadAsync(
        Guid boardId,
        Guid cardId,
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, _, card) = await BoardAccess.LoadCardAsync(boardId, cardId, caller, session, snapshots, ct);
        if (card is null)
            return (problem, null);
        var comments = await BoardStore.LoadCommentsForCardAsync(session, card.Id, ct);
        return (problem, new LoadedUpdate(card, comments));
    }

    public static ProblemDetails Validate(
        UpdateCard cmd,
        [NotBody] LoadedUpdate loaded,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        var card = loaded.Card;
        if (cmd is null)
            return Refusals.BadRequest("Update body is required.");
        if (cmd.Priority is { } p && !Enum.IsDefined(p))
            return Refusals.BadRequest("Invalid priority.");

        var now = clock.GetUtcNow();
        var actor = CardActor.Person(caller.Id, caller.DisplayName);

        if (cmd.Criteria is not null)
        {
            var nextCriteria = new List<AcceptanceCriterion>();
            foreach (var item in cmd.Criteria)
            {
                if (string.IsNullOrWhiteSpace(item.Text)) continue;
                var trimmed = item.Text.Trim();
                if (trimmed.Length > WorkCard.MaxCriterionChars)
                    return Refusals.BadRequest($"Each acceptance criterion can be at most {WorkCard.MaxCriterionChars} characters.");
                nextCriteria.Add(new AcceptanceCriterion
                {
                    Id = item.Id is { } id && id != Guid.Empty ? id : Guid.NewGuid(),
                    Text = trimmed,
                    Checked = item.Checked,
                });
            }
            if (nextCriteria.Count > WorkCard.MaxCriteria)
                return Refusals.BadRequest($"A card can have at most {WorkCard.MaxCriteria} acceptance criteria.");
            card.AcceptanceCriteria = nextCriteria;
            card.UpdatedAt = now;
            card.RecordAudit("criteria_updated", actor, $"Updated acceptance criteria ({nextCriteria.Count(c => c.Checked)}/{nextCriteria.Count} checked)", now);
        }

        var spec = new CardUpdateSpec(
            cmd.Title,
            cmd.Description,
            cmd.Priority,
            cmd.Labels,
            cmd.Criteria is null ? cmd.AcceptanceCriteria : null,
            cmd.CheckCriteria,
            cmd.UncheckCriteria);

        var err = BoardStore.ApplyUpdate(card, spec, actor, now);
        return err is null ? WolverineContinue.NoProblems : Refusals.BadRequest(err);
    }

    [WolverinePut("/api/boards/{boardId:guid}/cards/{cardId:guid}")]
    public static (WorkCardView, Update<WorkCard>, BoardChangedNotice) Put(
        Guid boardId,
        Guid cardId,
        UpdateCard cmd,
        [NotBody] Person caller,
        [NotBody] LoadedUpdate loaded) =>
        (WorkCardView.Of(loaded.Card, loaded.Comments), Storage.Update(loaded.Card), new BoardChangedNotice(loaded.Card.OrgId, loaded.Card.BoardId, BoardChangeKinds.CardUpdated, loaded.Card.Id));
}
