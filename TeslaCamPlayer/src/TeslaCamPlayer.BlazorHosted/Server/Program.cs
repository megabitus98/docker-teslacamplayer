using Microsoft.AspNetCore.ResponseCompression;
using Serilog;
using Serilog.Events;
using TeslaCamPlayer.BlazorHosted.Server.Hubs;
using TeslaCamPlayer.BlazorHosted.Server.Providers;
using TeslaCamPlayer.BlazorHosted.Server.Providers.Interfaces;
using TeslaCamPlayer.BlazorHosted.Server.Services;
using TeslaCamPlayer.BlazorHosted.Server.Services.Decryption;
using TeslaCamPlayer.BlazorHosted.Server.Services.Interfaces;

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Is(LogEventLevel.Verbose)
    .WriteTo.Console()
    .CreateLogger();

// The page and appsettings.json are next to the program, also when it is started from another folder (a service, a shortcut).
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });

builder.Services.AddControllersWithViews().AddNewtonsoftJson();
builder.Services.AddRazorPages();
builder.Services.AddSingleton<ISettingsProvider, SettingsProvider>();
builder.Services.AddSingleton<IRefreshProgressService, RefreshProgressService>();
builder.Services.AddSingleton<IClipIndexRepository, SqliteClipIndexRepository>();
builder.Services.AddSingleton<IClipsService, ClipsService>();
builder.Services.AddSingleton<IExportService, ExportService>();
builder.Services.AddSingleton<IFfmpegCapabilities, FfmpegCapabilitiesService>();
builder.Services.AddSingleton<ISeiParserService, SeiParserService>();
builder.Services.AddMemoryCache(options => options.SizeLimit = 64);
builder.Services.AddSingleton<MinimapRouteStore>();
builder.Services.AddSingleton<IMinimapRouteService, MinimapRouteService>();
builder.Services.AddSingleton<IEventVideoService, EventVideoService>();
builder.Services.AddHostedService<ExportCleanupService>();

// Encrypted TeslaCam clip decryption (Tesla dashcam account auth + on-demand decrypt).
builder.Services.AddHttpClient("tesla", client =>
{
    client.Timeout = TimeSpan.FromSeconds(60);
    client.DefaultRequestHeaders.UserAgent.ParseAdd(
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/149.0.0.0 Safari/537.36");
});
// Update notifications: GitHub requires a User-Agent on API requests.
builder.Services.AddHttpClient("github", client =>
{
    client.DefaultRequestHeaders.UserAgent.ParseAdd("TeslaCamPlayer");
    client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
});
builder.Services.AddSingleton<IUpdateCheckService, UpdateCheckService>();

builder.Services.AddSingleton<ITeslaAuthService, TeslaAuthService>();
builder.Services.AddSingleton<ITeslaKeyService, TeslaKeyService>();
builder.Services.AddSingleton<IClipDecryptionService, ClipDecryptionService>();
builder.Services.AddHostedService<DecryptedCacheCleanupService>();

builder.Services.AddSignalR();
// Gzip only: at the default (fastest) level Brotli makes this JSON twice as large as gzip does.
builder.Services.AddResponseCompression(options => options.Providers.Add<GzipCompressionProvider>());
// HudRendererService picks its python and script paths itself (including a runtime OS check), so it
// registers the same way everywhere. Only ffprobe differs, and only Windows-vs-not: the Docker and
// Linux implementations are the same bare "ffprobe" on PATH.
builder.Services.AddSingleton<IHudRendererService, HudRendererService>();
#if WINDOWS
builder.Services.AddSingleton<FfProbeService, FfProbeServiceWindows>();
#else
builder.Services.AddSingleton<FfProbeService, FfProbeServiceLinux>();
#endif
builder.Services.AddTransient<IFfProbeService>(sp =>
    new HybridDurationProbeService(sp.GetRequiredService<FfProbeService>()));

var app = builder.Build();

var clipsRootPath = app.Services.GetService<ISettingsProvider>()!.Settings.ClipsRootPath;
try
{
    if (string.IsNullOrWhiteSpace(clipsRootPath) || !Directory.Exists(clipsRootPath))
    {
        Log.Warning("Configured clips root path doesn't exist, or no permission to access: {ClipsRootPath}. The WebUI settings dialog will prompt for configuration.", clipsRootPath);
    }
}
catch (Exception e)
{
    Log.Warning(e, "Configured clips root path could not be checked. The WebUI settings dialog will prompt for configuration.");
}

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseWebAssemblyDebugging();
}
else
{
    app.UseExceptionHandler("/Error");
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

app.UseHttpsRedirection();

// There is no login, and a browser lets every website send requests to a server in the home network. Only our own page
// can add this header: for another site the browser would ask first, and gets no permission. Comparing the address of the
// page with ours would be simpler, but a reverse proxy may change it.
app.Use(async (context, next) =>
{
    var request = context.Request;
    var isRead = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method);
    var isRefused = isRead
        // Every site may open a WebSocket, so the hub needs the id that its /negotiate gives out
        ? request.Path.StartsWithSegments("/hubs") && !request.Query.ContainsKey("id")
        : request.Headers.ContainsKey("Origin") && !request.Headers.ContainsKey("X-Requested-With");
    if (!isRefused)
    {
        await next(context);
        return;
    }

    Log.Warning("Refused {Method} {Path}: sent by another website, or by a page that is older than this server.", request.Method, request.Path);
    context.Response.StatusCode = StatusCodes.Status403Forbidden;
    await context.Response.WriteAsync("Please reload the page.");
});

// JSON, JS and CSS only (the default MIME types): video, images and range responses pass through
// untouched, and so do the framework files that are already compressed on disk.
app.UseResponseCompression();

app.UseBlazorFrameworkFiles();

// .proto is not in the default MIME map; without this the client's fetch of dashcam.proto 404s.
var staticContentTypeProvider = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
staticContentTypeProvider.Mappings[".proto"] = "text/plain";
// Without this header browsers use their copies for days without asking, also over an upgrade.
var staticFiles = new StaticFileOptions
{
    ContentTypeProvider = staticContentTypeProvider,
    OnPrepareResponse = context => context.Context.Response.Headers.CacheControl = "no-cache"
};
app.UseStaticFiles(staticFiles);

app.UseRouting();


app.MapRazorPages();
app.MapControllers();
app.MapHub<StatusHub>("/hubs/status");
app.MapFallbackToFile("index.html", staticFiles);

// Reads the event index once, so that the first visitor does not wait for it. After an upgrade this also
// adds missing database indexes, which takes a minute for a large library on a busy disk.
app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
{
    try
    {
        var clipsService = app.Services.GetRequiredService<IClipsService>();
        await clipsService.GetClipsPagedAsync(0, 40);
        await clipsService.CompleteIndexAsync(); // a new installation fills its list by itself, also after an interruption
    }
    catch (Exception e)
    {
        Log.Warning(e, "Preparing the event list failed; it is read on the first request instead.");
    }
}));

app.Run();
