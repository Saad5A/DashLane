using DashLane.Data;
using DashLane.Services;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using System.Threading.RateLimiting;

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
builder.Services.AddScoped<IMembershipService>(services => services.GetRequiredService<MembershipService>());
builder.Services.AddScoped<AccountMail>();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("password-reset", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 8, Window = TimeSpan.FromMinutes(1) }));
});
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<RideService>();
builder.Services.AddSingleton<ChatModerationService>();
builder.Services.AddScoped<IRideService>(services => services.GetRequiredService<RideService>());
builder.Services.AddMemoryCache();
builder.Services.AddScoped<LocationRouteService>();
builder.Services.AddScoped<ILocationRouteService>(services => services.GetRequiredService<LocationRouteService>());
builder.Services.AddScoped<LocationSearchService>();
// The public OSRM server answers 403 to requests without a User-Agent.
builder.Services.AddHttpClient("routing", client =>
{
    client.DefaultRequestHeaders.UserAgent.ParseAdd("DashLane/1.0 (local ride-sharing app)");
    client.Timeout = TimeSpan.FromSeconds(8);
});
builder.Services.AddScoped<DriverService>();
builder.Services.AddHostedService<DispatchExpiryWorker>();
builder.Services.AddHostedService<SafetyAlertWorker>();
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
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
        options.Events.OnValidatePrincipal = async context =>
        {
            var user = context.Principal;
            var id = user?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            var version = user?.FindFirst("session_version")?.Value ?? "0";
            var db = context.HttpContext.RequestServices.GetRequiredService<DashLaneContext>();
            if (!int.TryParse(id, out var memberId) || !int.TryParse(version, out var sessionVersion) ||
                !await db.Members.AnyAsync(member => member.Id == memberId && member.DeletedUtc == null && !member.IsSuspended &&
                    member.SessionVersion == sessionVersion &&
                    ((builder.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("Demo:Enabled")) ||
                     member.DocumentType != "Demo identity"), context.HttpContext.RequestAborted))
                context.RejectPrincipal();
        };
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

builder.Services.AddAuthorization(options => options.AddPolicy("Operations", policy =>
    policy.RequireAuthenticatedUser().RequireAssertion(async context =>
    {
        if (context.Resource is not HttpContext http ||
            !int.TryParse(context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, out var memberId))
            return false;

        var member = await http.RequestServices.GetRequiredService<MembershipService>().FindAsync(memberId);
        return member is { DeletedUtc: null, IsSuspended: false } &&
            (member.IsAdmin || builder.Configuration.GetSection("Operations:MemberIds").Get<int[]>()?.Contains(memberId) == true);
    })));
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

// Legacy uploads may still exist on disk until staff migrate or remove them.
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/uploads"))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }
    await next();
});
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
app.UseRateLimiter();
app.UseRequestLocalization();

app.UseAuthentication();
app.UseAuthorization();

app.Use(async (context, next) =>
{
    var controller = context.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor>()?.ControllerName;
    var isTripHub = context.Request.Path.StartsWithSegments("/hubs/trip-chat");
    if ((controller is "Driver" or "Rides" or "DriverApi" or "RidesApi" || isTripHub) &&
        context.User.Identity?.IsAuthenticated == true &&
        int.TryParse(context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, out var memberId))
    {
        var member = await context.RequestServices.GetRequiredService<MembershipService>().FindAsync(memberId);
        if (member is { IdentityStepComplete: false })
        {
            if (controller is "DriverApi" or "RidesApi" || isTripHub)
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
            else
                context.Response.Redirect(context.Request.PathBase + "/");
            return;
        }
    }
    await next();
});

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");
app.MapHub<DashLane.Hubs.TripChatHub>("/hubs/trip-chat");

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<DashLaneContext>();
    await DatabaseInitializer.InitializeAsync(db);
    if (app.Environment.IsDevelopment() && app.Configuration.GetValue<bool>("Demo:Enabled"))
        await SampleDataSeeder.SeedAsync(db);
    else
        await SampleDataSeeder.DisableAsync(db);
}

app.Run();
