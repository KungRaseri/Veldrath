using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RealmEngine.Data.Persistence;
using RealmEngine.Data.Repositories;
using RealmEngine.Data.Seeders;
using RealmEngine.Shared.Abstractions;
using RealmEngine.Shared.Models;
using Veldrath.Server.Data.Repositories;
using Veldrath.Server.Features.Characters;
using Veldrath.Server.Features.Quest;
using Character = Veldrath.Server.Data.Entities.Character;

namespace Veldrath.Server.Tests.Features;

/// <summary>
/// Unit tests for the quest mutation hub handlers in
/// <see cref="Veldrath.Server.Features.Quest.QuestMutationHubCommands"/>: accept, abandon, turn in and advance.
/// Every case checks the returned result, the journal that was persisted back to the character, and the projection
/// the client receives (<c>Quests</c>), because a mutation that returns success but writes nothing would leave the
/// journal and the HUD describing different worlds.
/// </summary>
public class QuestMutationHubCommandHandlerTests
{
    private const string Active = CharacterQuestEntry.StatusActive;
    private const string Completed = CharacterQuestEntry.StatusCompleted;

    // ── Fixtures ──────────────────────────────────────────────────────────────

    private static Character MakeCharacter(string blob = "[]") => new()
    {
        Id = Guid.NewGuid(),
        AccountId = Guid.NewGuid(),
        Name = "QuestHero",
        ClassName = "Warrior",
        SlotIndex = 1,
        Attributes = "{}",
        InventoryBlob = "[]",
        QuestBlob = blob,
    };

    private static string Journal(params CharacterQuestEntry[] entries) =>
        QuestJournal.Serialize(entries);

    private static CharacterQuestEntry Entry(
        string slug,
        string status = Active,
        int gold = 25,
        int xp = 60,
        Dictionary<string, int>? objectives = null,
        Dictionary<string, int>? progress = null) =>
        new(slug,
            $"Title of {slug}",
            $"Description of {slug}",
            status,
            gold,
            xp,
            objectives ?? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
            progress ?? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
            DateTimeOffset.UtcNow);

    private static (Mock<ICharacterRepository> Repo, Character Character) CharacterRepo(Character character)
    {
        var repo = new Mock<ICharacterRepository>();
        repo.Setup(r => r.GetByIdAsync(character.Id, It.IsAny<CancellationToken>())).ReturnsAsync(character);
        repo.Setup(r => r.UpdateAsync(It.IsAny<Character>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        return (repo, character);
    }

    private static Mock<ICharacterRepository> MissingCharacterRepo()
    {
        var repo = new Mock<ICharacterRepository>();
        repo.Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Character?)null);
        return repo;
    }

    private static Mock<IQuestRepository> QuestRepo(params Quest[] quests)
    {
        var repo = new Mock<IQuestRepository>();
        repo.Setup(r => r.GetAllAsync()).ReturnsAsync(quests.ToList());
        foreach (var quest in quests)
            repo.Setup(r => r.GetBySlugAsync(quest.Slug)).ReturnsAsync(quest);
        repo.Setup(r => r.GetBySlugAsync(It.IsAny<string>()))
            .ReturnsAsync((string slug) => quests.FirstOrDefault(q => q.Slug == slug));
        return repo;
    }

    /// <summary>
    /// A real <see cref="ContentDbContext"/> over SQLite seeded with the shipped quest catalog.
    /// </summary>
    /// <remarks>
    /// The accept handler copies objectives and rewards straight out of the catalog, so a fixture that stubbed the
    /// shared model would prove nothing about the shipped rows: this seeds <see cref="QuestsSeeder"/> and then reads
    /// through <see cref="EfCoreQuestRepository"/>, owned JSON columns included.
    /// </remarks>
    private sealed class SeededQuestCatalog : IDisposable
    {
        private readonly SqliteConnection _connection = new("Data Source=:memory:");

        private SeededQuestCatalog() => _connection.Open();

        public ContentDbContext Db { get; private set; } = null!;

        public IQuestRepository Repository =>
            new EfCoreQuestRepository(Db, NullLogger<EfCoreQuestRepository>.Instance);

        public static async Task<SeededQuestCatalog> CreateAsync()
        {
            var catalog = new SeededQuestCatalog();
            catalog.Db = new ContentDbContext(new DbContextOptionsBuilder<ContentDbContext>()
                .UseSqlite(catalog._connection)
                .Options);
            await catalog.Db.Database.EnsureCreatedAsync();
            await QuestsSeeder.SeedAsync(catalog.Db);
            return catalog;
        }

        public void Dispose()
        {
            Db.Dispose();
            _connection.Dispose();
        }
    }

    private static AcceptQuestHubCommandHandler AcceptHandler(
        ICharacterRepository chars, IQuestRepository quests) =>
        new(chars, quests, NullLogger<AcceptQuestHubCommandHandler>.Instance);

    private static AbandonQuestHubCommandHandler AbandonHandler(ICharacterRepository chars) =>
        new(chars, NullLogger<AbandonQuestHubCommandHandler>.Instance);

    private static TurnInQuestHubCommandHandler TurnInHandler(
        ICharacterRepository chars, IQuestRepository quests) =>
        new(chars, quests, NullLogger<TurnInQuestHubCommandHandler>.Instance);

    private static AdvanceQuestObjectivesHubCommandHandler AdvanceHandler(ICharacterRepository chars) =>
        new(chars, NullLogger<AdvanceQuestObjectivesHubCommandHandler>.Instance);

    // ── AcceptQuestHubCommandHandler ──────────────────────────────────────────

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Accept_WithoutSlug_FailsWithoutTouchingTheCharacter(string slug)
    {
        var (repo, character) = CharacterRepo(MakeCharacter());

        var result = await AcceptHandler(repo.Object, QuestRepo().Object)
            .Handle(new AcceptQuestHubCommand(character.Id, slug), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("slug is required");
        repo.Verify(r => r.UpdateAsync(It.IsAny<Character>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Accept_UnknownCharacter_ReportsTheMissingCharacter()
    {
        var id = Guid.NewGuid();

        var result = await AcceptHandler(MissingCharacterRepo().Object, QuestRepo().Object)
            .Handle(new AcceptQuestHubCommand(id, "missing-quest"), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain(id.ToString()).And.Contain("not found");
    }

    [Fact]
    public async Task Accept_QuestAlreadyInJournal_FailsAndKeepsTheJournal()
    {
        var character = MakeCharacter(Journal(Entry("wolves")));
        var (repo, _) = CharacterRepo(character);

        var result = await AcceptHandler(repo.Object, QuestRepo(new Quest { Slug = "wolves" }).Object)
            .Handle(new AcceptQuestHubCommand(character.Id, "wolves"), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("already in your journal");
        repo.Verify(r => r.UpdateAsync(It.IsAny<Character>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Accept_JournalSlugMatchIsCaseInsensitive()
    {
        var character = MakeCharacter(Journal(Entry("Wolves")));
        var (repo, _) = CharacterRepo(character);

        var result = await AcceptHandler(repo.Object, QuestRepo(new Quest { Slug = "wolves" }).Object)
            .Handle(new AcceptQuestHubCommand(character.Id, "wolves"), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("already in your journal");
    }

    [Fact]
    public async Task Accept_UnknownCatalogQuest_Fails()
    {
        var character = MakeCharacter();
        var (repo, _) = CharacterRepo(character);

        var result = await AcceptHandler(repo.Object, QuestRepo().Object)
            .Handle(new AcceptQuestHubCommand(character.Id, "no-such-quest"), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("no-such-quest").And.Contain("does not exist");
    }

    [Fact]
    public async Task Accept_CatalogLookupThrows_FailsInsteadOfPropagating()
    {
        var character = MakeCharacter();
        var (repo, _) = CharacterRepo(character);
        var quests = new Mock<IQuestRepository>();
        quests.Setup(r => r.GetBySlugAsync(It.IsAny<string>()))
            .ThrowsAsync(new InvalidOperationException("catalog is down"));

        var result = await AcceptHandler(repo.Object, quests.Object)
            .Handle(new AcceptQuestHubCommand(character.Id, "wolves"), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("does not exist");
        repo.Verify(r => r.UpdateAsync(It.IsAny<Character>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Accept_ValidQuest_AppendsAnActiveEntryWithEmptyProgress()
    {
        var character = MakeCharacter();
        var (repo, _) = CharacterRepo(character);
        var quest = new Quest
        {
            Slug = "wolves",
            Title = "Thin the Pack",
            Description = "Cull the wolves.",
            GoldReward = 40,
            XpReward = 120,
            Objectives = new Dictionary<string, int> { ["kill:Barrow Wolf"] = 3 },
        };

        var result = await AcceptHandler(repo.Object, QuestRepo(quest).Object)
            .Handle(new AcceptQuestHubCommand(character.Id, "wolves"), CancellationToken.None);

        result.Success.Should().BeTrue();
        var persisted = QuestJournal.Parse(character.QuestBlob).Should().ContainSingle().Subject;
        persisted.Slug.Should().Be("wolves");
        persisted.Title.Should().Be("Thin the Pack");
        persisted.Description.Should().Be("Cull the wolves.");
        persisted.Status.Should().Be(Active);
        persisted.GoldReward.Should().Be(40);
        persisted.XpReward.Should().Be(120);
        persisted.Objectives.Should().ContainKey("kill:Barrow Wolf").WhoseValue.Should().Be(3);
        persisted.Progress.Should().BeEmpty("accepting starts every objective at zero");

        var dto = result.Quests.Should().ContainSingle().Subject;
        dto.Slug.Should().Be("wolves");
        dto.CanTurnIn.Should().BeFalse();
        dto.Objectives.Should().ContainSingle();
        dto.Objectives[0].Current.Should().Be(0);
        dto.Objectives[0].Required.Should().Be(3);
        dto.Objectives[0].Complete.Should().BeFalse();
        repo.Verify(r => r.UpdateAsync(character, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Accept_BlankTitleAndZeroRewards_FallsBackToSlugAndBaseRewards()
    {
        var character = MakeCharacter();
        var (repo, _) = CharacterRepo(character);
        var quest = new Quest
        {
            Slug = "untitled",
            Title = "  ",
            BaseGoldReward = 7,
            BaseXpReward = 11,
        };

        var result = await AcceptHandler(repo.Object, QuestRepo(quest).Object)
            .Handle(new AcceptQuestHubCommand(character.Id, "untitled"), CancellationToken.None);

        result.Success.Should().BeTrue();
        var persisted = QuestJournal.Parse(character.QuestBlob).Single();
        persisted.Title.Should().Be("untitled", "a blank catalog title falls back to the slug");
        persisted.GoldReward.Should().Be(7);
        persisted.XpReward.Should().Be(11);
    }

    [Fact]
    public async Task Accept_KeepsExistingEntriesAndProjectsAllOfThem()
    {
        var character = MakeCharacter(Journal(Entry("wolves")));
        var (repo, _) = CharacterRepo(character);
        var quest = new Quest { Slug = "bandits", Title = "Bandit Trouble", GoldReward = 5, XpReward = 10 };

        var result = await AcceptHandler(repo.Object, QuestRepo(quest).Object)
            .Handle(new AcceptQuestHubCommand(character.Id, "bandits"), CancellationToken.None);

        result.Quests.Should().HaveCount(2);
        result.Quests.Select(q => q.Slug).Should().BeEquivalentTo(["wolves", "bandits"]);
        QuestJournal.Parse(character.QuestBlob).Should().HaveCount(2);
    }

    [Fact]
    public async Task Accept_FirstStepsFromTheShippedCatalog_CopiesItsObjectiveAndReward()
    {
        // The bug this pins: EfCoreQuestRepository used to map only the summary, so accepting the tutorial produced
        // a journal entry with no objectives and no rewards — complete on arrival, worth nothing.
        using var catalog = await SeededQuestCatalog.CreateAsync();
        var character = MakeCharacter();
        var (repo, _) = CharacterRepo(character);

        var result = await AcceptHandler(repo.Object, catalog.Repository)
            .Handle(new AcceptQuestHubCommand(character.Id, "first-steps"), CancellationToken.None);

        result.Success.Should().BeTrue();
        var persisted = QuestJournal.Parse(character.QuestBlob).Should().ContainSingle().Subject;
        persisted.Slug.Should().Be("first-steps");
        persisted.Title.Should().Be("First Steps");
        persisted.Description.Should().NotBeNullOrWhiteSpace("the journal shows the quest step's text");
        persisted.GoldReward.Should().Be(10);
        persisted.XpReward.Should().Be(50);
        persisted.Objectives.Should().ContainKey("talk:wayfarer-elder");
        persisted.Objectives["talk:wayfarer-elder"].Should().Be(1);
        persisted.Progress.Should().BeEmpty("accepting starts every objective at zero");
        persisted.IsComplete.Should().BeFalse("nobody has spoken to the wayfarer elder yet");

        var dto = result.Quests.Should().ContainSingle().Subject;
        dto.CanTurnIn.Should().BeFalse();
        dto.Objectives.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new QuestObjectiveDto("talk:wayfarer-elder", 0, 1, false));
        repo.Verify(r => r.UpdateAsync(character, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Accept_FirstSteps_RefusesTurnInUntilTheTalkStepIsAdvancedThenGrantsTheSeededRewards()
    {
        using var catalog = await SeededQuestCatalog.CreateAsync();
        var character = MakeCharacter();
        var (repo, _) = CharacterRepo(character);

        var accepted = await AcceptHandler(repo.Object, catalog.Repository)
            .Handle(new AcceptQuestHubCommand(character.Id, "first-steps"), CancellationToken.None);
        accepted.Success.Should().BeTrue();

        var refused = await TurnInHandler(repo.Object, QuestRepo().Object)
            .Handle(new TurnInQuestHubCommand(character.Id, "first-steps"), CancellationToken.None);

        refused.Success.Should().BeFalse("the one objective is still open");
        refused.ErrorMessage.Should().Be("Not every objective is complete yet.");
        refused.GoldReward.Should().Be(0);
        refused.XpReward.Should().Be(0);

        var advanced = await AdvanceHandler(repo.Object)
            .Handle(
                new AdvanceQuestObjectivesHubCommand(
                    character.Id, QuestObjectiveKinds.Talk, "wayfarer-elder"),
                CancellationToken.None);

        advanced.Success.Should().BeTrue();
        advanced.QuestsChanged.Should().Be(1);
        advanced.Quests.Single().CanTurnIn.Should().BeTrue();

        var turnedIn = await TurnInHandler(repo.Object, QuestRepo().Object)
            .Handle(new TurnInQuestHubCommand(character.Id, "first-steps"), CancellationToken.None);

        turnedIn.Success.Should().BeTrue();
        turnedIn.Slug.Should().Be("first-steps");
        turnedIn.GoldReward.Should().Be(10, "the reward comes from the seeded catalog row");
        turnedIn.XpReward.Should().Be(50);
        QuestJournal.Parse(character.QuestBlob).Single().Status.Should().Be(Completed);
    }

    // ── AbandonQuestHubCommandHandler ─────────────────────────────────────────

    [Fact]
    public async Task Abandon_UnknownCharacter_ReportsTheMissingCharacter()
    {
        var id = Guid.NewGuid();

        var result = await AbandonHandler(MissingCharacterRepo().Object)
            .Handle(new AbandonQuestHubCommand(id, "wolves"), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("not found");
    }

    [Fact]
    public async Task Abandon_QuestNotInJournal_Fails()
    {
        var character = MakeCharacter();
        var (repo, _) = CharacterRepo(character);

        var result = await AbandonHandler(repo.Object)
            .Handle(new AbandonQuestHubCommand(character.Id, "wolves"), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Be("That quest is not active in your journal.");
        repo.Verify(r => r.UpdateAsync(It.IsAny<Character>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Abandon_AlreadyCompletedQuest_Fails()
    {
        var character = MakeCharacter(Journal(Entry("wolves", Completed)));
        var (repo, _) = CharacterRepo(character);

        var result = await AbandonHandler(repo.Object)
            .Handle(new AbandonQuestHubCommand(character.Id, "wolves"), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("not active");
        QuestJournal.Parse(character.QuestBlob).Should().ContainSingle("a completed quest is history, not deletable");
    }

    [Fact]
    public async Task Abandon_ActiveQuest_RemovesItAndPersistsTheJournal()
    {
        var character = MakeCharacter(Journal(Entry("wolves"), Entry("bandits")));
        var (repo, _) = CharacterRepo(character);

        var result = await AbandonHandler(repo.Object)
            .Handle(new AbandonQuestHubCommand(character.Id, "wolves"), CancellationToken.None);

        result.Success.Should().BeTrue();
        result.Quests.Should().ContainSingle().Which.Slug.Should().Be("bandits");
        QuestJournal.Parse(character.QuestBlob).Should().ContainSingle().Which.Slug.Should().Be("bandits");
        repo.Verify(r => r.UpdateAsync(character, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Abandon_SlugMatchIsCaseInsensitive()
    {
        var character = MakeCharacter(Journal(Entry("Wolves")));
        var (repo, _) = CharacterRepo(character);

        var result = await AbandonHandler(repo.Object)
            .Handle(new AbandonQuestHubCommand(character.Id, "wOlVeS"), CancellationToken.None);

        result.Success.Should().BeTrue();
        result.Quests.Should().BeEmpty();
    }

    // ── TurnInQuestHubCommandHandler ──────────────────────────────────────────

    [Fact]
    public async Task TurnIn_UnknownCharacter_ReportsTheMissingCharacter()
    {
        var id = Guid.NewGuid();

        var result = await TurnInHandler(MissingCharacterRepo().Object, QuestRepo().Object)
            .Handle(new TurnInQuestHubCommand(id, "wolves"), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("not found");
    }

    [Fact]
    public async Task TurnIn_QuestNotInJournal_Fails()
    {
        var character = MakeCharacter();
        var (repo, _) = CharacterRepo(character);

        var result = await TurnInHandler(repo.Object, QuestRepo().Object)
            .Handle(new TurnInQuestHubCommand(character.Id, "wolves"), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Be("That quest is not in your journal.");
    }

    [Fact]
    public async Task TurnIn_AlreadyCompleted_Fails()
    {
        var character = MakeCharacter(Journal(Entry("wolves", Completed)));
        var (repo, _) = CharacterRepo(character);

        var result = await TurnInHandler(repo.Object, QuestRepo().Object)
            .Handle(new TurnInQuestHubCommand(character.Id, "wolves"), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("already been turned in");
        repo.Verify(r => r.UpdateAsync(It.IsAny<Character>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TurnIn_IncompleteObjectives_Fails()
    {
        var character = MakeCharacter(Journal(Entry(
            "wolves",
            objectives: new() { ["kill:Barrow Wolf"] = 3 },
            progress: new() { ["kill:Barrow Wolf"] = 1 })));
        var (repo, _) = CharacterRepo(character);

        var result = await TurnInHandler(repo.Object, QuestRepo().Object)
            .Handle(new TurnInQuestHubCommand(character.Id, "wolves"), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Be("Not every objective is complete yet.");
        repo.Verify(r => r.UpdateAsync(It.IsAny<Character>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TurnIn_CompleteQuest_MarksItCompletedAndReturnsTheRewards()
    {
        var character = MakeCharacter(Journal(Entry(
            "wolves",
            gold: 55,
            xp: 210,
            objectives: new() { ["kill:Barrow Wolf"] = 3 },
            progress: new() { ["kill:Barrow Wolf"] = 3 })));
        var (repo, _) = CharacterRepo(character);

        var result = await TurnInHandler(repo.Object, QuestRepo().Object)
            .Handle(new TurnInQuestHubCommand(character.Id, "wolves"), CancellationToken.None);

        result.Success.Should().BeTrue();
        result.Slug.Should().Be("wolves");
        result.GoldReward.Should().Be(55);
        result.XpReward.Should().Be(210);

        var persisted = QuestJournal.Parse(character.QuestBlob).Should().ContainSingle().Subject;
        persisted.Status.Should().Be(Completed);

        var dto = result.Quests.Should().ContainSingle().Subject;
        dto.Status.Should().Be(Completed);
        dto.CanTurnIn.Should().BeFalse("a turned-in quest is no longer claimable");
        repo.Verify(r => r.UpdateAsync(character, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TurnIn_QuestWithNoObjectives_IsCompleteByDefinition()
    {
        var character = MakeCharacter(Journal(Entry("errand", gold: 3, xp: 4)));
        var (repo, _) = CharacterRepo(character);

        var result = await TurnInHandler(repo.Object, QuestRepo().Object)
            .Handle(new TurnInQuestHubCommand(character.Id, "errand"), CancellationToken.None);

        result.Success.Should().BeTrue();
        result.Quests.Single().Objectives.Should().BeEmpty();
    }

    [Fact]
    public async Task TurnIn_ProjectionClampsProgressToTheRequiredCount()
    {
        // A journal written by an older build may hold progress beyond the requirement.
        var character = MakeCharacter(Journal(Entry(
            "wolves",
            objectives: new() { ["kill:Barrow Wolf"] = 2 },
            progress: new() { ["kill:Barrow Wolf"] = 9 })));
        var (repo, _) = CharacterRepo(character);

        var result = await TurnInHandler(repo.Object, QuestRepo().Object)
            .Handle(new TurnInQuestHubCommand(character.Id, "wolves"), CancellationToken.None);

        var objective = result.Quests.Single().Objectives.Single();
        objective.Current.Should().Be(2, "the projected current count never exceeds the requirement");
        objective.Required.Should().Be(2);
        objective.Complete.Should().BeTrue();
    }

    [Fact]
    public async Task TurnIn_GatherMushroomsFromTheShippedCatalog_PaysTheThreeSeededPotions()
    {
        // The bug this pins: turn-in marked the quest completed and returned the journal's gold/xp, but nothing read
        // the catalog's `rewards.items` rows, so `gather-mushrooms` promised three potions and paid none.
        using var catalog = await SeededQuestCatalog.CreateAsync();
        var character = MakeCharacter();
        var (repo, _) = CharacterRepo(character);

        var accepted = await AcceptHandler(repo.Object, catalog.Repository)
            .Handle(new AcceptQuestHubCommand(character.Id, "gather-mushrooms"), CancellationToken.None);
        accepted.Success.Should().BeTrue();
        accepted.Quests.Single().CanTurnIn.Should().BeFalse("ten mushrooms are still to be collected");

        var advanced = await AdvanceHandler(repo.Object)
            .Handle(
                new AdvanceQuestObjectivesHubCommand(
                    character.Id, QuestObjectiveKinds.Collect, "glowcap-mushroom", 10),
                CancellationToken.None);
        advanced.QuestsChanged.Should().Be(1);
        advanced.Quests.Single().CanTurnIn.Should().BeTrue();

        var writesBefore = repo.Invocations.Count(i => i.Method.Name == nameof(ICharacterRepository.UpdateAsync));
        var turnedIn = await TurnInHandler(repo.Object, catalog.Repository)
            .Handle(new TurnInQuestHubCommand(character.Id, "gather-mushrooms"), CancellationToken.None);

        turnedIn.Success.Should().BeTrue();
        turnedIn.Slug.Should().Be("gather-mushrooms");
        turnedIn.GoldReward.Should().Be(15, "gold is paid from the stats the journal copied");
        turnedIn.XpReward.Should().Be(75, "the gold/xp reward rows must not pay a second time");
        turnedIn.Rewards.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new QuestItemRewardDto("health-potion", 3));

        CharacterBag.Count(CharacterBag.Read(character.InventoryBlob), "health-potion").Should().Be(3,
            "the seeded item reward is written into the bag the client reads");
        QuestJournal.Parse(character.QuestBlob).Single().Status.Should().Be(Completed);
        repo.Invocations.Count(i => i.Method.Name == nameof(ICharacterRepository.UpdateAsync))
            .Should().Be(writesBefore + 1, "the journal and the bag are persisted in one write");
    }

    [Fact]
    public async Task TurnIn_SecondAttempt_DoesNotGrantTheItemsAgain()
    {
        var quest = new Quest
        {
            Slug = "errand",
            RewardItems = [new QuestItemReward("health-potion", 2)],
        };
        var character = MakeCharacter(Journal(Entry("errand")));
        var (repo, _) = CharacterRepo(character);

        var first = await TurnInHandler(repo.Object, QuestRepo(quest).Object)
            .Handle(new TurnInQuestHubCommand(character.Id, "errand"), CancellationToken.None);
        first.Success.Should().BeTrue();

        var second = await TurnInHandler(repo.Object, QuestRepo(quest).Object)
            .Handle(new TurnInQuestHubCommand(character.Id, "errand"), CancellationToken.None);

        second.Success.Should().BeFalse("a turned-in quest is history");
        second.Rewards.Should().BeEmpty();
        CharacterBag.Count(CharacterBag.Read(character.InventoryBlob), "health-potion").Should().Be(2,
            "the refused second turn-in grants nothing");
    }

    [Fact]
    public async Task TurnIn_QuestGoneFromTheCatalog_CompletesWithoutItemRewards()
    {
        var character = MakeCharacter(Journal(Entry("wolves", gold: 5, xp: 10)));
        var (repo, _) = CharacterRepo(character);

        var result = await TurnInHandler(repo.Object, QuestRepo().Object)
            .Handle(new TurnInQuestHubCommand(character.Id, "wolves"), CancellationToken.None);

        result.Success.Should().BeTrue("the journal already carries the paid gold and experience");
        result.GoldReward.Should().Be(5);
        result.Rewards.Should().BeEmpty();
        CharacterBag.Read(character.InventoryBlob).Should().BeEmpty("there was no catalog row to pay from");
        QuestJournal.Parse(character.QuestBlob).Single().Status.Should().Be(Completed);
    }

    [Fact]
    public async Task TurnIn_CatalogThrows_StillCompletesAndPaysNoItems()
    {
        var character = MakeCharacter(Journal(Entry("wolves")));
        var (repo, _) = CharacterRepo(character);
        var quests = new Mock<IQuestRepository>();
        quests.Setup(r => r.GetBySlugAsync(It.IsAny<string>()))
            .ThrowsAsync(new InvalidOperationException("catalog is down"));

        var result = await TurnInHandler(repo.Object, quests.Object)
            .Handle(new TurnInQuestHubCommand(character.Id, "wolves"), CancellationToken.None);

        result.Success.Should().BeTrue("a catalog outage must not strand a completed quest in the journal");
        result.Rewards.Should().BeEmpty();
        QuestJournal.Parse(character.QuestBlob).Single().Status.Should().Be(Completed);
    }

    // ── AdvanceQuestObjectivesHubCommandHandler ───────────────────────────────

    [Theory]
    [InlineData("", "wolf")]
    [InlineData("kill", "")]
    [InlineData(" ", " ")]
    public async Task Advance_WithoutKindOrKey_Fails(string kind, string key)
    {
        var character = MakeCharacter();
        var (repo, _) = CharacterRepo(character);

        var result = await AdvanceHandler(repo.Object)
            .Handle(new AdvanceQuestObjectivesHubCommand(character.Id, kind, key), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Kind and key are required");
        repo.Verify(r => r.UpdateAsync(It.IsAny<Character>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Advance_UnknownCharacter_ReportsTheMissingCharacter()
    {
        var result = await AdvanceHandler(MissingCharacterRepo().Object)
            .Handle(new AdvanceQuestObjectivesHubCommand(Guid.NewGuid(), "kill", "wolf"), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("not found");
    }

    [Fact]
    public async Task Advance_NoMatchingObjective_SucceedsWithoutWriting()
    {
        var character = MakeCharacter(Journal(Entry("wolves", objectives: new() { ["kill:Barrow Wolf"] = 3 })));
        var before = character.QuestBlob;
        var (repo, _) = CharacterRepo(character);

        var result = await AdvanceHandler(repo.Object)
            .Handle(new AdvanceQuestObjectivesHubCommand(character.Id, "collect", "wolf-pelt"), CancellationToken.None);

        result.Success.Should().BeTrue();
        result.QuestsChanged.Should().Be(0);
        character.QuestBlob.Should().Be(before, "nothing changed, so nothing is rewritten");
        repo.Verify(r => r.UpdateAsync(It.IsAny<Character>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Advance_MatchingObjective_IncrementsAndPersists()
    {
        var character = MakeCharacter(Journal(Entry("wolves", objectives: new() { ["kill:Barrow Wolf"] = 3 })));
        var (repo, _) = CharacterRepo(character);

        var result = await AdvanceHandler(repo.Object)
            .Handle(new AdvanceQuestObjectivesHubCommand(character.Id, "kill", "Barrow Wolf"), CancellationToken.None);

        result.Success.Should().BeTrue();
        result.QuestsChanged.Should().Be(1);
        QuestJournal.Parse(character.QuestBlob).Single()
            .Progress["kill:Barrow Wolf"].Should().Be(1);

        var objective = result.Quests.Single().Objectives.Single();
        objective.Current.Should().Be(1);
        objective.Complete.Should().BeFalse();
        repo.Verify(r => r.UpdateAsync(character, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Advance_RespectsTheAmountAndCapsAtTheRequirement()
    {
        var character = MakeCharacter(Journal(Entry("wolves", objectives: new() { ["kill:Barrow Wolf"] = 2 })));
        var (repo, _) = CharacterRepo(character);

        var result = await AdvanceHandler(repo.Object)
            .Handle(new AdvanceQuestObjectivesHubCommand(character.Id, "kill", "Barrow Wolf", 5), CancellationToken.None);

        result.QuestsChanged.Should().Be(1);
        result.Quests.Single().Objectives.Single().Current.Should().Be(2);
        result.Quests.Single().CanTurnIn.Should().BeTrue();
        QuestJournal.Parse(character.QuestBlob).Single().IsComplete.Should().BeTrue();
    }

    [Fact]
    public async Task Advance_SkipsCompletedQuests()
    {
        var character = MakeCharacter(Journal(Entry(
            "wolves",
            Completed,
            objectives: new() { ["kill:Barrow Wolf"] = 3 })));
        var (repo, _) = CharacterRepo(character);

        var result = await AdvanceHandler(repo.Object)
            .Handle(new AdvanceQuestObjectivesHubCommand(character.Id, "kill", "Barrow Wolf"), CancellationToken.None);

        result.QuestsChanged.Should().Be(0);
        result.Quests.Single().CanTurnIn.Should().BeFalse();
        repo.Verify(r => r.UpdateAsync(It.IsAny<Character>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Advance_UpdatesEveryMatchingQuestInOneCall()
    {
        var character = MakeCharacter(Journal(
            Entry("wolves", objectives: new() { ["kill:Barrow Wolf"] = 2 }),
            Entry("wolf-pelts", objectives: new() { ["kill:Barrow Wolf"] = 1 })));
        var (repo, _) = CharacterRepo(character);

        var result = await AdvanceHandler(repo.Object)
            .Handle(new AdvanceQuestObjectivesHubCommand(character.Id, "kill", "Barrow Wolf"), CancellationToken.None);

        result.QuestsChanged.Should().Be(2);
        result.Quests.Should().OnlyContain(q => q.Objectives[0].Current == 1);
    }
}
