using System.Threading.Tasks;
using FadingFlame.Admin;

namespace FadingFlame.Leagues
{
    public interface ILeagueCreationService
    {
        Task MakePromotionsAndDemotions(int expectedSeasonId);
        Task CreatePromotions(int currentSeasonId);
        Task MakeSeasonOfficial(int expectedSeasonId);
        Task CreateEmptyLeagueInCurrentSeason();
        Task SetSecondariesAndDeploymentsForNextSeason(Season season);
    }
}
