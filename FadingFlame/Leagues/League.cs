using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FadingFlame.Admin;
using FadingFlame.Lists;
using FadingFlame.Matchups;
using FadingFlame.Players;
using FadingFlame.Repositories;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace FadingFlame.Leagues
{
    public class League : IIdentifiable, IVersionable
    {
        public const int MaxPlayerCount = 6;
        public const int GamesCount = MaxPlayerCount - 1;
        public string Name { get; set; }
        public int Version { get; set; } = 0;
        public int Season { get; set; }
        [BsonId]
        public ObjectId Id { get; set; }
        public List<PlayerInLeague> Players { get; set; } = new();
        public string DivisionId { get; set; }
        public List<GameDay> GameDays { get; set; } = new();
        
        [BsonIgnore]
        public List<Matchup> PromotionMatches => GameDays.Count == MaxPlayerCount 
            ? GameDays.Last().Matchups 
            : new List<Matchup>();

        public DateTime StartDate { get; set; }
        [BsonElement("RelegationDeadLine")]
        public DateTime PromotionDeadLine { get; set; }

        public ObjectId PlayerAt(int place) => Players[place - 1].Id;

        public Matchup PromotionMatch(ObjectId defender, ObjectId challenger) =>
            PromotionMatches.SingleOrDefault(m => m.IsPromotion && m.Player1 == defender && m.Player2 == challenger);

        public PromotionRoundUpdate SyncPromotionMatches(IEnumerable<(ObjectId Defender, ObjectId Challenger)> pairings)
        {
            var matches = new List<Matchup>();
            var added = new List<Matchup>();
            foreach (var (defender, challenger) in pairings)
            {
                var match = PromotionMatch(defender, challenger);
                if (match == null)
                {
                    match = Matchup.CreatePromotionGame(defender, challenger);
                    added.Add(match);
                }
                matches.Add(match);
            }

            var obsolete = GameDays.Skip(GamesCount).SelectMany(d => d.MatchupIds)
                .Except(matches.Select(m => m.Id)).ToList();
            if (added.Count == 0 && obsolete.Count == 0 && GameDays.Count == GamesCount + 1) return null;

            SetPromotionMatches(matches);
            return new PromotionRoundUpdate(added, obsolete);
        }

        public static League CreateSpareAfter(Season season, League lowest)
        {
            var isB = lowest.DivisionId.EndsWith("B", StringComparison.OrdinalIgnoreCase);
            var groupIndex = (PromotionRules.LevelOf(lowest) - 1) * 2 + (isB ? 2 : 1);
            var spare = LeagueConstants.CreateGroup(season, groupIndex);
            spare.StartDate = lowest.StartDate;
            for (var i = 0; i < lowest.Players.Count; i++)
            {
                var dummy = Player.Create($"DummyPlayer_{i}", $"DummyMail_{i}");
                dummy.Id = ObjectId.GenerateNewId();
                spare.AddPlayer(dummy);
            }
            spare.CreateGameDays();
            for (var i = 0; i < spare.GameDays.Count; i++)
            {
                spare.GameDays[i].Deployment = lowest.GameDays[i].Deployment;
                spare.GameDays[i].SecondaryObjective = lowest.GameDays[i].SecondaryObjective;
            }
            return spare;
        }

        public void RemoveFromLeague(ObjectId playerId)
        {
            SwapPlayer(playerId, ObjectId.Empty);
        }

        private void SwapPlayer(ObjectId oldPlayer, ObjectId newPlayer)
        {
            if (Players.Any(p => p.Id == newPlayer)) return; 
            var player = Players.Single(p => p.Id == oldPlayer);

            player.Id = newPlayer;

            var matchesOfPlayer = GameDays.SelectMany(gameDay => gameDay.Matchups)
                .Where(m => m.Player1 == oldPlayer || m.Player2 == oldPlayer);
            foreach (var matchup in matchesOfPlayer)
            {
                if (matchup.Player1 == oldPlayer)
                {
                    matchup.Player1 = newPlayer;
                }

                if (matchup.Player2 == oldPlayer)
                {
                    matchup.Player2 = newPlayer;
                }
            }
        }

        private Matchup GetMatchup(ObjectId matchId)
        {
            return GameDays.SelectMany(g => g.Matchups).Single(m => m.Id == matchId);
        }

        public async Task<MatchResult> ReportGame(
            IMmrRepository mmrRepository, 
            MatchResultDto matchResultDto, 
            Mmr player1Mmr,
            Mmr player2Mmr,
            GameList player1List, 
            GameList player2List)
        {
            var player1Result = matchResultDto.Player1;
            var player2Result = matchResultDto.Player2;


            var match = GetMatchup(matchResultDto.MatchId);
            
            var result = await MatchResult.Create(mmrRepository, matchResultDto.SecondaryObjective, matchResultDto._3_0_SecondaryObjective, player1Mmr, player2Mmr, player1Result, player2Result, player1List, player2List, matchResultDto.WasDefLoss);
            match.RecordResult(result);

            if (!match.IsPromotion)
            {
                var player1 = Players.Single(p => p.Id == player1Result.Id);
                var player2 = Players.Single(p => p.Id == player2Result.Id);

                player1.RecordResult(result.Player1.BattlePoints, result.Player1.VictoryPoints);
                player2.RecordResult(result.Player2.BattlePoints, result.Player2.VictoryPoints);

                ReorderPlayers();
            }

            return result;
        }

        public void AddPlayer(Player player)
        {
            if (Players.Count == MaxPlayerCount) return;
            
            Players = Players.Where(p => p.Id != player.Id).ToList();
            var playerInLeague = PlayerInLeague.Create(player.Id);
            Players.Add(playerInLeague);
        }

        public static League Create(int season, DateTime startDate, string divisionId, string name)
        {
            return new()
            {
                Season = season,
                DivisionId = divisionId,
                Name = name,
                StartDate = startDate
            };
        }

        public void CreateGameDays()
        {
            var teams = Players.ToList();
            if (teams.Count % 2 != 0)
            {
                teams.Add(PlayerInLeague.Create(ObjectId.Empty));
            }
            var numberOfRounds = teams.Count - 1;
            var numberOfMatchesInARound = teams.Count / 2;

            var teamsTemp = new List<PlayerInLeague>();

            teamsTemp.AddRange(teams.Skip(numberOfMatchesInARound).Take(numberOfMatchesInARound));
            teamsTemp.AddRange(teams.Skip(1).Take(numberOfMatchesInARound - 1).Reverse());

            var numberOfPlayers = teamsTemp.Count;

            var gameDays = new List<GameDay>();

            for (var gameDayIndex = 0; gameDayIndex < numberOfRounds; gameDayIndex++)
            {
                var matchups = new List<Matchup>();

                var playerIndex = gameDayIndex % numberOfPlayers;

                var offset = StartDate.AddDays(14 * gameDayIndex);
                var matchup = Matchup.CreateForLeague(teamsTemp[playerIndex], teams.First());
                matchups.Add(matchup);

                for (var index = 1; index < numberOfMatchesInARound; index++)
                {
                    var firstPlayerIndex = (gameDayIndex + index) % numberOfPlayers;
                    var secondPlayerIndex = (gameDayIndex + numberOfPlayers - index) % numberOfPlayers;

                    var playerInLeague = teamsTemp[firstPlayerIndex];
                    var playerAsGuest = teamsTemp[secondPlayerIndex];
                    if (playerInLeague.Id == ObjectId.Empty || playerAsGuest.Id == ObjectId.Empty)
                    {
                        continue;
                    }

                    var matchupInner = Matchup.CreateForLeague(playerInLeague, playerAsGuest);
                    matchups.Add(matchupInner);
                }

                var round = GameDay.Create(offset, matchups);
                gameDays.Add(round);
            }

            Players = Players.Where(l => l.Id != ObjectId.Empty).ToList();
            GameDays = gameDays;
        }

        public void PenaltyPointsForPlayer(ObjectId playerId, int penaltyPoints)
        {
            var player = Players.Single(p => p.Id == playerId);
            player.Penalty(penaltyPoints);
            ReorderPlayers();
        }

        public void DeleteGameReport(ObjectId matchId)
        {
            var match = GetAndDeletePlayerResults(matchId);
            match.DeleteResult();
        }

        private Matchup GetAndDeletePlayerResults(ObjectId matchId)
        {
            var match = GetMatchup(matchId);

            if (!match.IsPromotion)
            {
                var player1 = Players.First(p => p.Id == match.Player1);
                var player2 = Players.First(p => p.Id == match.Player2);

                player1.DeleteResult(match.Result.Player1.BattlePoints, match.Result.Player1.VictoryPoints);
                player2.DeleteResult(match.Result.Player2.BattlePoints, match.Result.Player2.VictoryPoints);

                ReorderPlayers();
            }

            return match;
        }

        public void ReorderPlayers()
        {
            var comparer = new PlayerPlacementComparer(this);
            Players = Players.OrderBy(c => c, comparer).ToList();
        }

        public void ReplaceDummyPlayer(ObjectId playerId)
        {
            SwapPlayer(ObjectId.Empty, playerId);
        }

        public void SetScenarioAndDeployments(List<SecondaryObjective> secondaryObjectives, List<Deployment> deployments)
        {
            for (int i = 0; i < GameDays.Count; i++)
            {
                GameDays[i].SetScenarioAndDeployments(secondaryObjectives[i], deployments[i]);
            }
        }

        public void SetZeroToZero(ObjectId matchId)
        {
            var match = GetMatchup(matchId);
            match.SetZeroToZero();

            if (!match.IsPromotion)
            {
                var player1 = Players.First(p => p.Id == match.Player1);
                var player2 = Players.First(p => p.Id == match.Player2);

                player1.RecordResult(match.Result.Player1.BattlePoints, match.Result.Player1.VictoryPoints);
                player2.RecordResult(match.Result.Player2.BattlePoints, match.Result.Player2.VictoryPoints);

                ReorderPlayers();
            }
        }

        public void SetPromotionMatches(List<Matchup> matches)
        {
            GameDays = GameDays.Take(GamesCount).ToList();
            GameDays.Add(GameDay.Create(GameDays.Last().StartDate.AddDays(14), matches));
        }

        public void ResetZeroToZero(ObjectId matchId)
        {
            var match = GetAndDeletePlayerResults(matchId);
            match.ResetGame();
        }
    }

    public record PromotionRoundUpdate(List<Matchup> Added, List<ObjectId> Obsolete);

    public class PlayerPlacementComparer : IComparer<PlayerInLeague>
    {
        private readonly League _league;

        public PlayerPlacementComparer(League league)
        {
            _league = league;
        }

        public int Compare(PlayerInLeague a, PlayerInLeague b)
        {
            if (a != null && b != null)
            {
                if (a.BattlePoints != b.BattlePoints)
                {
                    return b.BattlePoints - a.BattlePoints;
                }

                var gameBetweenPlayers = _league.GameDays
                    .SelectMany(g => g.Matchups)
                    .FirstOrDefault(m => m.Player1 == a.Id && m.Player2 == b.Id || m.Player2 == a.Id && m.Player1 == b.Id);
                if (gameBetweenPlayers?.IsFinished == true && gameBetweenPlayers.Result.IsDraw)
                {
                    return gameBetweenPlayers.Result.Winner == a.Id ? -1 : 1;
                }

                return b.VictoryPoints - a.VictoryPoints;
            }

            return 0;
        }
    }
}