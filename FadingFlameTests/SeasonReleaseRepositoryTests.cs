using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FadingFlame.Admin;
using FadingFlame.Lists;
using FadingFlame.Players;
using MongoDB.Bson;
using MongoDB.Driver;
using NUnit.Framework;

namespace FadingFlameTests;

public class SeasonReleaseRepositoryTests
{
    [Test]
    public async Task RetryingAfterAPartialReleaseKeepsLaterRegistrationsAndPlayerEdits()
    {
        var connection = Environment.GetEnvironmentVariable("DISPOSABLE_SEASON_TEST_MONGO");
        if (string.IsNullOrEmpty(connection)) Assert.Ignore("Requires disposable MongoDB.");
        var client = new MongoClient(connection);
        var seasons = new SeasonRepository(client);
        var lists = new ListRepository(client);
        var players = new PlayerRepository(client, lists);
        var nextSignup = new Army();
        var season = Season.Create(200);
        Assert.That((await seasons.LoadSeasons()).Any(s => s.SeasonId >= 200), Is.False);
        await seasons.Update(season);
        var first = NewPlayer();
        var second = NewPlayer();
        await players.Insert(first);
        await players.Insert(second);
        var roster = new List<SeasonRegistration>
        {
            new(first.Id, first.ArmyIdNextSeason), new(second.Id, second.ArmyIdNextSeason)
        };
        try
        {
            await seasons.BeginRelease(200, roster);
            await players.ReleaseLists(200, roster.Take(1).ToList());
            await seasons.Update(season); // A stale settings form must preserve the saved release.
            var loaded = (await seasons.LoadSeasons()).Single(s => s.SeasonId == 200);
            Assert.That(loaded.ReleaseRoster, Is.EqualTo(roster));
            await Assert.ThrowsAsync<InvalidOperationException>(() => players.Update(first));
            var latest = (await players.LoadAll()).Single(p => p.Id == first.Id);
            latest.DiscordTag = "updated";
            await players.Update(latest);
            await players.ReleaseLists(200, loaded.ReleaseRoster);
            await seasons.OpenRegistration(201);
            await players.SaveRegistration(201, latest, nextSignup, null);
            await players.ReleaseLists(200, loaded.ReleaseRoster);
            await seasons.OpenRegistration(201);

            var saved = (await players.LoadAll()).ToDictionary(p => p.Id);
            Assert.That(saved[first.Id].ArmyIdNextSeason, Is.EqualTo(latest.ArmyIdNextSeason));
            Assert.That(saved[first.Id].DiscordTag, Is.EqualTo("updated"));
            foreach (var entry in roster)
                Assert.That(saved[entry.PlayerId].ArmyIdCurrentSeason, Is.EqualTo(entry.ArmyId));
            Assert.That(saved[second.Id].ArmyIdNextSeason, Is.EqualTo(ObjectId.Empty));
            Assert.That((await seasons.LoadSeasons()).Count(s => s.SeasonId == 201), Is.EqualTo(1));
        }
        finally
        {
            await seasons.Delete(season);
            await seasons.Delete(Season.Create(201));
            if (nextSignup.Id != ObjectId.Empty) await lists.Delete(nextSignup.Id);
            var ids = roster.Select(r => r.PlayerId).ToList();
            await client.GetDatabase("FadingFlame").GetCollection<Player>("Player").DeleteManyAsync(p => ids.Contains(p.Id));
        }
    }

    [Test]
    public async Task AnOldWithdrawalFormCannotDeleteThePublishedArmy()
    {
        var connection = Environment.GetEnvironmentVariable("DISPOSABLE_SEASON_TEST_MONGO");
        if (string.IsNullOrEmpty(connection)) Assert.Ignore("Requires disposable MongoDB.");
        var client = new MongoClient(connection);
        var lists = new ListRepository(client);
        var players = new PlayerRepository(client, lists);
        var seasons = new SeasonRepository(client);
        var season = Season.Create(300);
        Assert.That((await seasons.LoadSeasons()).Any(s => s.SeasonId >= 300), Is.False);
        await seasons.Update(season);
        var player = new Player { Id = ObjectId.GenerateNewId() };
        var army = new Army();
        try
        {
            await players.Insert(player);
            await players.SaveRegistration(300, player, army, 7);
            var staleForm = await players.Load(player.Id);
            var roster = await seasons.BeginRelease(300, new() { new(player.Id, army.Id) });
            await Assert.ThrowsAsync<InvalidOperationException>(() => players.SaveRegistration(300, staleForm, null, null));
            await players.ReleaseLists(300, roster);
            await seasons.OpenRegistration(301);
            await Assert.ThrowsAsync<InvalidOperationException>(() => players.SaveRegistration(300, staleForm, null, null));
            Assert.That((await players.Load(player.Id)).ArmyCurrentSeason.Id, Is.EqualTo(army.Id));
        }
        finally
        {
            await seasons.Delete(season);
            await seasons.Delete(Season.Create(301));
            await lists.Delete(army.Id);
            await client.GetDatabase("FadingFlame").GetCollection<Player>("Player").DeleteOneAsync(p => p.Id == player.Id);
        }
    }

    private static Player NewPlayer() => new() { Id = ObjectId.GenerateNewId(), ArmyIdNextSeason = ObjectId.GenerateNewId() };
}
