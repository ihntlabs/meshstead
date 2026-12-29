using Marten;
using Marten.Schema;
using Meshstead.Boards;
using Microsoft.Extensions.Logging;

namespace Meshstead.Web.Boards;

/// <summary>
/// One-time idempotent startup migration extracting legacy embedded <see cref="WorkCard.Comments"/>
/// arrays into standalone <see cref="WorkCardCommentRecord"/> documents, updating
/// <see cref="WorkCard.CommentCount"/>, and clearing <see cref="WorkCard.Comments"/>.
/// </summary>
public sealed class WorkCardCommentsUpgradeInitialData(ILogger<WorkCardCommentsUpgradeInitialData> log) : IInitialData
{
    private const int BatchSize = 100;

    public async Task Populate(IDocumentStore store, CancellationToken cancellation) =>
        await RunAsync(store, cancellation, log);

    public static async Task<int> RunAsync(IDocumentStore store, CancellationToken ct, ILogger? log = null)
    {
        var schema = store.Options.DatabaseSchemaName;
        var cardTable = $"{schema}.mt_doc_workcard";

        var legacyCardIds = new List<Guid>();
        await using (var conn = store.Storage.Database.CreateConnection())
        {
            await conn.OpenAsync(ct);
            await using var select = conn.CreateCommand();
            select.CommandText = $"""
                SELECT id
                FROM {cardTable}
                WHERE jsonb_typeof(COALESCE(data->'Comments', data->'comments')) = 'array'
                  AND jsonb_array_length(COALESCE(data->'Comments', data->'comments')) > 0
                """;
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                legacyCardIds.Add(reader.GetGuid(0));
        }

        if (legacyCardIds.Count == 0)
            return 0;

        var migratedComments = 0;
        var migratedCards = 0;

        for (var offset = 0; offset < legacyCardIds.Count; offset += BatchSize)
        {
            var batchIds = legacyCardIds.Skip(offset).Take(BatchSize).ToArray();
            await using var session = store.LightweightSession();
            var cards = await session.LoadManyAsync<WorkCard>(ct, batchIds);
            var existingRecords = await session.Query<WorkCardCommentRecord>()
                .Where(c => batchIds.Contains(c.CardId))
                .ToListAsync(ct);

            var existingByCard = existingRecords
                .GroupBy(c => c.CardId)
                .ToDictionary(g => g.Key, g => g.Select(r => r.Id).ToHashSet());

            foreach (var card in cards)
            {
                if (card.Comments.Count == 0)
                    continue;

                if (!existingByCard.TryGetValue(card.Id, out var seenIds))
                {
                    seenIds = [];
                    existingByCard[card.Id] = seenIds;
                }

                foreach (var legacy in card.Comments)
                {
                    var commentId = legacy.Id != Guid.Empty ? legacy.Id : Guid.NewGuid();
                    if (!seenIds.Add(commentId))
                        continue;

                    session.Insert(new WorkCardCommentRecord
                    {
                        Id = commentId,
                        OrgId = card.OrgId,
                        BoardId = card.BoardId,
                        CardId = card.Id,
                        AuthorKind = legacy.AuthorKind,
                        AuthorId = legacy.AuthorId,
                        AuthorName = legacy.AuthorName,
                        Body = legacy.Body,
                        CreatedAt = legacy.CreatedAt,
                    });
                    migratedComments++;
                }

                card.CommentCount = seenIds.Count;
                card.Comments.Clear();
                session.Update(card);
                migratedCards++;
            }

            await session.SaveChangesAsync(ct);
        }

        log?.LogInformation(
            "Migrated {CommentCount} legacy embedded board card comments across {CardCount} cards into WorkCardCommentRecord.",
            migratedComments, migratedCards);

        return migratedComments;
    }
}
