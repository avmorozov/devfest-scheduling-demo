using System.Net;
using DevFest.Scheduling.Components;
using DevFest.Scheduling.Engine;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseStaticWebAssets();
var port = builder.Configuration.GetValue("Scheduling:Port", 5077);
builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents()
    .AddHubOptions(options => options.MaximumReceiveMessageSize = 1024 * 1024);
builder.Services.AddSingleton<ScheduleWorkspace>();

var app = builder.Build();
_ = app.Services.GetRequiredService<ScheduleWorkspace>();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}

app.UseWebSockets(new WebSocketOptions
{
    AllowedOrigins = { $"http://127.0.0.1:{port}", $"http://localhost:{port}" }
});
app.UseAntiforgery();
app.MapStaticAssets();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.Run();
