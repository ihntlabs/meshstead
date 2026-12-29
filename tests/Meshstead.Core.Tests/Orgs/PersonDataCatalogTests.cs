using Meshstead.Orgs;

namespace Meshstead.Core.Tests.Orgs;

public class PersonDataCatalogTests
{
    [Fact]
    public void catalog_entries_are_unique_and_carry_non_empty_key_summaries()
    {
        var entries = PersonDataCatalog.Entries;
        entries.ShouldNotBeEmpty();

        var names = entries.Select(e => e.DocumentTypeName).ToList();
        names.Distinct(StringComparer.Ordinal).Count().ShouldBe(names.Count);

        foreach (var entry in entries)
        {
            entry.DocumentTypeName.ShouldNotBeNullOrWhiteSpace();
            entry.KeySummary.ShouldNotBeNullOrWhiteSpace();
            Enum.IsDefined(entry.Disposition).ShouldBeTrue();
            if (entry.DocumentType is not null)
                entry.DocumentTypeName.ShouldBe(entry.DocumentType.Name);
        }
    }

    [Fact]
    public void personal_export_manifest_includes_user_owned_content_and_excludes_secrets_and_auth_tokens()
    {
        var exported = PersonDataCatalog.Entries
            .Where(e => e.IncludeInPersonalExport)
            .Select(e => e.DocumentTypeName)
            .ToHashSet(StringComparer.Ordinal);

        exported.ShouldContain("Person");
        exported.ShouldContain("Room");
        exported.ShouldContain("MessageRecord");
        exported.ShouldContain("Memory");
        exported.ShouldContain("LearnedMemory");
        exported.ShouldContain("Job");
        exported.ShouldContain("MeshsteadApp");
        exported.ShouldContain("KnowledgeCollection");
        exported.ShouldContain("WorkBoard");
        exported.ShouldContain("WorkCard");
        exported.ShouldContain("SharedList");

        exported.ShouldNotContain("SecretBlob");
        exported.ShouldNotContain("UserSecret");
        exported.ShouldNotContain("Connection");
        exported.ShouldNotContain("McpOAuthToken");
        exported.ShouldNotContain("UserSession");
        exported.ShouldNotContain("Invite");
        exported.ShouldNotContain("EmailVerificationToken");
        exported.ShouldNotContain("PersonalApiKey");
        exported.ShouldNotContain("PersonErasure");
    }
}
