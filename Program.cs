using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using _bootstrap_scaffold.Account;
using _bootstrap_scaffold.Analysis;
using _bootstrap_scaffold.MarketData;
using _bootstrap_scaffold.Strategies;
using _bootstrap_scaffold.Watchlist;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();
builder.Services.AddRazorPages();
// Render Polish and other non-ASCII UI text as-is instead of numeric HTML entities.
builder.Services.Configure<Microsoft.Extensions.WebEncoders.WebEncoderOptions>(options =>
    options.TextEncoderSettings = new System.Text.Encodings.Web.TextEncoderSettings(System.Text.Unicode.UnicodeRanges.All));
builder.Services.AddMemoryCache();

builder.Services.AddOptions<MarketDataOptions>()
    .Bind(builder.Configuration.GetSection(MarketDataOptions.SectionName))
    .Validate(
        options => options.Validate(Options.DefaultName, options).Succeeded,
        "MarketData configuration is invalid.")
    .ValidateOnStart();
builder.Services.AddSingleton<IMarketDataCache, InMemoryMarketDataCache>();
builder.Services.AddSingleton<IMarketDataRequestBudget, InMemoryMarketDataRequestBudget>();
builder.Services.AddSingleton<IMarketDataService, MarketDataService>();
builder.Services.AddSingleton<IPerformanceCalculator, PerformanceCalculator>();
builder.Services.AddSingleton<IOpportunityScorer, OpportunityScorer>();
builder.Services.AddSingleton<IAnalysisExplanationBuilder, AnalysisExplanationBuilder>();
builder.Services.AddSingleton<IAnalysisService, AnalysisService>();
builder.Services.AddOptions<WatchlistOptions>()
    .Bind(builder.Configuration.GetSection(WatchlistOptions.SectionName));
builder.Services.AddSingleton<IWatchlistStore, AzureTableWatchlistStore>();
builder.Services.AddOptions<SimulatedPortfolioOptions>()
    .Bind(builder.Configuration.GetSection(SimulatedPortfolioOptions.SectionName));
builder.Services.AddSingleton<ISimulatedPortfolioStore, AzureTableSimulatedPortfolioStore>();
builder.Services.AddOptions<AnalysisSummaryOptions>()
    .Bind(builder.Configuration.GetSection(AnalysisSummaryOptions.SectionName));
builder.Services.AddSingleton<IAnalysisSummaryGenerator, UnavailableAnalysisSummaryGenerator>();
builder.Services.AddMarketDataProvider(builder.Configuration, builder.Environment);

var entraSection = builder.Configuration.GetSection("Entra");
builder.Services.AddOptions<EntraOptions>()
    .Bind(entraSection)
    .Validate(
        options => builder.Environment.IsDevelopment() || options.HasRequiredValues,
        "Entra:Authority, Entra:TenantId, Entra:ClientId, Entra:ClientSecret, and Entra:CallbackPath are required outside Development.")
    .ValidateOnStart();

builder.Services
    .AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        options.DefaultSignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        // API routes must answer 401 instead of redirecting to the identity provider.
        // Interactive sign-in challenges OpenIdConnect explicitly by scheme name.
        options.DefaultChallengeScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    })
    .AddCookie(options =>
    {
        options.Cookie.Name = "__Host-Argus.Auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Events.OnRedirectToLogin = async context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(
                new ProblemDetails
                {
                    Status = StatusCodes.Status401Unauthorized,
                    Title = "Authentication required",
                    Detail = "Authenticate before accessing this resource.",
                    Instance = context.Request.Path
                },
                options: null,
                contentType: "application/problem+json");
        };
    })
    .AddOpenIdConnect(options =>
    {
        options.Authority = entraSection["Authority"];
        options.ClientId = entraSection["ClientId"];
        options.ClientSecret = entraSection["ClientSecret"];
        options.CallbackPath = entraSection["CallbackPath"] ?? "/signin-oidc";
        options.ResponseType = "code";
        options.UsePkce = true;
        options.SaveTokens = false;
        options.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        options.RequireHttpsMetadata = true;
        if (entraSection.GetValue<bool>("AllowAnyTenant"))
        {
            options.TokenValidationParameters.IssuerValidator = (issuer, token, _) => EntraIssuerValidator.ValidateAnyTenant(issuer, token);
        }
        // Without id_token_hint (SaveTokens is off) Entra needs client_id to honour
        // post_logout_redirect_uri; otherwise users stay on Microsoft's signed-out page.
        options.Events.OnRedirectToIdentityProviderForSignOut = context =>
        {
            context.ProtocolMessage.ClientId = context.Options.ClientId;
            return Task.CompletedTask;
        };
        options.Events.OnAccessDenied = context =>
        {
            context.HandleResponse();
            context.Response.Redirect("/account/error?code=access-denied");
            return Task.CompletedTask;
        };
        options.Events.OnRemoteFailure = context =>
        {
            context.HandleResponse();
            context.Response.Redirect("/account/error?code=provider-failure");
            return Task.CompletedTask;
        };
    });

builder.Services.AddAuthorization();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

if (!app.Environment.IsEnvironment("Testing"))
{
    app.UseHttpsRedirection();
}
app.Use(async (context, next) =>
{
    // UI language is a per-request preference; Polish stays the default without a cookie.
    _bootstrap_scaffold.Localization.Lang.Current = _bootstrap_scaffold.Localization.Lang.Parse(
        context.Request.Cookies[_bootstrap_scaffold.Localization.Lang.CookieName]);
    await next(context);
});

app.UseAuthentication();
app.UseAuthorization();

app.MapStaticAssets();
app.MapRazorPages();

app.MapGet("/api/me", (ClaimsPrincipal user) =>
{
    var subjectId = user.FindFirstValue("sub") ?? user.FindFirstValue(ClaimTypes.NameIdentifier);
    if (string.IsNullOrWhiteSpace(subjectId))
    {
        return Results.Problem(
            statusCode: StatusCodes.Status401Unauthorized,
            title: "Authenticated subject unavailable",
            detail: "The authenticated principal does not contain a subject identifier.");
    }

    return Results.Ok(new CurrentUserResponse(
        subjectId,
        user.FindFirstValue("name") ?? user.Identity?.Name,
        user.FindFirstValue(ClaimTypes.Email) ?? user.FindFirstValue("email")));
})
.WithName("GetCurrentUser")
.RequireAuthorization();

app.MapPost("/api/market-data", async (
    MarketDataRequest? request,
    IMarketDataService marketDataService,
    CancellationToken cancellationToken) =>
{
    var result = await marketDataService.GetAsync(request, cancellationToken);
    if (!result.Succeeded)
    {
        var error = result.Error!;
        return Results.Problem(
            statusCode: error.StatusCode,
            title: error.Title,
            detail: error.Detail,
            extensions: new Dictionary<string, object?>
            {
                ["errorCategory"] = error.Category.ToString(),
                ["retryable"] = error.IsRetryable
            });
    }

    return Results.Ok(result.Response);
})
.WithName("GetMarketData")
.RequireAuthorization();

var summaries = new[]
{
    "Freezing", "Bracing", "Chilly", "Cool", "Mild", "Warm", "Balmy", "Hot", "Sweltering", "Scorching"
};

app.MapGet("/weatherforecast", () =>
{
    var forecast = Enumerable.Range(1, 5).Select(index =>
        new WeatherForecast
        (
            DateOnly.FromDateTime(DateTime.Now.AddDays(index)),
            Random.Shared.Next(-20, 55),
            summaries[Random.Shared.Next(summaries.Length)]
        ))
        .ToArray();
    return forecast;
})
.WithName("GetWeatherForecast");

app.Run();

record WeatherForecast(DateOnly Date, int TemperatureC, string? Summary)
{
    public int TemperatureF => 32 + (int)(TemperatureC / 0.5556);
}

record CurrentUserResponse(string SubjectId, string? DisplayName, string? Email);

sealed class EntraOptions
{
    public string? Authority { get; set; }
    public string? TenantId { get; set; }
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? CallbackPath { get; set; }
    public bool AllowAnyTenant { get; set; }

    public bool HasRequiredValues =>
        !string.IsNullOrWhiteSpace(Authority) &&
        !string.IsNullOrWhiteSpace(TenantId) &&
        !string.IsNullOrWhiteSpace(ClientId) &&
        !string.IsNullOrWhiteSpace(ClientSecret) &&
        !string.IsNullOrWhiteSpace(CallbackPath);
}

public partial class Program;
