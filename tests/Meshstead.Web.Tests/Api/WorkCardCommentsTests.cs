using System.Text.Json;
using System.Text.Json.Serialization;
using Marten;
using Meshstead.Boards;
using Meshstead.Orgs;
using Meshstead.Web.Boards;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public sealed class WorkCardCommentsTests(MeshsteadFixture f) : IAsyncLifetime
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public ValueTask InitializeAsync() => new(f.ResetAsync());
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task posting_comments_stores_standalone_records_and_returns_ordered_comments()
    {
        var fam = await f.FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);

        var boardRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { name = "Delivery" }).ToUrl("/api/boards");
            s.StatusCodeShouldBe(201);
        });
        var board = JsonSerializer.Deserialize<BoardCreatedResponse>(await boardRes.ReadAsTextAsync(), WebJson)!.Board;

        var cardRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { title = "Extract comments" }).ToUrl($"/api/boards/{board.Id}/cards");
            s.StatusCodeShouldBe(201);
        });
        var card = JsonSerializer.Deserialize<CardCreatedResponse>(await cardRes.ReadAsTextAsync(), WebJson)!.Card;

        var firstRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { body = "First comment" }).ToUrl($"/api/boards/{board.Id}/cards/{card.Id}/comments");
            s.StatusCodeShouldBe(200);
        });
        var afterFirst = JsonSerializer.Deserialize<WorkCardView>(await firstRes.ReadAsTextAsync(), WebJson)!;
        afterFirst.Comments.Select(c => c.Body).ShouldBe(["First comment"]);

        var secondRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new { body = "Second comment" }).ToUrl($"/api/boards/{board.Id}/cards/{card.Id}/comments");
            s.StatusCodeShouldBe(200);
        });
        var afterSecond = JsonSerializer.Deserialize<WorkCardView>(await secondRes.ReadAsTextAsync(), WebJson)!;
        afterSecond.Comments.Select(c => c.Body).ShouldBe(["First comment", "Second comment"]);

        // Mutation endpoints preserve the full comment list on the returned WorkCardView.
        var updateRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { priority = CardPriority.High }).ToUrl($"/api/boards/{board.Id}/cards/{card.Id}");
            s.StatusCodeShouldBe(200);
        });
        var updated = JsonSerializer.Deserialize<WorkCardView>(await updateRes.ReadAsTextAsync(), WebJson)!;
        updated.Comments.Select(c => c.Body).ShouldBe(["First comment", "Second comment"]);

        // GET /api/boards/{boardId} loads all comments without N+1 and preserves order.
        var getRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url($"/api/boards/{board.Id}");
            s.StatusCodeShouldBe(200);
        });
        var detail = JsonSerializer.Deserialize<BoardDetailView>(await getRes.ReadAsTextAsync(), WebJson)!;
        detail.Cards.Single().Comments.Select(c => c.Body).ShouldBe(["First comment", "Second comment"]);

        // Database stores WorkCardCommentRecord rows while WorkCard.Comments remains empty.
        await using var q = f.Query();
        var storedCard = (await q.LoadAsync<WorkCard>(card.Id)).ShouldNotBeNull();
        storedCard.CommentCount.ShouldBe(2);
        storedCard.Comments.ShouldBeEmpty();

        var records = await q.Query<WorkCardCommentRecord>()
            .Where(c => c.OrgId == org && c.CardId == card.Id)
            .OrderBy(c => c.CreatedAt)
            .ToListAsync();
        records.Select(r => r.Body).ShouldBe(["First comment", "Second comment"]);
    }

    [Fact]
    public async Task comment_limit_is_enforced_from_comment_count()
    {
        var fam = await f.FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        var boardId = Guid.NewGuid();
        var cardId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Store(new WorkBoard
            {
                Id = boardId,
                OrgId = org,
                Name = "Capped",
                NameKey = "capped",
                LiveNameKey = "capped",
                Scope = Scope.Org(new OrgId(org)).ToString(),
                NextCardNumber = 2,
                CreatedAt = now,
                UpdatedAt = now,
            });
            session.Store(new WorkCard
            {
                Id = cardId,
                OrgId = org,
                BoardId = boardId,
                Number = 1,
                Title = "Full card",
                CommentCount = WorkCard.MaxComments,
                CreatedAt = now,
                UpdatedAt = now,
            });
            await session.SaveChangesAsync();
        }

        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { body = "One too many" }).ToUrl($"/api/boards/{boardId}/cards/{cardId}/comments");
            s.StatusCodeShouldBe(400);
        });
        (await res.ReadAsTextAsync()).ShouldContain($"at most {WorkCard.MaxComments} comments");
    }

    [Fact]
    public async Task deleting_a_card_deletes_its_comment_records()
    {
        var fam = await f.FamilyAsync();

        var boardRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { name = "Cleanup" }).ToUrl("/api/boards");
            s.StatusCodeShouldBe(201);
        });
        var board = JsonSerializer.Deserialize<BoardCreatedResponse>(await boardRes.ReadAsTextAsync(), WebJson)!.Board;

        var cardRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { title = "To delete" }).ToUrl($"/api/boards/{board.Id}/cards");
            s.StatusCodeShouldBe(201);
        });
        var card = JsonSerializer.Deserialize<CardCreatedResponse>(await cardRes.ReadAsTextAsync(), WebJson)!.Card;

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { body = "Should disappear" }).ToUrl($"/api/boards/{board.Id}/cards/{card.Id}/comments");
            s.StatusCodeShouldBe(200);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Delete.Url($"/api/boards/{board.Id}/cards/{card.Id}");
            s.StatusCodeShouldBe(204);
        });

        await using var q = f.Query();
        (await q.LoadAsync<WorkCard>(card.Id)).ShouldBeNull();
        (await q.Query<WorkCardCommentRecord>().CountAsync(c => c.CardId == card.Id)).ShouldBe(0);
    }

    [Fact]
    public async Task startup_migration_extracts_legacy_embedded_comments_idempotently()
    {
        var fam = await f.FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        var boardId = Guid.NewGuid();
        var cardId = Guid.NewGuid();
        var existingCommentId = Guid.NewGuid();
        var newLegacyCommentId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Store(new WorkBoard
            {
                Id = boardId,
                OrgId = org,
                Name = "Legacy",
                NameKey = "legacy",
                LiveNameKey = "legacy",
                Scope = Scope.Org(new OrgId(org)).ToString(),
                NextCardNumber = 2,
                CreatedAt = now,
                UpdatedAt = now,
            });
            session.Store(new WorkCardCommentRecord
            {
                Id = existingCommentId,
                OrgId = org,
                BoardId = boardId,
                CardId = cardId,
                AuthorKind = "Person",
                AuthorId = fam.Jeff.ToString(),
                AuthorName = "Jeff",
                Body = "Already migrated",
                CreatedAt = now.AddMinutes(-2),
            });
            session.Store(new WorkCard
            {
                Id = cardId,
                OrgId = org,
                BoardId = boardId,
                Number = 1,
                Title = "Legacy card",
                CommentCount = 0,
                CreatedAt = now.AddMinutes(-5),
                UpdatedAt = now,
                Comments =
                [
                    new CardComment
                    {
                        Id = existingCommentId,
                        AuthorKind = "Person",
                        AuthorId = fam.Jeff.ToString(),
                        AuthorName = "Jeff",
                        Body = "Already migrated",
                        CreatedAt = now.AddMinutes(-2),
                    },
                    new CardComment
                    {
                        Id = newLegacyCommentId,
                        AuthorKind = "Person",
                        AuthorId = fam.Amanda.ToString(),
                        AuthorName = "Amanda",
                        Body = "Still embedded",
                        CreatedAt = now.AddMinutes(-1),
                    },
                ],
            });
            await session.SaveChangesAsync();
        }

        var firstRun = await WorkCardCommentsUpgradeInitialData.RunAsync(f.Host.DocumentStore(), CancellationToken.None);
        firstRun.ShouldBe(1);

        var secondRun = await WorkCardCommentsUpgradeInitialData.RunAsync(f.Host.DocumentStore(), CancellationToken.None);
        secondRun.ShouldBe(0);

        await using var q = f.Query();
        var migratedCard = (await q.LoadAsync<WorkCard>(cardId)).ShouldNotBeNull();
        migratedCard.CommentCount.ShouldBe(2);
        migratedCard.Comments.ShouldBeEmpty();

        var records = await q.Query<WorkCardCommentRecord>()
            .Where(c => c.CardId == cardId)
            .OrderBy(c => c.CreatedAt)
            .ToListAsync();
        records.Select(r => r.Id).ShouldBe([existingCommentId, newLegacyCommentId]);
    }

    [Fact]
    public async Task erase_person_deletes_personal_board_comments_and_scrubs_shared_board_comments()
    {
        var fam = await f.FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        var target = fam.Amanda;
        var personalBoardId = Guid.NewGuid();
        var personalCardId = Guid.NewGuid();
        var personalCommentId = Guid.NewGuid();
        var sharedBoardId = Guid.NewGuid();
        var sharedCardId = Guid.NewGuid();
        var targetSharedCommentId = Guid.NewGuid();
        var jeffSharedCommentId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Store(new WorkBoard
            {
                Id = personalBoardId,
                OrgId = org,
                Name = "Personal Board",
                NameKey = "personal board",
                LiveNameKey = "personal board",
                Scope = Scope.Person(new PersonId(target)).ToString(),
                NextCardNumber = 2,
                CreatedByKind = "Person",
                CreatedById = target.ToString(),
                CreatedByName = "Amanda",
                CreatedAt = now,
                UpdatedAt = now,
            });
            session.Store(new WorkCard
            {
                Id = personalCardId,
                OrgId = org,
                BoardId = personalBoardId,
                Number = 1,
                Title = "Private card",
                CommentCount = 1,
                CreatedAt = now,
                UpdatedAt = now,
            });
            session.Store(new WorkCardCommentRecord
            {
                Id = personalCommentId,
                OrgId = org,
                BoardId = personalBoardId,
                CardId = personalCardId,
                AuthorKind = "Person",
                AuthorId = target.ToString(),
                AuthorName = "Amanda",
                Body = "Private note",
                CreatedAt = now,
            });

            session.Store(new WorkBoard
            {
                Id = sharedBoardId,
                OrgId = org,
                Name = "Shared Board",
                NameKey = "shared board",
                LiveNameKey = "shared board",
                Scope = Scope.Org(new OrgId(org)).ToString(),
                NextCardNumber = 2,
                CreatedByKind = "Person",
                CreatedById = fam.Jeff.ToString(),
                CreatedByName = "Jeff",
                CreatedAt = now,
                UpdatedAt = now,
            });
            session.Store(new WorkCard
            {
                Id = sharedCardId,
                OrgId = org,
                BoardId = sharedBoardId,
                Number = 1,
                Title = "Shared card",
                CommentCount = 2,
                CreatedAt = now,
                UpdatedAt = now,
            });
            session.Store(new WorkCardCommentRecord
            {
                Id = targetSharedCommentId,
                OrgId = org,
                BoardId = sharedBoardId,
                CardId = sharedCardId,
                AuthorKind = "Person",
                AuthorId = target.ToString(),
                AuthorName = "Amanda",
                Body = "Shared comment by erased user",
                CreatedAt = now,
            });
            session.Store(new WorkCardCommentRecord
            {
                Id = jeffSharedCommentId,
                OrgId = org,
                BoardId = sharedBoardId,
                CardId = sharedCardId,
                AuthorKind = "Person",
                AuthorId = fam.Jeff.ToString(),
                AuthorName = "Jeff",
                Body = "Shared comment by Jeff",
                CreatedAt = now.AddSeconds(1),
            });
            await session.SaveChangesAsync();
        }

        await f.Host.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(fam.Jeff);
                    s.Post.Url($"/api/admin/people/{target}/deactivate");
                    s.StatusCodeShouldBe(204);
                });
            }));

        await f.Host.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(fam.Jeff);
                    s.Post.Url($"/api/admin/people/{target}/erase");
                    s.StatusCodeShouldBe(202);
                });
            }));

        await using var q = f.Query();
        (await q.LoadAsync<WorkCardCommentRecord>(personalCommentId)).ShouldBeNull();
        (await q.Query<WorkCardCommentRecord>().CountAsync(c => c.BoardId == personalBoardId)).ShouldBe(0);

        var scrubbed = (await q.LoadAsync<WorkCardCommentRecord>(targetSharedCommentId)).ShouldNotBeNull();
        scrubbed.AuthorName.ShouldBe(Person.ErasedDisplayName);

        var preserved = (await q.LoadAsync<WorkCardCommentRecord>(jeffSharedCommentId)).ShouldNotBeNull();
        preserved.AuthorName.ShouldBe("Jeff");
    }
}
