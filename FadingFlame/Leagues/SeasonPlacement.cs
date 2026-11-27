using System;
using System.Collections.Generic;
using System.Linq;
using FadingFlame.Admin;
using FadingFlame.Players;
using MongoDB.Bson;

namespace FadingFlame.Leagues;

public static class SeasonPlacement
{
    private const int LevelCapacity = 2 * League.MaxPlayerCount;
    private const int ProtectedLevels = 2;

    public static string ScheduleWarning(Season season) =>
        season.StartDate > DateTime.MaxValue.AddDays(-14 * (League.GamesCount + 1))
            ? "Set the next season start date before creating its schedule."
            : null;

    public static string EnrollmentWarning(List<Player> enrolled, IReadOnlySet<ObjectId> experienced)
    {
        var count = enrolled.Count;
        if (count == 0 || count % League.MaxPlayerCount != 0)
        {
            var missing = League.MaxPlayerCount - count % League.MaxPlayerCount;
            return $"{count} players enrolled. Enroll {missing} more to form full groups of six.";
        }
        if (enrolled.Any(p => !PromotionRules.IsPlayer(p.Id)) ||
            enrolled.Select(p => p.Id).Distinct().Count() != count)
            return "Enrollment must contain distinct players and no placeholders.";

        var protectedSeats = Math.Min(count, ProtectedLevels * LevelCapacity);
        var missingExperienced = protectedSeats - enrolled.Count(p => experienced.Contains(p.Id));
        return missingExperienced > 0
            ? $"Leagues 1 and 2 need {missingExperienced} more experienced players among the {count} signups."
            : null;
    }

    public static string DraftWarning(List<League> draft, List<Player> enrolled, IReadOnlySet<ObjectId> experienced, Season season = null)
    {
        var ids = draft.SelectMany(g => g.Players).Select(p => p.Id).ToList();
        if (draft.Count == 0 || draft.Any(g => g.Players.Count != League.MaxPlayerCount) ||
            ids.Count != enrolled.Count || !ids.ToHashSet().SetEquals(enrolled.Select(p => p.Id)))
            return "Rebuild the draft to put every enrolled player in a full group of six.";
        var expectedDivisions = Enumerable.Range(0, draft.Count).Select(LeagueConstants.DivisionIdAt)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!expectedDivisions.SetEquals(draft.Select(g => g.DivisionId)))
            return "Rebuild the draft to restore missing or duplicate divisions.";
        if (season != null && draft.Any(g => g.StartDate != season.StartDate || g.Season != season.SeasonId))
            return "Rebuild the draft using the current season number and start date.";
        foreach (var group in draft)
        {
            if (!HasRoundRobinSchedule(group))
                return $"Rebuild the draft to restore the round-robin schedule for {group.DivisionId}.";
        }
        if (draft.Where(g => PromotionRules.LevelOf(g) <= ProtectedLevels)
            .SelectMany(g => g.Players).Any(p => !experienced.Contains(p.Id)))
            return "Rebuild the draft to keep first-time players out of Leagues 1 and 2.";
        return null;
    }

    private static bool HasRoundRobinSchedule(League group)
    {
        if (group.GameDays.Count != League.GamesCount) return false;

        var roster = group.Players.Select(p => p.Id).ToHashSet();
        var pairs = new HashSet<(ObjectId, ObjectId)>();
        foreach (var day in group.GameDays)
        {
            if (day.Matchups == null || day.Matchups.Count != League.MaxPlayerCount / 2) return false;
            var playing = new HashSet<ObjectId>();
            foreach (var match in day.Matchups)
            {
                if (match.IsPromotion || !playing.Add(match.Player1) || !playing.Add(match.Player2)) return false;
                var pair = match.Player1.CompareTo(match.Player2) < 0
                    ? (match.Player1, match.Player2) : (match.Player2, match.Player1);
                if (!pairs.Add(pair)) return false;
            }
            if (!playing.SetEquals(roster)) return false;
        }
        return true;
    }

    public static List<League> Build(Season season, List<League> current, List<Player> enrolled,
        IReadOnlySet<ObjectId> experienced)
    {
        var warning = EnrollmentWarning(enrolled, experienced) ?? ScheduleWarning(season);
        if (warning != null) throw new InvalidOperationException(warning);

        var draft = new List<League>();
        foreach (var roster in AllocateLevels(current, enrolled, experienced))
        {
            var shuffled = roster.ToArray();
            Random.Shared.Shuffle(shuffled);
            foreach (var players in shuffled.Chunk(League.MaxPlayerCount))
            {
                var group = LeagueConstants.CreateGroup(season, draft.Count);
                foreach (var player in players) group.AddPlayer(player);
                group.CreateGameDays();
                draft.Add(group);
            }
        }
        var draftWarning = DraftWarning(draft, enrolled, experienced, season);
        if (draftWarning != null) throw new InvalidOperationException(draftWarning);
        return draft;
    }

    public static string PlacementWarning(List<League> draft, List<League> current,
        List<Player> enrolled, IReadOnlySet<ObjectId> experienced)
    {
        try
        {
            var expected = AllocateLevels(current, enrolled, experienced);
            var actual = draft.ToLookup(PromotionRules.LevelOf);
            for (var i = 0; i < expected.Count; i++)
            {
                var assigned = actual[i + 1].SelectMany(g => g.Players).Select(p => p.Id).ToHashSet();
                if (!assigned.SetEquals(expected[i].Select(p => p.Id)))
                    return $"Placements for League {i + 1} have changed. Rebuild the draft before release.";
            }
            return null;
        }
        catch (InvalidOperationException ex) { return ex.Message; }
    }

    private static List<List<Player>> AllocateLevels(List<League> current, List<Player> enrolled,
        IReadOnlySet<ObjectId> experienced)
    {
        var earned = PromotionRules.EarnedLevels(current);
        var standings = current.SelectMany(g => g.Players.Select((p, index) => (p.Id, Place: index + 1)))
            .Where(p => PromotionRules.IsPlayer(p.Id))
            .ToDictionary(p => p.Id, p => p.Place);
        var incumbents = enrolled.Where(p => earned.ContainsKey(p.Id))
            .OrderBy(p => earned[p.Id]).ThenBy(p => standings[p.Id])
            .ThenByDescending(p => p.Mmr?.Rating).ThenBy(p => p.Id).ToList();
        var entrants = enrolled.Where(p => !earned.ContainsKey(p.Id))
            .OrderByDescending(p => SeedRating(p, experienced.Contains(p.Id))).ThenBy(p => p.Id).ToList();

        var levels = new List<List<Player>>();
        var levelCount = (enrolled.Count + LevelCapacity - 1) / LevelCapacity;
        for (var level = 1; level <= levelCount; level++)
        {
            var capacity = Math.Min(LevelCapacity, enrolled.Count - (level - 1) * LevelCapacity);
            var roster = new List<Player>();
            // Earned places come first. In the protected levels, advance existing league players into vacancies.
            TakePlayers(incumbents, roster, capacity, p => earned[p.Id] <= level || level <= ProtectedLevels);
            TakePlayers(entrants, roster, capacity, p => level > ProtectedLevels || experienced.Contains(p.Id));
            TakePlayers(incumbents, roster, capacity, _ => true);
            if (roster.Count != capacity)
                throw new InvalidOperationException($"Could not fill League {level} with eligible players.");

            levels.Add(roster);
        }
        return levels;
    }

    private static void TakePlayers(List<Player> pool, List<Player> roster, int capacity, Func<Player, bool> eligible)
    {
        var selected = pool.Where(eligible).Take(capacity - roster.Count).ToList();
        roster.AddRange(selected);
        foreach (var player in selected) pool.Remove(player);
    }

    private static double SeedRating(Player player, bool experienced) =>
        experienced ? player.Mmr?.Rating ?? Mmr.Create().Rating : 1000 + 100 * (player.SelfAssessment ?? 1);
}
