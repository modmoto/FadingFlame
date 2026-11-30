using System;
using System.Security.Claims;

namespace FadingFlame.Players;

public class LoggedInUserState
{
    public const string AdminRole = "admin-fading-flame";

    // set once per circuit from the AuthenticationStateProvider in MainLayout,
    // HttpContext is not reliable in Blazor Server components
    private ClaimsPrincipal _user = new(new ClaimsIdentity());

    public void SetUser(ClaimsPrincipal user)
    {
        _user = user ?? new ClaimsPrincipal(new ClaimsIdentity());
    }

    public event EventHandler UserLoggedIn;
    public event EventHandler UserTimeSet;

    public virtual void SetUserData(Player player)
    {
        LoggedInPlayer = player;
        LoadingPlayer = false;
        UserLoggedIn?.Invoke(this, EventArgs.Empty);
    }
        
    public virtual void ToggleAdmin()
    {
        UserIsAdmin = !UserIsAdmin;
        UserLoggedIn?.Invoke(this, EventArgs.Empty);
    }

    public bool UserIsLoggedIn => _user.Identity?.IsAuthenticated ?? false;
    public bool UserCanBeAdmin => UserIsLoggedIn && _user.IsInRole(AdminRole);
    public bool UserIsAdmin { get; private set; }
    public Player LoggedInPlayer { get; private set; } = new();
    public DateTimeOffset? CurrentUserTime { get; private set; }
    public bool LoadingPlayer { get; private set; } = true;
    // claim names as the identity server sends them, the login provider (password, Google, Discord) does not matter here
    public string UserName => _user.FindFirst("given_name")?.Value;
    public string AccountEmail => _user.FindFirst("email")?.Value;
    public string DiscordId => _user.FindFirst("discord_id")?.Value;
    public string DiscordUsername => _user.FindFirst("discord_username")?.Value;

    public void SetUserTime(DateTimeOffset currentUserTime)
    {
        CurrentUserTime = currentUserTime;
        UserTimeSet?.Invoke(this, EventArgs.Empty);
    }
}
