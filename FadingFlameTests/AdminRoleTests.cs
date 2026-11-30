using System.Security.Claims;
using System.Text.Json;
using FadingFlame;
using FadingFlame.Players;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NUnit.Framework;

namespace FadingFlameTests;

public class AdminRoleTests
{
    [TestCase(true, LoggedInUserState.AdminRole)]
    [TestCase(true, "player", LoggedInUserState.AdminRole)]
    [TestCase(false, "player", "admin")]
    [TestCase(false)]
    public void UserInfoRolesDetermineAdminEligibility(bool expected, params string[] roles)
    {
        var builder = WebApplication.CreateBuilder();
        new Startup(builder.Configuration).ConfigureServices(builder.Services);
        using var app = builder.Build();
        var options = app.Services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get("oidc");
        Assert.That(options.Scope, Does.Contain("roles"));
        Assert.That(options.GetClaimsFromUserInfoEndpoint, Is.True);

        var identity = new ClaimsIdentity("oidc", "name", options.TokenValidationParameters.RoleClaimType);
        var userInfo = JsonSerializer.SerializeToElement(new
        {
            role = roles.Length == 1 ? (object)roles[0] : roles
        });
        foreach (var action in options.ClaimActions)
            action.Run(userInfo, identity, "test");

        var state = new LoggedInUserState();
        state.SetUser(new ClaimsPrincipal(identity));
        Assert.That(state.UserCanBeAdmin, Is.EqualTo(expected));
        state.SetUser(new ClaimsPrincipal(new ClaimsIdentity(identity.Claims, null, "name", identity.RoleClaimType)));
        Assert.That(state.UserCanBeAdmin, Is.False);
    }
}
