using System;
using System.IO;
using System.Threading.Tasks;
using FadingFlame.Admin;
using FadingFlame.Discord;
using FadingFlame.GlobalLadder;
using FadingFlame.Leagues;
using FadingFlame.Lists;
using FadingFlame.Matchups;
using FadingFlame.Players;
using FadingFlame.Playoffs;
using FadingFlame.ReadModelBase;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MongoDB.Driver;

namespace FadingFlame
{
    public class Startup
    {
        public Startup(IConfiguration configuration)
        {
            Configuration = configuration;
        }

        public IConfiguration Configuration { get; }

        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRazorPages();
            services.AddServerSideBlazor();
            services.AddControllers()
                .AddJsonOptions(options =>
                    {
                        options.JsonSerializerOptions.Converters.Add(new ObjectIdConverter());
                    }
                );
            
            // Caddy terminates TLS and forwards plain http; trust its X-Forwarded-* headers so redirect urls use https
            services.Configure<ForwardedHeadersOptions>(options =>
            {
                options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
                // Caddy runs in the docker network with a changing ip
                options.KnownIPNetworks.Clear();
                options.KnownProxies.Clear();
            });

            // The login cookie is encrypted with Data Protection keys. Without persisted keys every new container
            // gets fresh keys and the cookie becomes invalid, so keep them in a volume.
            services.AddDataProtection()
                .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(AppContext.BaseDirectory, "dataprotection-keys")))
                .SetApplicationName("FadingFlame");

            services.AddAuthentication(options =>
                {
                    options.DefaultScheme = "Cookies";
                    options.DefaultChallengeScheme = "oidc";
                })
                .AddCookie("Cookies", options =>
                {
                    // stay logged in for a year, extended on every visit
                    options.ExpireTimeSpan = TimeSpan.FromDays(365);
                    options.SlidingExpiration = true;
                })
                .AddOpenIdConnect("oidc", options =>
                {
                    options.Authority = Environment.GetEnvironmentVariable("IDENTITY_BASE_URI") != null ? $"https://{Environment.GetEnvironmentVariable("IDENTITY_BASE_URI")}" : "https://test.identity.fading-flame.com/";
                    options.ClientSecret = Environment.GetEnvironmentVariable("FADING_FLAME_SECRET");
                    options.SignedOutRedirectUri = Environment.GetEnvironmentVariable("SIGNOUT_URI") != null ? $"https://{Environment.GetEnvironmentVariable("SIGNOUT_URI")}/signout-callback-oidc" : "https://localhost:5000/signout-callback-oidc";

                    options.ClientId = "fading-flame";
                    options.ResponseType = "code";
                   
                    options.Scope.Add("profile");
                    options.Scope.Add("email");
                    options.Scope.Add("roles");
                    // discord_id and discord_username, only set if the user signed in with Discord once
                    options.Scope.Add("discord");
                    options.GetClaimsFromUserInfoEndpoint = true;
                    // keep the claim names as the identity server sends them (email, given_name, sub, ...)
                    options.MapInboundClaims = false;
                    options.ClaimActions.MapUniqueJsonKey("discord_id", "discord_id");
                    options.ClaimActions.MapUniqueJsonKey("discord_username", "discord_username");
                    options.ClaimActions.MapJsonKey("role", "role");
                    options.TokenValidationParameters.RoleClaimType = "role";

                    options.SaveTokens = true;

                    // keep the cookie after the browser is closed instead of a session cookie
                    options.Events.OnTicketReceived = context =>
                    {
                        context.Properties.IsPersistent = true;
                        return Task.CompletedTask;
                    };
                });

            services.AddHttpClient<IMmrRepository, MmrRepository>(c =>
            {
                var mmrUri = Environment.GetEnvironmentVariable("MMR_SERVICE_URI") ?? "https://mmr-service.w3champions.com";
                c.BaseAddress = new Uri(mmrUri);
            }); 
            
            services.AddHttpClient<IGeoLocationService, GeoLocationService>(c =>
            {
                c.BaseAddress = new Uri("http://www.geoplugin.net/json.gp");
            });
            
            services.AddHttpClient<IListValidationService, ListValidationService>(c =>
            {
                c.BaseAddress = new Uri("http://newrecruit.eu");
            });

           
            services.AddSingleton(_ =>
            {
                var mongoConnectionString = Environment.GetEnvironmentVariable("MONGO_DB_CONNECTION_STRING");
                return new MongoClient(mongoConnectionString);
            });
            
            services.AddSingleton<IDiscordBot>(option =>
            {
                var token = Environment.GetEnvironmentVariable("DISCORD_TOKEN");
                var discordBot = new DiscordBot(token, option.GetService<IPlayerRepository>());
                return discordBot;
            });

            services.AddTransient<IChallengeService, ChallengeService>();
            services.AddTransient<IVersionRepository, VersionRepository>();
            services.AddTransient<IRankingReadmodelRepository, RankingReadmodelRepository>();
            services.AddTransient<ILeagueRepository, LeagueRepository>();
            services.AddTransient<IPlayerRepository, PlayerRepository>();
            services.AddTransient<IPlayoffCommandHandler, PlayoffCommandHandler>();
            services.AddTransient<IPlayoffRepository, PlayoffRepository>();
            services.AddTransient<ISeasonRepository, SeasonRepository>();
            services.AddTransient<IMatchupRepository, MatchupRepository>();
            services.AddTransient<ILeagueCreationService, LeagueCreationService>();
            services.AddTransient<IListAcceptAndRejectService, ListAcceptAndRejectService>();
            services.AddTransient<IListRepository, ListRepository>();
            services.AddTransient<PenaltyService>();
            services.AddScoped<LoggedInUserState>();
            services.AddScoped<SeasonState>();
            services.AddHttpContextAccessor();
            services.AddReadModelService<SetMissingMatchesToDrawHandler>();
            services.AddReadModelService<PlayerRankingModelReadHandler>();
        }

        public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
        {
            app.UseForwardedHeaders();

            if (env.IsDevelopment())
            {
                app.UseDeveloperExceptionPage();
            }
            else
            {
                app.UseExceptionHandler("/Error");
                app.UseHsts();
            }

            app.UseStaticFiles();

            app.UseRouting();
            
            app.UseAuthentication();
            app.UseAuthorization();

            app.UseEndpoints(endpoints =>
            {
                endpoints.MapBlazorHub();
                endpoints.MapControllers();
                endpoints.MapFallbackToPage("/_Host");
            });
        }
    }
    
    public static class ReadModelExtensions
    {
        public static IServiceCollection AddReadModelService<TService>(this IServiceCollection services) where TService : class, IAsyncUpdatable
        {
            services.AddTransient<TService>();
            services.AddSingleton<IHostedService, AsyncService<TService>>();
            return services;
        }
    }
}
