using Meshstead.BrowserProfiles;
using Meshstead.Secrets;
using Meshstead.Skills;

namespace Meshstead.Core.Tests.BrowserProfiles;

public class BrowserWorkflowCompilerTests
{
    private const string FakeApiKey = "sk-proj-1234567890abcdefghijklmnop";
    private const string KnownSecret = "super-secret-value-9988";

    [Fact]
    public void compile_strips_userinfo_and_redacts_sensitive_query_and_fragment_params()
    {
        var steps = new[]
        {
            new RecordedBrowserStep(
                RecordedBrowserStepKind.Navigate,
                "https://alice:hunter2@portal.example.com/callback?token=tok_abc123&access_token=at_1&api_key=k1&key=k2&secret=s1&password=pw1&code=c1&state=st1&sig=sg1&signature=sg2&session=ss1&auth=au1&tab=billing#access_token=frag_tok&view=main",
                Selector: null,
                Label: null,
                Value: null,
                AtMs: 1000),
        };

        var draft = BrowserWorkflowCompiler.Compile(steps, HeldSecrets.Of([]), suggestedName: "Portal Login");

        draft.Markdown.ShouldNotContain("alice:hunter2");
        draft.Markdown.ShouldNotContain("hunter2");
        draft.Markdown.ShouldNotContain("tok_abc123");
        draft.Markdown.ShouldNotContain("at_1");
        draft.Markdown.ShouldNotContain("pw1");
        draft.Markdown.ShouldNotContain("sg1");
        draft.Markdown.ShouldNotContain("sg2");
        draft.Markdown.ShouldNotContain("ss1");
        draft.Markdown.ShouldNotContain("au1");
        draft.Markdown.ShouldNotContain("frag_tok");
        draft.Markdown.ShouldContain("tab=billing");
        draft.Markdown.ShouldContain("token=REDACTED");
        draft.Markdown.ShouldContain("signature=REDACTED");
        draft.Markdown.ShouldContain("access_token=REDACTED");
        draft.Hosts.ShouldBe(["portal.example.com"]);
        draft.StepCount.ShouldBe(1);
    }

    [Fact]
    public void compile_upgrades_pasted_known_secret_and_key_shape_to_fill_secret_without_leaking_marker()
    {
        var held = HeldSecrets.Of([KnownSecret]);
        var steps = new[]
        {
            new RecordedBrowserStep(
                RecordedBrowserStepKind.Navigate,
                "https://app.example.com/settings",
                null,
                null,
                null,
                100),
            new RecordedBrowserStep(
                RecordedBrowserStepKind.Fill,
                "https://app.example.com/settings",
                "input[name=\"username\"]",
                "Username",
                "alice@example.com",
                200),
            new RecordedBrowserStep(
                RecordedBrowserStepKind.Fill,
                "https://app.example.com/settings",
                "input[name=\"custom_field\"]",
                "Custom Secret",
                KnownSecret,
                300),
            new RecordedBrowserStep(
                RecordedBrowserStepKind.Fill,
                "https://app.example.com/settings",
                "input[name=\"key_field\"]",
                "API Key",
                // Zero-width split evasion attempt
                "s\u200Bk-proj-1234567890abcdefghijklmnop",
                400),
        };

        var draft = BrowserWorkflowCompiler.Compile(steps, held, inPageMaskedFields: 1, suggestedName: "Example Settings");

        draft.MaskedFieldCount.ShouldBe(3); // 1 in-page + 2 upgraded fills
        draft.Body.ShouldContain("alice@example.com");
        draft.Body.ShouldNotContain(KnownSecret);
        draft.Body.ShouldNotContain(FakeApiKey);
        draft.Body.ShouldNotContain("\u200B");
        draft.Body.ShouldNotContain(SecretForms.Removed);
        draft.Body.ShouldNotContain("[redacted]");
        draft.Body.ShouldContain("vault_fill(vault_ref: \"<YOUR_SAVED_SECRET_NAME>\"");
        draft.Body.ShouldContain("browser(action: \"save_profile\")");
    }

    [Fact]
    public void compile_emits_valid_agentskills_markdown_that_round_trips_through_codec()
    {
        var steps = new[]
        {
            new RecordedBrowserStep(RecordedBrowserStepKind.Navigate, "https://app.example.com/login", null, null, null, 1),
            new RecordedBrowserStep(RecordedBrowserStepKind.Fill, "https://app.example.com/login", "#email", "Email", "ops@example.com", 2),
            new RecordedBrowserStep(RecordedBrowserStepKind.FillSecret, "https://app.example.com/login", "#password", "Password", "MUST_BE_IGNORED", 3),
            new RecordedBrowserStep(RecordedBrowserStepKind.Select, "https://app.example.com/login", "#region", "Region", "us-east-1", 4),
            new RecordedBrowserStep(RecordedBrowserStepKind.Submit, "https://app.example.com/login", "form#login", "Sign in", null, 5),
            new RecordedBrowserStep(RecordedBrowserStepKind.Click, "https://app.example.com/home", "a.reports", "Reports", null, 6),
        };

        var draft = BrowserWorkflowCompiler.Compile(steps, HeldSecrets.Of([]), inPageMaskedFields: 1, suggestedName: "Daily Reports Export!!");

        draft.Body.ShouldNotContain("MUST_BE_IGNORED");
        draft.Body.ShouldContain("browser(action: \"navigate\"");
        draft.Body.ShouldContain("browser(action: \"snapshot\"");
        draft.Body.ShouldContain("browser(action: \"click\"");
        draft.Body.ShouldContain("browser(action: \"type\"");
        draft.Body.ShouldContain("browser(action: \"select_option\"");
        draft.Body.ShouldContain("browser(action: \"save_profile\")");
        draft.Body.ShouldContain("vault_fill(vault_ref: \"<YOUR_SAVED_SECRET_NAME>\"");

        var parsed = SkillPackCodec.ParseMarkdown(draft.Markdown);
        parsed.Ok.ShouldBeTrue(parsed.Error);
        parsed.Value!.Name.ShouldBe("daily-reports-export");
        parsed.Value.Description.ShouldBe(draft.Description);
        parsed.Value.Body.TrimEnd().ShouldBe(draft.Body.TrimEnd());
    }

    [Fact]
    public void compile_caps_steps_and_truncates_values()
    {
        var steps = Enumerable.Range(0, BrowserProfileLimits.MaxRecordedSteps + 25)
            .Select(i => new RecordedBrowserStep(
                RecordedBrowserStepKind.Fill,
                "https://app.example.com/form",
                $"#field-{i}",
                $"Field {i}",
                new string('a', BrowserProfileLimits.MaxRecordedValueChars + 100),
                i))
            .ToList();

        var draft = BrowserWorkflowCompiler.Compile(steps, HeldSecrets.Of([]));

        draft.StepCount.ShouldBe(BrowserProfileLimits.MaxRecordedSteps);
        draft.Body.ShouldNotContain($"#field-{BrowserProfileLimits.MaxRecordedSteps}");
        draft.Body.ShouldNotContain(new string('a', BrowserProfileLimits.MaxRecordedValueChars + 1));
    }

    [Fact]
    public void compile_sanitizes_invisible_unicode_from_labels_selectors_and_name()
    {
        var steps = new[]
        {
            new RecordedBrowserStep(
                RecordedBrowserStepKind.Click,
                "https://app.\u202Eexample.com/home",
                "#btn\u200B-save",
                "Save\u200D Now",
                null,
                1),
        };

        var draft = BrowserWorkflowCompiler.Compile(steps, HeldSecrets.Of([]), suggestedName: "my\u200B-flow");

        draft.Markdown.ShouldNotContain("\u202E");
        draft.Markdown.ShouldNotContain("\u200B");
        draft.Markdown.ShouldNotContain("\u200D");
        draft.Name.ShouldBe("my-flow");
        draft.Body.ShouldContain("#btn-save");
        draft.Body.ShouldContain("Save Now");
    }
}
