using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Meshstead.TestSupport;

/// <summary>
/// The provider's API as <c>gh</c> 2.105.0 asks it, behind <see cref="TestGitServer"/>'s one listener. The two API hosts answer only
/// <c>Bearer</c> one of two made-up tokens, each its own account's; every other credential is a 401. The GraphQL answers are canned by operation name, recorded from a
/// run of that <c>gh</c> against a fake server; an operation it has no answer for is a 404, so a newer <c>gh</c> that asks something else
/// fails here. A job's log answers a 302 to a host of no provider's, which serves it and wants no credential. Every request is recorded with
/// the credential it carried and the names of its headers.
/// </summary>
public sealed class TestGitHubApi(string token)
{
    /// <summary>A second made-up token, another account's: whose credential signed a request shows in what the API answers.</summary>
    public const string SecondToken = "ztk-PLAIN-git-second-4Mn8Bv2Cx6Yz1Qk3Wd5E";

    /// <summary>The size of a job's log and of the largest upload: 64 MiB.</summary>
    public const int LogBytes = 64 * 1024 * 1024;

    private const int BlockBytes = 1024 * 1024;

    private static readonly byte[] Block = MakeBlock();

    private static readonly Lazy<string> LogHashOnce = new(() =>
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var i = 0; i < LogBytes / BlockBytes; i++) hash.AppendData(Block);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    });

    /// <summary>One request as it arrived.</summary>
    public sealed record Seen(string Host, string Method, string Target, string? Authorization, IReadOnlyList<string> HeaderNames, string? Operation);

    private readonly object _gate = new();
    private readonly List<Seen> _seen = [];
    private TaskCompletionSource? _hold;
    private TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The first account's credential, as the API hosts take it.</summary>
    public string ExpectedAuthorization => $"Bearer {token}";

    private string? LoginOf(string authorization) =>
        authorization == ExpectedAuthorization ? "octocat" : authorization == $"Bearer {SecondToken}" ? "hubot" : null;

    /// <summary>Every request in arrival order.</summary>
    public IReadOnlyList<Seen> Requests
    {
        get { lock (_gate) return [.. _seen]; }
    }

    /// <summary>The log's SHA-256.</summary>
    public string LogHash => LogHashOnce.Value;

    /// <summary>The SHA-256 of the last upload, and how many bytes it was.</summary>
    public (string Hash, long Bytes)? LastUpload { get; private set; }

    /// <summary>The next log stops after its first part until <see cref="ReleaseLog"/>; the task completes once that part is sent.</summary>
    public Task HoldLog()
    {
        _hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return _reached.Task;
    }

    public void ReleaseLog()
    {
        _hold?.TrySetResult();
        _hold = null;
    }

    private static byte[] MakeBlock()
    {
        var block = new byte[BlockBytes];
        new Random(20261124).NextBytes(block);
        return block;
    }

    private static readonly Dictionary<string, object> GraphQl = Canned();

    private static Dictionary<string, object> Canned()
    {
        var repository = new
        {
            id = "R_1", databaseId = 1, name = "work", owner = new { login = "octo" }, hasIssuesEnabled = true, description = "", hasWikiEnabled = false,
            viewerPermission = "WRITE", defaultBranchRef = new { name = "main" }, mergeCommitAllowed = true, rebaseMergeAllowed = true, squashMergeAllowed = true,
        };
        var pull = new
        {
            id = "PR_1", number = 1, title = "a change", state = "OPEN", body = "b", url = "https://github.com/octo/work/pull/1",
            author = new { login = "octocat", id = "U_1", name = "Octo" }, isDraft = false, mergeable = "MERGEABLE", mergeStateStatus = "CLEAN",
            baseRefName = "main", headRefName = "feature", headRefOid = new string('0', 40), isCrossRepository = false,
            headRepositoryOwner = new { id = "U_2", login = "octo", name = "Octo" }, headRepository = new { id = "R_1", name = "work" },
            commits = new { totalCount = 1, nodes = Array.Empty<object>() }, additions = 1, deletions = 0,
        };
        var noMore = new { hasNextPage = false, endCursor = "" };
        return new(StringComparer.Ordinal)
        {
            ["Viewer"] = new { viewer = new { login = "octocat" } },
            ["RepositoryInfo"] = new { repository },
            ["PullRequestForBranch"] = new { repository = new { pullRequests = new { nodes = Array.Empty<object>() }, defaultBranchRef = new { name = "main" } } },
            ["PullRequestCreate"] = new { createPullRequest = new { pullRequest = new { id = "PR_1", url = "https://github.com/octo/work/pull/1" } } },
            ["PullRequestByNumber"] = new { repository = new { pullRequest = pull } },
            ["PullRequestProjectItems"] = new { repository = new { pullRequest = new { projectItems = new { totalCount = 0, nodes = Array.Empty<object>(), pageInfo = noMore } } } },
            ["PullRequestList"] = new { repository = new { pullRequests = new { totalCount = 1, nodes = new[] { pull }, pageInfo = noMore } } },
            ["PullRequest_fields"] = new
            {
                PullRequest = new { fields = new[] { new { name = "id" } } }, StatusCheckRollupContextConnection = new { fields = new[] { new { name = "nodes" } } },
            },
            ["PullRequest_fields2"] = new { WorkflowRun = new { fields = new[] { new { name = "event" } } } },
            ["PullRequestMerge"] = new { mergePullRequest = new { clientMutationId = (string?)null } },
            ["RepositoryReleaseByTag"] = new { repository = new { release = new { databaseId = 7, isDraft = false } } },
        };
    }

    public async Task HandleAsync(HttpContext ctx)
    {
        var host = ctx.Request.Host.Host;
        var path = ctx.Request.Path.Value ?? "/";
        string? body = null, operation = null;
        if (host == TestGitServer.ApiHost && path == "/graphql")
        {
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            body = await reader.ReadToEndAsync(ctx.RequestAborted);
            using var json = JsonDocument.Parse(body);
            operation = Regex.Match(json.RootElement.GetProperty("query").GetString() ?? "", @"(?:query|mutation)\s+(\w+)").Groups[1].Value;
        }
        var authorization = ctx.Request.Headers.Authorization.ToString();
        lock (_gate)
            _seen.Add(new(host, ctx.Request.Method, path + (ctx.Request.QueryString.Value ?? ""), authorization.Length > 0 ? authorization : null,
                [.. ctx.Request.Headers.Keys.Order(StringComparer.OrdinalIgnoreCase)], operation));

        if (host == TestGitServer.LogsHost)
        {
            await LogAsync(ctx);
            return;
        }
        if (LoginOf(authorization) is not { } login)
        {
            await JsonAsync(ctx, StatusCodes.Status401Unauthorized, new { message = "Bad credentials" });
            return;
        }

        switch (host, ctx.Request.Method, path)
        {
            case (TestGitServer.ApiHost, "GET", "/user"):
                await JsonAsync(ctx, StatusCodes.Status200OK, new { login, id = 583231 });
                break;
            case (TestGitServer.ApiHost, "POST", "/graphql") when GraphQl.TryGetValue(operation!, out var data):
                await JsonAsync(ctx, StatusCodes.Status200OK, new { data });
                break;
            case (TestGitServer.ApiHost, "GET", "/repos/octo/work/actions/jobs/1/logs"):
                ctx.Response.StatusCode = StatusCodes.Status302Found;
                ctx.Response.Headers.Location = $"https://{TestGitServer.LogsHost}/x?sig=1";
                ctx.Response.ContentLength = 0;
                break;
            case (TestGitServer.ApiHost, "GET", "/repos/octo/work/releases/tags/v1"):
                await JsonAsync(ctx, StatusCodes.Status200OK, new
                {
                    id = 7, tag_name = "v1", draft = false, assets = Array.Empty<object>(),
                    upload_url = $"https://{TestGitServer.UploadsHost}/repos/octo/work/releases/7/assets{{?name,label}}",
                });
                break;
            case (TestGitServer.UploadsHost, "POST", "/repos/octo/work/releases/7/assets"):
                await UploadAsync(ctx);
                break;
            default:
                await JsonAsync(ctx, StatusCodes.Status404NotFound, new { message = $"the fixture has no answer for {operation ?? path}" });
                break;
        }
    }

    private async Task LogAsync(HttpContext ctx)
    {
        ctx.Response.ContentType = "text/plain";
        ctx.Response.ContentLength = LogBytes;
        try
        {
            for (var i = 0; i < LogBytes / BlockBytes; i++)
            {
                await ctx.Response.Body.WriteAsync(Block, ctx.RequestAborted);
                if (i > 0 || _hold is not { } hold) continue;
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                _reached.TrySetResult();
                await hold.Task.WaitAsync(ctx.RequestAborted);
            }
        }
        catch (OperationCanceledException)
        {
            // The download was cut: its end is the row's own evidence.
        }
    }

    private async Task UploadAsync(HttpContext ctx)
    {
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[BlockBytes];
        var bytes = 0L;
        int n;
        while ((n = await ctx.Request.Body.ReadAsync(buffer, ctx.RequestAborted)) > 0)
        {
            hash.AppendData(buffer, 0, n);
            bytes += n;
        }
        LastUpload = (Convert.ToHexStringLower(hash.GetHashAndReset()), bytes);
        await JsonAsync(ctx, StatusCodes.Status201Created, new { id = 1, name = ctx.Request.Query["name"].ToString(), state = "uploaded" });
    }

    private static async Task JsonAsync(HttpContext ctx, int status, object answer)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(answer);
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.ContentLength = bytes.Length;
        await ctx.Response.Body.WriteAsync(bytes, ctx.RequestAborted);
    }
}
