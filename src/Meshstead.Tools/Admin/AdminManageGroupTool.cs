using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools.Admin;

/// <summary>
/// <c>admin_manage_group</c>: creates, updates, or deletes an <see cref="OrgGroup"/> with explicit single-call
/// admin approval (<see cref="ApprovalNeed"/> with <c>TurnKey = null</c> and <c>StandingKey = null</c>).
/// </summary>
public sealed partial class AdminManageGroupTool : ITool
{
    public const string Name = "admin_manage_group";
    public const string Group = AdminManageAgentTool.Group;

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonAlnumRun();

    private const string Schema = """
        {
          "type": "object",
          "required": ["action"],
          "properties": {
            "action": {
              "type": "string",
              "enum": ["create", "update", "delete"],
              "description": "Whether to create, update, or delete an org group."
            },
            "group_id": {
              "type": "string",
              "description": "Target OrgGroup GUID. Required for update and delete."
            },
            "name": {
              "type": "string",
              "description": "Group name (1–100 characters). Required for create; optional for update."
            },
            "description": {
              "type": ["string", "null"],
              "description": "Optional group description (up to 500 characters)."
            },
            "members": {
              "type": "array",
              "items": { "type": "string" },
              "description": "Person GUIDs who are members of this group."
            },
            "managers": {
              "type": "array",
              "items": { "type": "string" },
              "description": "Person GUIDs who are managers of this group."
            }
          }
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Create, update, or delete an organization group (requires explicit admin approval).",
        Schema,
        ToolEffect.Write,
        ToolLimits.Ordinary,
        Group: Group);

    private sealed record ValidatedPlan(
        string Action,
        OrgGroup? Existing,
        string? GroupName,
        string? Slug,
        bool HasDescription,
        string? Description,
        List<Guid>? Members,
        List<Guid>? Managers);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var (plan, failure) = await ValidateAsync(call.ArgumentsJson, ctx, services, ct);
        if (failure is not null)
            return ApprovalNeed.Fails(failure);

        return new ApprovalNeed(BuildSummary(plan!), Scope.Org(ctx.Org));
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = Visibility.Of(Workspaces.For(ctx).Scope);
        var (plan, failure) = await ValidateAsync(call.ArgumentsJson, ctx, services, ct);
        if (failure is not null)
            return ToolResult.Fail(failure, vis);

        var p = plan!;
        var db = services.GetRequiredService<IDocumentStore>();
        var clock = services.GetRequiredService<TimeProvider>();
        var now = clock.GetUtcNow();

        await using var session = db.LightweightSession();
        if (p.Action == "create")
        {
            var group = new OrgGroup
            {
                Id = Guid.NewGuid(),
                OrgId = ctx.Org.Value,
                Name = p.GroupName!,
                Slug = p.Slug!,
                Description = p.Description ?? "",
                Members = p.Members ?? [],
                Managers = p.Managers ?? [],
                CreatedAt = now,
                UpdatedAt = now,
            };
            session.Insert(group);
            await session.SaveChangesAsync(ct);

            return ToolResult.Ok(JsonSerializer.Serialize(new
            {
                action = "create",
                group_id = group.Id,
                name = group.Name,
                slug = group.Slug,
                description = group.Description,
                members = group.Members,
                managers = group.Managers,
            }, AdminToolHelpers.JsonOptions), vis);
        }

        if (p.Action == "update")
        {
            var group = p.Existing!;
            if (p.GroupName is not null)
            {
                group.Name = p.GroupName;
                group.Slug = p.Slug!;
            }
            if (p.HasDescription)
                group.Description = p.Description ?? "";
            if (p.Members is not null)
                group.Members = p.Members;
            if (p.Managers is not null)
                group.Managers = p.Managers;
            group.UpdatedAt = now;

            session.Store(group);
            await session.SaveChangesAsync(ct);

            return ToolResult.Ok(JsonSerializer.Serialize(new
            {
                action = "update",
                group_id = group.Id,
                name = group.Name,
                slug = group.Slug,
                description = group.Description,
                members = group.Members,
                managers = group.Managers,
            }, AdminToolHelpers.JsonOptions), vis);
        }

        // delete
        var target = p.Existing!;
        session.Delete<OrgGroup>(target.Id);

        var agents = await session.Query<AgentDefinition>()
            .Where(a => a.OrgId == ctx.Org.Value && a.GroupIds.Contains(target.Id))
            .ToListAsync(ct);
        foreach (var agent in agents)
        {
            agent.GroupIds.RemoveAll(id => id == target.Id);
            session.Store(agent);
        }

        var rooms = await session.Query<Room>()
            .Where(r => r.OrgId == ctx.Org.Value && r.GroupId == target.Id && r.DeletingAt == null)
            .ToListAsync(ct);
        foreach (var room in rooms)
        {
            room.GroupId = null;
            room.OpenToGroup = false;
            session.Store(room);
        }

        await session.SaveChangesAsync(ct);

        return ToolResult.Ok(JsonSerializer.Serialize(new
        {
            action = "delete",
            group_id = target.Id,
            name = target.Name,
        }, AdminToolHelpers.JsonOptions), vis);
    }

    private static string Slugify(string name)
    {
        var slug = NonAlnumRun().Replace(name.Trim().ToLowerInvariant(), "-").Trim('-');
        return slug.Length > OrgGroup.MaxSlugLength ? slug[..OrgGroup.MaxSlugLength].TrimEnd('-') : slug;
    }

    private static async Task<(ValidatedPlan? Plan, string? Failure)> ValidateAsync(
        string rawJson, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!AdminToolHelpers.TryParseObject(rawJson, out var root, out var parseErr))
            return (null, parseErr);

        var db = services.GetRequiredService<IDocumentStore>();
        await using var q = db.QuerySession();

        var (_, authError) = await AdminToolHelpers.AuthorizeActiveAdminAsync(ctx, q, "manage groups", ct);
        if (authError is not null)
            return (null, authError);

        if (!AdminToolHelpers.TryGetRequiredString(root, "action", out var action, out var actionErr))
            return (null, actionErr);

        if (action is not ("create" or "update" or "delete"))
            return (null, "Parameter \"action\" must be \"create\", \"update\", or \"delete\".");

        OrgGroup? existing = null;
        if (action is "update" or "delete")
        {
            if (!AdminToolHelpers.TryGetRequiredGuid(root, "group_id", out var groupId, out var gidErr))
                return (null, gidErr);

            existing = await q.LoadAsync<OrgGroup>(groupId, ct);
            if (existing is null || existing.OrgId != ctx.Org.Value)
                return (null, $"Group '{groupId}' does not exist in this organization.");
        }

        if (action == "delete")
            return (new ValidatedPlan(action, existing, null, null, false, null, null, null), null);

        string? groupName = null;
        string? slug = null;
        if (!AdminToolHelpers.TryGetOptionalString(root, "name", out var hasName, out var rawName, out var nameErr))
            return (null, nameErr);

        if (action == "create" && (!hasName || string.IsNullOrWhiteSpace(rawName)))
            return (null, "Parameter \"name\" is required.");

        if (hasName)
        {
            if (string.IsNullOrWhiteSpace(rawName))
                return (null, "Group name cannot be empty.");
            var trimmed = rawName.Trim();
            if (trimmed.Length > OrgGroup.MaxNameLength)
                return (null, $"Group name must be at most {OrgGroup.MaxNameLength} characters.");
            slug = Slugify(trimmed);
            if (string.IsNullOrEmpty(slug))
                return (null, "Group name must contain at least one letter or digit.");
            groupName = trimmed;

            var existingId = existing?.Id ?? Guid.Empty;
            var conflict = await q.Query<OrgGroup>()
                .Where(g => g.OrgId == ctx.Org.Value && g.Slug == slug && g.Id != existingId)
                .AnyAsync(ct);
            if (conflict)
                return (null, $"A group with slug '{slug}' already exists in this organization.");
        }

        if (!AdminToolHelpers.TryGetOptionalString(root, "description", out var hasDescription, out var description, out var descErr))
            return (null, descErr);
        if (hasDescription && description is { Length: > OrgGroup.MaxDescriptionLength })
            return (null, $"Group description must be at most {OrgGroup.MaxDescriptionLength} characters.");

        if (!AdminToolHelpers.TryGetOptionalGuidList(root, "members", out var hasMembers, out var members, out var memErr))
            return (null, memErr);
        if (!AdminToolHelpers.TryGetOptionalGuidList(root, "managers", out var hasManagers, out var managers, out var mgrErr))
            return (null, mgrErr);

        var allPersonIds = members.Concat(managers).Distinct().ToList();
        if (allPersonIds.Count > 0)
        {
            var foundPeople = await q.Query<Person>()
                .Where(p => p.OrgId == ctx.Org.Value && p.DisabledAt == null && allPersonIds.Contains(p.Id))
                .Select(p => p.Id)
                .ToListAsync(ct);
            var foundSet = foundPeople.ToHashSet();
            var missing = allPersonIds.FirstOrDefault(id => !foundSet.Contains(id));
            if (missing != Guid.Empty)
                return (null, $"Person '{missing}' does not exist or is deactivated in this organization.");
        }

        return (new ValidatedPlan(
            action,
            existing,
            groupName,
            slug,
            hasDescription,
            description?.Trim(),
            hasMembers ? members : null,
            hasManagers ? managers : null), null);
    }

    private static string BuildSummary(ValidatedPlan p)
    {
        var sb = new StringBuilder();
        switch (p.Action)
        {
            case "create":
                sb.Append($"Create group \"{p.GroupName}\"");
                if (p.Members is { Count: > 0 }) sb.Append($"\nMembers: {p.Members.Count}");
                if (p.Managers is { Count: > 0 }) sb.Append($"\nManagers: {p.Managers.Count}");
                break;
            case "update":
                sb.Append($"Update group \"{p.Existing!.Name}\" ({p.Existing.Id})");
                if (p.GroupName is not null && !string.Equals(p.GroupName, p.Existing.Name, StringComparison.Ordinal))
                    sb.Append($"\nNew name: \"{p.GroupName}\"");
                if (p.Members is not null) sb.Append($"\nMembers: {p.Members.Count}");
                if (p.Managers is not null) sb.Append($"\nManagers: {p.Managers.Count}");
                break;
            case "delete":
                sb.Append($"Delete group \"{p.Existing!.Name}\" ({p.Existing.Id})");
                break;
        }
        return sb.ToString();
    }
}
