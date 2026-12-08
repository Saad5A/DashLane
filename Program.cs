using DashLane.Data;
using DashLane.Services;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.EntityFrameworkCore;

EnvFile.Load(Path.Combine(Directory.GetCurrentDirectory(), ".env"));
Text.Load(Path.Combine(Directory.GetCurrentDirectory(), "Resources"));

var builder = WebApplication.CreateBuilder(args);

var dataDirectory = Path.Combine(builder.Environment.ContentRootPath, "App_Data");
Directory.CreateDirectory(dataDirectory);

var googleOptions = builder.Configuration.GetSection(GoogleAuthOptions.SectionName).Get<GoogleAuthOptions>()
    ?? new GoogleAuthOptions();
builder.Services.AddSingleton(googleOptions);

var otpOptions = OtpOptions.FromConfiguration(builder.Configuration);
builder.Services.AddSingleton(otpOptions);
if (!otpOptions.IsConfigured)
{
    Console.WriteLine("Warning: SMS codes are not configured. Add TWILIO_ACCOUNT_SID and TWILIO_AUTH_TOKEN to .env.");
}

builder.Services.AddSingleton(builder.Configuration.GetSection(SiteOptions.SectionName).Get<SiteOptions>() ?? new SiteOptions());

var idCheckOptions = builder.Configuration.GetSection(IdCheckOptions.SectionName).Get<IdCheckOptions>() ?? new IdCheckOptions();
builder.Services.AddSingleton(idCheckOptions);
if (!idCheckOptions.IsConfigured)
{
    Console.WriteLine("Note: automatic ID checks are off. Add IdCheck__IdAnalyzerApiKey to .env (free plan at https://www.idanalyzer.com).");
}

builder.Services.AddHttpClient("twilio", client => client.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddHttpClient("idanalyzer", client => client.Timeout = TimeSpan.FromSeconds(60));
builder.Services.AddHttpClient("nominatim", client =>
{
    client.DefaultRequestHeaders.UserAgent.ParseAdd("DashLane/1.0 (local ride-sharing app)");
    client.Timeout = TimeSpan.FromSeconds(8);
});

builder.Services.AddDbContext<DashLaneContext>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("DashLane")));
builder.Services.AddScoped<MembershipService>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<RideService>();
builder.Services.AddMemoryCache();
builder.Services.AddScoped<LocationRouteService>();
builder.Services.AddScoped<LocationSearchService>();
// The public OSRM server answers 403 to requests without a User-Agent.
builder.Services.AddHttpClient("routing", client =>
{
    client.DefaultRequestHeaders.UserAgent.ParseAdd("DashLane/1.0 (local ride-sharing app)");
    client.Timeout = TimeSpan.FromSeconds(8);
});
builder.Services.AddScoped<DriverService>();
builder.Services.AddHostedService<DispatchExpiryWorker>();
builder.Services.AddScoped<OtpSender>();
builder.Services.AddScoped<IdVerifier>();
builder.Services.AddLocalization();
builder.Services.Configure<RequestLocalizationOptions>(options =>
{
    var cultures = new[] { "en-CA", "fr-CA", "en-US" };
    options.SetDefaultCulture("en-CA")
        .AddSupportedCultures(cultures)
        .AddSupportedUICultures(cultures);
    options.RequestCultureProviders.Insert(0, new Microsoft.AspNetCore.Localization.CookieRequestCultureProvider());
});

var authentication = builder.Services.AddAuthentication(options =>
    {
        options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        options.DefaultChallengeScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    })
    .AddCookie(options =>
    {
        options.LoginPath = "/Home/SignIn";
        options.LogoutPath = "/Home/SignOut";
        options.Cookie.Name = "dashlane.auth";
        options.Cookie.HttpOnly = true;
        options.SlidingExpiration = true;
    })
    .AddCookie("External", options =>
    {
        options.Cookie.Name = "dashlane.external";
        options.ExpireTimeSpan = TimeSpan.FromMinutes(5);
        options.Cookie.HttpOnly = true;
    });

if (googleOptions.IsConfigured)
{
    authentication.AddGoogle(options =>
    {
        options.ClientId = googleOptions.ClientId;
        options.ClientSecret = googleOptions.ClientSecret;
        options.SignInScheme = "External";
        options.CallbackPath = "/signin-google";
        options.SaveTokens = false;
        options.CorrelationCookie.SameSite = SameSiteMode.Lax;
        options.CorrelationCookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    });
}

builder.Services.AddControllersWithViews();
builder.Services.AddSignalR(options => options.MaximumReceiveMessageSize = 8 * 1024);
builder.Services.AddSingleton<DashLane.Hubs.TripChatPublisher>();
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProvider>();
    options.Providers.Add<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProvider>();
    options.MimeTypes = Microsoft.AspNetCore.ResponseCompression.ResponseCompressionDefaults.MimeTypes.Concat(["image/svg+xml"]);
});

var app = builder.Build();
app.UseResponseCompression();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

if (!app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = context =>
    {
        // asp-append-version adds ?v=<hash>, so fingerprinted URLs can be cached for a year.
        var cache = context.Context.Request.Path.StartsWithSegments("/uploads") ? "private, no-store"
            : context.Context.Request.Query.ContainsKey("v") || context.File.Name.EndsWith(".woff2")
                ? "public, max-age=31536000, immutable"
                : "public, max-age=3600";
        context.Context.Response.Headers.CacheControl = cache;
    }
});

app.UseRouting();
app.UseRequestLocalization();

app.UseAuthentication();
app.UseAuthorization();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");
app.MapHub<DashLane.Hubs.TripChatHub>("/hubs/trip-chat");

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<DashLaneContext>();
    await DatabaseInitializer.InitializeAsync(db);
    await SampleDataSeeder.SeedAsync(db);
}

app.Run();
