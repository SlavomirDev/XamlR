// Browser side of the sample admin. The designer components call the management API of the BFF that serves this app
// (same origin) and authenticate with the admin sign-in cookie, so the API key never reaches the browser.
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.Services.AddXamlRDesigner(o => o.ServerUrl = builder.HostEnvironment.BaseAddress);
await builder.Build().RunAsync();
