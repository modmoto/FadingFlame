using System;
using System.Collections.Generic;
using System.Linq;
using FadingFlame.Leagues;
using NUnit.Framework;

namespace FadingFlameTests;

public class SeasonPlacementTests
{
    [TestCase(0, 6)]
    [TestCase(1, 5)]
    [TestCase(13, 5)]
    [TestCase(23, 1)]
    [TestCase(109, 5)]
    public void EnrollmentWarningGivesTheExactShortfall(int count, int missing)
    {
        var field = new SeasonField(0);
        for (int i = 0; i < count; i++) field.SignUp($"Player {i}", experienced: true);
        Assert.That(SeasonPlacement.EnrollmentWarning(field.Enrolled, field.Experienced),
            Does.Contain($"Enroll {missing} more"));
    }

    [Test]
    public void FullHeadcountStillRequiresEnoughExperiencedPlayers()
    {
        var field = new SeasonField(3);
        for (int i = 0; i < 6; i++) field.SignUp($"New player {i}", assessment: 10);
        Assert.That(() => field.Build(), Throws.TypeOf<InvalidOperationException>()
            .With.Message.Contains("6 more experienced players"));
    }

    [Test]
    public void ReturningPlayersCanFillProtectedVacanciesEvenAtDefaultMmr()
    {
        var field = new SeasonField(3);
        for (int i = 0; i < 6; i++) field.SignUp($"Returning {i}", experienced: true);
        var newcomers = Enumerable.Range(1, 6).Select(i => field.SignUp($"New {i}", assessment: 10)).ToList();
        var draft = field.Build();
        Assert.That(draft.Single(g => g.DivisionId == "3A").Players.Select(p => p.Id),
            Is.EquivalentTo(newcomers.Select(p => p.Id)));
    }

    [Test]
    public void EntrantsShareVacanciesInOrderOfReturningMmrAndNewPlayerAssessment()
    {
        var field = new SeasonField(4);
        var strongestReturner = field.SignUp("Highest rated", experienced: true, rating: 1990, assessment: 1);
        var strongestNewcomer = field.SignUp("Highest assessment", assessment: 10);
        for (int i = 0; i < 16; i++) field.SignUp($"Lower assessment {i}", assessment: 2);
        var draft = field.Build();
        var levelThree = draft.Where(g => PromotionRules.LevelOf(g) == 3).SelectMany(g => g.Players).Select(p => p.Id);
        Assert.That(levelThree, Does.Contain(strongestReturner.Id));
        Assert.That(levelThree, Does.Contain(strongestNewcomer.Id));
    }

    [Test]
    public void ShrinkingPastAnEmptyMiddleLevelStillPlacesEverySignup()
    {
        var field = new SeasonField(12);
        var leaving = field.Groups.Where(g => PromotionRules.LevelOf(g) is 2 or 3 or 4)
            .SelectMany(g => g.Players).Select(p => p.Id).ToHashSet();
        field.Enrolled.RemoveAll(p => leaving.Contains(p.Id));
        AssertSeason(field, field.Build());
    }

    [TestCase(1, 1)]
    [TestCase(2, 2)]
    [TestCase(3, 3)]
    [TestCase(4, 4)]
    [TestCase(5, 7)]
    [TestCase(18, 11)]
    [TestCase(17, 18)]
    [TestCase(18, 37)]
    public void CompleteSeasonHasFullGroupsAndPlayableSchedules(int previousGroups, int nextGroups)
    {
        var field = new SeasonField(previousGroups);
        int target = nextGroups * 6;
        if (field.Enrolled.Count > target) field.Enrolled.RemoveRange(target, field.Enrolled.Count - target);
        while (field.Enrolled.Count < target) field.SignUp($"New {field.Enrolled.Count}");
        field.Groups.Reverse();
        var draft = field.Build();
        AssertSeason(field, draft);
        if (nextGroups == 37)
            Assert.That(draft.Last().Name, Is.EqualTo("League 19A"));
    }

    [Test]
    public void WithdrawnPlayerReplacedAfterDraftRequiresRebuildEvenWithSameHeadcount()
    {
        var field = new SeasonField(4);
        var draft = field.Build();
        field.Enrolled.RemoveAt(0);
        field.SignUp("Replacement", experienced: true);
        Assert.That(SeasonPlacement.DraftWarning(draft, field.Enrolled, field.Experienced), Does.Contain("Rebuild"));
    }

    [TestCase("1A")]
    [TestCase("3A")]
    [TestCase("invalid")]
    public void DraftWithDuplicateMissingOrInvalidDivisionIsBlocked(string replacementId)
    {
        var field = new SeasonField(2);
        var draft = field.Build();
        draft.Last().DivisionId = replacementId;
        Assert.That(SeasonPlacement.DraftWarning(draft, field.Enrolled, field.Experienced), Does.Contain("division"));
    }

    [Test]
    public void DraftScheduledBeforeStartDateChangeMustBeRebuilt()
    {
        var field = new SeasonField(1);
        var draft = field.Build();
        field.Next.StartDate = field.Next.StartDate.AddDays(7);
        Assert.That(SeasonPlacement.DraftWarning(draft, field.Enrolled, field.Experienced, field.Next),
            Does.Contain("start date"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void DraftWithMissingOrRepeatedGamesMustBeRebuilt(bool repeated)
    {
        var field = new SeasonField(1);
        var draft = field.Build();
        var days = draft.Single().GameDays;
        if (repeated) days.Last().Matchups = days.First().Matchups;
        else days.Last().Matchups.Clear();
        Assert.That(SeasonPlacement.DraftWarning(draft, field.Enrolled, field.Experienced),
            Does.Contain("schedule for 1A"));
    }

    private static void AssertSeason(SeasonField field, List<League> draft)
    {
        Assert.That(draft.SelectMany(g => g.Players).Select(p => p.Id),
            Is.EquivalentTo(field.Enrolled.Select(p => p.Id)));
        foreach (var group in draft)
        {
            Assert.That(group.Players, Has.Count.EqualTo(6));
            Assert.That(group.GameDays, Has.Count.EqualTo(5));
            var games = group.GameDays.SelectMany(d => d.Matchups).ToList();
            foreach (var player in group.Players)
            {
                var opponents = games.Where(m => m.Player1 == player.Id || m.Player2 == player.Id)
                    .Select(m => m.Player1 == player.Id ? m.Player2 : m.Player1);
                Assert.That(opponents, Is.EquivalentTo(group.Players.Where(p => p.Id != player.Id).Select(p => p.Id)));
            }
        }
    }
}
