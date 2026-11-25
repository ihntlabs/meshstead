using System.Text;
using System.Text.Json;
using Bobcat;
using Bobcat.Xunit;
using Marten;
using Meshstead.Connections;
using Meshstead.Plugins.HomeAssistant;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Web.Tests.Api;
using Meshstead.Web.Tests.Specs;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests.Leak;

/// <summary>
/// Secrets kept out of what a tool answers and what a model is sent, as a whole turn: a member asks the agent in their private chat
/// (the real message endpoint), the fake model calls <c>terminal</c>, and <see cref="FakeSandbox"/> prints what the command printed.
/// Every secret the install holds is taken out of a tool's answer before it is cut, stored or shown, and out of every prompt before
/// it is sent, a summarizer's included; whatever is shaped like a key is masked in an answer. When the secrets can't be listed, an
/// answer is not shown, and no prompt is sent. The token is made up and shaped like no well-known key; the key-shaped one is split
/// in the source so that it is not itself a key in the repository.
/// </summary>
[BobcatFeature("Secrets kept out of tool answers and prompts")]
public class SecretScrubSpecs(MeshsteadFixture f) : MeshsteadSpec(f)
{
    /// <summary>A Home Assistant token the install holds. 42 characters, so its base64 ends on a whole group.</summary>
    private const string Token = "ztk-PLAIN-held-token-7Qf2Lm9XaB4cD8eG1hJ5K";

    private const string WatchedHost = "status.example";

    /// <summary>A key nobody saved, shaped like a GitHub token.</summary>
    private const string FreshKey = "gh" + "p_Zq9Xw8Vu7Ts6Rq5Po4Nm3Lk2Jh1Gf0Ed9Cb8A";

    /// <summary>A token saved during a turn, by no other spec: no list made before it was saved can hold it.</summary>
    private const string SavedMidTurn = "ztk-PLAIN-saved-mid-turn-Kd8Lm2Np4Qr6St9Vw";

    /// <summary>An app password: sixteen lower-case letters, as a mail provider makes one.</summary>
    private const string AppPassword = "qwhzkfmprtxvbnly";

    private const string Removed = SecretForms.Removed;

    /// <summary>A secret a generator made for the dev .env: the one dev value that is hidden.</summary>
    private const string GeneratedSecret = "Zq9Xw8Vu7Ts6Rq5Po4Nm3Lk2Jh1Gf0Ed9C";

    private const string DevEnv =
        "DB_PASSWORD=devpass\nPOSTGRES_PASSWORD=postgres\nJWT_SECRET=dev-secret-change-me\nSESSION_SECRET=changeme\nAPI_KEY=your-api-key-here\n"
        + "DATABASE_URL=postgres://app:app@localhost:5432/app\nASPNETCORE_ENVIRONMENT=Development\nREDIS_URL=redis://localhost:6379\n"
        + "CSRF_SECRET=" + GeneratedSecret;

    private const string DevSettings =
        "{\n  \"ConnectionStrings\": { \"Default\": \"Host=localhost;Database=app;Username=app;Password=app\" },\n"
        + "  \"Jwt\": { \"Key\": \"dev-only-jwt-signing-key-32chars\", \"Secret\": \"dev-only-secret-change-me-please\" },\n  \"Smtp\": { \"Host\": \"localhost\", \"Port\": 1025, \"Password\": \"mailhog\" }\n}";

    private const string DevCompose = "services:\n  db:\n    image: postgres\n    environment:\n      POSTGRES_PASSWORD: example";

    private readonly List<string> _appSaw = [];
    private readonly List<string> _written = [];

    /// <summary>The sed command the refusal sentence advises, with its NAME, value and FILE filled in: the spec runs exactly what an agent would.</summary>
    private static string AdvisedCommand(string name, string value, string file)
    {
        var advice = System.Text.RegularExpressions.Regex.Match(WriteFileTool.MaskedContent, "sed -i '[^']*' FILE").Value;
        Claim(advice.Length > 0, "the refusal sentence advises no sed command");
        return advice.Replace("NAME", name, StringComparison.Ordinal).Replace("new value", value, StringComparison.Ordinal)
            .Replace("FILE", file, StringComparison.Ordinal);
    }

    /// <summary>Runs <paramref name="command"/> with /bin/sh in a scratch folder holding the workspace's files, then takes the files back.</summary>
    private static (int Code, string Output) RunInShell(string command, Dictionary<string, string> files)
    {
        var dir = Directory.CreateTempSubdirectory("p1-sed-").FullName;
        try
        {
            foreach (var (path, text) in files) File.WriteAllText(System.IO.Path.Combine(dir, path), text);
            using var shell = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/bin/sh", ["-c", command])
            {
                WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true,
            })!;
            var output = shell.StandardOutput.ReadToEnd() + shell.StandardError.ReadToEnd();
            shell.WaitForExit();
            foreach (var path in files.Keys.ToList()) files[path] = File.ReadAllText(System.IO.Path.Combine(dir, path));
            return (shell.ExitCode, output.TrimEnd('\n'));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private Family _people = null!;
    private SpanRecorder.Recording? _recording;

    // ---------------------------------------------------------------- Answers

    /// <summary>
    /// A command prints a token the install holds and a key of a well-known kind nobody saved: the answer is stored, and read by the
    /// model at its next step, with the marker for each, and neither is held in any table, log entry or span the turn made.
    /// </summary>
    [BobcatSpec]
    public async Task a_command_that_prints_a_held_secret_and_a_fresh_key_leaves_neither_in_the_step_or_the_next_prompt()
    {
        // Given a Home Assistant connection in the install, which holds the token
        await AConnectionHoldsTheToken();
        // And a private chat whose agent will run a command that prints the token and a key nobody saved
        await TheAgentWillRunACommandThatPrints($"HA_TOKEN={Token}\nGITHUB={FreshKey}");
        TheTurnsSpansAreRecorded();

        // When the admin asks the agent in their private chat
        await TheAdminAsks("Show me the environment.");

        // Then the command's answer is stored with the marker for each
        await TheStoredAnswerEndsWith($"HA_TOKEN={Removed}\nGITHUB={Removed}");
        // And the model's next prompt shows that answer, and holds no part of either
        TheNextPromptShows($"HA_TOKEN={Removed}\nGITHUB={Removed}");
        NoPromptHoldsAnyPartOf(Token);
        NoPromptHoldsAnyPartOf(FreshKey);
        // And neither is held in any table, log entry or span of the install
        await ItIsNowhereInTheInstall(Token);
        await ItIsNowhereInTheInstall(FreshKey);
    }

    /// <summary>
    /// Each row is a spelling of the held token a command prints: the answer is stored and shown with the marker in its place. A
    /// spelling that is the token only once %-decoded cannot be cut out where it stands, so the whole answer is the marker. (Every other
    /// spelling and view is a row of <c>SecretFormsTests</c>; these two show the rule end to end.)
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | spelling                    | shown          |
        | as it is                    | value: marker. |
        | every byte percent-encoded  | marker         |
        """)]
    public async Task a_held_secret_a_command_prints_in_any_spelling_is_neither_kept_nor_shown(string spelling, string shown)
    {
        // Given a Home Assistant connection in the install, which holds the token
        await AConnectionHoldsTheToken();
        // And a private chat whose agent will run a command that prints the token in that spelling
        var printed = Spelled(spelling);
        await TheAgentWillRunACommandThatPrints($"value: {printed}.");

        // When the admin asks the agent in their private chat
        await TheAdminAsks("Show me the value.");

        // Then the answer is stored, and shown to the model, with the marker where the row says
        var expected = shown.Replace("marker", Removed, StringComparison.Ordinal);
        await TheStoredAnswerEndsWith(expected);
        TheNextPromptShows(expected);
        NoPromptHoldsAnyPartOf(printed);
        NoPromptHoldsAnyPartOf(Token);
    }

    /// <summary>
    /// A secret saved while a turn runs is taken out of the next answer: the secrets are listed afresh for each answer, after its tool
    /// ran, never taken from a list made for an earlier one.
    /// </summary>
    [BobcatSpec]
    public async Task a_secret_saved_between_two_commands_of_a_turn_is_taken_out_of_the_second_answer()
    {
        // Given a private chat whose agent will run two commands, the second of which saves a new token as a connection's and prints it
        await TheAgentWillRunTwoCommandsTheSecondSavingANewTokenAndPrinting($"HA_TOKEN={SavedMidTurn}");

        // When the admin asks the agent in their private chat
        await TheAdminAsks("Check, then connect it and show me.");

        // Then the second answer is stored with the marker in the new token's place, and no prompt holds any part of it
        await TheStoredAnswersAre("exit 0\nNetwork: no connections.\nnothing yet", $"exit 0\nNetwork: no connections.\nHA_TOKEN={Removed}");
        NoPromptHoldsAnyPartOf(SavedMidTurn);
    }

    /// <summary>
    /// An answer too long for the prompt is cleaned before it is cut and kept: the copies of the token around the cut leave no part of
    /// themselves in the cut answer the model reads, and none in the artifact that keeps the whole answer.
    /// </summary>
    [BobcatSpec]
    public async Task a_long_answer_is_cleaned_before_it_is_cut_and_kept()
    {
        // Given a Home Assistant connection in the install, which holds the token
        await AConnectionHoldsTheToken();
        // And answers cut at 4,000 characters
        AnswersAreCutAt(4_000);
        // And a private chat whose agent will run a command that prints 7,330 characters, with the token over and over across the cut
        await TheAgentWillRunACommandThatPrints(new string('a', 3_900) + string.Concat(Enumerable.Repeat(Token + " ", 10)) + new string('b', 3_000));

        // When the admin asks the agent in their private chat
        await TheAdminAsks("Show me the log.");

        // Then the answer the model reads is cut there, and holds no part of the token
        TheNextPromptShowsAnAnswerCutAt("4,000");
        NoPromptHoldsAnyPartOf(Token);
        // And the artifact that keeps the whole answer holds the marker for each copy, and no part of the token
        await TheKeptAnswerHoldsTheMarkerAndNoPartOf(Token, copies: 10);
    }

    /// <summary>
    /// When the secrets can't be listed for an answer, the answer is not shown: it is stored, and read by the model, as the "could not be
    /// checked" marker, and the command's outcome stays.
    /// </summary>
    [BobcatSpec]
    public async Task an_answer_whose_secrets_cannot_be_listed_is_not_shown()
    {
        // Given a Home Assistant connection in the install, which holds the token
        await AConnectionHoldsTheToken();
        // And a private chat whose agent will run a command that prints it
        await TheAgentWillRunACommandThatPrints($"HA_TOKEN={Token}");
        // And the secrets can't be listed when a tool's answer is checked
        TheSecretsCannotBeListedForAToolsAnswer();

        // When the admin asks the agent in their private chat
        await TheAdminAsks("Show me the environment.");

        // Then the answer is stored as succeeded, holding only the marker
        await TheStoredAnswerIs($"Succeeded: {SecretForms.Unchecked}");
        // And the model reads only the marker
        TheNextPromptShows(SecretForms.Unchecked);
        NoPromptHoldsAnyPartOf(Token);
    }

    /// <summary>
    /// A tool that fails with a held secret in its message answers without it, and logs without it: a failure's message is cleaned as an
    /// answer is, before it is cut at 2,048 characters (the token lies across that cut) and before it is logged.
    /// </summary>
    [BobcatSpec]
    public async Task a_tool_that_fails_with_a_held_secret_in_its_message_answers_and_logs_without_it()
    {
        // Given a Home Assistant connection in the install, which holds the token
        await AConnectionHoldsTheToken();
        // And a private chat whose agent will call a tool that fails with a long message, the token across its 2,048th character
        await TheAgentWillCallAToolThatFailsSaying(new string('x', 2_020) + $" refused {Token}");

        // When the admin asks the agent in their private chat
        await TheAdminAsks("Try it.");

        // Then the failure is stored, and shown to the model, with the marker in the token's place and no part of it
        await TheStoredAnswerIs($"Failed: {new string('x', 2_020)} refused {Removed}");
        NoPromptHoldsAnyPartOf(Token);
        // And the token is in no table or log entry of the install
        await ItIsNowhereInTheInstall(Token);
    }

    /// <summary>
    /// A connection's secret is taken out of answers from eight characters (an app password is sixteen): only a provider's placeholder
    /// keys count from twenty.
    /// </summary>
    [BobcatSpec]
    public async Task a_sixteen_character_connection_secret_is_taken_out_of_an_answer()
    {
        // Given a connection in the install that holds an app password of sixteen characters
        await SaveAConnectionHolding(AppPassword);
        // And a private chat whose agent will run a command that prints it
        await TheAgentWillRunACommandThatPrints($"IMAP_PASSWORD={AppPassword}");

        // When the admin asks the agent in their private chat
        await TheAdminAsks("Show me the value.");

        // Then the answer is stored, and shown to the model, with the marker in its place
        await TheStoredAnswerEndsWith($"IMAP_PASSWORD={Removed}");
        NoPromptHoldsAnyPartOf(AppPassword);
    }

    /// <summary>
    /// An answer longer than what is kept is scanned only to a margin past it; a held secret across the end of that scan is scanned in part,
    /// so the margin's clean end goes too. Masking earlier text (a private key) shrinks what comes before, so without that the part would
    /// fall inside what is kept.
    /// </summary>
    [BobcatSpec]
    public async Task a_held_secret_across_the_end_of_the_scan_leaves_no_part_in_the_kept_answer()
    {
        // Given a Home Assistant connection in the install, which holds the token
        await AConnectionHoldsTheToken();
        // And answers kept to 10,000 characters and cut at 4,000
        AnswersAreKeptTo(10_000);
        AnswersAreCutAt(4_000);
        // And a private chat whose agent will run a command that prints a private key, then the token over and over from 9,900 characters
        // to past 14,600: across the 10,000 kept, and across any end of the scan up to a 4,600-character margin
        var pem = "-----BEGIN RSA PRIVATE KEY-----\n" + string.Concat(Enumerable.Repeat(new string('Q', 63) + "\n", 94)) + "-----END RSA PRIVATE KEY-----\n";
        await TheAgentWillRunACommandThatPrints(pem + new string('a', 9_900 - pem.Length) + string.Concat(Enumerable.Repeat(Token + " ", 110))
            + new string('b', 2_000));

        // When the admin asks the agent in their private chat
        await TheAdminAsks("Show me the log.");

        // Then the kept answer holds no part of the token, and the answer the model reads says it was cut
        await TheKeptAnswerHoldsNoPartOf(Token);
        TheNextPromptShowsAnAnswerCutAt("4,000");
    }

    // ---------------------------------------------------------------- A job's check

    /// <summary>
    /// A job's check output is cleaned as a tool's answer is, before it is hashed, kept or posted: a watched page that shows a held
    /// token, a bearer header and a key of a well-known kind is posted to the owner with the marker for each.
    /// </summary>
    [BobcatSpec]
    public async Task a_jobs_check_output_is_posted_without_held_secrets_or_key_shapes()
    {
        // Given a Home Assistant connection in the install, which holds the token
        await AConnectionHoldsTheToken();
        // And a job with no instruction that watches a page showing the token, a bearer header and a key nobody saved
        await AJobWithNoInstructionWatchesAPageShowing($"Status: degraded. Debug: {Token} Authorization: Bearer abc123def456ghi789 and {FreshKey}");

        // When the job's time comes
        await TheJobsTimeComes();

        // Then its output is posted with the marker for each, and none of the values
        await TheJobsOutputPostIs($"Status: degraded. Debug: {Removed} Authorization: Bearer {Removed} and {Removed}");
    }
    /// <summary>A job's check script's output is cleaned as a page is, before it is hashed, kept or posted.</summary>
    [BobcatSpec]
    public async Task a_jobs_check_script_output_is_posted_without_held_secrets_or_key_shapes()
    {
        // Given a Home Assistant connection in the install, which holds the token
        await AConnectionHoldsTheToken();
        // And a job with no instruction whose check script prints the token and a key nobody saved
        await AJobWithNoInstructionRunsAScriptThatPrints($"debug {Token} and {FreshKey}");

        // When the job's time comes
        await TheJobsTimeComes();

        // Then its output is posted with the marker for each
        await TheJobsOutputPostIs($"debug {Removed} and {Removed}");
    }

    /// <summary>
    /// A watched page is cleaned before it is cut to what a check keeps (16,000 characters): a held token across that cut leaves no part
    /// of itself in the output.
    /// </summary>
    [BobcatSpec]
    public async Task a_held_secret_across_the_check_cut_leaves_no_part_in_the_jobs_output()
    {
        // Given a Home Assistant connection in the install, which holds the token
        await AConnectionHoldsTheToken();
        // And a job with no instruction that watches a page where the token starts 15 characters before the check's 16,000
        await AJobWithNoInstructionWatchesAPageShowing(new string('a', 15_985) + Token + " and more after it");

        // When the job's time comes
        await TheJobsTimeComes();

        // Then its output holds no part of the token
        await TheJobsOutputHoldsNoPartOf(Token);
    }

    // ---------------------------------------------------------------- A developer's own config

    /// <summary>
    /// An agent building a web app writes its dev config (a .env, an appsettings file, a compose file), reads each back, runs the app,
    /// and changes a value: every dev value (a placeholder, a plain word, localhost, a dev connection string) reads back as written;
    /// only a generated secret is hidden. The files and the app keep the real value: masking touches only what the model is shown.
    /// Writing the read text back whole is refused, saying to change the hidden value with a command; the command works, and the
    /// value it sets reads back.
    /// </summary>
    [BobcatSpec]
    public async Task an_agent_configures_an_app_reads_its_dev_config_back_and_changes_a_hidden_value_with_a_command()
    {
        // Given a private chat whose agent will write a dev .env, appsettings and compose file, read each back, cat the .env, run the app,
        // write the .env back as it read it, change the generated secret with sed, and read the .env again
        await TheAgentWillConfigureAnApp();

        // When the admin asks the agent in their private chat
        await TheAdminAsks("Set up the app's dev config and test it.");

        // Then each file was read back exactly as written, but for the generated secret, which is hidden
        await TheAnswersAre(
            $"c4: {DevEnv.Replace(GeneratedSecret, Removed)}",
            $"c5: {DevSettings}",
            $"c6: {DevCompose}",
            $"c7: exit 0\nNetwork: no connections.\n{DevEnv.Replace(GeneratedSecret, Removed)}",
            $"c8: exit 0\nNetwork: no connections.\napp started with CSRF_SECRET={Removed}",
            $"c9: {WriteFileTool.MaskedContent}",
            "c10: exit 0\nNetwork: no connections.",
            $"c11: {DevEnv.Replace(GeneratedSecret, "/run/secrets/csrf")}");
        // And the app was given the real secret from the file, and the file now holds the value the command set
        TheAppWasGivenTheRealSecret();
        TheEnvFileHolds(DevEnv.Replace(GeneratedSecret, "/run/secrets/csrf"));
        // And the refused write never reached the file: the .env was written once, by the first write
        TheFilesWrittenAre(".env", "appsettings.Development.json", "docker-compose.yml");
    }

    // ---------------------------------------------------------------- Prompts

    /// <summary>
    /// A command run before its secret was saved, whose call and answer hold it, reaches the model without it at the next turn: the
    /// prompt's calls and answers are cleaned as it is sent, not only as they were stored.
    /// </summary>
    [BobcatSpec]
    public async Task a_call_and_its_answer_stored_before_their_secret_was_saved_reach_the_model_without_it()
    {
        // Given a command the agent ran in the admin's private chat, whose call and answer both hold the token, before it was saved
        await ACommandRanThatHoldsTheTokenInItsCallAndAnswer();
        // And then a Home Assistant connection in the install, which holds the token
        await AConnectionHoldsTheToken();
        TheAgentWillAnswerPlainly();

        // When the admin asks the agent in their private chat again
        await TheAdminAsks("And now?");

        // Then the model was sent the call and the answer with the marker in the token's place, and no part of the token
        TheModelWasSent($"echo {Removed}");
        TheModelWasSent($"\n{Removed}\n</tool_output>");
        NoPromptHoldsAnyPartOf(Token);
    }

    /// <summary>
    /// A message stored before its token was saved still reaches the model without it: every prompt is cleaned as it is sent, and the
    /// log says how many were taken out, never what.
    /// </summary>
    [BobcatSpec]
    public async Task a_message_holding_a_held_secret_reaches_the_model_without_it()
    {
        // Given a message in the admin's private chat that holds the token, written before the token was saved
        await AMessageInThePrivateChatHolds($"my token is {Token}");
        // And then a Home Assistant connection in the install, which holds the token
        await AConnectionHoldsTheToken();
        TheAgentWillAnswerPlainly();

        // When the admin asks the agent in their private chat
        await TheAdminAsks("What did I tell you?");

        // Then the model was sent the message with the marker in the token's place
        TheModelWasSent($"my token is {Removed}");
        NoPromptHoldsAnyPartOf(Token);
        // And the log says one was taken out, and holds no part of it
        TheLogSaysAPromptHadSecretsTakenOut();
    }

    /// <summary>A summary is made from a cleaned history: the summarizer is never sent a held secret, nor the answer after it.</summary>
    [BobcatSpec]
    public async Task the_summarizer_is_never_sent_a_held_secret()
    {
        // Given a long history in the admin's private chat, whose first message holds the token, for a model with a small window
        await AMessageInThePrivateChatHolds($"my token is {Token}");
        await ALongHistoryForASmallWindow();
        // And then a Home Assistant connection in the install, which holds the token
        await AConnectionHoldsTheToken();

        // When the admin asks the agent in their private chat
        await TheAdminAsks("What now?");

        // Then the history was summarised, and the summarizer was sent the message with the marker in the token's place
        TheSummarizerWasSent($"my token is {Removed}");
        NoPromptHoldsAnyPartOf(Token);
    }

    /// <summary>When the secrets can't be listed, no prompt is sent: the model is never called, and the turn fails saying why.</summary>
    [BobcatSpec]
    public async Task the_model_is_not_called_when_the_secrets_cannot_be_listed()
    {
        // Given a private chat whose agent would answer, a retry an hour off (so a retry would show), and secrets that can't be listed
        await APrivateChat();
        TheAgentWillAnswerPlainly();
        F.Host.Services.GetRequiredService<Meshstead.Turns.TurnSettings>().RetryDelays = [TimeSpan.FromHours(1)];
        F.Secrets.Fails = true;

        // When the admin asks the agent in their private chat
        await TheAdminAsks("Hello?");

        // Then the model was never called, and the turn failed with the sentence that says why
        ThenNone("model calls", F.Model.Calls.Select(c => string.Join(" | ", c.Everything())));
        await TheTurnFailedWith(SecretForms.PromptNotChecked);
        ThenNone("step retries", (await F.ThreadEventsAsync(_people.PJThread)).OfType<TurnStepRetried>().Select(e => e.Reason));
    }

    /// <summary>
    /// A database blip while the secrets are listed for a prompt is tried again, as a provider's blip is: the step is retried (not failed),
    /// and no prompt was sent.
    /// </summary>
    [BobcatSpec]
    public async Task a_prompt_whose_secrets_cannot_be_listed_for_a_moment_is_tried_again()
    {
        // Given a private chat whose agent would answer, a retry an hour off, and secrets that can't be listed while the database blips
        await APrivateChat();
        TheAgentWillAnswerPlainly();
        F.Host.Services.GetRequiredService<Meshstead.Turns.TurnSettings>().RetryDelays = [TimeSpan.FromHours(1)];
        F.Secrets.Fails = true;
        F.Secrets.Transient = true;

        // When the admin asks the agent in their private chat
        await TheAdminAsks("Hello?");

        // Then the step is to be tried again, for the reason that says why, the turn has not failed, and the model was never called
        await TheStepIsRetriedFor(SecretForms.PromptNotChecked);
        ThenNone("model calls", F.Model.Calls.Select(c => string.Join(" | ", c.Everything())));
    }

    /// <summary>
    /// A command or a program that holds a hidden value's marker (a heredoc of what was read, say) is not run: it would write the marker
    /// into a file instead of the value. The answer is the same sentence <c>write_file</c> gives, and nothing reaches the sandbox.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | tool         |
        | terminal     |
        | execute_code |
        """)]
    public async Task a_command_holding_a_hidden_values_marker_is_not_run(string tool)
    {
        // Given a private chat whose agent will rewrite its .env with the text it read, a hidden value's marker in it
        _people = await F.FamilyAsync(provider: "fake", tools: [tool]);
        var heredoc = $"cat > .env <<'EOF'\nDB_PASSWORD=devpass\nCSRF_SECRET={Removed}\nEOF";
        var args = tool == "terminal" ? JsonSerializer.Serialize(new { command = heredoc }) : JsonSerializer.Serialize(new { language = "bash", code = heredoc });
        F.Model.Script(new FakeStep(Calls: [new FakeCall("c1", tool, args)]), new FakeStep("done"));

        // When the admin asks the agent in their private chat
        await TheAdminAsks("Put the .env back.");

        // Then it is refused with the sentence that says how to change one line, and nothing ran
        await TheStoredAnswerIs($"Failed: {WriteFileTool.MaskedContent}");
        ThenNone("commands the sandbox ran", F.Sandbox.Runs.Select(r => r.Request.Command));
    }

    // ---------------------------------------------------------------- Steps

    [Given("a Home Assistant connection in the install, which holds the token")]
    public Task AConnectionHoldsTheToken() => SaveAConnectionHolding(Token);

    /// <summary>Anyone's, in any org: the install holds it, so it is taken out wherever it appears.</summary>
    private async Task SaveAConnectionHolding(string token)
    {
        Origin.TryParse("http://192.168.1.40:8123", out var origin).ShouldBeTrue();
        await using var scope = F.Host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ConnectionStore>().SaveAsync(new OrgId(Guid.NewGuid()), new PersonId(Guid.NewGuid()),
            new HomeAssistantKind(), "Home", [origin], token, null, null, CancellationToken.None);
    }

    [Given("a private chat whose agent may run commands")]
    public async Task APrivateChat()
    {
        _people = await F.FamilyAsync(provider: "fake", tools: ["terminal"]);
    }

    [Given("a private chat whose agent will run a command that prints {printed}")]
    public async Task TheAgentWillRunACommandThatPrints(string printed)
    {
        await APrivateChat();
        F.Sandbox.OnRun = (_, _) => new RunResult(0, printed, "", RunEnd.Exited, false);
        F.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "terminal", """{"command":"printenv"}""")]), new FakeStep("done"));
    }

    [Given("a private chat whose agent will call a tool that fails, saying {message}")]
    public async Task TheAgentWillCallAToolThatFailsSaying(string message)
    {
        _people = await F.FamilyAsync(provider: "fake", tools: ["boom_tool"]);
        F.Tools.Boom.Message = message;
        F.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "boom_tool", "{}")]), new FakeStep("sorry"));
    }

    /// <summary>The command, run in a first turn whose prompts are then set aside, so the next prompt is the one the claims read.</summary>
    [Given("a command the agent ran in the admin's private chat, whose call and answer both hold the token, before it was saved")]
    public async Task ACommandRanThatHoldsTheTokenInItsCallAndAnswer()
    {
        await APrivateChat();
        F.Sandbox.OnRun = (_, _) => new RunResult(0, Token, "", RunEnd.Exited, false);
        F.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "terminal", JsonSerializer.Serialize(new { command = $"echo {Token}" }))]),
            new FakeStep("done"));
        await F.PostAndWaitAsync(_people.Jeff, _people.PJThread, "Run it.");
        F.Model.Reset();
    }

    [Given("a private chat whose agent will run two commands, the second of which saves a new token as a connection's and prints {printed}")]
    public async Task TheAgentWillRunTwoCommandsTheSecondSavingANewTokenAndPrinting(string printed)
    {
        await APrivateChat();
        var runs = 0;
        F.Sandbox.OnRun = (_, _) =>
        {
            if (Interlocked.Increment(ref runs) == 1) return new RunResult(0, "nothing yet", "", RunEnd.Exited, false);
            // The sandbox's answer is synchronous: the save is waited for here, before the command ends.
            SaveAConnectionHolding(SavedMidTurn).GetAwaiter().GetResult();
            return new RunResult(0, printed, "", RunEnd.Exited, false);
        };
        F.Model.Script(
            new FakeStep(Calls: [new FakeCall("c1", "terminal", """{"command":"check"}""")]),
            new FakeStep(Calls: [new FakeCall("c2", "terminal", """{"command":"connect"}""")]),
            new FakeStep("done"));
    }

    [Given("answers kept to {chars} characters")]
    public void AnswersAreKeptTo(int chars) => F.Host.Services.GetRequiredService<ToolSettings>().MaxArtifactChars = chars;

    [Given("a job with no instruction that watches a page showing {body}")]
    public async Task AJobWithNoInstructionWatchesAPageShowing(string body)
    {
        var world = await F.SkillWorldAsync(provider: "fake");
        F.WebFetch.Resolver.Answer(WatchedHost, "93.184.216.34");
        F.WebFetch.Web.Page(WatchedHost, "/status", "text/plain", body);
        var job = JobTestData.Weekly(world, "Status page", "");
        job.Instruction = null;
        job.Schedule = new Meshstead.Jobs.JobSchedule("*/10 * * * *", null);
        job.Check = new Meshstead.Jobs.JobCheck([$"http://{WatchedHost}/status"], null);
        await F.InsertJobsAsync(job);
    }

    [Given("a job with no instruction whose check script prints {stdout}")]
    public async Task AJobWithNoInstructionRunsAScriptThatPrints(string stdout)
    {
        await AJobWithNoInstructionWatchesAPageShowing("the page the script reads");
        await using (var session = F.Host.DocumentStore().LightweightSession())
        {
            var job = (await session.Query<Meshstead.Jobs.Job>().ToListAsync()).Single();
            job.Check = new Meshstead.Jobs.JobCheck([.. job.Check!.Fetch], "#!/bin/sh\necho checked");
            session.Store(job);
            await session.SaveChangesAsync();
        }
        F.Sandbox.OnRun = (_, _) => new RunResult(0, stdout, "", RunEnd.Exited, false);
    }

    [Given("a private chat whose agent will configure an app in its workspace")]
    public async Task TheAgentWillConfigureAnApp()
    {
        _people = await F.FamilyAsync(provider: "fake", tools: ["read_file", "write_file", "terminal"]);
        F.Sandbox.OnRun = (workspace, request) =>
        {
            var files = F.Sandbox.Files[workspace];
            switch (request.Command)
            {
                case "cat .env":
                    return new RunResult(0, files[".env"], "", RunEnd.Exited, false);
                case "dotnet run":
                    // The app reads its own .env, as a process does: the real value.
                    var secret = files[".env"].Split('\n').Single(l => l.StartsWith("CSRF_SECRET=", StringComparison.Ordinal))["CSRF_SECRET=".Length..];
                    _appSaw.Add(secret);
                    return new RunResult(0, $"app started with CSRF_SECRET={secret}", "", RunEnd.Exited, false);
                default:
                    // The command the refusal advises, run for real by the shell on a copy of the .env: advice that doesn't work fails here.
                    var (code, output) = RunInShell(request.Command, files);
                    return new RunResult(code, output, "", RunEnd.Exited, false);
            }
        };
        F.Sandbox.OnWrite = (_, path) =>
        {
            lock (_written) _written.Add(path);
            return Task.CompletedTask;
        };
        static FakeCall Write(string id, string path, string content) =>
            new(id, "write_file", JsonSerializer.Serialize(new { path, content }));
        static FakeCall Read(string id, string path) => new(id, "read_file", JsonSerializer.Serialize(new { path }));
        static FakeCall Run(string id, string command) => new(id, "terminal", JsonSerializer.Serialize(new { command }));
        F.Model.Script(
            new FakeStep(Calls: [Write("c1", ".env", DevEnv), Write("c2", "appsettings.Development.json", DevSettings), Write("c3", "docker-compose.yml", DevCompose)]),
            new FakeStep(Calls: [Read("c4", ".env"), Read("c5", "appsettings.Development.json"), Read("c6", "docker-compose.yml")]),
            new FakeStep(Calls: [Run("c7", "cat .env"), Run("c8", "dotnet run")]),
            // The .env as the agent read it, written back whole: it holds the marker where the secret was.
            new FakeStep(Calls: [Write("c9", ".env", DevEnv.Replace(GeneratedSecret, Removed))]),
            new FakeStep(Calls: [Run("c10", AdvisedCommand("CSRF_SECRET", "/run/secrets/csrf", ".env"))]),
            new FakeStep(Calls: [Read("c11", ".env")]),
            new FakeStep("done"));
    }

    /// <summary>The minute's tick just after the job is due, under the host's clock (the schedule itself is paused in tests).</summary>
    [When("the job's time comes")]
    public async Task TheJobsTimeComes()
    {
        var at = JobTestData.MondayAt8NewYork.AddSeconds(5);
        F.ClockAt(at);
        await WhenReceived(new Meshstead.Jobs.JobsTick(at));
    }

    [Given("answers cut at {cap} characters")]
    public void AnswersAreCutAt(int cap) => F.Host.Services.GetRequiredService<ToolSettings>().MaxResultChars = cap;

    [Given("the agent will answer with no tool")]
    public void TheAgentWillAnswerPlainly() => F.Model.Reply = _ => "all done";

    [Given("a message in the admin's private chat that holds {text}")]
    public async Task AMessageInThePrivateChatHolds(string text)
    {
        await APrivateChat();
        await F.SeedMessageAsync(_people.PJThread, _people.Jeff, text);
    }

    [Given("a long history for a model with a small window")]
    public async Task ALongHistoryForASmallWindow()
    {
        await F.SeedLongAsync(_people.PJThread, _people.Jeff);
        await F.SetContextWindowAsync(1_000);
        // Room to read everything, so the token would be there if the prompt were not cleaned.
        F.UseBigSummarizer();
        F.Model.Script(new FakeStep("SUMMARY"), new FakeStep("answer"));
    }

    [Given("the secrets can't be listed when a tool's answer is checked")]
    public void TheSecretsCannotBeListedForAToolsAnswer() =>
        F.Secrets.FailsWhen = () => Environment.StackTrace.Contains("ExecuteToolHandler", StringComparison.Ordinal);

    /// <summary>From here on, the spans the host records are kept, for <see cref="ItIsNowhereInTheInstall"/> to look in.</summary>
    public void TheTurnsSpansAreRecorded() => _recording = F.Spans.Record();

    [When("the admin asks the agent in their private chat: {text}")]
    public Task TheAdminAsks(string text) =>
        WhenRequested("the admin posts in their private chat", _people.Jeff,
            s => s.Post.Json(new { text }).ToUrl($"/api/threads/{_people.PJThread}/messages"), answers: 202);

    /// <summary>The command's answer as stored, all of it, or (for an answer of the marker alone) exactly that.</summary>
    [Then("the command's answer is stored ending with {ending}")]
    public async Task TheStoredAnswerEndsWith(string ending)
    {
        var answers = (await AnswersAsync()).Select(a => a.Content).ToList();
        Claim(answers.Count == 1 && (answers[0] == ending || answers[0].EndsWith("\n" + ending, StringComparison.Ordinal)),
            $"the stored answers {JsonSerializer.Serialize(answers)} are not one answer ending with {JsonSerializer.Serialize(ending)}");
    }

    [Then("the stored answer is {answer}")]
    public async Task TheStoredAnswerIs(string answer) =>
        ThenExactly("stored answers", (await AnswersAsync()).Select(a => $"{a.Outcome}: {a.Content}"), answer);

    [Then("the model's next prompt shows {shown} as the answer")]
    public void TheNextPromptShows(string shown)
    {
        var calls = F.Model.Calls;
        Claim(calls.Count >= 2, $"the model was called {calls.Count} time(s), so no prompt followed the answer");
        if (calls.Count >= 2)
            Claim(calls[1].Everything().Any(t => t.Contains("\n" + shown + "\n</tool_output>", StringComparison.Ordinal)),
                $"the next prompt shows no answer ending with {shown}");
    }

    [Then("the stored answers are {answers}")]
    public async Task TheStoredAnswersAre(params string[] answers) =>
        ThenExactly("stored answers", (await AnswersAsync()).Select(a => a.Content), answers);

    [Then("the model's next prompt shows an answer cut at {cap} characters")]
    public void TheNextPromptShowsAnAnswerCutAt(string cap)
    {
        var calls = F.Model.Calls;
        Claim(calls.Count >= 2 && calls[1].Everything().Any(t => t.Contains($"[Result cut at {cap} characters.", StringComparison.Ordinal)),
            $"the next prompt shows no answer cut at {cap} characters");
    }

    [Then("the model was sent {text}")]
    public void TheModelWasSent(string text) =>
        Claim(F.Model.Calls.Any(c => !c.IsSummarizer() && c.Everything().Any(t => t.Contains(text, StringComparison.Ordinal))),
            $"no prompt held {text}");

    [Then("the summarizer was sent {text}")]
    public void TheSummarizerWasSent(string text)
    {
        var summarizer = F.Model.Calls.Where(c => c.IsSummarizer()).ToList();
        Claim(summarizer.Count == 1, $"the summarizer was called {summarizer.Count} time(s)");
        Claim(summarizer.Any(c => c.Everything().Any(t => t.Contains(text, StringComparison.Ordinal))), $"the summarizer was not sent {text}");
    }

    [Then("no prompt holds any part of {value}")]
    public void NoPromptHoldsAnyPartOf(string value) =>
        ThenNone($"parts of the value in a prompt", F.Model.Calls.SelectMany(c => c.Everything()).SelectMany(t => PartsOf(value, t)).Distinct());

    [Then("the artifact that keeps the answer holds the marker {copies} times, and no part of {value}")]
    public async Task TheKeptAnswerHoldsTheMarkerAndNoPartOf(string value, int copies)
    {
        await using var q = F.Query();
        var kept = (await q.Query<Artifact>().Where(a => a.Kind == Artifact.ToolResult).ToListAsync()).Select(a => a.Text).ToList();
        Claim(kept.Count == 1, $"{kept.Count} answers were kept as artifacts");
        if (kept.Count == 1) ClaimEqual("markers in the kept answer", Count(kept[0], Removed), copies);
        ThenNone("parts of the value in a kept answer", kept.SelectMany(k => PartsOf(value, k)).Distinct());
    }

    [Then("the job's output is posted as {text}")]
    public async Task TheJobsOutputPostIs(string text)
    {
        await using var q = F.Query();
        var posts = (await q.Query<MessageRecord>().Where(m => m.AuthorKind == AuthorKind.Job).ToListAsync())
            .Where(m => m.Job?.Part == JobPart.Output).Select(m => m.Text);
        ThenExactly("output posts", posts, text);
    }

    [Then("the job's output holds no part of {value}")]
    public async Task TheJobsOutputHoldsNoPartOf(string value)
    {
        await using var q = F.Query();
        var posts = (await q.Query<MessageRecord>().Where(m => m.AuthorKind == AuthorKind.Job).ToListAsync())
            .Where(m => m.Job?.Part == JobPart.Output).Select(m => m.Text).ToList();
        Claim(posts.Count == 1, $"{posts.Count} outputs were posted");
        ThenNone("parts of the value in the output", posts.SelectMany(p => PartsOf(value, p)).Distinct());
    }

    /// <summary>The stored answers of the calls each of <paramref name="answers"/> names ("call: content"), exactly.</summary>
    [Then("the answers are {answers}")]
    public async Task TheAnswersAre(params string[] answers)
    {
        var stored = (await AnswersAsync()).ToDictionary(a => a.CallId, a => a.Content);
        ThenExactly("answers", answers.Select(a => a[..a.IndexOf(':')]).Select(call => $"{call}: {stored.GetValueOrDefault(call, "(none)")}"), answers);
    }

    [Then("the files written are {paths}")]
    public void TheFilesWrittenAre(params string[] paths)
    {
        // The three first writes run side by side, so in any order: compared sorted.
        lock (_written) ThenExactly("files written", [.. _written.Order(StringComparer.Ordinal)], [.. paths.Order(StringComparer.Ordinal)]);
    }

    [Then("the app was given the real secret")]
    public void TheAppWasGivenTheRealSecret() => ThenExactly("secrets the app was given", _appSaw, GeneratedSecret);

    [Then("the .env file holds {text}")]
    public void TheEnvFileHolds(string text) =>
        ClaimEqual(".env in the workspace", F.Sandbox.Files.Values.Select(f => f.GetValueOrDefault(".env")).OfType<string>().SingleOrDefault(), text);

    [Then("the kept answer holds no part of {value}")]
    public async Task TheKeptAnswerHoldsNoPartOf(string value)
    {
        await using var q = F.Query();
        var kept = (await q.Query<Artifact>().Where(a => a.Kind == Artifact.ToolResult).ToListAsync()).Select(a => a.Text).ToList();
        Claim(kept.Count == 1, $"{kept.Count} answers were kept as artifacts");
        ThenNone("parts of the value in a kept answer", kept.SelectMany(k => PartsOf(value, k)).Distinct());
    }

    [Then("the step is retried for {reason}")]
    public async Task TheStepIsRetriedFor(string reason)
    {
        var events = await F.ThreadEventsAsync(_people.PJThread);
        ThenExactly("step retries", events.OfType<TurnStepRetried>().Select(e => e.Reason), reason);
        ThenNone("turn failures", events.OfType<TurnFailed>().Select(e => e.Reason));
    }

    [Then("the turn failed with {reason}")]
    public async Task TheTurnFailedWith(string reason) =>
        ThenExactly("turn failures", (await F.ThreadEventsAsync(_people.PJThread)).OfType<TurnFailed>().Select(e => e.Reason), reason);

    /// <summary>
    /// The line that counts what was taken out of a prompt says one, and holds nothing else of it. (The message itself was stored, and
    /// logged by the store's own SQL log, as the person wrote it, before the token was saved.)
    /// </summary>
    [Then("the log says a prompt had one secret taken out, and nothing of it")]
    public void TheLogSaysAPromptHadSecretsTakenOut()
    {
        var counted = F.Logs.Entries.Where(e => e.Contains("were taken out of a prompt before it was sent", StringComparison.Ordinal)).ToList();
        Claim(counted.Count > 0 && counted.All(e => e.EndsWith(": 1 held secret(s) were taken out of a prompt before it was sent", StringComparison.Ordinal)),
            $"the lines that count it are {JsonSerializer.Serialize(counted)}");
        ThenNone("counting lines holding part of the token", counted.Where(e => PartsOf(Token, e).Any()));
    }

    [Then("{value} is in no table, log entry or span of the install")]
    public async Task ItIsNowhereInTheInstall(string value)
    {
        // A span ends a moment after its work: wait for the turn's, so the scan has spans to look in.
        if (_recording is not null) await _recording.UntilAsync(spans => spans.Count > 0, "the turn's spans");
        var scan = await F.EverywhereAsync(value, _recording);
        ThenNone("places holding it", scan.Places);
        if (_recording is not null) Claim(scan.SpansSeen > 0, "no span was recorded, so the span scan proves nothing");
    }

    // ---------------------------------------------------------------- Mechanics

    /// <summary>Each stored tool answer of the admin's private chat.</summary>
    private async Task<List<ToolCallCompleted>> AnswersAsync() =>
        (await F.ThreadEventsAsync(_people.PJThread)).OfType<ToolCallCompleted>().ToList();

    /// <summary>Every piece of <paramref name="value"/> of eight characters that <paramref name="text"/> holds.</summary>
    private static IEnumerable<string> PartsOf(string value, string text) =>
        Enumerable.Range(0, Math.Max(0, value.Length - 7)).Select(i => value.Substring(i, 8)).Where(p => text.Contains(p, StringComparison.Ordinal));

    private static int Count(string text, string marker) =>
        (text.Length - text.Replace(marker, "", StringComparison.Ordinal).Length) / marker.Length;

    private static string Spelled(string spelling)
    {
        var bytes = Encoding.UTF8.GetBytes(Token);
        return spelling switch
        {
            "as it is" => Token,
            "every byte percent-encoded" => string.Concat(bytes.Select(b => $"%{b:X2}")),
            "hex" => Convert.ToHexStringLower(bytes),
            "upper-case hex" => Convert.ToHexString(bytes),
            "base64" => Convert.ToBase64String(bytes),
            "base64url" => Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_'),
            _ => throw new ArgumentOutOfRangeException(nameof(spelling), spelling, "no such spelling"),
        };
    }
}
