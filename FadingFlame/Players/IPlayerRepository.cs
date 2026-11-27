using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FadingFlame.Admin;
using FadingFlame.Lists;
using FadingFlame.Repositories;
using MongoDB.Bson;
using MongoDB.Driver;

namespace FadingFlame.Players
{
    public interface IPlayerRepository
    {
        Task<List<Player>> LoadAll();
        Task<Player> Load(ObjectId id);
        Task UpdateWithLists(Player player);
        Task Update(Player player);
        Task Insert(Player player);
        Task<Player> LoadByEmail(string accountEmail);
        Task<List<Player>> PlayersThatEnrolledInNextSeason();
        Task<List<Player>> LoadForLeague(List<ObjectId> playerIds);
        Task ReleaseLists(int seasonId, List<SeasonRegistration> roster);
        Task SaveRegistration(int seasonId, Player player, Army nextArmy, int? assessment);
    }

    public class PlayerRepository : MongoDbRepositoryBase, IPlayerRepository
    {
        private readonly IListRepository _listRepository;

        public PlayerRepository(MongoClient mongoClient, IListRepository listRepository) : base(mongoClient)
        {
            _listRepository = listRepository;
        }

        public Task<List<Player>> LoadAll()
        {
            return LoadAll<Player>();
        }

        public async Task<Player> Load(ObjectId id)
        {
            var player = await LoadFirst<Player>(id);
            if (player == null) return null;
            await LoadLists(player);
            return player;
        }

        private async Task LoadLists(Player player)
        {
            var currentList = await _listRepository.Load(player.ArmyIdCurrentSeason);
            var nextList = await _listRepository.Load(player.ArmyIdNextSeason);
            player.ArmyCurrentSeason = currentList;
            player.ArmyNextSeason = nextList;
        }

        public Task UpdateWithLists(Player player) => SeasonChanges.Run(async () =>
        {
            var stored = await LoadFirst<Player>(player.Id);
            if (stored != null && (stored.LastReleasedSeasonId != player.LastReleasedSeasonId ||
                (player.Id != Leagues.LeagueConstants.FreeWinPlayer && stored.ArmyIdNextSeason != player.ArmyIdNextSeason)))
                throw new System.InvalidOperationException("The registration changed. Reload before saving lists.");

            if (player.ArmyCurrentSeason != null)
            {
                if (player.ArmyIdCurrentSeason == default)
                {
                    await _listRepository.Insert(player.ArmyCurrentSeason);
                    player.ArmyIdCurrentSeason = player.ArmyCurrentSeason.Id;
                }
                else
                {
                    await _listRepository.Update(player.ArmyCurrentSeason);
                }
            }
            
            if (player.ArmyNextSeason != null)
            {
                if (player.ArmyIdNextSeason == default)
                {
                    await _listRepository.Insert(player.ArmyNextSeason);
                    player.ArmyIdNextSeason = player.ArmyNextSeason.Id;
                }
                else
                {
                    await _listRepository.Update(player.ArmyNextSeason);
                }
            }

            await SavePlayer(player, stored?.ArmyIdNextSeason ?? ObjectId.Empty);
        });

        public Task Update(Player player) => SavePlayer(player, player.ArmyIdNextSeason);

        private async Task SavePlayer(Player player, ObjectId expectedRegistration)
        {
            try
            {
                await Upsert(player, p => p.Id == player.Id && p.LastReleasedSeasonId == player.LastReleasedSeasonId &&
                    p.ArmyIdNextSeason == expectedRegistration);
            }
            catch (MongoException ex) when (ex is MongoCommandException { Code: 11000 } ||
                                            ex is MongoWriteException { WriteError.Category: ServerErrorCategory.DuplicateKey })
            {
                throw new System.InvalidOperationException("The season or registration changed. Reload the player before saving.", ex);
            }
        }

        public Task Insert(Player player)
        {
            return base.Insert(player);
        }

        public async Task<Player> LoadByEmail(string accountEmail)
        {
            var player = await LoadFirst<Player>(p => p.AccountEmail == accountEmail);
            if (player != null)
            {
                await LoadLists(player);    
            }
            
            return player;
        }

        public Task<List<Player>> PlayersThatEnrolledInNextSeason()
        {
            var placeholder = Leagues.LeagueConstants.FreeWinPlayer;
            return LoadAll<Player>(p => p.ArmyIdNextSeason != default && p.Id != placeholder);
        }

        public async Task<List<Player>> LoadForLeague(List<ObjectId> playerIds)
        {
            var players = await LoadAll<Player>(p => playerIds.Contains(p.Id));
            await AddArmies(players);
            return players;
        }

        private async Task AddArmies(List<Player> players)
        {
            var armyIds = players.Select(p => p.ArmyIdCurrentSeason).ToList();
            var armies = await _listRepository.Load(armyIds);
            foreach (var player in players)
            {
                var armyOfPlayer = armies.SingleOrDefault(a => a.Id == player.ArmyIdCurrentSeason);
                player.ArmyCurrentSeason = armyOfPlayer;
            }
        }

        public Task SaveRegistration(int seasonId, Player player, Army nextArmy, int? assessment) => SeasonChanges.Run(async () =>
        {
            var next = await CreateCollection<Season>().Find(_ => true)
                .SortByDescending(s => s.SeasonId).FirstOrDefaultAsync();
            if (next?.SeasonId != seasonId || next.ReleaseRoster != null)
                throw new System.InvalidOperationException("Registration for this season has closed. Reload the page.");

            // Each submission gets its own document. A stale form can never edit a published list.
            var oldId = player.ArmyIdNextSeason;
            var newId = ObjectId.Empty;
            if (nextArmy != null)
            {
                nextArmy.Id = ObjectId.GenerateNewId();
                nextArmy.Season = seasonId;
                await _listRepository.Insert(nextArmy);
                newId = nextArmy.Id;
            }
            var change = Builders<Player>.Update.Set(p => p.ArmyIdNextSeason, newId);
            if (assessment.HasValue) change = change.Set(p => p.SelfAssessment, assessment);
            var saved = await CreateCollection<Player>().UpdateOneAsync(p => p.Id == player.Id &&
                p.LastReleasedSeasonId == player.LastReleasedSeasonId && p.ArmyIdNextSeason == oldId, change);
            if (saved.MatchedCount == 0)
            {
                if (newId != ObjectId.Empty) await _listRepository.Delete(newId);
                throw new System.InvalidOperationException("Your registration changed. Reload the page before editing your lists.");
            }

            player.ArmyIdNextSeason = newId;
            player.ArmyNextSeason = nextArmy;
            if (assessment.HasValue) player.SelfAssessment = assessment;
            if (oldId != ObjectId.Empty && oldId != player.ArmyIdCurrentSeason)
                await _listRepository.Delete(oldId);
        });

        public async Task ReleaseLists(int seasonId, List<SeasonRegistration> roster)
        {
            var players = CreateCollection<Player>();
            var updates = new List<WriteModel<Player>>();
            foreach (var entry in roster)
            {
                var pending = Builders<Player>.Filter.Where(p => p.Id == entry.PlayerId &&
                    (p.LastReleasedSeasonId == null || p.LastReleasedSeasonId < seasonId));
                // Keep a new submission made since the release roster was captured.
                const string nextArmy = nameof(Player.ArmyIdNextSeason);
                var fields = new BsonDocument
                {
                    { nameof(Player.ArmyIdCurrentSeason), entry.ArmyId },
                    { nameof(Player.LastReleasedSeasonId), seasonId },
                    { nextArmy, new BsonDocument("$cond", new BsonArray
                        { new BsonDocument("$eq", new BsonArray { "$" + nextArmy, entry.ArmyId }), ObjectId.Empty, "$" + nextArmy }) }
                };
                PipelineDefinition<Player, Player> change = new[] { new BsonDocument("$set", fields) };
                updates.Add(new UpdateOneModel<Player>(pending, Builders<Player>.Update.Pipeline(change)));
            }

            var result = await players.BulkWriteAsync(updates);
            if (result.MatchedCount == roster.Count) return;
            // A retry may find some or all of the lists already released.
            var ids = roster.Select(entry => entry.PlayerId).ToList();
            var released = await players.CountDocumentsAsync(p => ids.Contains(p.Id) && p.LastReleasedSeasonId >= seasonId);
            if (released != roster.Count)
                throw new System.InvalidOperationException("A player in the release roster is missing. The season has not advanced.");
        }
    }
}
