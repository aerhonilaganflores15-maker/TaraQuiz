using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Pomelo.EntityFrameworkCore.MySql.Infrastructure;
using TaraQuiz.Components;
using TaraQuiz.Data;
using TaraQuiz;
using TaraQuiz.Services;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseMySql(
        builder.Configuration.GetConnectionString("DefaultConnection"),
        new MySqlServerVersion(new Version(8, 0, 33))
    )
);

// Configure Identity
builder.Services.AddIdentity<ApplicationUser, IdentityRole>()
    .AddEntityFrameworkStores<ApplicationDbContext>()
    .AddDefaultTokenProviders();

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
builder.Services.AddScoped<ProfileService>();

// AI quiz generation & multi-provider fallback (Batch 4A)
builder.Services.Configure<AiSettings>(builder.Configuration.GetSection("Ai"));
builder.Services.AddHttpClient("AiProvider", c => c.Timeout = TimeSpan.FromSeconds(25));
builder.Services.AddSingleton<AiProviderRouter>();
builder.Services.AddScoped<AiQuizGeneratorService>();
builder.Services.AddScoped<StudyChatSession>();
builder.Services.AddScoped<StudyChatService>();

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
var pagesThatNeedAnAccount = new[] { "/library", "/duel", "/profile", "/review", "/exam" };
app.Use(async (context, next) =>
{
    var needsAccount = pagesThatNeedAnAccount.Any(p =>
        context.Request.Path.StartsWithSegments(p, StringComparison.OrdinalIgnoreCase));

    if (needsAccount && context.User.Identity?.IsAuthenticated != true)
    {
        var back = Uri.EscapeDataString(context.Request.Path + context.Request.QueryString);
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