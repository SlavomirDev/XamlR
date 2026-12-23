# XamlR

XamlR is server-driven UI for .NET MAUI. Your app's screens are XAML files in an ASP.NET Core project. The MAUI app downloads them at runtime, so you can change a screen without shipping a new app version.

The server code reads like minimal APIs: `AddXamlR()`, `MapXamlR()`, a `Screens/` folder, and lambdas for data and actions.

## Packages

| Package | What it is for |
|---|---|
| `XamlR.Server` | ASP.NET Core side: screens (files and classes), data and actions, sessions, authorization, uploads, management API, SignalR hub |
| `XamlR.Client` | .NET MAUI side (Android, iOS, Mac Catalyst, Windows), including the `AddXamlRControls()` source generator |
| `XamlR.Protocol` | Shared DTOs, source-generated JSON, XAML sanitizer, rule language, linter, animations |
| `XamlR.Server.Storage` | Storage abstraction for screens edited in the admin UI (`IXamlStore`), in-memory and file stores |
| `XamlR.Server.Storage.PostgreSQL`, `.MSSQL`, `.MySQL`, `.MongoDB`, `.S3` | One storage provider per database; install only the one you use |
| `XamlR.Server.Redis` | Session store in Redis for running several server nodes |
| `XamlR.Designer` | Razor components for an admin UI that edits screens |
| `XamlR.Management.Client` | Typed client for the management API, for the admin UI or CI scripts |
| `XamlR.Testing` | `ScreenTestHost` and `FakeResponder` for testing screens without a network |

## Quick start

Server, `Program.cs`:

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddXamlR(o => o.RootScreen = "home");

var app = builder.Build();
app.MapXamlR();   // picks up Screens/*.xaml and screen classes

// AppDb is your own DbContext; parameters are bound like in minimal APIs.
app.MapXamlRData("videos.list", (int page, AppDb db) =>
    db.Videos.OrderBy(v => v.Id).Skip((page - 1) * 20).Take(20).ToListAsync());

app.Run();
```

MAUI app, `MauiProgram.cs`:

```csharp
builder.UseMauiApp<App>().UseXamlR("https://api.example.com");
```

The start screen comes from the server: `new NavigationPage(new XamlRPage())`.

The full guide, samples and architecture notes are in the project repository linked on this page.
