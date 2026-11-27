using System;
using System.Collections.Generic;
using System.Linq;
using FadingFlame.Matchups;
using MongoDB.Bson;

namespace FadingFlame.Leagues;

public record PromotionFixture(League Host, int Level, ObjectId Defender, ObjectId Challenger)
{
    public bool RequiresMatch => PromotionRules.IsPlayer(Defender) && PromotionRules.IsPlayer(Challenger);

    public Matchup PlayedMatch => Host.PromotionMatches.SingleOrDefault(m =>
        m.IsPromotion && m.Player1 == Defender && m.Player2 == Challenger);
}

public static class PromotionRules
{
    internal static bool IsPlayer(ObjectId id) => id != ObjectId.Empty && id != LeagueConstants.FreeWinPlayer;

    public static int LevelOf(League group)
    {
        var id = group.DivisionId;
        if (string.IsNullOrEmpty(id) || char.ToUpperInvariant(id[^1]) is not ('A' or 'B') ||
            !int.TryParse(id[..^1], out var level) || level < 1 || id[..^1] != level.ToString())
            throw new InvalidOperationException($"Invalid league division '{id}'.");
        return level;
    }

    public static List<PromotionFixture> Fixtures(List<League> groups) =>
        PromotionContests(groups).Where(f => f.RequiresMatch).ToList();

    private static List<PromotionFixture> PromotionContests(List<League> groups)
    {
        var byDivision = new Dictionary<string, League>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            LevelOf(group);
            if (!byDivision.TryAdd(group.DivisionId, group))
                throw new InvalidOperationException($"Division {group.DivisionId} occurs twice.");
            if (group.Players.Count != League.MaxPlayerCount)
                throw new InvalidOperationException($"Current division {group.DivisionId} needs six players to determine promotions.");
        }

        var fixtures = new List<PromotionFixture>();
        foreach (var host in groups)
        {
            var level = LevelOf(host);
            var lane = host.DivisionId[^1];
            if (level > 1 && byDivision.TryGetValue($"{level + 2}{lane}", out var twoBelow))
                AddFixture(host, 4, twoBelow, 1);
            if (byDivision.TryGetValue($"{level + 1}{lane}", out var oneBelow))
                AddFixture(host, 5, oneBelow, 2);
        }
        return fixtures;

        void AddFixture(League host, int defenderPlace, League lower, int challengerPlace)
        {
            fixtures.Add(new PromotionFixture(host, LevelOf(host),
                host.Players[defenderPlace - 1].Id, lower.Players[challengerPlace - 1].Id));
        }
    }

    public static string ConflictingResult(List<League> groups, IEnumerable<PromotionFixture> fixtures)
    {
        var expected = fixtures.Select(f => (f.Host, f.Defender, f.Challenger)).ToHashSet();
        foreach (var group in groups)
        {
            if (group.PromotionMatches.Any(m => m.IsFinished && IsPlayer(m.Player1) && IsPlayer(m.Player2) &&
                !expected.Contains((group, m.Player1, m.Player2))))
                return $"A recorded promotion result conflicts with the standings in {group.DivisionId}. Review that result before creating the next season.";
        }
        return null;
    }

    public static Dictionary<ObjectId, int> EarnedLevels(List<League> groups)
    {
        var contests = PromotionContests(groups);
        var conflict = ConflictingResult(groups, contests);
        if (conflict != null) throw new InvalidOperationException(conflict);
        var levels = new Dictionary<ObjectId, int>();
        var bottom = groups.Select(LevelOf).DefaultIfEmpty().Max();
        foreach (var group in groups)
        {
            var level = LevelOf(group);
            foreach (var standing in group.Players)
            {
                if (!IsPlayer(standing.Id)) continue;
                if (!levels.TryAdd(standing.Id, level))
                    throw new InvalidOperationException($"A player in {group.DivisionId} appears twice in the standings.");
            }
            var winner = group.Players.First().Id;
            var last = group.Players.Last().Id;
            if (level > 1 && IsPlayer(winner)) levels[winner] = level - 1;
            if (level < bottom && IsPlayer(last)) levels[last] = level + 1;
        }

        foreach (var fixture in contests)
        {
            // A withdrawal leaves a placeholder in the standings. Its opponent takes the higher place.
            if (!fixture.RequiresMatch)
            {
                if (IsPlayer(fixture.Challenger)) levels[fixture.Challenger] = fixture.Level;
                continue;
            }

            var match = fixture.PlayedMatch;
            if (match?.Result == null)
                throw new InvalidOperationException($"Create and finish the promotion matches for {fixture.Host.DivisionId} first.");
            var challengerWon = !match.Result.IsDraw && match.Result.Winner == fixture.Challenger;
            if (!challengerWon && !match.Result.IsDraw && match.Result.Winner != fixture.Defender)
                throw new InvalidOperationException($"Invalid promotion winner in {fixture.Host.DivisionId}.");
            levels[fixture.Defender] = challengerWon ? fixture.Level + 1 : fixture.Level;
            levels[fixture.Challenger] = challengerWon ? fixture.Level : fixture.Level + 1;
        }
        return levels;
    }
}
