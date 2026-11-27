using System;
using System.Linq;
using FadingFlame.Leagues;
using MongoDB.Bson;
using NUnit.Framework;

namespace FadingFlameTests;

public class PromotionRulesTests
{
    [TestCase("1A", 1, 1)]
    [TestCase("2B", 1, 1)]
    [TestCase("3A", 1, 2)]
    [TestCase("4A", 1, 3)]
    [TestCase("2A", 3, 2)]
    [TestCase("3B", 6, 4)]
    [TestCase("4A", 6, 4)]
    public void AutomaticMovement(string division, int place, int expectedLevel)
    {
        var field = new SeasonField(8);
        var earned = PromotionRules.EarnedLevels(field.Groups);
        Assert.That(earned[field.Finisher(division, place)], Is.EqualTo(expectedLevel));
    }

    [TestCase("2A", 5, "3A", 2, true)]
    [TestCase("2A", 5, "3A", 2, false)]
    [TestCase("2B", 4, "4B", 1, true)]
    [TestCase("2B", 4, "4B", 1, false)]
    public void ChallengerWinOrDrawDecidesBothDestinations(string host, int defendingPlace,
        string lower, int challengingPlace, bool challengerWins)
    {
        var field = new SeasonField(8);
        var defender = field.Finisher(host, defendingPlace);
        var challenger = field.Finisher(lower, challengingPlace);
        var match = field.Group(host).PromotionMatches.Single(m => m.Player1 == defender);
        Assert.That(match.Player2, Is.EqualTo(challenger));
        match.Result.Winner = challengerWins ? challenger : ObjectId.Empty;

        field.Groups.Reverse();
        field.Group(host).GameDays.Last().Matchups.Reverse();
        var levels = PromotionRules.EarnedLevels(field.Groups);
        Assert.That(levels[challenger], Is.EqualTo(challengerWins ? 2 : 3));
        Assert.That(levels[defender], Is.EqualTo(challengerWins ? 3 : 2));
    }

    [Test]
    public void LeagueTenHostsATwoLevelPromotion()
    {
        var field = new SeasonField(23);
        var defender = field.Finisher("10A", 4);
        var challenger = field.Finisher("12A", 1);
        Assert.That(field.Group("10A").PromotionMatches.Any(m => m.Player1 == defender && m.Player2 == challenger));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void MissingOrUnfinishedPromotionIdentifiesItsHost(bool missing)
    {
        var field = new SeasonField(3);
        var matches = field.Group("1A").GameDays.Last().Matchups;
        if (missing) matches.Clear();
        else matches.Single().Result = null;
        Assert.That(() => field.Build(), Throws.TypeOf<InvalidOperationException>().With.Message.Contains("1A"));
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void WithdrawnDefenderConcedesThePromotionWithoutAReport(bool twoLevels, bool freeWinDummy)
    {
        var field = new SeasonField(8);
        var host = field.Group("2A");
        var challenger = twoLevels ? field.Finisher("4A", 1) : field.Finisher("3A", 2);
        host.Players[twoLevels ? 3 : 4].Id = freeWinDummy ? LeagueConstants.FreeWinPlayer : ObjectId.Empty;
        host.GameDays.Last().Matchups.RemoveAll(m => m.Player2 == challenger);

        Assert.That(PromotionRules.Fixtures(field.Groups).Any(f => f.Challenger == challenger), Is.False);
        var levels = PromotionRules.EarnedLevels(field.Groups);
        Assert.That(levels[challenger], Is.EqualTo(2));
        Assert.That(levels.ContainsKey(ObjectId.Empty), Is.False);
        Assert.That(levels.ContainsKey(LeagueConstants.FreeWinPlayer), Is.False);
    }

    [Test]
    public void LegacyLowercaseDivisionsStillPairWithUppercaseDivisions()
    {
        var field = new SeasonField(3);
        var challenger = field.Finisher("2A", 2);
        field.Group("2A").DivisionId = "2a";
        var match = field.Group("1A").PromotionMatches.Single();
        match.Result.Winner = challenger;
        Assert.That(PromotionRules.EarnedLevels(field.Groups)[challenger], Is.EqualTo(1));
    }

    [Test]
    public void IncompletePreviousGroupIdentifiesTheDivision()
    {
        var field = new SeasonField(4);
        field.Group("2B").Players.RemoveAt(5);
        Assert.That(() => field.Build(), Throws.TypeOf<InvalidOperationException>().With.Message.Contains("2B"));
    }
}
