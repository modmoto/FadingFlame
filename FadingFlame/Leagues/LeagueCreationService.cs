using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FadingFlame.Admin;
using FadingFlame.Matchups;
using FadingFlame.Players;
using MongoDB.Bson;

namespace FadingFlame.Leagues
{
    public class LeagueCreationService : ILeagueCreationService
    {
        private readonly ISeasonRepository _seasonRepository;
        private readonly ILeagueRepository _leagueRepository;
        private readonly IPlayerRepository _playerRepository;
        private readonly IMatchupRepository _matchupRepository;

        public LeagueCreationService(
            ISeasonRepository seasonRepository,
            ILeagueRepository leagueRepository,
            IPlayerRepository playerRepository,
            IMatchupRepository matchupRepository)
        {
            _seasonRepository = seasonRepository;
            _leagueRepository = leagueRepository;
            _playerRepository = playerRepository;
            _matchupRepository = matchupRepository;
        }

        public Task MakePromotionsAndDemotions(int expectedSeasonId) => SeasonChanges.Run(async () =>
        {
            var seasons = await _seasonRepository.LoadSeasons();
            var next = seasons.First();
            if (next.SeasonId != expectedSeasonId)
                throw new InvalidOperationException("The season has changed. Refresh before building a draft.");
            if (next.ReleaseRoster != null)
                throw new InvalidOperationException("Season release has started. Resume the release instead of rebuilding the draft.");
            var current = await _leagueRepository.LoadForSeason(seasons[1].SeasonId);
            var enrolled = await _playerRepository.PlayersThatEnrolledInNextSeason();
            var experienced = await _leagueRepository.PreviousParticipants(next.SeasonId);
            var draft = SeasonPlacement.Build(next, current, enrolled, experienced);
            AssignScenarios(draft);
            await _leagueRepository.ReplaceDraft(next.SeasonId, draft);
        });

        public Task MakeSeasonOfficial(int expectedSeasonId) => SeasonChanges.Run(async () =>
        {
            var seasons = await _seasonRepository.LoadSeasons();
            var next = seasons.First();
            if (next.SeasonId != expectedSeasonId)
                throw new InvalidOperationException("The season changed. Refresh the admin page.");

            var roster = next.ReleaseRoster;
            if (roster == null)
            {
                var enrolled = await _playerRepository.PlayersThatEnrolledInNextSeason();
                await _leagueRepository.RecoverDraft(next.SeasonId);
                var draft = await _leagueRepository.LoadForSeason(next.SeasonId);
                var experienced = await _leagueRepository.PreviousParticipants(next.SeasonId);
                var current = await _leagueRepository.LoadForSeason(seasons[1].SeasonId);
                var warning = SeasonPlacement.EnrollmentWarning(enrolled, experienced)
                    ?? SeasonPlacement.ScheduleWarning(next)
                    ?? SeasonPlacement.DraftWarning(draft, enrolled, experienced, next)
                    ?? SeasonPlacement.PlacementWarning(draft, current, enrolled, experienced);
                if (warning != null) throw new InvalidOperationException(warning);
                roster = enrolled.Select(p => new SeasonRegistration(p.Id, p.ArmyIdNextSeason)).ToList();
                roster = await _seasonRepository.BeginRelease(next.SeasonId, roster);
            }

            await _playerRepository.ReleaseLists(next.SeasonId, roster);
            await _seasonRepository.OpenRegistration(next.SeasonId + 1);
        });

        public async Task CreateEmptyLeagueInCurrentSeason()
        {
            var seasons = await _seasonRepository.LoadSeasons();
            var currentSeason = seasons[1];
            var currentLeagues = await _leagueRepository.LoadForSeason(currentSeason.SeasonId);
            var lowestLeague = currentLeagues.OrderBy(PromotionRules.LevelOf).ThenBy(g => g.DivisionId).LastOrDefault()
                ?? throw new InvalidOperationException("Create the current season's first group before adding a spare group.");
            var nextIndex = (PromotionRules.LevelOf(lowestLeague) - 1) * 2 + (lowestLeague.DivisionId.EndsWith("B", StringComparison.OrdinalIgnoreCase) ? 2 : 1);
            var league = LeagueConstants.CreateGroup(currentSeason, nextIndex);
            league.StartDate = lowestLeague.StartDate;
            for (int i = 0; i < lowestLeague.Players.Count; i++)
            {
                var player = Player.Create($"DummyPlayer_{i}", $"DummyMail_{i}");
                player.Id = ObjectId.GenerateNewId();
                league.AddPlayer(player);
            }
            league.CreateGameDays();
            for (var i = 0; i < league.GameDays.Count; i++)
            {
                league.GameDays[i].Deployment = lowestLeague.GameDays[i].Deployment;
                league.GameDays[i].SecondaryObjective = lowestLeague.GameDays[i].SecondaryObjective;
            }

            await _leagueRepository.Insert(new List<League> { league });
        }

        public async Task SetSecondariesAndDeploymentsForNextSeason(Season season)
        {
            var leagues = await _leagueRepository.LoadForSeason(season.SeasonId);
            AssignScenarios(leagues);
            foreach (var league in leagues) await _leagueRepository.Update(league);
        }

        private static void AssignScenarios(List<League> leagues)
        {
            var secondaryObjectives = new List<SecondaryObjective>
            {
                SecondaryObjective.TrophiesOfWar,
                SecondaryObjective.DivideAndConquer,
                SecondaryObjective.Breakthrough,
                SecondaryObjective.SecureTarget,
                SecondaryObjective.HoldTheCentre,
                SecondaryObjective.SkullOfHaraldRedstub
            };
            var deployments = new List<Deployment>
            {
                Deployment.FrontlineClash,
                Deployment.Bottleneck,
                Deployment.Spearhead,
                Deployment.Encircle,
                Deployment.RefusedFlank,
                Deployment.AssaultAtFirstLight
            };

            secondaryObjectives.Shuffle();
            deployments.Shuffle();

            foreach (var league in leagues) league.SetScenarioAndDeployments(secondaryObjectives, deployments);
        }

        public Task CreatePromotions(int currentSeasonId) => SeasonChanges.Run(async () =>
        {
            var seasons = await _seasonRepository.LoadSeasons();
            if (seasons[1].SeasonId != currentSeasonId)
                throw new InvalidOperationException("The season has changed. Refresh before creating promotion matches.");

            var groups = await _leagueRepository.LoadForSeason(currentSeasonId);
            var expected = PromotionRules.Fixtures(groups);
            var conflict = PromotionRules.ConflictingResult(groups, expected);
            if (conflict != null) throw new InvalidOperationException(conflict);
            if (groups.Any(g => g.GameDays.Count < League.GamesCount))
                throw new InvalidOperationException("Create the regular season schedule before the promotion round.");

            var fixtures = expected.ToLookup(f => f.Host);
            foreach (var group in groups)
                await SaveMissingPromotionMatches(group, fixtures[group]);
        });

        private async Task SaveMissingPromotionMatches(League group, IEnumerable<PromotionFixture> fixtures)
        {
            var matches = new List<Matchup>();
            var added = new List<Matchup>();
            foreach (var fixture in fixtures)
            {
                var match = fixture.PlayedMatch;
                if (match == null)
                {
                    match = Matchup.CreatePromotionGame(fixture.Defender, fixture.Challenger);
                    added.Add(match);
                }
                matches.Add(match);
            }

            var existingIds = group.GameDays.Skip(League.GamesCount).SelectMany(d => d.MatchupIds);
            var obsolete = existingIds.Except(matches.Select(m => m.Id)).ToList();
            if (added.Count == 0 && obsolete.Count == 0 && group.GameDays.Count == League.GamesCount + 1) return;

            group.SetPromotionMatches(matches);
            if (!await _leagueRepository.SavePromotionRound(group, added))
                throw new InvalidOperationException($"Division {group.DivisionId} changed. Reload and try again.");
            if (obsolete.Count > 0) await _matchupRepository.DeleteMatches(obsolete);
        }
    }
}
