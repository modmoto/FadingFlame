using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FadingFlame.Matchups;
using FadingFlame.Repositories;
using MongoDB.Bson;
using MongoDB.Driver;

namespace FadingFlame.Leagues
{
    public interface ILeagueRepository
    {
        Task<List<League>> LoadForSeason(int season);
        Task<List<League>> LoadAllLeagues();
        Task<HashSet<ObjectId>> PreviousParticipants(int beforeSeason);
        Task RecoverDraft(int season);
        Task ReplaceDraft(int season, List<League> draft);
        Task<League> Load(ObjectId id);
        Task Insert(List<League> newLeagues);
        Task DeleteForSeason(int season);
        Task<bool> Update(League league);
        Task<bool> SavePromotionRound(League group, List<Matchup> newlyCreated);
        Task<List<League>> LoadLeaguesForPlayer(ObjectId playerId);
        Task<League> LoadLeagueForPlayerInSeason(ObjectId playerId, int season);
        Task DeleteLeague(ObjectId leagueId);
    }

    public class LeagueRepository : MongoDbRepositoryBase, ILeagueRepository
    {
        private readonly IMatchupRepository _matchupRepository;
        private static readonly SemaphoreSlim DraftAccess = new(1, 1);
        private static readonly ObjectId WriterId = ObjectId.GenerateNewId();

        public LeagueRepository(MongoClient mongoClient, IMatchupRepository matchupRepository) : base(mongoClient)
        {
            _matchupRepository = matchupRepository;
        }

        public async Task<List<League>> LoadForSeason(int season)
        {
            await DraftAccess.WaitAsync();
            try
            {
                var replacement = await LoadFirst<DraftReplacement>(r => r.Id == season);
                if (replacement != null && (replacement.Writer == WriterId || replacement.Interrupted))
                {
                    await RecoverDraftReplacement(replacement);
                    replacement = null;
                }
                var leagues = await LoadAll<League>(l => l.Season == season);
                if (replacement != null)
                {
                    // A different web process may still be inserting. Serve one whole generation
                    // without cleaning up documents which its writer still needs.
                    var present = leagues.Select(g => g.Id).ToHashSet();
                    var visible = replacement.NewGroups.All(present.Contains)
                        ? replacement.NewGroups : replacement.PreviousGroups;
                    leagues = leagues.Where(g => visible.Contains(g.Id)).ToList();
                }
                await AddMatches(leagues);
                return leagues;
            }
            finally
            {
                DraftAccess.Release();
            }
        }

        public async Task<HashSet<ObjectId>> PreviousParticipants(int beforeSeason)
        {
            var rosters = await CreateCollection<League>().Find(g => g.Season < beforeSeason)
                .Project(g => g.Players.Select(p => p.Id).ToList()).ToListAsync();
            return rosters.SelectMany(ids => ids).ToHashSet();
        }

        public async Task ReplaceDraft(int season, List<League> draft)
        {
            if (draft.Count == 0 || draft.Any(group => group.Season != season))
                throw new ArgumentException("A replacement draft must contain groups from the requested season.", nameof(draft));

            await DraftAccess.WaitAsync();
            try
            {
                // The deployment has one season writer. Once we hold its gate, a journal left
                // by the previous process can be recovered even after an ungraceful shutdown.
                await RecoverPendingDraft(season);
                var previous = await LoadAll<League>(g => g.Season == season);
                // A retry can reuse the same in-memory draft. Give every candidate document its own ID
                // so rolling it back cannot delete a match that is still in the published draft.
                foreach (var group in draft)
                {
                    group.Id = ObjectId.GenerateNewId();
                    foreach (var day in group.GameDays)
                    {
                        foreach (var match in day.Matchups) match.Id = ObjectId.GenerateNewId();
                        day.MatchupIds = day.Matchups.Select(match => match.Id).ToList();
                    }
                }
                var replacement = new DraftReplacement
                {
                    Id = season,
                    Token = ObjectId.GenerateNewId(),
                    Writer = WriterId,
                    PreviousGroups = previous.Select(g => g.Id).ToList(),
                    PreviousMatches = MatchIds(previous),
                    NewGroups = draft.Select(g => g.Id).ToList(),
                    NewMatches = MatchIds(draft)
                };
                await Insert(replacement);
                try
                {
                    await Insert(draft);
                }
                catch
                {
                    await CreateCollection<DraftReplacement>().UpdateOneAsync(r => r.Token == replacement.Token,
                        Builders<DraftReplacement>.Update.Set(r => r.Interrupted, true));
                    throw;
                }
                await FinishReplacement(replacement, complete: true);
            }
            finally
            {
                DraftAccess.Release();
            }
        }

        // Standalone MongoDB cannot transact across collections. Groups are inserted after their
        // matches, so the complete set of new group IDs is the commit point after an interruption.
        private async Task<bool> AllGroupsInserted(DraftReplacement replacement)
        {
            var inserted = await CreateCollection<League>().CountDocumentsAsync(g => replacement.NewGroups.Contains(g.Id));
            return inserted == replacement.NewGroups.Count;
        }

        private async Task RecoverDraftReplacement(DraftReplacement replacement) =>
            await FinishReplacement(replacement, await AllGroupsInserted(replacement));

        public async Task RecoverDraft(int season)
        {
            await DraftAccess.WaitAsync();
            try { await RecoverPendingDraft(season); }
            finally { DraftAccess.Release(); }
        }

        private async Task RecoverPendingDraft(int season)
        {
            var replacement = await LoadFirst<DraftReplacement>(r => r.Id == season);
            if (replacement != null) await RecoverDraftReplacement(replacement);
        }

        private async Task FinishReplacement(DraftReplacement replacement, bool complete)
        {
            await DeleteMultiple<League>(complete ? replacement.PreviousGroups : replacement.NewGroups);
            await _matchupRepository.DeleteMatches(complete ? replacement.PreviousMatches : replacement.NewMatches);
            await Delete<DraftReplacement>(r => r.Id == replacement.Id && r.Token == replacement.Token);
        }

        private sealed class DraftReplacement
        {
            public int Id { get; set; }
            public ObjectId Token { get; set; }
            public ObjectId Writer { get; set; }
            public bool Interrupted { get; set; }
            public List<ObjectId> NewGroups { get; set; }
            public List<ObjectId> NewMatches { get; set; }
            public List<ObjectId> PreviousGroups { get; set; }
            public List<ObjectId> PreviousMatches { get; set; }
        }

        private static List<ObjectId> MatchIds(IEnumerable<League> groups) =>
            groups.SelectMany(g => g.GameDays).SelectMany(d => d.MatchupIds).ToList();

        public Task<List<League>> LoadAllLeagues()
        {
            return LoadAll<League>();
        }

        public async Task<League> Load(ObjectId id)
        {
            var league = await LoadFirst<League>(id);
            if (league != null) await AddMatches(new[] { league });

            return league;
        }

        private async Task AddMatches(IEnumerable<League> groups)
        {
            var matches = await _matchupRepository.LoadMatches(MatchIds(groups));
            var byId = matches.ToDictionary(match => match.Id);
            foreach (var day in groups.SelectMany(group => group.GameDays))
            {
                day.Matchups = day.MatchupIds.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
            }
        }

        public async Task Insert(List<League> newLeagues)
        {
            var matchups = newLeagues.SelectMany(l => l.GameDays.SelectMany(g => g.Matchups)).ToList();
            await _matchupRepository.InsertMatches(matchups);    
            await base.Insert(newLeagues);
        }

        public async Task DeleteForSeason(int season)
        {
            var leagues = await LoadForSeason(season);
            var matchups = leagues.SelectMany(l => l.GameDays.SelectMany(g => g.MatchupIds)).ToList();
            await _matchupRepository.DeleteMatches(matchups);
            await DeleteMultiple<League>(l => l.Season == season);
        }

        public async Task<bool> Update(League league)
        {
            var result = await UpdateVersionsave(league);
            if (result)
            {
                var matchups = league.GameDays.SelectMany(g => g.Matchups).ToList();
                await _matchupRepository.UpdateMatches(matchups);
            }

            return result;
        }

        public async Task<bool> SavePromotionRound(League group, List<Matchup> newlyCreated)
        {
            await _matchupRepository.InsertMatches(newlyCreated);
            // Historical league documents can be missing Version, which reads as zero.
            var filter = Builders<League>.Filter;
            var version = filter.Eq(g => g.Version, group.Version);
            if (group.Version == 0) version |= filter.Exists(g => g.Version, false);
            var changes = Builders<League>.Update.Set(g => g.GameDays, group.GameDays).Inc(g => g.Version, 1);
            var result = await CreateCollection<League>().UpdateOneAsync(filter.Eq(g => g.Id, group.Id) & version, changes);
            if (result.MatchedCount == 0)
            {
                await _matchupRepository.DeleteMatches(newlyCreated.Select(m => m.Id).ToList());
                return false;
            }
            group.Version++;
            return true;
        }

        public Task<List<League>> LoadLeaguesForPlayer(ObjectId playerId)
        {
            return LoadAll<League>(l => l.Players.Any(r => r.Id == playerId));
        }

        public async Task<League> LoadLeagueForPlayerInSeason(ObjectId playerId, int season)
        {
            var league = await LoadFirst<League>(l => l.Players.Any(r => r.Id == playerId) && l.Season == season);
            if (league != null) await AddMatches(new[] { league });
            return league;
        }

        public Task DeleteLeague(ObjectId leagueId)
        {
            return Delete<League>(leagueId);
        }
    }
}
