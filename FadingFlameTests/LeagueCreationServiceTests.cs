using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FadingFlame.Admin;
using FadingFlame.Leagues;
using FadingFlame.Matchups;
using FadingFlame.Players;
using Moq;
using NUnit.Framework;

namespace FadingFlameTests;

public class LeagueCreationServiceTests
{
    private SeasonField _field;
    private Mock<ILeagueRepository> _leagues;
    private Mock<ISeasonRepository> _seasons;
    private Mock<IPlayerRepository> _players;
    private LeagueCreationService _service;

    [SetUp]
    public void SetUp()
    {
        _field = new SeasonField(6);
        _leagues = new Mock<ILeagueRepository>();
        _seasons = new Mock<ISeasonRepository>();
        _players = new Mock<IPlayerRepository>();
        _seasons.Setup(r => r.LoadSeasons()).ReturnsAsync(new List<Season> { _field.Next, Season.Create(1) });
        _leagues.Setup(r => r.LoadForSeason(1)).ReturnsAsync(_field.Groups);
        _leagues.Setup(r => r.PreviousParticipants(2)).ReturnsAsync(_field.Experienced);
        _players.Setup(r => r.PlayersThatEnrolledInNextSeason()).ReturnsAsync(_field.Enrolled);
        _service = new LeagueCreationService(_seasons.Object, _leagues.Object, _players.Object,
            new Mock<IMatchupRepository>().Object);
    }

    [Test]
    public async Task IncompleteEnrollmentPreservesTheExistingDraft()
    {
        _field.Enrolled.RemoveAt(0);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.MakePromotionsAndDemotions(2));
        _leagues.Verify(r => r.ReplaceDraft(It.IsAny<int>(), It.IsAny<List<League>>()), Times.Never);
    }

    [Test]
    public async Task PromotionsAreCreatedForMatchingDivisionsRegardlessOfLoadOrder()
    {
        foreach (var group in _field.Groups) group.CreateGameDays();
        _field.Groups.Reverse();
        _leagues.Setup(r => r.SavePromotionRound(It.IsAny<League>(), It.IsAny<List<Matchup>>())).ReturnsAsync(true);
        await _service.CreatePromotions(1);
        var match = _field.Group("1B").PromotionMatches.Single();
        Assert.That(match.Player1, Is.EqualTo(_field.Finisher("1B", 5)));
        Assert.That(match.Player2, Is.EqualTo(_field.Finisher("2B", 2)));
        Assert.That(_field.Group("3A").PromotionMatches, Is.Empty);
    }

    [Test]
    public async Task DraftContainsEarnedPromotionsAndSharedScenarios()
    {
        var challenger = _field.Finisher("2A", 2);
        _field.Group("1A").PromotionMatches.Single().Result.Winner = challenger;
        List<League> saved = null;
        _leagues.Setup(r => r.ReplaceDraft(2, It.IsAny<List<League>>()))
            .Callback<int, List<League>>((_, groups) => saved = groups).Returns(Task.CompletedTask);
        await _service.MakePromotionsAndDemotions(2);
        Assert.That(saved.Where(g => PromotionRules.LevelOf(g) == 1).SelectMany(g => g.Players).Select(p => p.Id),
            Does.Contain(challenger));
        foreach (var group in saved)
            Assert.That(group.GameDays.Select(d => (d.SecondaryObjective, d.Deployment)),
                Is.EqualTo(saved.First().GameDays.Select(d => (d.SecondaryObjective, d.Deployment))));
    }

    [Test]
    public async Task CannotReleaseAStaleDraft()
    {
        var draft = _field.Build();
        _leagues.Setup(r => r.LoadForSeason(2)).ReturnsAsync(draft);
        _field.Enrolled.RemoveAt(0);
        _field.SignUp("Replacement", experienced: true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.MakeSeasonOfficial(2));
        _seasons.Verify(r => r.BeginRelease(It.IsAny<int>(), It.IsAny<List<SeasonRegistration>>()), Times.Never);
        _players.Verify(r => r.ReleaseLists(It.IsAny<int>(), It.IsAny<List<SeasonRegistration>>()), Times.Never);
    }

    [Test]
    public async Task ReleaseMovesEnrolledListsAndOpensRegistrationForTheFollowingSeason()
    {
        _leagues.Setup(r => r.LoadForSeason(2)).ReturnsAsync(_field.Build());
        foreach (var player in _field.Enrolled) player.ArmyIdNextSeason = player.Id;
        _seasons.Setup(r => r.BeginRelease(2, It.IsAny<List<SeasonRegistration>>()))
            .ReturnsAsync((int _, List<SeasonRegistration> entries) => entries);
        await _service.MakeSeasonOfficial(2);
        _players.Verify(r => r.ReleaseLists(2, It.Is<List<SeasonRegistration>>(entries =>
            entries.Count == _field.Enrolled.Count && entries.All(e => e.ArmyId == e.PlayerId))), Times.Once);
        _seasons.Verify(r => r.OpenRegistration(3), Times.Once);
    }

    [Test]
    public async Task ChangedPromotionWinnerRequiresANewDraft()
    {
        _leagues.Setup(r => r.LoadForSeason(2)).ReturnsAsync(_field.Build());
        var match = _field.Group("1A").PromotionMatches.Single();
        match.Result.Winner = match.Player2;

        Assert.That(async () => await _service.MakeSeasonOfficial(2),
            Throws.TypeOf<InvalidOperationException>().With.Message.Contains("Placements for League 1"));
        _seasons.Verify(r => r.OpenRegistration(3), Times.Never);
    }

    [Test]
    public async Task InterruptedReleaseResumesWithTheOriginalRoster()
    {
        var roster = _field.Enrolled.Select(p => new SeasonRegistration(p.Id, p.Id)).ToList();
        _field.Next.ReleaseRoster = roster;
        _players.SetupSequence(r => r.ReleaseLists(2, roster))
            .ThrowsAsync(new TimeoutException()).Returns(Task.CompletedTask);
        await Assert.ThrowsAsync<TimeoutException>(() => _service.MakeSeasonOfficial(2));
        _seasons.Verify(r => r.OpenRegistration(It.IsAny<int>()), Times.Never);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.MakePromotionsAndDemotions(2));
        await _service.MakeSeasonOfficial(2);
        _seasons.Verify(r => r.OpenRegistration(3), Times.Once);
        _players.Verify(r => r.PlayersThatEnrolledInNextSeason(), Times.Never);
    }

    [Test]
    public async Task StaleAdminPageCannotReleaseTheWrongSeason()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.MakeSeasonOfficial(1));
        _seasons.Verify(r => r.BeginRelease(It.IsAny<int>(), It.IsAny<List<SeasonRegistration>>()), Times.Never);
    }

    [Test]
    public async Task RetryCreatesMissingFixturesAndPreservesReportedMatches()
    {
        var finished = _field.Group("1A").PromotionMatches.Single();
        var missing = _field.Group("2B");
        missing.CreateGameDays();
        _leagues.Setup(r => r.SavePromotionRound(missing, It.IsAny<List<Matchup>>())).ReturnsAsync(true);
        await _service.CreatePromotions(1);
        Assert.That(_field.Group("1A").PromotionMatches.Single(), Is.SameAs(finished));
        Assert.That(missing.PromotionMatches, Has.Count.EqualTo(1));
        await _service.CreatePromotions(1);
        _leagues.Verify(r => r.SavePromotionRound(It.IsAny<League>(), It.IsAny<List<Matchup>>()), Times.Once);
    }
}
