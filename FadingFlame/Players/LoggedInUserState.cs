using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;

namespace FadingFlame.Players;

public class LoggedInUserState
{
    // set once per circuit from the AuthenticationStateProvider in MainLayout,
    // HttpContext is not reliable in Blazor Server components
    private ClaimsPrincipal _user = new(new ClaimsIdentity());

    public void SetUser(ClaimsPrincipal user)
    {
        _user = user ?? new ClaimsPrincipal(new ClaimsIdentity());
    }

    public event EventHandler UserLoggedIn;
    public event EventHandler UserTimeSet;

    private List<string> _admins = new()
    {
        "simonheiss87@gmail.com", // modmoto
        "tulmir@gmail.com", // tulmir
        "naughtylusbupport@protonmail.com", // nautilus
        "kara_te@yahoo.de", // just_flo
        "maik.henschen@web.de", // SouthsideDevil
    };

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
    public bool UserCanBeAdmin => _admins.Contains(AccountEmail?.ToLower());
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