using System.Globalization;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Protocol;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox;

/// <summary>
/// The service's routes. Everything a request names is checked here, before the runner is called: the workspace key,
/// a checkpoint id, a path, and the size of every text in UTF-8 bytes. Nothing a request carries (command, stdin, file
/// text, a path, output) is logged: only the workspace key, the operation, sizes and exit codes.
/// </summary>
static class SandboxApi
{
    public const string CouldNotRun = "The command could not be run.";
    public const string TookTooLong = "The file operation took too long.";
    public const string OperationFailed = "The file operation failed.";
    public const string NothingThere = ExportProblems.NothingThere;
    public const string NotAFile = ExportProblems.NotAFile;
    public const string NotAFolder = ExportProblems.NotAFolder;
    public const string CantBeRead = ExportProblems.CantBeRead;
    public const string IsALink = ExportProblems.IsALink;
    public const string TooLarge = ExportProblems.TooLarge;
    public const string Changed = ExportProblems.Changed;
    public static readonly string BadMax = ExportProblems.BadMax;
    /// <summary>The answer to a checkpoint asked for in a scratch workspace (<see cref="WorkspaceKey.ForScratch"/>).</summary>
    public const string ScratchTakesNoCheckpoint = "A scratch workspace takes no checkpoint.";
    public const string BadMachineHeader = "The " + MachineHeader.Name + " header must be exactly n=0 or n=1, once.";
    /// <summary>The answer to a machine header on a scratch workspace (<see cref="WorkspaceKey.ForScratch"/>): it is no machine.</summary>
    public const string ScratchTakesNoMachineHeader = "A scratch workspace takes no " + MachineHeader.Name + " header.";
    /// <summary>The answer to Git transport descriptors on a scratch workspace (<see cref="WorkspaceKey.ForScratch"/>): no descriptor, no broker.</summary>
    public const string ScratchTakesNoGitTransports = "A scratch workspace takes no Git transports.";
    /// <summary>The answer to secret environment variables on a scratch workspace (<see cref="WorkspaceKey.ForScratch"/>).</summary>
    public const string ScratchTakesNoSecrets = "A scratch workspace takes no secrets.";
    /// <summary>Virtual host URL injected for sandboxed Programmatic Tool Calling (Code Mode).</summary>
    public const string CodeModeUrl = "http://tools.meshstead.internal";
    /// <summary>Environment variable carrying the Code Mode base URL.</summary>
    public const string CodeModeUrlEnvVar = "MESHSTEAD_CODE_MODE_URL";
    /// <summary>Environment variable carrying the ephemeral per-command Code Mode bearer token.</summary>
    public const string CodeModeTokenEnvVar = "MESHSTEAD_CODE_MODE_TOKEN";
    /// <summary>The answer when a Code Mode token is supplied for a non-<c>p-</c>/non-<c>r-</c> workspace (e.g. scratch or MCP sandbox).</summary>
    public const string CodeModeRequiresWorkspace = "A Code Mode token is only allowed on person or room workspaces.";
    /// <summary>The answer when a Code Mode token fails length or character validation (never echoes the token).</summary>
    public static readonly string BadCodeModeToken =
        $"The Code Mode token must be {SandboxLimits.CodeModeMinTokenLength} to {SandboxLimits.CodeModeMaxTokenLength} URL-safe ASCII characters.";

    /// <summary>A write's stdout and stderr are only mkdir's and cat's complaints.</summary>
    private const int WriteOutputBytes = 64 * 1024;
    /// <summary>The size line (at most 20 digits and a newline), then one byte more than the largest file.</summary>
    private const int ReadOutputBytes = 21 + SandboxLimits.MaxFileBytes + 1;
    /// <summary>The longest size line an export prints: 20 digits and a newline.</summary>
    private const int SizeLineBytes = 21;

    public static void Map(WebApplication app)
    {
        var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Meshstead.Sandbox.Api");
        var time = app.Services.GetRequiredService<TimeProvider>();
        var v1 = app.MapGroup("/v1");
        // Before anything else: with no backend, every route that names a workspace is refused with the reason, before any work.
        if (app.Services.GetService<BackendChoice>() is { Kind: BackendKind.None } none) v1.AddEndpointFilter(RefuseWorkspaces(none.Reason));
        // Before any route's own check or call: the machine header of a request for a workspace, read once for all of them.
        v1.AddEndpointFilter(ReadMachineHeader);

        v1.MapGet("/status", (ISandboxRunner runner, EgressSockets egress, CancellationToken aborted) => Status(runner, egress, log, aborted));
        v1.MapGet("/workspaces", (ISandboxRunner runner, CancellationToken aborted) => ListWorkspaces(runner, log, aborted));
        v1.MapPost("/workspaces/{key}/runs", (string key, [FromBody] RunRequest? request, ISandboxRunner runner, CancellationToken aborted) =>
            Run(key, request, runner, log, time, aborted));
        v1.MapGet("/workspaces/{key}/files", (string key, [FromQuery] string? path, ISandboxRunner runner, IOptions<SandboxSettings> settings, CancellationToken aborted) =>
            ReadFile(key, path, runner, settings.Value, log, time, aborted));
        v1.MapPut("/workspaces/{key}/files", (string key, [FromQuery] string? path, [FromBody] WriteFileRequest? request, ISandboxRunner runner, IOptions<SandboxSettings> settings, CancellationToken aborted) =>
            WriteFile(key, path, request, runner, settings.Value, log, time, aborted));
        v1.MapPost("/workspaces/{key}/files/edit", (string key, [FromQuery] string? path, [FromBody] EditFileRequest? request, ISandboxRunner runner, IOptions<SandboxSettings> settings, CancellationToken aborted) =>
            EditFile(key, path, request, runner, settings.Value, log, time, aborted));
        v1.MapPost("/workspaces/{key}/search", (string key, [FromBody] SearchFilesRequest? request, ISandboxRunner runner, IOptions<SandboxSettings> settings, CancellationToken aborted) =>
            SearchFiles(key, request, runner, settings.Value, log, time, aborted));
        v1.MapPost("/workspaces/{key}/processes", (string key, [FromBody] StartProcessRequest? request, ISandboxRunner runner, CancellationToken aborted) =>
            StartProcess(key, request, runner, log, time, aborted));
        v1.MapGet("/workspaces/{key}/processes", (string key, ISandboxRunner runner, IOptions<SandboxSettings> settings, CancellationToken aborted) =>
            ListProcesses(key, runner, settings.Value, log, time, aborted));
        v1.MapGet("/workspaces/{key}/processes/{id}", (string key, string id, [FromQuery] int? tail, ISandboxRunner runner, IOptions<SandboxSettings> settings, CancellationToken aborted) =>
            GetProcess(key, id, tail, runner, settings.Value, log, time, aborted));
        v1.MapPost("/workspaces/{key}/processes/{id}/input", (string key, string id, [FromBody] ProcessInputRequest? request, ISandboxRunner runner, IOptions<SandboxSettings> settings, CancellationToken aborted) =>
            SendProcessInput(key, id, request, runner, settings.Value, log, time, aborted));
        v1.MapPost("/workspaces/{key}/processes/{id}/kill", (string key, string id, ISandboxRunner runner, IOptions<SandboxSettings> settings, CancellationToken aborted) =>
            KillProcess(key, id, runner, settings.Value, log, time, aborted));
        v1.MapGet("/workspaces/{key}/entries", (string key, [FromQuery] string? path, ISandboxRunner runner, IOptions<SandboxSettings> settings, CancellationToken aborted) =>
            ListEntries(key, path, runner, settings.Value, log, time, aborted));
        v1.MapGet("/workspaces/{key}/exports", (string key, [FromQuery(Name = ExportQuery.Path)] string? path, [FromQuery(Name = ExportQuery.Max)] string? max,
            ISandboxRunner runner, CancellationToken aborted) =>
            Export(key, path, max, runner, log, time, aborted));
        v1.MapGet("/workspaces/{key}/manifest", (string key, ISandboxRunner runner, IOptions<SandboxSettings> settings, CancellationToken aborted) =>
            Manifest(key, runner, settings.Value, log, time, aborted));
        v1.MapPost("/workspaces/{key}/checkpoints/{id}/restore", (string key, string id, [FromQuery(Name = RestoreQuery.ReplaceCopy)] bool? replaceCopy,
            ISandboxRunner runner, CancellationToken aborted) =>
            Restore(key, id, replaceCopy == true, runner, log, aborted));
        v1.MapGet("/workspaces/{key}/usage", (string key, ISandboxRunner runner, CancellationToken aborted) =>
            Usage(key, runner, log, aborted));
        v1.MapPost("/workspaces/{key}/stop", (string key, ISandboxRunner runner, CancellationToken aborted) =>
            Lifecycle("Stop", key, runner.StopAsync, log, aborted));
        v1.MapDelete("/workspaces/{key}", (string key, ISandboxRunner runner, CancellationToken aborted) =>
            Lifecycle("Delete", key, runner.DeleteWorkspaceAsync, log, aborted));
        v1.MapPost("/workspaces/{key}/checkpoints/delete", (string key, [FromBody] DeleteCheckpointsRequest? request, ISandboxRunner runner, CancellationToken aborted) =>
            DeleteCheckpoints(key, request, runner, log, aborted));
        v1.MapGet("/workspaces/{key}/zip", (string key, HttpContext http, ISandboxRunner runner, IOptions<SandboxSettings> settings) =>
            Zip(key, http, runner, settings.Value, log, time));
        v1.MapGet("/workspaces/{key}/ports", (string key, ISandboxRunner runner, CancellationToken aborted) =>
            ListPorts(key, runner, log, aborted));
        v1.MapGet("/workspaces/{key}/tcp/{port:int}", (string key, int port, HttpContext http, ISandboxRunner runner, CancellationToken aborted) =>
            OpenTcp(key, port, http, runner, log, aborted));
    }

    /// <summary>
    /// Reads <see cref="MachineHeader"/> on every route that names a workspace, before the runner is called. A value that is not
    /// exactly <c>n=0</c> or <c>n=1</c>, or two of them, is a 400, and so is any on a scratch workspace; nothing is done then. A valid one
    /// is handed to the runner (<see cref="ISandboxRunner.SetMachineFlag"/>); none at all hands it null, which leaves a machine as it is.
    /// A key that is not a key is left for the route's own 400.
    /// </summary>
    private static async ValueTask<object?> ReadMachineHeader(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (http.Request.RouteValues["key"] is not string key || !WorkspaceKey.IsValid(key)) return await next(context);
        bool? containers = null;
        // Present with nothing in it, with an empty value or with two is as wrong as a value that is not n=0 or n=1.
        if (http.Request.Headers.TryGetValue(MachineHeader.Name, out var values))
        {
            if (values.Count != 1 || !MachineHeader.TryParse(values[0], out var flag)) return BadRequest(BadMachineHeader);
            if (WorkspaceKey.IsScratch(key)) return BadRequest(ScratchTakesNoMachineHeader);
            containers = flag;
        }
        // A scratch key with a header was answered above; one with none has nothing to say.
        if (!WorkspaceKey.IsScratch(key))
            http.RequestServices.GetRequiredService<ISandboxRunner>().SetMachineFlag(key, containers);
        return await next(context);
    }

    /// <summary>
    /// A service with no backend (<see cref="BackendKind.None"/>) answers every route that names a workspace 503 with
    /// <c>{"error": reason}</c>, before the machine header is read or the runner is asked anything. <c>/status</c> is answered as usual.
    /// </summary>
    private static Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>> RefuseWorkspaces(string reason) =>
        (context, next) => context.HttpContext.Request.RouteValues.ContainsKey("key")
            || context.HttpContext.Request.Path.Equals("/v1/workspaces", StringComparison.OrdinalIgnoreCase)
            ? ValueTask.FromResult<object?>(TypedResults.Json(new { error = reason }, statusCode: StatusCodes.Status503ServiceUnavailable))
            : next(context);

    private static async Task<IResult> ListWorkspaces(ISandboxRunner runner, ILogger log, CancellationToken aborted)
    {
        try
        {
            var keys = await runner.ListWorkspacesAsync(aborted);
            log.LogInformation("Listed {Count} workspaces", keys.Count);
            return TypedResults.Ok(new WorkspaceList(keys));
        }
        catch (OperationCanceledException) when (aborted.IsCancellationRequested)
        {
            log.LogInformation("List workspaces was abandoned by the caller");
            return Problem(StatusCodes.Status500InternalServerError, CouldNotRun);
        }
        catch (Exception ex)
        {
            log.LogError("List workspaces failed: {ExceptionType}", ex.GetType().Name);
            return Problem(StatusCodes.Status500InternalServerError, CouldNotRun);
        }
    }

    private static async Task<IResult> Status(ISandboxRunner runner, EgressSockets egress, ILogger log, CancellationToken aborted)
    {
        try
        {
            var status = await runner.StatusAsync(aborted);
            return TypedResults.Ok(status with { Warnings = [.. status.Warnings, .. egress.Warnings()] });
        }
        catch (Exception ex)
        {
            log.LogError("Status failed: {ExceptionType}", ex.GetType().Name);
            return Problem(StatusCodes.Status500InternalServerError, CouldNotRun);
        }
    }

    /// <summary>
    /// How long a scratch workspace's delete may take. Fixed, not the request's token (the delete must happen however the
    /// request ended), and well inside the core client's margin after a command's own time, so a stalled engine costs the
    /// caller a delay it can bear, not its answer.
    /// </summary>
    public static readonly TimeSpan ScratchDeleteBound = TimeSpan.FromSeconds(20);

    private static async Task<IResult> Run(string key, RunRequest? request, ISandboxRunner runner, ILogger log, TimeProvider time, CancellationToken aborted)
    {
        if (!WorkspaceKey.IsValid(key)) return BadKey();
        if (!WorkspaceKey.IsScratch(key)) return await RunIn(key, request, runner, log, aborted);
        try
        {
            return await RunIn(key, request, runner, log, aborted);
        }
        finally
        {
            // However the request ended, even refused before anything ran (the inputs were written first): a scratch
            // workspace is gone with its run.
            await DeleteScratchAsync(key, runner, log, time);
        }
    }

    private static async Task<IResult> RunIn(string key, RunRequest? request, ISandboxRunner runner, ILogger log, CancellationToken aborted)
    {
        if (request is null) return BadRequest("The request has no body.");
        if (string.IsNullOrWhiteSpace(request.Command)) return BadRequest("The command is empty.");
        if (Bytes(request.Command) > SandboxLimits.MaxCommandBytes) return BadRequest("The command is too long.");
        if (request.TimeoutSeconds is < 1 or > SandboxLimits.MaxTimeoutSeconds)
            return BadRequest($"The timeout must be between 1 and {SandboxLimits.MaxTimeoutSeconds} seconds.");
        if (request.CommandSeconds is { } own && (own < 1 || own > request.TimeoutSeconds))
            return BadRequest("The command's own limit must be between 1 s and the timeout.");
        if (request.Stdin is not null && Bytes(request.Stdin) > SandboxLimits.MaxStdinBytes) return BadRequest("The input is too long.");
        if (request.Checkpoint is not null && !CheckpointId.IsValid(request.Checkpoint)) return BadCheckpoint();
        if (request.Checkpoint is not null && WorkspaceKey.IsScratch(key)) return BadRequest(ScratchTakesNoCheckpoint);

        // The run's Git transports are non-secret descriptors, validated before the runner: the command's environment is the
        // fixed text their canonical kind/host pairs make (<see cref="Git.GitEnvironment"/>), never anything the request shaped.
        // A scratch run names no machine and has no network socket: a descriptor has nothing to attach to there.
        if (!TryBuildRunEnvironment(key, request.GitTransports, request.SecretEnvironment, out var extraEnvironment, out var envError, request.CodeModeToken))
            return BadRequest(envError!);

        // The request's whole budget, the command's own limit within it, and the request's own abort token: a request the
        // core gives up on stops its command. No startup files: Debian's /etc/profile resets PATH for every user but root,
        // which drops the image's /workspace tool folders, and a profile in /workspace would be the agent's own code.
        var spec = new RunSpec(key, ["bash", "--noprofile", "--norc", "-c", request.Command], request.Stdin,
            TimeSpan.FromSeconds(request.TimeoutSeconds), SandboxLimits.MaxOutputBytes, request.Checkpoint,
            request.CommandSeconds is { } limit ? TimeSpan.FromSeconds(limit) : null, extraEnvironment);
        RunResult result;
        try
        {
            result = await runner.RunAsync(spec, aborted);
        }
        catch (OperationCanceledException) when (aborted.IsCancellationRequested)
        {
            log.LogInformation("Run in {Workspace} was abandoned by the caller", key);
            return Problem(StatusCodes.Status500InternalServerError, CouldNotRun);
        }
        catch (MachineRefusedException ex)
        {
            return Refused("Run", key, ex, log);
        }
        catch (Exception ex)
        {
            log.LogError("Run in {Workspace} failed: {ExceptionType}", key, ex.GetType().Name);
            return Problem(StatusCodes.Status500InternalServerError, CouldNotRun);
        }
        log.LogInformation("Run in {Workspace}: exit {ExitCode}, ended {End}, {StdoutBytes} + {StderrBytes} bytes of output, cut {OutputCut}",
            key, result.ExitCode, result.End, Bytes(result.Stdout), Bytes(result.Stderr), result.OutputCut);
        return TypedResults.Ok(result);
    }

    /// <summary>
    /// Deletes a scratch workspace once its run has ended, whatever the caller does (so not on the request's token) and
    /// within <see cref="ScratchDeleteBound"/>. A delete that fails or runs out of time is logged (the key, and the exception
    /// type or the bound) and does not change the run's answer; what it left is swept up by the idle reaper and at start.
    /// </summary>
    private static async Task DeleteScratchAsync(string key, ISandboxRunner runner, ILogger log, TimeProvider time)
    {
        using var bound = new CancellationTokenSource(ScratchDeleteBound, time);
        try
        {
            await runner.DeleteWorkspaceAsync(key, bound.Token);
        }
        catch (OperationCanceledException) when (bound.IsCancellationRequested)
        {
            log.LogError("Deleting the scratch workspace {Workspace} timed out after {Seconds} s", key, (int)ScratchDeleteBound.TotalSeconds);
        }
        catch (Exception ex)
        {
            log.LogError("Deleting the scratch workspace {Workspace} failed: {ExceptionType}", key, ex.GetType().Name);
        }
    }

    private static async Task<IResult> ReadFile(string key, string? path, ISandboxRunner runner, SandboxSettings settings, ILogger log, TimeProvider time, CancellationToken aborted)
    {
        if (!WorkspaceKey.IsValid(key)) return BadKey();
        if (!SandboxPath.TryNormalize(path, out var normalized, out var error)) return BadRequest(error);

        var spec = new RunSpec(key, FileArgv.Read(normalized), null, FileBudget(settings), ReadOutputBytes, null);
        var (result, failure) = await RunFileOperation("Read", spec, runner, log, time, aborted);
        if (failure is not null) return failure;
        switch (result!.ExitCode)
        {
            case 0: break;
            case FileArgv.Missing: return Problem(StatusCodes.Status404NotFound, NothingThere);
            case FileArgv.WrongKind: return BadRequest(NotAFile);
            case FileArgv.Unreadable: return BadRequest(CantBeRead);
            default: return Problem(StatusCodes.Status500InternalServerError, OperationFailed);
        }

        var stdout = result.Stdout;
        var newline = stdout.IndexOf('\n');
        if (newline < 0 || !long.TryParse(stdout.AsSpan(0, newline), NumberStyles.None, CultureInfo.InvariantCulture, out var size))
            return Problem(StatusCodes.Status500InternalServerError, OperationFailed);

        var text = stdout[(newline + 1)..];
        var cut = result.OutputCut || size > SandboxLimits.MaxFileBytes || Bytes(text) > SandboxLimits.MaxFileBytes;
        if (cut) text = FirstBytes(text, SandboxLimits.MaxFileBytes);
        // The runner decodes output as UTF-8 with invalid sequences replaced by U+FFFD.
        var binary = text.Contains('\0') || text.Contains('�');
        return TypedResults.Ok(new FileContent(binary ? "" : text, size, cut, binary));
    }

    private static async Task<IResult> WriteFile(string key, string? path, WriteFileRequest? request, ISandboxRunner runner, SandboxSettings settings, ILogger log, TimeProvider time, CancellationToken aborted)
    {
        if (!WorkspaceKey.IsValid(key)) return BadKey();
        if (!SandboxPath.TryNormalize(path, out var normalized, out var error)) return BadRequest(error);
        if (normalized == ".") return BadRequest(NotAFile);
        if (request is null) return BadRequest("The request has no body.");
        if (request.Text is null) return BadRequest("The text is missing.");
        if (Bytes(request.Text) > SandboxLimits.MaxFileBytes) return BadRequest("The text is too long.");
        if (request.Checkpoint is not null && !CheckpointId.IsValid(request.Checkpoint)) return BadCheckpoint();
        if (request.Checkpoint is not null && WorkspaceKey.IsScratch(key)) return BadRequest(ScratchTakesNoCheckpoint);

        var spec = new RunSpec(key, FileArgv.Write(normalized), request.Text, FileBudget(settings), WriteOutputBytes, request.Checkpoint);
        var (result, failure) = await RunFileOperation("Write", spec, runner, log, time, aborted);
        if (failure is not null) return failure;
        return result!.ExitCode == 0
            ? TypedResults.Ok(new WriteFileResult(result.Checkpoint))
            : Problem(StatusCodes.Status500InternalServerError, OperationFailed);
    }

    private static async Task<IResult> EditFile(string key, string? path, EditFileRequest? request, ISandboxRunner runner, SandboxSettings settings, ILogger log, TimeProvider time, CancellationToken aborted)
    {
        if (!WorkspaceKey.IsValid(key)) return BadKey();
        if (!SandboxPath.TryNormalize(path, out var normalized, out var error)) return BadRequest(error);
        if (normalized == ".") return BadRequest(NotAFile);
        if (request is null) return BadRequest("The request has no body.");
        if (string.IsNullOrEmpty(request.OldText)) return BadRequest("Give the text to replace in \"old_text\".");
        if (request.NewText is null) return BadRequest("Give the replacement text in \"new_text\".");
        if (Bytes(request.OldText) > SandboxLimits.MaxFileBytes || Bytes(request.NewText) > SandboxLimits.MaxFileBytes)
            return BadRequest("The edit text is too long.");
        if (request.Checkpoint is not null && !CheckpointId.IsValid(request.Checkpoint)) return BadCheckpoint();
        if (request.Checkpoint is not null && WorkspaceKey.IsScratch(key)) return BadRequest(ScratchTakesNoCheckpoint);

        var readSpec = new RunSpec(key, FileArgv.Read(normalized), null, FileBudget(settings), ReadOutputBytes, null);
        var (readResult, readFailure) = await RunFileOperation("EditRead", readSpec, runner, log, time, aborted);
        if (readFailure is not null) return readFailure;
        switch (readResult!.ExitCode)
        {
            case 0: break;
            case FileArgv.Missing: return Problem(StatusCodes.Status404NotFound, NothingThere);
            case FileArgv.WrongKind: return BadRequest(NotAFile);
            case FileArgv.Unreadable: return BadRequest(CantBeRead);
            default: return Problem(StatusCodes.Status500InternalServerError, OperationFailed);
        }

        var stdout = readResult.Stdout;
        var newline = stdout.IndexOf('\n');
        if (newline < 0 || !long.TryParse(stdout.AsSpan(0, newline), NumberStyles.None, CultureInfo.InvariantCulture, out var size))
            return Problem(StatusCodes.Status500InternalServerError, OperationFailed);

        var text = stdout[(newline + 1)..];
        if (readResult.OutputCut || size > SandboxLimits.MaxFileBytes || Bytes(text) > SandboxLimits.MaxFileBytes)
            return TypedResults.Ok(new EditFileResult(EditFileOutcome.TooLarge, 0,
                Error: $"{normalized} is larger than the {SandboxLimits.MaxFileBytes:N0}-byte edit limit."));

        if (text.Contains('\0') || text.Contains('\uFFFD'))
            return TypedResults.Ok(new EditFileResult(EditFileOutcome.Binary, 0,
                Error: $"{normalized} is not text and cannot be edited."));

        var patch = EditPatch.Apply(text, normalized, request.OldText, request.NewText, request.ReplaceAll);
        if (patch.Kind != EditFileOutcome.Applied)
            return TypedResults.Ok(new EditFileResult(patch.Kind, 0, Error: patch.Error));

        var writeSpec = new RunSpec(key, FileArgv.Write(normalized), patch.UpdatedText!, FileBudget(settings), WriteOutputBytes, request.Checkpoint);
        var (writeResult, writeFailure) = await RunFileOperation("EditWrite", writeSpec, runner, log, time, aborted);
        if (writeFailure is not null) return writeFailure;
        return writeResult!.ExitCode == 0
            ? TypedResults.Ok(new EditFileResult(EditFileOutcome.Applied, patch.Replacements, writeResult.Checkpoint,
                FirstLine: patch.FirstLine, LineDelta: patch.LineDelta))
            : Problem(StatusCodes.Status500InternalServerError, OperationFailed);
    }

    private static async Task<IResult> SearchFiles(string key, SearchFilesRequest? request, ISandboxRunner runner, SandboxSettings settings, ILogger log, TimeProvider time, CancellationToken aborted)
    {
        if (!WorkspaceKey.IsValid(key)) return BadKey();
        if (request is null) return BadRequest("The request has no body.");
        if (!SandboxPath.TryNormalize(request.Path, out var normalized, out var error)) return BadRequest(error);
        if (string.IsNullOrEmpty(request.Pattern) && string.IsNullOrEmpty(request.Glob))
            return BadRequest("Give a search \"pattern\" or a file \"glob\".");
        if (request.Pattern is { Length: > 0 } pat && (pat.Contains('\0', StringComparison.Ordinal) || Bytes(pat) > 2_000))
            return BadRequest("The search pattern is invalid or too long.");
        if (request.Glob is { Length: > 0 } glob && (glob.Contains('\0', StringComparison.Ordinal) || Bytes(glob) > 500))
            return BadRequest("The file glob is invalid or too long.");
        if (request.MaxResults is < 1 or > SearchArgv.MaxAllowedResults)
            return BadRequest($"\"max_results\" must be between 1 and {SearchArgv.MaxAllowedResults}.");

        var spec = new RunSpec(key, SearchArgv.For(normalized, request), null, FileBudget(settings), SearchArgv.MaxSearchOutputBytes, null);
        var (result, failure) = await RunFileOperation("Search", spec, runner, log, time, aborted);
        if (failure is not null) return failure;
        switch (result!.ExitCode)
        {
            case 0: break;
            case SearchArgv.Missing: return Problem(StatusCodes.Status404NotFound, NothingThere);
            case SearchArgv.InvalidQuery: return BadRequest("The search pattern or glob is invalid.");
            default: return Problem(StatusCodes.Status500InternalServerError, OperationFailed);
        }

        return TypedResults.Ok(SearchArgv.Parse(result, request));
    }

    private const string NoSuchProcess = "There is no such process.";
    private const string ScratchTakesNoProcesses = "A scratch workspace cannot run background processes.";

    private static async Task<IResult> StartProcess(string key, StartProcessRequest? request, ISandboxRunner runner, ILogger log, TimeProvider time, CancellationToken aborted)
    {
        if (!WorkspaceKey.IsValid(key)) return BadKey();
        if (WorkspaceKey.IsScratch(key)) return BadRequest(ScratchTakesNoProcesses);
        if (request is null) return BadRequest("The request has no body.");
        if (string.IsNullOrWhiteSpace(request.Command)) return BadRequest("The command is empty.");
        if (Bytes(request.Command) > SandboxLimits.MaxCommandBytes) return BadRequest("The command is too long.");
        if (request.Name is { Length: > 100 } || request.Name?.Contains('\0', StringComparison.Ordinal) == true)
            return BadRequest("The process name is invalid.");
        if (request.Checkpoint is not null && !CheckpointId.IsValid(request.Checkpoint)) return BadCheckpoint();

        if (!TryBuildRunEnvironment(key, request.GitTransports, request.SecretEnvironment, out var extraEnvironment, out var envError))
            return BadRequest(envError!);

        var procId = ProcessArgv.NewId();
        var spec = new RunSpec(key, ProcessArgv.Start(key, procId, request.Name, request.Command), null,
            TimeSpan.FromSeconds(SandboxLimits.FileOperationSeconds + 15), 64 * 1024, request.Checkpoint, null, extraEnvironment);
        var (result, failure) = await RunFileOperation("StartProcess", spec, runner, log, time, aborted);
        if (failure is not null) return failure;
        if (result!.ExitCode != 0) return Problem(StatusCodes.Status500InternalServerError, OperationFailed);

        var info = ProcessArgv.ParseSummaryLine(result.Stdout, procId, request.Name, request.Command)
            ?? new BackgroundProcessInfo(procId, string.IsNullOrWhiteSpace(request.Name) ? null : request.Name, request.Command,
                null, BackgroundProcessStatuses.Running, null, time.GetUtcNow(), null);
        return TypedResults.Ok(new StartProcessResult(info, result.Checkpoint));
    }

    private static async Task<IResult> ListProcesses(string key, ISandboxRunner runner, SandboxSettings settings, ILogger log, TimeProvider time, CancellationToken aborted)
    {
        if (!WorkspaceKey.IsValid(key)) return BadKey();
        if (WorkspaceKey.IsScratch(key)) return TypedResults.Ok(new ProcessListResult([]));
        var sep = "__PROC_SEP_" + Guid.NewGuid().ToString("N") + "__";
        var spec = new RunSpec(key, ProcessArgv.List(key, sep), null, FileBudget(settings), 128 * 1024, null);
        var (result, failure) = await RunFileOperation("ListProcesses", spec, runner, log, time, aborted);
        if (failure is not null) return failure;
        if (result!.ExitCode != 0) return Problem(StatusCodes.Status500InternalServerError, OperationFailed);
        return TypedResults.Ok(ProcessArgv.ParseList(result.Stdout));
    }

    private static async Task<IResult> GetProcess(string key, string id, int? tail, ISandboxRunner runner, SandboxSettings settings, ILogger log, TimeProvider time, CancellationToken aborted)
    {
        if (!WorkspaceKey.IsValid(key)) return BadKey();
        if (WorkspaceKey.IsScratch(key)) return BadRequest(ScratchTakesNoProcesses);
        if (!ProcessArgv.IsValidId(id)) return BadRequest("That is not a process id.");
        var tailLines = tail ?? ProcessArgv.DefaultTailLines;
        if (tailLines is < 1 or > ProcessArgv.MaxTailLines)
            return BadRequest($"\"tail\" must be between 1 and {ProcessArgv.MaxTailLines}.");

        var sep = "__PROC_SEP_" + Guid.NewGuid().ToString("N") + "__";
        var spec = new RunSpec(key, ProcessArgv.Status(key, id, tailLines, sep), null, FileBudget(settings), 128 * 1024, null);
        var (result, failure) = await RunFileOperation("GetProcess", spec, runner, log, time, aborted);
        if (failure is not null) return failure;
        if (result!.ExitCode == ProcessArgv.Missing) return Problem(StatusCodes.Status404NotFound, NoSuchProcess);
        if (result.ExitCode != 0) return Problem(StatusCodes.Status500InternalServerError, OperationFailed);

        var parsed = ProcessArgv.ParseStatus(result.Stdout, sep);
        return parsed is not null ? TypedResults.Ok(parsed) : Problem(StatusCodes.Status500InternalServerError, OperationFailed);
    }

    private static async Task<IResult> SendProcessInput(string key, string id, ProcessInputRequest? request, ISandboxRunner runner, SandboxSettings settings, ILogger log, TimeProvider time, CancellationToken aborted)
    {
        if (!WorkspaceKey.IsValid(key)) return BadKey();
        if (WorkspaceKey.IsScratch(key)) return BadRequest(ScratchTakesNoProcesses);
        if (!ProcessArgv.IsValidId(id)) return BadRequest("That is not a process id.");
        if (request?.Input is null) return BadRequest("The input is missing.");
        if (Bytes(request.Input) > SandboxLimits.MaxStdinBytes) return BadRequest("The input is too long.");

        var spec = new RunSpec(key, ProcessArgv.SendInput(key, id), request.Input, FileBudget(settings), 8 * 1024, null);
        var (result, failure) = await RunFileOperation("SendProcessInput", spec, runner, log, time, aborted);
        if (failure is not null) return failure;
        return result!.ExitCode switch
        {
            0 => TypedResults.NoContent(),
            ProcessArgv.Missing => Problem(StatusCodes.Status404NotFound, NoSuchProcess),
            ProcessArgv.NotRunning => BadRequest("The process is no longer running."),
            _ => Problem(StatusCodes.Status500InternalServerError, OperationFailed),
        };
    }

    private static async Task<IResult> KillProcess(string key, string id, ISandboxRunner runner, SandboxSettings settings, ILogger log, TimeProvider time, CancellationToken aborted)
    {
        if (!WorkspaceKey.IsValid(key)) return BadKey();
        if (WorkspaceKey.IsScratch(key)) return BadRequest(ScratchTakesNoProcesses);
        if (!ProcessArgv.IsValidId(id)) return BadRequest("That is not a process id.");

        var spec = new RunSpec(key, ProcessArgv.Kill(key, id), null, FileBudget(settings), 16 * 1024, null);
        var (result, failure) = await RunFileOperation("KillProcess", spec, runner, log, time, aborted);
        if (failure is not null) return failure;
        if (result!.ExitCode == ProcessArgv.Missing) return Problem(StatusCodes.Status404NotFound, NoSuchProcess);
        if (result.ExitCode != 0) return Problem(StatusCodes.Status500InternalServerError, OperationFailed);

        var info = ProcessArgv.ParseSummaryLine(result.Stdout, id, null, "")
            ?? new BackgroundProcessInfo(id, null, "", null, BackgroundProcessStatuses.Killed, null, null, null);
        return TypedResults.Ok(info);
    }

    private static async Task<IResult> ListEntries(string key, string? path, ISandboxRunner runner, SandboxSettings settings, ILogger log, TimeProvider time, CancellationToken aborted)
    {
        if (!WorkspaceKey.IsValid(key)) return BadKey();
        if (!SandboxPath.TryNormalize(path, out var normalized, out var error)) return BadRequest(error);

        var spec = new RunSpec(key, FileArgv.List(normalized), null, FileBudget(settings), SandboxLimits.MaxOutputBytes, null);
        var (result, failure) = await RunFileOperation("List", spec, runner, log, time, aborted);
        if (failure is not null) return failure;
        switch (result!.ExitCode)
        {
            case 0: break;
            case FileArgv.Missing: return Problem(StatusCodes.Status404NotFound, NothingThere);
            case FileArgv.WrongKind: return BadRequest(NotAFolder);
            default: return Problem(StatusCodes.Status500InternalServerError, OperationFailed);
        }

        var records = result.Stdout.Split('\0');
        var entries = new List<FileEntry>();
        // The last piece is what follows the last NUL: empty, or a record the output cap cut short.
        foreach (var record in records.Take(records.Length - 1))
        {
            var fields = record.Split('\t', 3);
            if (fields.Length != 3 || fields[2].Length == 0 || !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var size))
                continue;
            entries.Add(new FileEntry(fields[2], Kind(fields[0]), size));
        }
        // Sorted, then capped: the first entries by name, not the first the directory happened to hold. Cut when the folder
        // holds more than the answer shows: the cap was hit, or the output cap stopped find (then the entries are the
        // first by name of what was captured).
        var cut = result.OutputCut || entries.Count > SandboxLimits.MaxEntries;
        var shown = entries.OrderBy(e => e.Name, StringComparer.Ordinal).Take(SandboxLimits.MaxEntries).ToArray();
        return TypedResults.Ok(new FileListing(shown, cut));
    }

    /// <summary>
    /// Copies one regular file out of the workspace, as bytes, through <see cref="ExportArgv"/>:
    /// a command in the workspace's container, never a read of the service's own filesystem. A link anywhere in the path
    /// is refused, not followed. The body is exactly the file's bytes, or there is no body.
    /// </summary>
    private static async Task<IResult> Export(string key, string? path, string? max, ISandboxRunner runner, ILogger log, TimeProvider time, CancellationToken aborted)
    {
        if (!WorkspaceKey.IsValid(key)) return BadKey();
        if (!SandboxPath.TryNormalize(path, out var normalized, out var error)) return BadRequest(error);
        if (normalized == ".") return BadRequest(NotAFile);
        // Bound as text: a max that isn't a number gets the same answer as one out of range, not the framework's.
        if (!long.TryParse(max, NumberStyles.None, CultureInfo.InvariantCulture, out var most) || most is < 1 or > SandboxLimits.MaxExportBytes)
            return BadRequest(BadMax);

        var spec = new RunSpec(key, ExportArgv.For(normalized.Split('/'), most), null, TimeSpan.FromSeconds(SandboxLimits.ExportSeconds),
            SizeLineBytes + (int)most + 1, null);
        RawRunResult result;
        using (var deadline = new CancellationTokenSource(spec.Timeout, time))
        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(aborted, deadline.Token))
        {
            try
            {
                result = await runner.RunRawAsync(spec, budget.Token);
            }
            catch (OperationCanceledException) when (!aborted.IsCancellationRequested)
            {
                log.LogWarning("Export in {Workspace} ran out of time", key);
                return Problem(StatusCodes.Status500InternalServerError, TookTooLong);
            }
            catch (MachineRefusedException ex)
            {
                return Refused("Export", key, ex, log);
            }
            catch (Exception ex)
            {
                log.LogError("Export in {Workspace} failed: {ExceptionType}", key, ex.GetType().Name);
                return Problem(StatusCodes.Status500InternalServerError, CouldNotRun);
            }
        }
        log.LogInformation("Export in {Workspace}: exit {ExitCode}, ended {End}, {StdoutBytes} bytes of output, cut {OutputCut}",
            key, result.ExitCode, result.End, result.Stdout.Length, result.OutputCut);
        if (result.TimedOut) return Problem(StatusCodes.Status500InternalServerError, TookTooLong);
        switch (result.ExitCode)
        {
            case 0: break;
            case ExportArgv.Missing: return Problem(StatusCodes.Status404NotFound, NothingThere);
            case ExportArgv.NotAFile: return BadRequest(NotAFile);
            case ExportArgv.Unreadable: return BadRequest(CantBeRead);
            case ExportArgv.Link: return BadRequest(IsALink);
            case ExportArgv.TooLarge: return BadRequest(TooLarge);
            case ExportArgv.NameTooLong: return BadRequest(SandboxPath.TooLong);
            default: return Problem(StatusCodes.Status500InternalServerError, OperationFailed);
        }

        var stdout = result.Stdout;
        var newline = stdout.Span[..Math.Min(stdout.Length, SizeLineBytes)].IndexOf((byte)'\n');
        if (newline < 0 || !long.TryParse(stdout.Span[..newline], NumberStyles.None, CultureInfo.InvariantCulture, out var size))
            return Problem(StatusCodes.Status500InternalServerError, OperationFailed);
        if (size > most) return BadRequest(TooLarge);
        var bytes = stdout[(newline + 1)..];
        // One byte more or fewer than the size it reported: the file grew or shrank under the copy.
        if (bytes.Length != size) return BadRequest(Changed);
        return TypedResults.Bytes(bytes, "application/octet-stream");
    }

    /// <summary>The zip of a workspace with no files: only the end-of-central-directory record.</summary>
    private static readonly byte[] EmptyZip = [0x50, 0x4B, 0x05, 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    /// <summary>
    /// The whole workspace as one zip, through <see cref="ZipArgv"/>: a command in the workspace's container, never a read
    /// of the service's own filesystem, and no link followed. The bytes are passed on as the command writes them, a piece at
    /// a time, with no length: nothing is kept beyond the piece in hand and nothing is written to disk.
    /// <para>
    /// The workspace is counted first (<see cref="ISandboxRunner.UsageAsync"/>): more than the most is a 400 before anything
    /// is zipped, and a workspace with no files (or no volume, which the count does not create) is an empty zip, with
    /// nothing run. A zip that fails before its first byte is a problem answer. One that fails after it (a non-zero exit,
    /// the most overrun, the 600 s budget, the runner failing) breaks the connection, so the caller never holds a zip that
    /// looks whole: a stream that ends without its last chunk is the only way to say so once the 200 has gone.
    /// </para>
    /// </summary>
    private static async Task<IResult> Zip(string key, HttpContext http, ISandboxRunner runner, SandboxSettings settings, ILogger log, TimeProvider time)
    {
        if (!WorkspaceKey.IsValid(key)) return BadKey();
        var aborted = http.RequestAborted;
        var most = settings.ZipLimit;
        var start = time.GetTimestamp();
        var whole = TimeSpan.FromSeconds(SandboxLimits.ZipSeconds);
        // The API's own deadline, past the runner's (which ends the command itself): a runner that never answers still ends
        // the request.
        using var deadline = new CancellationTokenSource(whole + SandboxRunner.Backstop, time);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(aborted, deadline.Token);

        WorkspaceUsage usage;
        try
        {
            usage = await runner.UsageAsync(key, budget.Token);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException && !aborted.IsCancellationRequested)
            {
                log.LogWarning("Zip of {Workspace} ran out of time while counting", key);
                return Problem(StatusCodes.Status500InternalServerError, TookTooLong);
            }
            return Failed("Zip", key, ex, log, aborted);
        }
        if (usage.Bytes > most)
        {
            log.LogInformation("Zip of {Workspace} refused: {Bytes} bytes, over {Most}", key, usage.Bytes, most);
            return BadRequest(LifecycleProblems.ZipTooLarge);
        }
        if (usage is { Files: 0, Cut: false })
        {
            log.LogInformation("Zip of {Workspace}: no files", key);
            // As every zip is answered: streamed, with no length.
            http.Response.StatusCode = StatusCodes.Status200OK;
            http.Response.ContentType = "application/zip";
            await http.Response.Body.WriteAsync(EmptyZip, aborted);
            return Results.Empty;
        }

        var spec = new RunSpec(key, ZipArgv.For(most), null, whole - time.GetElapsedTime(start), 0, null);
        var started = false;
        async ValueTask Send(ReadOnlyMemory<byte> piece, CancellationToken ct)
        {
            if (!started)
            {
                started = true;
                http.Response.StatusCode = StatusCodes.Status200OK;
                http.Response.ContentType = "application/zip";
            }
            await http.Response.Body.WriteAsync(piece, ct);
        }

        StreamedRunEnd end;
        try
        {
            end = await runner.RunStreamedAsync(spec, Send, budget.Token);
        }
        catch (Exception ex)
        {
            if (started)
            {
                log.LogWarning("Zip of {Workspace} broke off after it started: {ExceptionType}", key, ex.GetType().Name);
                http.Abort();
                return Results.Empty;
            }
            if (ex is OperationCanceledException && !aborted.IsCancellationRequested)
            {
                log.LogWarning("Zip of {Workspace} ran out of time", key);
                return Problem(StatusCodes.Status500InternalServerError, TookTooLong);
            }
            return Failed("Zip", key, ex, log, aborted);
        }
        log.LogInformation("Zip of {Workspace}: exit {ExitCode}, ended {End}, {Bytes} bytes", key, end.ExitCode, end.End, end.Bytes);

        // Whole only when the script exited 0, which it does only after closing the archive, and the runner read the
        // engine's stream to its end: a stream that broke first is reported Lost, never Exited, so this sends no truncated zip.
        if (end is { End: RunEnd.Exited, ExitCode: 0 } && started) return Results.Empty;
        if (started)
        {
            http.Abort();
            return Results.Empty;
        }
        if (end.TimedOut) return Problem(StatusCodes.Status500InternalServerError, TookTooLong);
        if (end is { End: RunEnd.Exited, ExitCode: ZipArgv.TooLarge }) return BadRequest(LifecycleProblems.ZipTooLarge);
        return Problem(StatusCodes.Status500InternalServerError, OperationFailed);
    }

    /// <summary>
    /// The workspace's manifest (<see cref="WorkspaceManifest"/>), through <see cref="ManifestArgv"/>: a fixed command in the
    /// workspace's machine, never a read of the service's own filesystem, and no link followed. Over the entry or output cap the
    /// answer is "too many" (200, <see cref="WorkspaceManifest.TooMany"/>: the core leaves the turn unmeasured); a walk that
    /// fails or runs out of time is the fixed 500, never a partial tree.
    /// </summary>
    private static async Task<IResult> Manifest(string key, ISandboxRunner runner, SandboxSettings settings, ILogger log, TimeProvider time, CancellationToken aborted)
    {
        if (!WorkspaceKey.IsValid(key)) return BadKey();
        var spec = new RunSpec(key, ManifestArgv.For(settings.ManifestEntryLimit), null,
            TimeSpan.FromMilliseconds(settings.ManifestTimeLimitMs), SandboxLimits.MaxOutputBytes, null);
        var (result, failure) = await RunFileOperation("Manifest", spec, runner, log, time, aborted);
        if (failure is not null) return failure;
        var manifest = ManifestArgv.Read(result!);
        if (manifest is null)
        {
            log.LogWarning("Manifest of {Workspace}: exit {ExitCode}, ended {End}", key, result!.ExitCode, result.End);
            return Problem(StatusCodes.Status500InternalServerError, OperationFailed);
        }
        log.LogInformation("Manifest of {Workspace}: {Entries} entries, too many {TooMany}", key, manifest.Entries.Count, manifest.TooMany);
        return TypedResults.Ok(manifest);
    }

    private static async Task<IResult> Usage(string key, ISandboxRunner runner, ILogger log, CancellationToken aborted)
    {
        if (!WorkspaceKey.IsValid(key)) return BadKey();
        try
        {
            var usage = await runner.UsageAsync(key, aborted);
            log.LogInformation("Usage of {Workspace}: {Files} files, {Bytes} bytes, cut {Cut}", key, usage.Files, usage.Bytes, usage.Cut);
            return TypedResults.Ok(usage);
        }
        catch (Exception ex)
        {
            return Failed("Usage", key, ex, log, aborted);
        }
    }

    /// <summary>Stop and delete: one operation on the workspace, 204 when it is done (what it found there or not).</summary>
    private static async Task<IResult> Lifecycle(string operation, string key, Func<string, CancellationToken, Task> run, ILogger log, CancellationToken aborted)
    {
        if (!WorkspaceKey.IsValid(key)) return BadKey();
        try
        {
            await run(key, aborted);
            log.LogInformation("{Operation} of {Workspace}: done", operation, key);
            return TypedResults.NoContent();
        }
        catch (Exception ex)
        {
            return Failed(operation, key, ex, log, aborted);
        }
    }

    private static async Task<IResult> DeleteCheckpoints(string key, DeleteCheckpointsRequest? request, ISandboxRunner runner, ILogger log, CancellationToken aborted)
    {
        if (!WorkspaceKey.IsValid(key)) return BadKey();
        if (request?.Ids is not { } ids) return BadRequest("The request has no body.");
        if (ids.Count > SandboxLimits.MaxCheckpointIds) return BadRequest(LifecycleProblems.TooManyIds);
        if (ids.Any(id => !CheckpointId.IsValid(id))) return BadCheckpoint();
        try
        {
            await runner.DeleteCheckpointsAsync(key, ids, aborted);
            log.LogInformation("Delete of {Count} checkpoints in {Workspace}: done", ids.Count, key);
            return TypedResults.NoContent();
        }
        catch (Exception ex)
        {
            return Failed("Delete of checkpoints", key, ex, log, aborted);
        }
    }

    /// <summary>A failed lifecycle call: logged by the workspace and the exception's type alone, answered with the fixed 500.</summary>
    private static IResult Failed(string operation, string key, Exception ex, ILogger log, CancellationToken aborted)
    {
        if (ex is MachineRefusedException refused) return Refused(operation, key, refused, log);
        if (ex is OperationCanceledException && aborted.IsCancellationRequested)
            log.LogInformation("{Operation} of {Workspace} was abandoned by the caller", operation, key);
        else
            log.LogError("{Operation} of {Workspace} failed: {ExceptionType}", operation, key, ex.GetType().Name);
        return Problem(StatusCodes.Status500InternalServerError, CouldNotRun);
    }

    private static async Task<IResult> Restore(string key, string id, bool replaceCopy, ISandboxRunner runner, ILogger log, CancellationToken aborted)
    {
        if (!WorkspaceKey.IsValid(key)) return BadKey();
        if (!CheckpointId.IsValid(id)) return BadCheckpoint();
        if (WorkspaceKey.IsScratch(key)) return BadRequest(ScratchTakesNoCheckpoint);
        try
        {
            var restored = await runner.RestoreAsync(key, id, replaceCopy, aborted);
            log.LogInformation("Restore in {Workspace}: {Restored}", key, restored);
            return restored ? TypedResults.NoContent() : Problem(StatusCodes.Status404NotFound, "There is no such checkpoint.");
        }
        catch (CheckpointFailedException ex)
        {
            // Its message is fixed text: whether anything changed, and what to restore next. It has no cause attached.
            log.LogError("Restore in {Workspace} failed: {ExceptionType}", key, ex.GetType().Name);
            // halfRestored: the files were changed, so a caller can tell the two cases apart without reading the words.
            return TypedResults.Problem(title: CouldNotRun, detail: ex.Message, statusCode: StatusCodes.Status500InternalServerError,
                extensions: new Dictionary<string, object?> { ["halfRestored"] = ex.HalfRestored });
        }
        catch (Exception ex)
        {
            log.LogError("Restore in {Workspace} failed: {ExceptionType}", key, ex.GetType().Name);
            return Problem(StatusCodes.Status500InternalServerError, CouldNotRun);
        }
    }

    /// <summary>
    /// The file operation itself. A write that may make the checkpoint waits the checkpoint out inside the same budget
    /// (<see cref="FileBudget"/>): with the fingerprint gone (protocol 5) nothing takes time outside the request's.
    /// </summary>
    private static TimeSpan FileBudget(SandboxSettings settings) =>
        TimeSpan.FromSeconds(SandboxLimits.FileOperationSeconds + settings.CheckpointWaitSeconds);

    private static async Task<(RunResult? Result, IResult? Failure)> RunFileOperation(
        string operation, RunSpec spec, ISandboxRunner runner, ILogger log, TimeProvider time, CancellationToken aborted)
    {
        // The API's own deadline: a runner that never answers still ends the request at the budget.
        using var deadline = new CancellationTokenSource(spec.Timeout, time);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(aborted, deadline.Token);
        try
        {
            var result = await runner.RunAsync(spec, budget.Token);
            log.LogInformation("{Operation} in {Workspace}: exit {ExitCode}, ended {End}, {StdoutBytes} bytes of output",
                operation, spec.Workspace, result.ExitCode, result.End, Bytes(result.Stdout));
            return result.TimedOut ? (null, Problem(StatusCodes.Status500InternalServerError, TookTooLong)) : (result, null);
        }
        catch (OperationCanceledException) when (!aborted.IsCancellationRequested)
        {
            log.LogWarning("{Operation} in {Workspace} ran out of time", operation, spec.Workspace);
            return (null, Problem(StatusCodes.Status500InternalServerError, TookTooLong));
        }
        catch (MachineRefusedException ex)
        {
            return (null, Refused(operation, spec.Workspace, ex, log));
        }
        catch (Exception ex)
        {
            log.LogError("{Operation} in {Workspace} failed: {ExceptionType}", operation, spec.Workspace, ex.GetType().Name);
            return (null, Problem(StatusCodes.Status500InternalServerError, CouldNotRun));
        }
    }

    private static string Kind(string findType) => findType switch
    {
        "f" => "file",
        "d" => "dir",
        "l" => "link",
        _ => "other",
    };

    private static int Bytes(string text) => Encoding.UTF8.GetByteCount(text);

    /// <summary>The longest prefix of whole characters that fits in <paramref name="max"/> UTF-8 bytes.</summary>
    private static string FirstBytes(string text, int max)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= max) return text;
        var n = max;
        while (n > 0 && (bytes[n] & 0xC0) == 0x80) n--;   // bytes[n] is the first byte left out; never split a character
        return Encoding.UTF8.GetString(bytes, 0, n);
    }

    /// <summary>
    /// A machine that cannot start for memory (<see cref="SandboxSettings.TotalMemoryMb"/>): a 409 whose title is the refusal's own
    /// fixed sentence, which names only sizes.
    /// </summary>
    private static IResult Refused(string operation, string key, MachineRefusedException ex, ILogger log)
    {
        log.LogWarning("{Operation} in {Workspace} refused: the machines' memory is used up", operation, key);
        return Problem(StatusCodes.Status409Conflict, ex.Message);
    }

    private static async Task<IResult> ListPorts(string key, ISandboxRunner runner, ILogger log, CancellationToken aborted)
    {
        if (!WorkspaceKey.IsValid(key)) return BadKey();
        if (WorkspaceKey.IsScratch(key)) return BadRequest("A scratch workspace cannot be previewed.");
        try
        {
            return TypedResults.Ok(await runner.ListPortsAsync(key, aborted));
        }
        catch (Exception ex)
        {
            return Failed("List ports", key, ex, log, aborted);
        }
    }

    private static async Task<IResult> OpenTcp(string key, int port, HttpContext http, ISandboxRunner runner, ILogger log, CancellationToken aborted)
    {
        if (!WorkspaceKey.IsValid(key)) return BadKey();
        if (WorkspaceKey.IsScratch(key)) return BadRequest("A scratch workspace cannot be previewed.");
        if (!PreviewPort.IsAllowed(port)) return BadRequest("That port cannot be previewed.");
        if (!http.WebSockets.IsWebSocketRequest) return BadRequest("A WebSocket request is required.");

        Stream upstream;
        try
        {
            upstream = await runner.OpenTcpAsync(key, port, aborted);
        }
        catch (OperationCanceledException) when (aborted.IsCancellationRequested)
        {
            return Results.Empty;
        }
        catch (SandboxTcpConnectException ex)
        {
            return Problem(StatusCodes.Status502BadGateway, ex.Message);
        }
        catch (Exception ex)
        {
            log.LogError("Tcp tunnel in {Workspace}:{Port} failed: {ExceptionType}", key, port, ex.GetType().Name);
            return Problem(StatusCodes.Status500InternalServerError, CouldNotRun);
        }

        await using (upstream)
        using (var ws = await http.WebSockets.AcceptWebSocketAsync())
        {
            await BridgeWebSocketAsync(ws, upstream, aborted);
        }
        return Results.Empty;
    }

    private static async Task BridgeWebSocketAsync(WebSocket ws, Stream upstream, CancellationToken aborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(aborted);

        async Task FromWebSocket()
        {
            var buf = new byte[16 * 1024];
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var res = await ws.ReceiveAsync(buf, cts.Token);
                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        if (upstream is NetworkStream ns)
                        {
                            try { ns.Socket.Shutdown(SocketShutdown.Send); }
                            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { }
                        }
                        break;
                    }
                    if (res.Count > 0)
                        await upstream.WriteAsync(buf.AsMemory(0, res.Count), cts.Token);
                }
            }
            catch (Exception e) when (e is WebSocketException or IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                await cts.CancelAsync();
            }
        }

        async Task FromUpstream()
        {
            var buf = new byte[16 * 1024];
            try
            {
                int n;
                while ((n = await upstream.ReadAsync(buf, cts.Token)) > 0)
                    await ws.SendAsync(buf.AsMemory(0, n), WebSocketMessageType.Binary, endOfMessage: true, cts.Token);
                if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", cts.Token);
            }
            catch (Exception e) when (e is WebSocketException or IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                await cts.CancelAsync();
            }
        }

        await Task.WhenAll(FromWebSocket(), FromUpstream());
    }

    private static bool TryBuildRunEnvironment(
        string key,
        IReadOnlyList<GitTransport>? gitTransports,
        IReadOnlyDictionary<string, string>? secretEnv,
        out List<string>? extraEnvironment,
        out string? error,
        string? codeModeToken = null)
    {
        extraEnvironment = null;
        error = null;
        if (gitTransports is { Count: > 0 })
        {
            if (WorkspaceKey.IsScratch(key))
            {
                error = ScratchTakesNoGitTransports;
                return false;
            }
            try
            {
                if (Git.GitEnvironment.For(gitTransports) is { } gitEnv)
                    (extraEnvironment ??= []).AddRange(gitEnv);
            }
            catch (ArgumentException ex)
            {
                error = ex.Message;
                return false;
            }
        }
        if (secretEnv is { Count: > 0 })
        {
            if (WorkspaceKey.IsScratch(key))
            {
                error = ScratchTakesNoSecrets;
                return false;
            }
            if (!TryFormatSecretEnvironment(secretEnv, out var formattedSecrets, out var secretError))
            {
                error = secretError;
                return false;
            }
            (extraEnvironment ??= []).AddRange(formattedSecrets);
        }
        if (codeModeToken is not null)
        {
            if (key.Length == 0 || key[0] is not ('p' or 'r') || WorkspaceKey.IsScratch(key) || WorkspaceKey.IsMcp(key))
            {
                error = CodeModeRequiresWorkspace;
                return false;
            }
            if (!IsValidCodeModeToken(codeModeToken))
            {
                error = BadCodeModeToken;
                return false;
            }
            var env = extraEnvironment ??= [];
            env.Add($"{CodeModeUrlEnvVar}={CodeModeUrl}");
            env.Add($"{CodeModeTokenEnvVar}={codeModeToken}");
        }
        return true;
    }

    private static bool IsValidCodeModeToken(string token) =>
        token.Length is >= SandboxLimits.CodeModeMinTokenLength and <= SandboxLimits.CodeModeMaxTokenLength
        && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private static bool TryFormatSecretEnvironment(IReadOnlyDictionary<string, string> env, out List<string> formatted, out string? error)
    {
        formatted = [];
        error = null;
        if (env.Count > SandboxLimits.MaxSecretEnvVars)
        {
            error = $"At most {SandboxLimits.MaxSecretEnvVars} secret environment variables can be injected per run.";
            return false;
        }
        foreach (var (key, value) in env)
        {
            if (string.IsNullOrEmpty(key) || key.Length is < 2 or > 64 || !char.IsAsciiLetterUpper(key[0])
                || !key.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c == '_')
                || IsReservedSecretEnvVar(key))
            {
                error = $"Secret environment variable \"{key}\" is not allowed.";
                return false;
            }
            if (value is null || value.Contains('\0', StringComparison.Ordinal))
            {
                error = $"Secret environment variable \"{key}\" has an invalid value.";
                return false;
            }
            if (Bytes(value) > SandboxLimits.MaxSecretValueBytes)
            {
                error = $"Secret environment variable \"{key}\" exceeds {SandboxLimits.MaxSecretValueBytes} bytes.";
                return false;
            }
            formatted.Add($"{key}={value}");
        }
        return true;
    }

    private static bool IsReservedSecretEnvVar(string key) =>
        key is "PATH" or "HOME" or "USER" or "LOGNAME" or "SHELL" or "PWD" or "OLDPWD"
            or "TMPDIR" or "TERM" or "LANG" or "NODE_OPTIONS" or "NODE_PATH"
            or "BASH_ENV" or "ENV" or "IFS" or "CDPATH"
            or "HTTP_PROXY" or "HTTPS_PROXY" or "ALL_PROXY" or "NO_PROXY"
        || key.StartsWith("LC_", StringComparison.Ordinal)
        || key.StartsWith("LD_", StringComparison.Ordinal)
        || key.StartsWith("GIT_", StringComparison.Ordinal)
        || key.StartsWith("MESHSTEAD_", StringComparison.Ordinal)
        || key.StartsWith("PYTHON", StringComparison.Ordinal)
        || key.StartsWith("SSH_", StringComparison.Ordinal)
        || key.StartsWith("SSL_", StringComparison.Ordinal)
        || key.StartsWith("CURL_", StringComparison.Ordinal);

    private static IResult BadKey() => BadRequest("That is not a workspace key.");
    private static IResult BadCheckpoint() => BadRequest("That is not a checkpoint id.");
    private static IResult BadRequest(string title) => Problem(StatusCodes.Status400BadRequest, title);
    private static IResult Problem(int status, string title) => TypedResults.Problem(title: title, statusCode: status);
}
