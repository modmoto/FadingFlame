using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FadingFlame.Leagues;
using FadingFlame.Matchups;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using NUnit.Framework;

namespace FadingFlameTests;

public class SeasonDraftRepositoryTests
{
    private MongoClient _client;
    private MatchupRepository _matches;
    private LeagueRepository _leagues;
    private SeasonField _field;
    private bool _ownsTestSeasons;

    [SetUp]
    public async Task CreateField()
    {
        _ownsTestSeasons = false;
        var connection = Environment.GetEnvironmentVariable("DISPOSABLE_SEASON_TEST_MONGO");
        if (string.IsNullOrEmpty(connection))
            Assert.Ignore("Set DISPOSABLE_SEASON_TEST_MONGO to a fresh, disposable MongoDB instance.");

        _client = new MongoClient(connection);
        _matches = new MatchupRepository(_client);
        _leagues = new LeagueRepository(_client, _matches);
        Assert.That(await _leagues.LoadAllLeagues(), Is.Empty, "This test requires an empty league database.");
        _ownsTestSeasons = true;
        _field = new SeasonField(4);
        await _leagues.Insert(_field.Groups);
    }

    [TearDown]
    public async Task DeleteTestSeasons()
    {
        if (!_ownsTestSeasons) return;
        await _leagues.DeleteForSeason(2);
        await _leagues.DeleteForSeason(1);
    }

    [Test]
    public async Task RebuildingTheSameDraftReplacesItsMatchesAndExcludesNewcomersFromHistory()
    {
        var newcomer = _field.SignUp("First timer");
        for (int i = 0; i < 5; i++) _field.SignUp($"New {i}");
        var draft = _field.Build();
        await _leagues.ReplaceDraft(2, draft);
        var original = await _leagues.LoadForSeason(2);
        var oldMatches = MatchIds(original);
        await _leagues.ReplaceDraft(2, draft);

        var replacement = await _leagues.LoadForSeason(2);
        Assert.That(replacement.SelectMany(g => g.Players).Select(p => p.Id),
            Is.EquivalentTo(_field.Enrolled.Select(p => p.Id)));
        Assert.That(replacement.SelectMany(g => g.GameDays).Sum(d => d.Matchups.Count),
            Is.EqualTo(replacement.Count * 15));
        Assert.That(await _matches.LoadMatches(oldMatches), Is.Empty);
        var history = await _leagues.PreviousParticipants(2);
        Assert.That(history, Does.Contain(_field.Finisher("1A", 1)));
        Assert.That(history, Does.Not.Contain(newcomer.Id));
    }

    [Test]
    public async Task InterruptedInsertPreservesTheExistingScheduleAndRemovesTheStagedMatches()
    {
        var draft = _field.Build();
        await _leagues.ReplaceDraft(2, draft);
        var oldMatches = MatchIds(draft);
        var interrupted = new Mock<IMatchupRepository>();
        interrupted.Setup(r => r.InsertMatches(It.IsAny<List<Matchup>>())).Returns(async (List<Matchup> batch) =>
        {
            await _matches.InsertMatches(batch);
            throw new TimeoutException();
        });

        var failedWriter = new LeagueRepository(_client, interrupted.Object);
        await Assert.ThrowsAsync<TimeoutException>(() => failedWriter.ReplaceDraft(2, draft));
        var recovered = await _leagues.LoadForSeason(2);
        Assert.That(MatchIds(recovered), Is.EquivalentTo(oldMatches));
        Assert.That((await _matches.LoadMatches(oldMatches)).Count, Is.EqualTo(oldMatches.Count));
        Assert.That(await _matches.LoadMatches(MatchIds(draft)), Is.Empty);
    }

    [Test]
    public async Task IncompleteWriteFromAnotherProcessIsHiddenUntilTheNextRebuildRecoversIt()
    {
        var original = _field.Build();
        await _leagues.ReplaceDraft(2, original);
        var staged = _field.Build();
        foreach (var group in staged) group.Id = ObjectId.GenerateNewId();
        var journals = _client.GetDatabase("FadingFlame").GetCollection<BsonDocument>("DraftReplacement");
        await journals.InsertOneAsync(new BsonDocument
        {
            { "_id", 2 },
            { "Token", ObjectId.GenerateNewId() },
            { "Writer", ObjectId.GenerateNewId() },
            { "NewGroups", new BsonArray(staged.Select(g => g.Id)) },
            { "NewMatches", new BsonArray(MatchIds(staged)) },
            { "PreviousGroups", new BsonArray(original.Select(g => g.Id)) },
            { "PreviousMatches", new BsonArray(MatchIds(original)) }
        });
        await _leagues.Insert(staged.Take(1).ToList());

        Assert.That(MatchIds(await _leagues.LoadForSeason(2)), Is.EquivalentTo(MatchIds(original)));
        Assert.That(await _matches.LoadMatches(MatchIds(staged)), Is.Not.Empty);

        var replacement = _field.Build();
        await _leagues.ReplaceDraft(2, replacement);
        Assert.That(MatchIds(await _leagues.LoadForSeason(2)), Is.EquivalentTo(MatchIds(replacement)));
        Assert.That(await _matches.LoadMatches(MatchIds(staged)), Is.Empty);
    }

    [Test]
    public async Task InterruptedCleanupKeepsTheCompletedReplacementAndRemovesRetiredMatches()
    {
        var original = _field.Build();
        await _leagues.ReplaceDraft(2, original);
        var interrupted = new Mock<IMatchupRepository>();
        interrupted.Setup(r => r.InsertMatches(It.IsAny<List<Matchup>>()))
            .Returns((List<Matchup> batch) => _matches.InsertMatches(batch));
        interrupted.Setup(r => r.DeleteMatches(It.IsAny<List<ObjectId>>())).ThrowsAsync(new TimeoutException());
        var failedWriter = new LeagueRepository(_client, interrupted.Object);
        var next = _field.Build();

        await Assert.ThrowsAsync<TimeoutException>(() => failedWriter.ReplaceDraft(2, next));
        var recovered = await _leagues.LoadForSeason(2);
        Assert.That(MatchIds(recovered), Is.EquivalentTo(MatchIds(next)));
        Assert.That(await _matches.LoadMatches(MatchIds(original)), Is.Empty);
    }

    [Test]
    public async Task SavingPromotionRoundPreservesConcurrentMatchResultsAndRejectsStaleGroupVersion()
    {
        var group = _field.Group("1A");
        var firstEditor = await _leagues.Load(group.Id);
        var staleEditor = await _leagues.Load(group.Id);
        var game = await _matches.LoadMatch(group.GameDays.First().MatchupIds.First());
        game.Result = new MatchResult { Winner = game.Player1 };
        await _matches.UpdateMatch(game);

        var firstPromotion = Matchup.CreatePromotionGame(_field.Finisher("1A", 5), _field.Finisher("2A", 2));
        firstEditor.SetPromotionMatches(new List<Matchup> { firstPromotion });
        Assert.That(await _leagues.SavePromotionRound(firstEditor, new List<Matchup> { firstPromotion }), Is.True);
        Assert.That((await _matches.LoadMatch(game.Id)).Result.Winner, Is.EqualTo(game.Player1));

        var conflicting = Matchup.CreatePromotionGame(firstPromotion.Player1, firstPromotion.Player2);
        staleEditor.SetPromotionMatches(new List<Matchup> { conflicting });
        Assert.That(await _leagues.SavePromotionRound(staleEditor, new List<Matchup> { conflicting }), Is.False);
        Assert.That(await _matches.LoadMatch(conflicting.Id), Is.Null);
        Assert.That((await _leagues.Load(group.Id)).PromotionMatches.Single().Id, Is.EqualTo(firstPromotion.Id));
    }

    private static List<ObjectId> MatchIds(List<League> groups) =>
        groups.SelectMany(g => g.GameDays).SelectMany(d => d.MatchupIds).ToList();
}
