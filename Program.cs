using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Pomelo.EntityFrameworkCore.MySql.Infrastructure;
using TaraQuiz.Components;
using TaraQuiz.Data;
using TaraQuiz;
using TaraQuiz.Services;

System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseMySql(
        builder.Configuration.GetConnectionString("DefaultConnection"),
        new MySqlServerVersion(new Version(8, 0, 33))
    ));

// Configure Identity
builder.Services.AddIdentity<ApplicationUser, IdentityRole>()
    .AddEntityFrameworkStores<ApplicationDbContext>()
    .AddDefaultTokenProviders();

builder.Services.AddScoped<IUserClaimsPrincipalFactory<ApplicationUser>, GuestClaimsFactory>();

// Login cookie settings
builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/auth";
    options.AccessDeniedPath = "/auth";
    options.ExpireTimeSpan = TimeSpan.FromDays(14);
});

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents()
    .AddHubOptions(options =>
    {
        options.MaximumReceiveMessageSize = 1024 * 1024; // 1 MB para sa mahabang pasted notes
    });

builder.Services.AddRazorPages(); // Required for Identity Razor Pages
builder.Services.AddCascadingAuthenticationState();

// Language, guest/account info and email
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<Localizer>();
builder.Services.AddScoped<CurrentProfile>();
builder.Services.AddScoped<EmailSender>();
builder.Services.AddScoped<QuizService>(); // quizzes: Library and Create
builder.Services.AddScoped<QuizEditService>();
builder.Services.AddScoped<ReviewerExportService>();
builder.Services.AddSingleton<ReviewerPendingStore>();
builder.Services.AddSingleton<UndoDeleteService>();
builder.Services.AddSingleton<LibraryRefreshService>();
builder.Services.AddSingleton<TaraTutorService>();
builder.Services.AddSingleton<UniversalQuizEngine>();
builder.Services.AddScoped<ProfileService>();
builder.Services.AddScoped<ProgressService>();

// AI quiz generation & multi-provider fallback (Batch 4A)
builder.Services.Configure<AiSettings>(builder.Configuration.GetSection("Ai"));
builder.Services.AddHttpClient("AiProvider", c => c.Timeout = TimeSpan.FromSeconds(45));
builder.Services.AddHttpClient("WebSearch", c => c.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddSingleton<AiProviderRouter>();
builder.Services.AddSingleton<WebSearchService>();
builder.Services.AddScoped<AiQuizGeneratorService>();
builder.Services.AddScoped<StudyChatSession>();
builder.Services.AddScoped<StudyChatService>();

// Social, Safe Study Chat, Leaderboards & TaraCoins (Batch 10)
builder.Services.Configure<SocialSettings>(builder.Configuration.GetSection("Social"));
builder.Services.Configure<DuelRewardSettings>(builder.Configuration.GetSection("Duels"));
builder.Services.AddSingleton<SocialService>();
builder.Services.AddSingleton<StudyMessagingService>();

// Live Multiplayer Duel coordinator (Batch 6)
builder.Services.AddSingleton<DuelService>();

// Auto-purge idle (>24h) Guest accounts (Batch 8D)
builder.Services.AddHostedService<GuestCleanupService>();

// Daily Email Study Reminders (Batch 9B)
builder.Services.AddHostedService<StudyReminderService>();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}
else
{
    app.UseDeveloperExceptionPage();
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);

// Only use HttpsRedirection in non-development
if (!app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

app.UseStaticFiles();

app.UseAuthentication();
app.UseAuthorization();

// Pages that need an account. A guest who opens them is sent to the sign in page.
// Add or remove names here (start of the address, lower case).
var pagesThatNeedAnAccount = new[] { "/duel", "/profile", "/review", "/exam", "/chat", "/leaderboard" };
var pagesThatNeedSession = new[] { "/library", "/reviewers" };

app.Use(async (context, next) =>
{
    var path = context.Request.Path;
    var isAuthed = context.User.Identity?.IsAuthenticated == true;
    var isGuest = context.User.HasClaim("tq_guest", "1");

    var needsAccount = pagesThatNeedAnAccount.Any(p =>
        path.StartsWithSegments(p, StringComparison.OrdinalIgnoreCase));

    if (needsAccount && (!isAuthed || isGuest))
    {
        var back = Uri.EscapeDataString(path + context.Request.QueryString);
        context.Response.Redirect($"/auth?mode=signin&returnUrl={back}");
        return;
    }

    var needsSession = pagesThatNeedSession.Any(p =>
        path.StartsWithSegments(p, StringComparison.OrdinalIgnoreCase));

    if (needsSession && !isAuthed)
    {
        var back = Uri.EscapeDataString(path + context.Request.QueryString);
        context.Response.Redirect($"/auth?mode=signin&returnUrl={back}");
        return;
    }

    await next();
});

app.UseAntiforgery();

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.MapAuthEndpoints();    // sign in, sign up, sign out, forgot / reset password
app.MapAppEndpoints();     // language, onboarding
app.MapLibraryEndpoints(); // delete a quiz from the Library
app.MapSettingsEndpoints();
app.MapRazorPages(); // Map Identity Pages

app.Run();