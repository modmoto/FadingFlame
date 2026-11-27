using System.Linq;
using System.Threading.Tasks;
using FadingFlame.Playoffs;
using MongoDB.Bson;
using NUnit.Framework;

namespace FadingFlameTests
{
    public class PlayoffQualificationTests
    {
        [Test]
        public async Task Create_QualifiesTopTwoFromEachTopLeagueGroup()
        {
            var leagues = Enumerable.Range(0, 20)
                .Select(_ => TestUtils.CreateLeagueWithPlayers(
                    ObjectId.GenerateNewId(), ObjectId.GenerateNewId(),
                    ObjectId.GenerateNewId(), ObjectId.GenerateNewId()))
                .ToList();


            var playoff = await Playoff.Create(TestUtils.MmrRepositoryMock(), 1, leagues);

            var freeWins = playoff.Rounds[0].Matchups
                .Where(m => m.Player2 == ObjectId.Empty).ToList();
            var expectedQualifiers = leagues.Take(4)
                .SelectMany(l => l.Players.Take(2)).Select(p => p.Id);
            CollectionAssert.AreEquivalent(expectedQualifiers, freeWins.Select(m => m.Player1));
            CollectionAssert.AreEquivalent(leagues.Take(4).Select(l => l.Players.First().Id),
                freeWins.Take(4).Select(m => m.Player1));
            Assert.IsTrue(freeWins.All(m => m.IsFinished));
            Assert.AreEqual(16, playoff.Rounds[0].Matchups.Count);
        }
    }
}
