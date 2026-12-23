using XamlR.Sample.Server;
using XamlR.Server;
using XamlR.Server.Redis;
using XamlR.Server.Storage;

var builder = WebApplication.CreateBuilder(args);

// Screens are the [Screen] classes (login, cart, checkout, clock, wishlist, profile) and the files in Screens/ (catalog).
// Screens/_theme.xaml is the default style pack. Nothing else needs registering.
// App sign-in uses the XamlR Ticket scheme (the protocol's cookie). The login screen calls ui.SignIn(...); [Authorize]
// screens (checkout, profile) then work as in any ASP.NET Core app, and anonymous users are sent to o.LoginScreen.
builder.Services.AddAuthentication(XamlRTicketDefaults.AuthenticationScheme).AddXamlRTicket();

var xamlr = builder.Services.AddXamlR(o =>
{
    o.RootScreen = "login";
    o.LoginScreen = "login";

    // Plain HTTP (port 5080, Android emulator at http://10.0.2.2:5080) is allowed in Development only.
    o.RequireHttps = !builder.Environment.IsDevelopment();

    // The designer palette learns the apps' custom controls from hello. Any client can add entries, so enable it in Development only.
    o.LearnControlsFromClients = builder.Environment.IsDevelopment();
})
.AddInteractiveServer()   // the clock screen (SignalR)
.AddInteractiveClient()   // rules and local.* actions on the device
// Avatar picker on the profile screen (ARCHITECTURE §19): images only, at most 5 MB.
.AddUploadHandler<AvatarUploadHandler>(AvatarUploadHandler.Name, o =>
{
    o.MaxSize = AvatarUploadHandler.MaxSize;
    o.AllowedTypes.Add("image/*");
    o.Description = "Profile avatar (image, up to 5 MB).";
});

// Optional distributed session store: set ConnectionStrings:Redis (e.g. "localhost:6379").
if (builder.Configuration.GetConnectionString("Redis") is { Length: > 0 } redis)
{
    xamlr.AddRedisSessionStore(redis);
}

// Screen storage for admin edits (ARCHITECTURE §11): XamlR:Storage = Memory (default) | FileSystem (XamlR:StoragePath,
// default App_Data/screens). Database providers are separate packages (.AddPostgreSqlStorage(...) etc.).
if (string.Equals(builder.Configuration["XamlR:Storage"], "FileSystem", StringComparison.OrdinalIgnoreCase))
{
    xamlr.AddFileSystemStorage(Path.Combine(builder.Environment.ContentRootPath, builder.Configuration["XamlR:StoragePath"] ?? "App_Data/screens"));
}

// The management API (designer) is exposed in Development only, behind an API key.
if (builder.Environment.IsDevelopment())
{
    builder.Services.AddAuthentication()
        .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, ManagementApiKeyHandler>(ManagementApiKeyHandler.SchemeName, null);
    builder.Services.AddAuthorizationBuilder()
        .AddPolicy(ManagementApiKeyHandler.PolicyName, policy => policy
            .AddAuthenticationSchemes(ManagementApiKeyHandler.SchemeName)
            .RequireAuthenticatedUser());
}

builder.Services.AddSingleton<ICartService, CartService>();
builder.Services.AddSingleton<IOrderService, OrderService>();
builder.AddSampleAdmin();

var app = builder.Build();

// Discovers the screens, maps the endpoints (including UseXamlR) and enables the render modes added above.
app.MapXamlR();

// Data and actions of the file screen Screens/Catalog.xaml, minimal-API style.
app.MapXamlRData("catalog.items", (string? q, ICartService cart) => cart.Items
        .Where(i => string.IsNullOrWhiteSpace(q) || i.Name.Contains(q.Trim(), StringComparison.OrdinalIgnoreCase))
        .Select(i => new { i.Index, i.Name, i.Price }))
    .WithDescription("Products of the demo catalog (filter with q).")
    .WithSample("[{\"index\":1,\"name\":\"Coffee beans 1 kg\",\"price\":12.5}]");

app.MapXamlRAction("catalog.pick", (int index, ICartService cart, IUiResponder ui) =>
    ui.Update("picked", cart.Items.FirstOrDefault(i => i.Index == index) is { } item ? $"Picked: {item.Name}" : "Unknown item"));

if (app.Environment.IsDevelopment())
{
    app.MapXamlRManagement(ManagementApiKeyHandler.PolicyName);
}

app.MapSampleAdmin();

app.MapGet("/", () => "XamlR sample server. Screens: login (root), cart, checkout, clock, wishlist, profile and the file screen catalog (endpoints under /_xamlr).");

app.Run();

/// <summary>Entry point; public for WebApplicationFactory.</summary>
public partial class Program;
