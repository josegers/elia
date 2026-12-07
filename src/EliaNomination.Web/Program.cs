using EliaNomination.Application.Abstractions;
using EliaNomination.Infrastructure;
using EliaNomination.Infrastructure.EliaB2B;
using EliaNomination.Infrastructure.Persistence;
using EliaNomination.Web.Api;
using EliaNomination.Web.Components;
using EliaNomination.Web.Realtime;
using EliaNomination.Web.Security;
using Microsoft.AspNetCore.Authentication.Cookies;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddCascadingAuthenticationState();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/login";
        options.Cookie.Name = "EliaNomination.Operator";
        options.Cookie.HttpOnly = true;
        options.SlidingExpiration = true;
    });
builder.Services.AddAuthorization();

builder.Services.AddSignalR();
builder.Services.AddOpenApi();

builder.Services.AddSingleton<RealtimeAlertBroadcaster>();
builder.Services.AddSingleton<IAlertBroadcaster>(sp => sp.GetRequiredService<RealtimeAlertBroadcaster>());
builder.Services.AddSingleton<MockEliaB2BProcessor>();

bool enableWatchdog = builder.Configuration.GetValue("Workers:EnableWatchdog", true);
builder.Services.AddEliaInfrastructure(builder.Configuration, enableWatchdog);

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<EliaDbContext>();
    var timeProvider = scope.ServiceProvider.GetRequiredService<TimeProvider>();
    var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("DatabaseInit");
    bool seedDemo = builder.Configuration.GetValue("Database:SeedDemoSchedules", true);
    await DatabaseInitializer.InitializeAsync(db, timeProvider, logger, seedDemo);
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}

app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapOpenApi();
app.MapAuthEndpoints();
app.MapNominationApiEndpoints();
app.MapHub<NominationAlertHub>("/hubs/alerts");

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

public partial class Program;
