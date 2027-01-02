using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Core.Tests.Rooms;

public class PersonChatOrganizationTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 2, 3, 30, 0, TimeSpan.Zero);

    [Fact]
    public void constants_match_g6_limits()
    {
        PersonChatOrganization.MaxFolders.ShouldBe(20);
        PersonChatOrganization.MaxFolderNameLength.ShouldBe(40);
        PersonChatOrganization.MaxPinnedRooms.ShouldBe(25);
        PersonChatOrganization.MaxPinnedThreads.ShouldBe(50);
    }

    [Fact]
    public void create_sets_owner_keys_timestamp_and_empty_collections()
    {
        var personId = Guid.NewGuid();
        var orgId = Guid.NewGuid();

        var org = PersonChatOrganization.Create(personId, orgId, Now);

        org.Id.ShouldBe(personId);
        org.PersonId.ShouldBe(personId);
        org.OrgId.ShouldBe(orgId);
        org.UpdatedAt.ShouldBe(Now);
        org.PinnedRooms.ShouldBeEmpty();
        org.PinnedThreads.ShouldBeEmpty();
        org.Folders.ShouldBeEmpty();
        org.RoomFolders.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Work", "Work")]
    [InlineData("  Household  ", "Household")]
    [InlineData("a", "a")]
    [InlineData("\tProjects\n", "Projects")]
    public void validate_folder_name_accepts_and_trims_valid_names(string raw, string expected)
    {
        var (trimmed, error) = PersonChatOrganization.ValidateFolderName(raw);

        trimmed.ShouldBe(expected);
        error.ShouldBeNull();
    }

    [Fact]
    public void validate_folder_name_accepts_max_length_after_trim()
    {
        var exact = new string('x', PersonChatOrganization.MaxFolderNameLength);
        var (trimmed, error) = PersonChatOrganization.ValidateFolderName($"  {exact}  ");

        trimmed.ShouldBe(exact);
        error.ShouldBeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\r\n")]
    public void validate_folder_name_rejects_empty_or_whitespace(string? raw)
    {
        var (trimmed, error) = PersonChatOrganization.ValidateFolderName(raw);

        trimmed.ShouldBeNull();
        error.ShouldBe(PersonChatOrganization.FolderNameRequiredMessage);
    }

    [Fact]
    public void validate_folder_name_rejects_names_longer_than_max_length()
    {
        var tooLong = new string('a', PersonChatOrganization.MaxFolderNameLength + 1);
        var (trimmed, error) = PersonChatOrganization.ValidateFolderName(tooLong);

        trimmed.ShouldBeNull();
        error.ShouldBe(PersonChatOrganization.FolderNameRequiredMessage);
    }

    [Theory]
    [InlineData("Work\nTeam")]
    [InlineData("Work\rTeam")]
    [InlineData("Work\tTeam")]
    [InlineData("Work\0Team")]
    [InlineData("Work\u001FTeam")]
    [InlineData("Work\u007FTeam")]
    public void validate_folder_name_rejects_control_characters(string raw)
    {
        var (trimmed, error) = PersonChatOrganization.ValidateFolderName(raw);

        trimmed.ShouldBeNull();
        error.ShouldBe(PersonChatOrganization.FolderNameControlCharsMessage);
    }

    [Fact]
    public void has_folder_named_compares_case_insensitively_and_respects_exception()
    {
        var workId = Guid.NewGuid();
        var homeId = Guid.NewGuid();
        var org = PersonChatOrganization.Create(Guid.NewGuid(), Guid.NewGuid(), Now);
        org.Folders.Add(new PersonRoomFolder { Id = workId, Name = "Work", CreatedAt = Now });
        org.Folders.Add(new PersonRoomFolder { Id = homeId, Name = "Home", CreatedAt = Now });

        org.HasFolderNamed("Work").ShouldBeTrue();
        org.HasFolderNamed("work").ShouldBeTrue();
        org.HasFolderNamed("WORK").ShouldBeTrue();
        org.HasFolderNamed("Travel").ShouldBeFalse();

        org.HasFolderNamed("Work", exceptFolderId: workId).ShouldBeFalse();
        org.HasFolderNamed("work", exceptFolderId: workId).ShouldBeFalse();
        org.HasFolderNamed("home", exceptFolderId: workId).ShouldBeTrue();
    }

    [Fact]
    public void remove_folder_removes_folder_and_all_room_assignments()
    {
        var workId = Guid.NewGuid();
        var homeId = Guid.NewGuid();
        var r1 = Guid.NewGuid();
        var r2 = Guid.NewGuid();
        var r3 = Guid.NewGuid();

        var org = PersonChatOrganization.Create(Guid.NewGuid(), Guid.NewGuid(), Now);
        org.Folders.Add(new PersonRoomFolder { Id = workId, Name = "Work", CreatedAt = Now });
        org.Folders.Add(new PersonRoomFolder { Id = homeId, Name = "Home", CreatedAt = Now });
        org.RoomFolders[r1] = workId;
        org.RoomFolders[r2] = workId;
        org.RoomFolders[r3] = homeId;

        org.RemoveFolder(workId).ShouldBeTrue();
        org.Folders.Select(f => f.Id).ShouldBe([homeId]);
        org.RoomFolders.Keys.ShouldBe([r3]);
        org.RoomFolders[r3].ShouldBe(homeId);

        org.RemoveFolder(workId).ShouldBeFalse();
    }

    [Fact]
    public void remove_folder_cleans_stale_room_assignments_even_when_folder_is_missing()
    {
        var missingFolderId = Guid.NewGuid();
        var otherFolderId = Guid.NewGuid();
        var staleRoom = Guid.NewGuid();
        var keptRoom = Guid.NewGuid();

        var org = PersonChatOrganization.Create(Guid.NewGuid(), Guid.NewGuid(), Now);
        org.Folders.Add(new PersonRoomFolder { Id = otherFolderId, Name = "Other", CreatedAt = Now });
        org.RoomFolders[staleRoom] = missingFolderId;
        org.RoomFolders[keptRoom] = otherFolderId;

        org.RemoveFolder(missingFolderId).ShouldBeTrue();
        org.RoomFolders.Keys.ShouldBe([keptRoom]);
    }

    [Fact]
    public void prune_rooms_returns_false_when_nothing_is_stale()
    {
        var folderId = Guid.NewGuid();
        var room1 = Guid.NewGuid();
        var room2 = Guid.NewGuid();

        var org = PersonChatOrganization.Create(Guid.NewGuid(), Guid.NewGuid(), Now);
        org.Folders.Add(new PersonRoomFolder { Id = folderId, Name = "Work", CreatedAt = Now });
        org.PinnedRooms[room1] = Now;
        org.RoomFolders[room2] = folderId;

        var live = new HashSet<Guid> { room1, room2 };
        org.PruneRooms(live).ShouldBeFalse();
        org.PinnedRooms.ShouldContainKey(room1);
        org.RoomFolders[room2].ShouldBe(folderId);
    }

    [Fact]
    public void prune_rooms_removes_dead_pins_dead_room_assignments_and_dangling_folder_ids()
    {
        var validFolder = Guid.NewGuid();
        var danglingFolder = Guid.NewGuid();
        var livePinned = Guid.NewGuid();
        var deadPinned = Guid.NewGuid();
        var liveValidFolderRoom = Guid.NewGuid();
        var liveDanglingFolderRoom = Guid.NewGuid();
        var deadFolderRoom = Guid.NewGuid();

        var org = PersonChatOrganization.Create(Guid.NewGuid(), Guid.NewGuid(), Now);
        org.Folders.Add(new PersonRoomFolder { Id = validFolder, Name = "Valid", CreatedAt = Now });
        org.PinnedRooms[livePinned] = Now;
        org.PinnedRooms[deadPinned] = Now;
        org.RoomFolders[liveValidFolderRoom] = validFolder;
        org.RoomFolders[liveDanglingFolderRoom] = danglingFolder;
        org.RoomFolders[deadFolderRoom] = validFolder;

        var live = new HashSet<Guid> { livePinned, liveValidFolderRoom, liveDanglingFolderRoom };

        org.PruneRooms(live).ShouldBeTrue();
        org.PinnedRooms.Keys.ShouldBe([livePinned]);
        org.RoomFolders.Keys.ShouldBe([liveValidFolderRoom]);
        org.RoomFolders[liveValidFolderRoom].ShouldBe(validFolder);
        org.Folders.Select(f => f.Id).ShouldBe([validFolder]);

        org.PruneRooms(live).ShouldBeFalse();
    }

    [Fact]
    public void prune_rooms_returns_true_when_only_dead_pinned_room_is_removed()
    {
        var deadRoom = Guid.NewGuid();
        var org = PersonChatOrganization.Create(Guid.NewGuid(), Guid.NewGuid(), Now);
        org.PinnedRooms[deadRoom] = Now;

        org.PruneRooms(new HashSet<Guid>()).ShouldBeTrue();
        org.PinnedRooms.ShouldBeEmpty();
    }

    [Fact]
    public void prune_rooms_returns_true_when_only_stale_room_folder_is_removed()
    {
        var liveRoom = Guid.NewGuid();
        var org = PersonChatOrganization.Create(Guid.NewGuid(), Guid.NewGuid(), Now);
        org.RoomFolders[liveRoom] = Guid.NewGuid();

        org.PruneRooms(new HashSet<Guid> { liveRoom }).ShouldBeTrue();
        org.RoomFolders.ShouldBeEmpty();
    }

    [Fact]
    public void prune_threads_removes_only_dead_thread_pins_and_reports_change()
    {
        var liveThread = Guid.NewGuid();
        var deadThread = Guid.NewGuid();
        var org = PersonChatOrganization.Create(Guid.NewGuid(), Guid.NewGuid(), Now);

        org.PruneThreads(new HashSet<Guid> { liveThread }).ShouldBeFalse();

        org.PinnedThreads[liveThread] = Now;
        org.PinnedThreads[deadThread] = Now.AddMinutes(1);

        var live = new HashSet<Guid> { liveThread };
        org.PruneThreads(live).ShouldBeTrue();
        org.PinnedThreads.Keys.ShouldBe([liveThread]);
        org.PinnedThreads[liveThread].ShouldBe(Now);

        org.PruneThreads(live).ShouldBeFalse();
    }

    [Fact]
    public void person_data_catalog_registers_person_chat_organization_for_erasure_and_export()
    {
        var entry = PersonDataCatalog.Entries.Single(e => e.DocumentType == typeof(PersonChatOrganization));

        entry.DocumentTypeName.ShouldBe(nameof(PersonChatOrganization));
        entry.Disposition.ShouldBe(PersonDataDisposition.EraseOwned);
        entry.IncludeInPersonalExport.ShouldBeTrue();
        entry.KeySummary.ShouldBe("Id == personId");
    }
}
