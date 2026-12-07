using System.Security.Claims;
using EliaNomination.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;

namespace EliaNomination.Web.Security;

public sealed class SimpleAuthOptions
{
    public const string SectionName = "Auth";
    public bool RequireLoginForUi { get; set; } = true;
    public string OperatorUsername { get; set; } = "operator";
    public string OperatorPassword { get; set; } = "Elia2026!";
}

/// <summary>
/// Endpoint filter enforcing X-Api-Key authentication for inbound /api/v1/* integration calls.
/// </summary>
public sealed class ApiKeyEndpointFilter : IEndpointFilter
{
    public const string HeaderName = "X-Api-Key";

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var httpContext = context.HttpContext;
        if (!httpContext.Request.Headers.TryGetValue(HeaderName, out var providedValues) ||
            string.IsNullOrWhiteSpace(providedValues.FirstOrDefault()))
        {
            return Results.Json(new { error = $"Missing required '{HeaderName}' header." }, statusCode: StatusCodes.Status401Unauthorized);
        }

        string rawKey = providedValues.First()!.Trim();
        string hash = DatabaseInitializer.ComputeSha256Hex(rawKey);

        var db = httpContext.RequestServices.GetRequiredService<EliaDbContext>();
        var timeProvider = httpContext.RequestServices.GetRequiredService<TimeProvider>();

        var credential = await db.ApiKeyCredentials
            .FirstOrDefaultAsync(k => k.KeySha256Hash == hash && k.IsActive, httpContext.RequestAborted);

        if (credential is null)
        {
            return Results.Json(new { error = "Invalid or revoked API key." }, statusCode: StatusCodes.Status401Unauthorized);
        }

        credential.LastUsedAtUtc = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(httpContext.RequestAborted);

        httpContext.Items["ApiClientName"] = credential.Name;
        return await next(context);
    }
}

public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/auth/login", async (HttpContext ctx, IConfiguration config) =>
        {
            var form = await ctx.Request.ReadFormAsync();
            string username = form["username"].ToString().Trim();
            string password = form["password"].ToString();
            string returnUrl = form["returnUrl"].ToString();
            if (string.IsNullOrWhiteSpace(returnUrl) || !returnUrl.StartsWith('/'))
            {
                returnUrl = "/";
            }

            var opts = config.GetSection(SimpleAuthOptions.SectionName).Get<SimpleAuthOptions>() ?? new SimpleAuthOptions();

            if (string.Equals(username, opts.OperatorUsername, StringComparison.OrdinalIgnoreCase) &&
                password == opts.OperatorPassword)
            {
                var claims = new List<Claim>
                {
                    new(ClaimTypes.Name, opts.OperatorUsername),
                    new(ClaimTypes.Role, "BrpOperator")
                };
                var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
                await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal, new AuthenticationProperties
                {
                    IsPersistent = true,
                    ExpiresUtc = DateTimeOffset.UtcNow.AddHours(12)
                });
                return Results.LocalRedirect(returnUrl);
            }

            return Results.LocalRedirect($"/login?error=1&returnUrl={Uri.EscapeDataString(returnUrl)}");
        }).DisableAntiforgery();

        app.MapGet("/auth/logout", async (HttpContext ctx) =>
        {
            await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.LocalRedirect("/login");
        });

        return app;
    }
}
