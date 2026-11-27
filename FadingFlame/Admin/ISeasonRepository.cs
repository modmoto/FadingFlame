using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FadingFlame.Repositories;
using MongoDB.Driver;

namespace FadingFlame.Admin
{
    public interface ISeasonRepository
    {
        Task<List<Season>> LoadSeasons();
        Task Update(Season season);
        Task<List<SeasonRegistration>> BeginRelease(int seasonId, List<SeasonRegistration> roster);
        Task OpenRegistration(int seasonId);
        Task Delete(Season season);
    }

    public class SeasonRepository : MongoDbRepositoryBase, ISeasonRepository
    {
        public SeasonRepository(MongoClient mongoClient) : base(mongoClient)
        {
        }

        public async Task<List<Season>> LoadSeasons()
        {
            var loadSeasons = await LoadAll<Season>();
            return loadSeasons.OrderByDescending(s => s.SeasonId).ToList();
        }

        public Task Update(Season season)
        {
            var settings = Builders<Season>.Update.Set(s => s.StartDate, season.StartDate)
                .Set(s => s.ListSubmissionDeadline, season.ListSubmissionDeadline)
                .Set(s => s.IsPubliclyVisible, season.IsPubliclyVisible);
            return CreateCollection<Season>().UpdateOneAsync(s => s.SeasonId == season.SeasonId,
                settings, new UpdateOptions { IsUpsert = true });
        }

        public async Task<List<SeasonRegistration>> BeginRelease(int seasonId, List<SeasonRegistration> roster)
        {
            var seasons = CreateCollection<Season>();
            var claimed = await seasons.UpdateOneAsync(s => s.SeasonId == seasonId && s.ReleaseRoster == null,
                Builders<Season>.Update.Set(s => s.ReleaseRoster, roster));
            if (claimed.MatchedCount == 1) return roster;
            var existing = await seasons.Find(s => s.SeasonId == seasonId).FirstOrDefaultAsync();
            return existing?.ReleaseRoster ?? throw new System.InvalidOperationException("The season no longer exists.");
        }

        public Task OpenRegistration(int seasonId)
        {
            var season = Season.Create(seasonId);
            var defaults = Builders<Season>.Update.SetOnInsert(s => s.StartDate, season.StartDate)
                .SetOnInsert(s => s.ListSubmissionDeadline, season.ListSubmissionDeadline);
            return CreateCollection<Season>().UpdateOneAsync(s => s.SeasonId == seasonId,
                defaults, new UpdateOptions { IsUpsert = true });
        }

        public Task Delete(Season season)
        {
            return Delete<Season>(s => s.SeasonId == season.SeasonId);
        }
    }
}
