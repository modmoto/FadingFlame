using System;
using System.Collections.Generic;
using System.Linq;
using FadingFlame.Admin;
using FadingFlame.Leagues;
using FadingFlame.Matchups;
using FadingFlame.Players;
using MongoDB.Bson;

namespace FadingFlameTests;

// A full previous season in finishing order. Defenders win unless a test sets a different result.
internal class SeasonField
{
    internal Season Next { get; } = new() { SeasonId = 2, StartDate = new DateTime(2026, 1, 1) };
    internal List<League> Groups { get; } = new();
    internal List<Player> Enrolled { get; } = new();
    internal HashSet<ObjectId> Experienced { get; } = new();

    internal SeasonField(int groupCount)
    {
        for (int index = 0; index < groupCount; index++)
        {
            var group = LeagueConstants.CreateGroup(new Season { SeasonId = 1, StartDate = Next.StartDate.AddYears(-1) }, index);
            for (int place = 1; place <= 6; place++)
                group.AddPlayer(SignUp($"{group.DivisionId} place {place}", experienced: true));
            group.CreateGameDays();
            Groups.Add(group);
        }
        var fixtures = PromotionRules.Fixtures(Groups).ToLookup(f => f.Host);
        foreach (var group in Groups)
            group.SetPromotionMatches(fixtures[group].Select(f =>
            {
                var match = Matchup.CreatePromotionGame(f.Defender, f.Challenger);
                match.Result = new MatchResult { Winner = f.Defender };
                return match;
            }).ToList());
    }

    internal Player SignUp(string name, bool experienced = false, int rating = 1500, int assessment = 5)
    {
        var player = Player.Create(name, name);
        player.Id = ObjectId.GenerateNewId();
        player.Mmr.Rating = rating;
        player.SelfAssessment = assessment;
        Enrolled.Add(player);
        if (experienced) Experienced.Add(player.Id);
        return player;
    }

    internal League Group(string id) => Groups.Single(g => g.DivisionId == id);
    internal ObjectId Finisher(string id, int place) => Group(id).Players[place - 1].Id;
    internal List<League> Build() => SeasonPlacement.Build(Next, Groups, Enrolled, Experienced);
}
