# XamlR

[![CI](https://github.com/SlavomirDev/XamlR/actions/workflows/ci.yml/badge.svg)](https://github.com/SlavomirDev/XamlR/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/vpre/XamlR.Server?label=NuGet)](https://www.nuget.org/packages/XamlR.Server)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue)](LICENSE)

XamlR is server-driven UI for .NET MAUI. The screens of your mobile app live as XAML files in your ASP.NET Core project. The app downloads them at runtime and renders them natively, so you can change a screen, fix a typo or reorder a form without publishing a new app version.

On the server it feels like minimal APIs: call `AddXamlR()` and `MapXamlR()`, put screens in a `Screens/` folder, and answer data requests and button taps with lambdas.

> **Status: early preview.** Packages are at 0.x and the API may still change. Android and iOS are in use; Mac Catalyst and Windows only compile. See [Known limitations](#known-limitations).

```mermaid
flowchart LR
    App["MAUI app<br/>XamlR.Client"] -- "HTTPS / SignalR" --> Server["Your ASP.NET Core app<br/>XamlR.Server + Screens/*.xaml"]
    Server -. "optional" .-> Store[("Screens edited in the admin UI<br/>PostgreSQL · SQL Server · MySQL · MongoDB · S3")]
    Admin["Admin UI (optional)<br/>XamlR.Designer"] -. "management API" .-> Server
```

## Your first screen in five minutes

### 1. The server

```powershell
dotnet add package XamlR.Server
```

`Program.cs`:

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddDbContext<AppDb>(o => o.UseSqlite("Data Source=app.db"));   // your own data, as usual
builder.Services.AddXamlR(o => o.RootScreen = "home");

var app = builder.Build();
app.MapXamlR();   // finds Screens/*.xaml and screen classes

app.MapXamlRData("videos.list", (int page, AppDb db) =>
    db.Videos.OrderBy(v => v.Id).Skip((page - 1) * 20).Take(20).ToListAsync());

app.MapXamlRAction("videos.like", async (int id, AppDb db, IUiResponder ui) =>
{
    var video = await db.Videos.FindAsync(id);
    video!.Likes++;
    await db.SaveChangesAsync();
    await ui.Update("likes", video.Likes);
});

app.Run();
```

`Screens/Home.xaml` becomes the screen with id `home`. The id comes from the file name, so `MachineInfo.xaml` becomes `machine-info`.

```xml
<ContentView xmlns="http://schemas.microsoft.com/dotnet/2021/maui"
             xmlns:x="http://schemas.microsoft.com/winfx/2009/xaml"
             xmlns:xr="http://schemas.xamlr.dev/xaml/2026"
             xr:Meta.Title="Videos">
  <xr:Data><xr:Source Key="videos" Name="videos.list" Parameters="page=1" /></xr:Data>

  <CollectionView ItemsSource="{Binding Values[videos]}">
    <CollectionView.ItemTemplate>
      <DataTemplate>
        <HorizontalStackLayout Spacing="8">
          <Label Text="{Binding [title]}" />
          <Button Text="♥" xr:Action.Name="videos.like" xr:Action.Parameter="{Binding [id]}" />
        </HorizontalStackLayout>
      </DataTemplate>
    </CollectionView.ItemTemplate>
  </CollectionView>
</ContentView>
```

Nothing else needs registering. The package embeds the files from `Screens/` into your assembly. In development the server reads them from disk instead, so an edited screen shows up without a restart. Put default styles in `Screens/_theme.xaml`, with a `ResourceDictionary` as its root.

### 2. The app

```powershell
dotnet add package XamlR.Client
```

```csharp
// MauiProgram.cs
builder.UseMauiApp<App>().UseXamlR("https://api.example.com");

// App.xaml.cs: the start screen comes from the server
protected override Window CreateWindow(IActivationState? state) => new(new NavigationPage(new XamlRPage()));
```

That's it. Both sides require HTTPS by default. For local development over plain HTTP, turn it off on both sides: `AddXamlR(o => o.RequireHttps = false)` on the server and `UseXamlR(url, o => o.RequireHttps = false)` in the app. The Android emulator reaches your machine at `http://10.0.2.2:<port>`.

## Going further

Everything below is optional. Each piece is switched on separately and does not change what already works.

### Interactivity

As in Razor components, only the `Static` mode is on until you enable more. In that mode each action is one HTTP request.

```csharp
// server; MapXamlR() then enables these modes
builder.Services.AddXamlR().AddInteractiveClient().AddInteractiveServer();

// app
builder.UseXamlR(url).AddInteractiveClient().AddInteractiveServer().AddDeviceActions();
```

- `InteractiveClient` runs declarative rules on the device (`calc`, `validate`, `visible`, `enabled`) with functions such as `sum`, `round` and `format`. List operations happen locally, so the screen reacts before the server answers.
- `InteractiveServer` keeps the screen's state on the server and pushes updates over SignalR, which covers timers and server-initiated changes. The session survives a dropped connection.
- `AddDeviceActions()` lets screens make calls, open https links, share, use the camera and file picker, read the location and use the clipboard.

### Your own controls

Mark a control with an attribute. The XAML attributes a screen may use are taken from the control's `BindableProperty` fields, so no JSON manifest is needed.

```csharp
[XamlRControl("video-card", Version = "2")]
public sealed class VideoCard : ContentView { /* TitleProperty, CoverProperty, ... */ }

builder.UseXamlR(url).AddControl<VideoCard>();                         // one line per control, trimming-safe
builder.UseXamlR(url).AddXamlRControls();                              // every [XamlRControl] in the app via a source generator, trimming-safe
builder.UseXamlR(url).AddControlsFromAssembly(typeof(App).Assembly);   // reflection, NOT trimming-safe
```

When the app connects, it sends the server a description of its controls (the "hello" message). The server validates each session's XAML against that description. With `o.LearnControlsFromClients` turned on, the admin UI also shows these controls in its palette. The device still validates everything itself; the server check is an extra layer.

When you change a control, raise its `Version`. A screen can require a version with `xr:Meta.RequiresControls="video-card@2"`, and older apps then get a fallback variant of the screen. Third-party component suites such as Syncfusion plug in through an `IControlPack`, described in [docs/CONTROL-PACKS.md](docs/CONTROL-PACKS.md).

### Sign-in and authorization

Users sign in from a screen, the way a login form works in a browser. The **XamlR Ticket** scheme plays the role of cookie authentication for the XamlR protocol, and you register it next to `AddCookie()` or `AddJwtBearer()`:

```csharp
builder.Services.AddAuthentication(XamlRTicketDefaults.AuthenticationScheme).AddXamlRTicket();   // lifetime, renewal and events are options
builder.Services.AddXamlR(o => o.LoginScreen = "login");   // like LoginPath: on 401 the app is sent to the login screen

app.MapXamlRAction("auth.login", async (string email, string password, IUsers users, IUiResponder ui) =>
{
    if (await users.CheckAsync(email, password) is not { } user) { await ui.Update("error", "Wrong email or password"); return; }
    await ui.SignIn(user.Id, user.Name, roles: user.Roles);   // or ui.SignIn(principal) / HttpContext.SignInAsync(...)
    await ui.ReturnToRequested("home");                       // back to the screen that required sign-in, like ReturnUrl
});
app.MapXamlRAction("auth.logout", (IUiResponder ui) => ui.SignOut("login"));
```

The server answers with a `ticket` message, the XamlR equivalent of `Set-Cookie`. It carries a ticket encrypted and signed with ASP.NET Core Data Protection, together with a new session id; the id always changes on sign-in and sign-out. The app keeps the ticket in SecureStorage (Keychain or Keystore; replace `ITicketStore` to keep it elsewhere) and sends it in the `XamlR-Ticket` header to its own server only.

From there it is standard ASP.NET Core authorization:

- `[Authorize]` on screen classes, `[OnAction]` methods, lambdas and data sources.
- `.RequireAuthorization("Admin")` on `MapXamlRData` and `MapXamlRAction`.
- `o.ScreenPolicies["admin/*"] = "Admin"` for screen files.

The ticket renews itself (sliding expiration, keeping the lifetime it was issued with; `AllowRefresh = false` makes it absolute) and can be revoked in `o.Events.OnValidatePrincipal`. At app start `await host.IsSignedInAsync()` reads the stored ticket. With several server nodes the Data Protection keys must be shared, just as for cookies.

Your own OAuth or JWT works too: the app takes the token from `o.AccessTokenProvider` and sends it as `Authorization: Bearer`. The 401 and 403 responses are configurable through `o.Responses`. A session belongs to the user who created it, so a session id that belongs to someone else, or one created anonymously before sign-in, gets `session_expired` instead of access.

Screen files and stored screens without `o.StoredScreenPolicy` or `o.ScreenPolicies` are open to anyone who has a session. The server warns about this at startup for ids like `admin/…`, and an unknown policy name stops the startup.

### Screen classes for complex logic

When a screen needs C# code, such as computed values, server-side state or a timer, write it as a class. A class wins over a file with the same id.

```csharp
[Screen("cart"), RenderMode(RenderMode.InteractiveClient)]
public sealed class CartScreen(ICartService cart, IXamlTemplateEngine templates) : Screen
{
    public override Task<ScreenView> RenderAsync(ScreenContext ctx) => ...;

    [OnAction("cart.checkout"), Authorize]
    public Task CheckoutAsync(UiEvent e, IUiResponder ui) => ...;
}
```

A data source can also be a class implementing `IScreenDataSource`, registered with `.AddDataSource<T>("name")`. Action handlers for a screen file can live in a class with `[OnAction]` methods, registered with `.AddTemplateActions<T>("screen-id")`. If you prefer explicit setup, `MapXamlR<TRoot>()` with explicit `Add*RenderMode()` calls works too.

### Editing screens from an admin UI

Storage is an optional layer on top of the files. A screen is resolved in this order: screen class, then a stored record, then the file from `Screens/`. Saving in the admin UI creates a record that overrides the file, and deleting the record brings the file back.

```powershell
dotnet add package XamlR.Server.Storage.PostgreSQL
dotnet add package XamlR.Designer
```

```csharp
builder.Services.AddXamlR().AddPostgreSqlStorage(builder.Configuration.GetConnectionString("Screens")!);
app.MapXamlRManagement("Admin");   // the admin API, always behind a policy
builder.Services.AddXamlRDesigner(o => o.ServerUrl = "https://api.example.com/");   // Razor components for the admin UI
```

```razor
<ScreenList OnOpen="Open" OnCreate="Create" />
<ScreenEditor ScreenId="@Id" OnClose="Back" />
```

### Other features

| Area | What you get |
|---|---|
| Several servers | `XamlROrigins.GetOrAdd("home", o => o.BaseAddress = …)` shows the screens of several back ends in one app, each server with its own session, ticket and saved screens; `new XamlRPage(host)` (ARCHITECTURE §21). |
| Versioning | A compatibility check on connect: protocol version N-1, minimum and current app version (`o.Compatibility`), XAML dialect. Screens can declare `xr:Meta.MinAppVersion` and ship different variants for different app versions. |
| Caching | Templates are cached on the device by SHA-256 and never downloaded twice. ETag and 304 responses, plus an immutable, CDN-friendly template endpoint. |
| Animations | Declarative, for example `xr:Animate.Appear="FadeIn &amp; SlideIn(Up, 16) then Pulse x2"`. |
| Shared elements | `xr:Shared="dev_42"` (or `{Binding [id]}` in a list row): the same object on two screens flies from its old place to its new one on a spring when the screen changes (ARCHITECTURE §29). |
| Scroll effects | `xr:Scroll.Source="page" xr:Scroll.Effect="Scale(0..216: 0% 1.14, 45% 1) &amp; Opacity(160..216: 100% 0)"`: an element follows how far a scroller has moved, on every frame; `xr:Scroll.Snap="0, 100, 216"` stops the scroller at points (ARCHITECTURE §33). |
| Held | `xr:Hold.Name="nav.push" xr:Hold.Parameter="device.menu?id=7"`: a finger that stays on an element runs an action of its own, and that touch is not a tap (ARCHITECTURE §35). |
| Files | `device.pickFile` with limits on type, size and count. Uploads are handled by `.AddUploadHandler<T>("avatar.upload")`. |
| Sessions | In memory, or in Redis for several server nodes (`XamlR.Server.Redis`, `.AddRedisSessionStore(...)`). |
| Security | XAML passes an allow-list on the server and again on the device. The server never sends code, only declarative rules. |
| Trimming | The client is trimming- and NativeAOT-compatible. A trimmed Release build for Android compiles without IL warnings. |

## Styling and design

The server sends the structure of a screen. Its look is assembled from layers, and each project tunes them as it needs:

| Layer | What it covers | How it changes |
|---|---|---|
| 1. App styles | Fonts, icons, base colors and styles (`App.xaml`, `Styles.xaml`) | With an app release |
| 2. Style pack from the server | Brand, colors, corner radii, shadows, implicit styles, dark theme (`AppThemeBinding`) | In `Screens/_theme.xaml` or the admin UI, no release needed; cached on the device |
| 3. Your components | Branded cards, players, charts, Syncfusion | With an app release; the server learns about them from the hello message |
| 4. Styles inside a screen | `ContentView.Resources`, element attributes | In the screen file or the admin UI |
| 5. Adaptation | `AppThemeBinding`, `OnPlatform`, `OnIdiom`, animations | In the style pack or the screen |

Screens refer to styles by key, for example `{StaticResource CardBorder}`. The set of keys is therefore the design contract between the app and its screens. The server's style pack is added last, so it overrides keys with the same name from the app's `MergedDictionaries`. Keys declared directly in `App.xaml` are never overridden by the server.

## Packages

| Package | What it is for |
|---|---|
| `XamlR.Server` | ASP.NET Core side: screens (files and classes), data and actions, sessions, authorization, uploads, management API, SignalR hub |
| `XamlR.Client` | .NET MAUI side (Android, iOS, Mac Catalyst, Windows), including the `AddXamlRControls()` source generator |
| `XamlR.Protocol` | Shared DTOs, source-generated JSON, XAML sanitizer, rule language, linter, animations |
| `XamlR.Server.Storage` | Storage abstraction for edited screens (`IXamlStore`), in-memory and file stores |
| `XamlR.Server.Storage.PostgreSQL`, `.MSSQL`, `.MySQL`, `.MongoDB`, `.S3` | One provider per database; install only the one you use |
| `XamlR.Server.Redis` | Session store in Redis |
| `XamlR.Designer` | Razor components for the admin UI: screen list, XAML editor with live validation, preview, editors for metadata, rules and data |
| `XamlR.Management.Client` | Typed client for the management API, used by the admin UI and CI scripts |
| `XamlR.Testing` | `ScreenTestHost` and `FakeResponder` for testing screens without a network |

## Samples

| Project | What it shows |
|---|---|
| `samples/XamlR.Sample.Server` | A screen file `Screens/Catalog.xaml` with `MapXamlRData` and `MapXamlRAction`, the theme in `Screens/_theme.xaml`, screen classes (login, cart, checkout, a clock over SignalR, a profile with an avatar upload, a wish list) and the admin UI at `/admin` |
| `samples/XamlR.Sample.Maui` | The MAUI app that shows those screens |
| `samples/XamlR.Sample.Controls` | A package of custom controls with `[XamlRControl]`, standing in for a third-party vendor |
| `samples/XamlR.Sample.Admin.Client` | The WebAssembly part of the admin UI, built from `XamlR.Designer` components |

Start the server, then the app:

```powershell
dotnet run --project samples/XamlR.Sample.Server
dotnet build samples/XamlR.Sample.Maui -t:Run -f net10.0-android
```

The server listens on `http://localhost:5080`, which the Android emulator reaches as `http://10.0.2.2:5080`. Sign in with any email and the password `demo`. The admin UI at `http://localhost:5080/admin` works only in the Development environment and takes its key from `appsettings.Development.json`.

## Building from source

You need the .NET 10 SDK and the MAUI workloads:

```powershell
dotnet workload install maui
dotnet build XamlR.slnx
dotnet test XamlR.slnx
```

Building the iOS app needs a Mac. The iOS and Mac Catalyst libraries build on Windows too.

The storage provider tests skip themselves (they log `SKIPPED` and pass) unless real databases are available. To run them locally, start the databases and set the `XAMLR_TEST_*` variables listed at the top of [tests/docker-compose.storage.yml](tests/docker-compose.storage.yml):

```powershell
docker compose -f tests/docker-compose.storage.yml up -d
```

Use `127.0.0.1` rather than `localhost` in the connection strings, because Docker Desktop on Windows may not answer on IPv6.

## Continuous integration and releases

Changes reach `main` through pull requests. One pipeline, [`ci.yml`](.github/workflows/ci.yml), checks them and publishes the packages:

- **Build and test** runs on Windows, the only runner that builds all MAUI targets without a Mac.
- **Storage providers** runs on Linux against real PostgreSQL, SQL Server, MySQL, MongoDB and an S3 mock. It fails if any database test skipped itself, so a broken service container cannot hide behind a green check.
- **Publish** runs only after a merge to `main`, and only if both jobs above passed. It packs every library under `src/`, pushes the packages and their symbols to nuget.org, and creates the tag `v<version>` with a GitHub release.

To release, bump `<Version>` in `Directory.Build.props` in your pull request. A version with a suffix such as `0.2.0-preview.1` becomes a prerelease. If the version was not bumped, the publish job sees that the release already exists and does nothing. Publishing uses nuget.org [trusted publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing): GitHub proves who it is and gets a short-lived key, so the repository stores no API key. A fork that publishes its own packages needs a trusted publishing policy and the repository variable `NUGET_USER`.

## Known limitations

- The sample app has been tried on Android (emulator, trimmed Release build). `XamlR.Client` also runs in an iOS app, but the sample itself has not been built for iOS yet. Mac Catalyst and Windows are compiled in CI and not tested by hand.
- Saving a screen in the admin UI publishes it immediately. There is no version history yet.
- With several server nodes, admin changes reach every node only after the cache lifetime expires, 5 seconds by default.
- The server remembers controls from the hello message (for the admin palette and for compiling screen files that use them) only when `o.LearnControlsFromClients = true`. It is off by default, because otherwise any client could add to the palette. The sample turns it on only in Development.

## Documentation

- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) covers the protocol and design decisions. The conventions behind the short setup are in §20.
- [docs/CONTROL-PACKS.md](docs/CONTROL-PACKS.md) explains custom and third-party components, with Syncfusion as the example.

## Contributing

Issues and pull requests are welcome. Before opening a pull request, run `dotnet build XamlR.slnx` and `dotnet test XamlR.slnx`; the build treats warnings as errors. Public types and members need XML doc comments, and client code must stay trimming-safe.

## License

[MIT](LICENSE)
