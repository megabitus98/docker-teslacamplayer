using System.Globalization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Microsoft.JSInterop;
using MudBlazor.Services;
using TeslaCamPlayer.BlazorHosted.Client;
using TeslaCamPlayer.BlazorHosted.Client.Helpers;
using TeslaCamPlayer.BlazorHosted.Client.Services;

// The browser's language must not decide how a number looks in CSS ("left: 12,5%") or which year a date has
CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = CultureInfo.GetCultureInfo("en-US");

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

builder.Services.AddScoped(_ => new HttpClient
{
    BaseAddress = new Uri(builder.HostEnvironment.BaseAddress),
    DefaultRequestHeaders = { { "X-Requested-With", "XMLHttpRequest" } }, // the server refuses changes without it, see its Program.cs
    Timeout = TimeSpan.FromMinutes(30) // decrypting a long event is one request
});
builder.Services.AddMudServices();
builder.Services.AddSingleton<StatusHubClient>();

var host = builder.Build();
InteropJson.Apply(host.Services.GetRequiredService<IJSRuntime>());
await host.RunAsync();
