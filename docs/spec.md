# XamlR — original specification

Server-driven UI framework for .NET MAUI.

This is the specification XamlR was built from. `docs/ARCHITECTURE.md` refines it and is the
binding contract; section numbers such as §3.1 in ARCHITECTURE that are marked as spec references
point here.

## Development rules

- Implement the framework in stages. Do not start stage N+1 until the acceptance criteria of stage N are met.
- The public API in section 3 must not change; it may only be extended.
- Everything the client receives from the server is untrusted input. No executable code is sent by the server.
- The code must be compatible with trimming and NativeAOT on iOS.
- Each stage ends with a report: what is done, what is not, known limitations, and the commands that run the sample and the tests.
- When a requirement is ambiguous, choose the most conservative option and record it in the report instead of inventing new features.

## 0. Goal

A set of libraries that lets UI logic be written on the server (ASP.NET Core), while the client
(.NET MAUI) displays XAML sent by the server and executes actions. The model follows Razor
Components: registration through DI, `Add*`/`Use*`/`Map*` methods, render modes. Each library is
self-contained: one NuGet package, configured with one call chain.

Non-goals: executing code sent by the server; control tree patches (Blazor `RenderBatch`); UDP or
raw TCP; offline logic beyond declarative rules.

## 1. Platform and solution layout

- Target `net10.0` (client: `net10.0-android;net10.0-ios;net10.0-maccatalyst;net10.0-windows10.0.19041.0`).
  If MAUI 10 is not available, use `net9.0`.
- Nullable enabled, warnings as errors, central package management, `Directory.Build.props`.
- Compatible with trimming and NativeAOT on iOS: no `Reflection.Emit`, no unannotated reflection.

```text
src/
  XamlR.Protocol/        # shared DTOs and serialization (netstandard2.1 + net10.0)
  XamlR.Server/          # ASP.NET Core, references only Protocol
  XamlR.Client/          # MAUI class library, references only Protocol
  XamlR.Testing/         # screen test host without a network
samples/
  XamlR.Sample.Server/
  XamlR.Sample.Maui/
tests/
  XamlR.Protocol.Tests/  XamlR.Server.Tests/  XamlR.Client.Tests/
```

Server and Client do not reference each other, only Protocol. Protocol is packaged as a dependency
of both. Check that the `XamlR.*` package IDs are free on NuGet; if not, use a company prefix in
every project and namespace.

## 2. Render modes (like Razor render modes)

| Mode | Name | Transport | State |
|---|---|---|---|
| Static | `RenderMode.Static` | HTTP POST/GET, the response is a batch of messages | on the client (`Values`) |
| InteractiveServer | `RenderMode.InteractiveServer` | SignalR (WebSocket), messages at any time | on the server (session) |
| InteractiveClient | `RenderMode.InteractiveClient` | HTTP plus local declarative rules | on the client |

The mode is set on a screen with the `[RenderMode(...)]` attribute and/or in `ScreenMeta`.
Precedence: screen attribute > `ScreenMeta` > global default. Screen code does not depend on the mode.

## 3. Public API (mandatory contract)

### 3.1 Server

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddXamlR(o =>
    {
        o.DefaultRenderMode = RenderMode.Static;
        o.SessionTimeout = TimeSpan.FromMinutes(20);
    })
    .AddInteractiveServer()                 // SignalR transport (optional)
    .AddInteractiveClient()                 // rules and local.* (optional)
    .AddSessionStore<RedisSessionStore>();  // in-memory by default

builder.Services.AddScoped<ICartService, CartService>(); // regular DI

var app = builder.Build();

app.UseXamlR();                             // middleware: auth, versions, rate limit, capabilities
app.MapXamlR<Root>()                        // Root: IScreenRoot, the screen registry
    .AddStaticRenderMode()
    .AddInteractiveServerRenderMode()
    .AddInteractiveClientRenderMode();
```

Requirements:

- Screens are discovered by `MapXamlR<TRoot>()`, which scans the `TRoot` assembly for `Screen`
  subclasses (a source generator is preferred; reflection is acceptable on the server), or are added
  explicitly with `.AddScreen<T>()`.
- Screens, templates and handlers are created through DI: scoped per event, or singleton per session
  for stateful screens, chosen with the `[ScreenLifetime]` attribute.
- Endpoints: `POST /_xamlr/event`, `GET /_xamlr/screen/{**id}`, hub `/_xamlr/hub`. The prefix is configurable.

### 3.2 Client

```csharp
var builder = MauiApp.CreateBuilder();
builder
    .UseMauiApp<App>()
    .UseXamlR(o =>
    {
        o.BaseAddress = new Uri("https://bff.example.com");
        o.DefaultRenderMode = RenderMode.Static;
        o.AccessTokenProvider = sp => sp.GetRequiredService<IAuth>().GetTokenAsync();
    })
    .AddInteractiveServer()        // SignalR client (optional)
    .AddInteractiveClient()        // rule interpreter (optional)
    .AddDeviceActions()            // call, openUrl, camera, share, geo, clipboard
    .AddAction<MyCustomAction>()   // custom device.* / local.* actions
    .AddControl<MyCard>("card");   // custom control available in XAML
```

The UI is hosted by `XamlRView` / `XamlRPage` (based on `ContentPage`), which takes a `ScreenId`.
`Shell.RegisterXamlRRoute("cart", "cart")` is also acceptable.

### 3.3 Screen (server model)

```csharp
[RenderMode(RenderMode.InteractiveServer)]
[Screen("cart")]
public class CartScreen(ICartService cart) : Screen
{
    public override Task<ScreenView> RenderAsync(ScreenContext ctx) => ...;

    public override async Task OnEventAsync(UiEvent e, IUiResponder ui)
    {
        // ui.Update / ui.Navigate / ui.Back / ui.Device / ui.Show
    }
}
```

Source-generated event routing with `[OnAction("cart.setQty")]` on methods is also allowed;
desirable but not required for the MVP.

## 4. Protocol (`XamlR.Protocol`)

Polymorphic DTOs, System.Text.Json with source generation (`JsonSerializerContext`), discriminator
field `t`. MessagePack is optional for SignalR.

- Server messages: `ShowScreen`, `UpdateValues`, `Navigate`, `Back`, `DeviceCall`, `ReplaceNode`
  (stage 5), `Error`, `Resume` acknowledgement.
- Client messages: `ClientHello`, `ClientEvent`, `Resume`.

Required fields:

- `ClientHello`: `AppVersion`, `ProtocolVersion`, `SupportedActions[]`, `SupportedControls[]`, `Platform`, `Locale`.
- `ClientEvent`: `SessionId`, `ScreenId`, `Rev`, `Action`, `Parameter`, `Values`, `EventId` (idempotency).
- `UpdateValues` and `ShowScreen`: `Rev`.
- The response to an HTTP event is an array of `ServerMessage`.

Rules: the client ignores messages with a `Rev` lower than the current one; the server rejects events
with a stale `Rev` (except idempotent retries with the same `EventId`); an unknown message type does
not crash the client (it is logged and skipped).

## 5. Server details

- `IUiResponder` with `BufferedResponder` (HTTP) and `HubResponder` (SignalR). A screen sees only the interface.
- `ISessionStore` (in-memory, plus the `XamlR.Server.Redis` extension) and `ISessionState` for stateful screens.
- XAML templates: `IXamlTemplateEngine`. Built in: `.xaml` files with substitution (Scriban or similar)
  and a strongly typed builder. The result passes the `XamlSanitizer` (allow-list) before it is sent.
- `UseXamlR()` adds: event authentication (standard `ClaimsPrincipal`), XAML variant selection by
  `ClientHello` (`[MinAppVersion]`, `[RequiresActions]`), event rate limiting, logging and metrics
  (OpenTelemetry `ActivitySource` and `Meter` named `XamlR`).
- Hub: connection resume (`Resume(sessionId, lastRev)`), keep-alive, message size limits.

## 6. Client details

- `IUiTransport` (`HttpTransport`, `SignalRTransport`). An HTTP response goes into the same `Incoming`
  channel as a push from the socket; the host does not know the mode.
- `UiHost`: the `Incoming` loop, applying messages on the UI thread.
- `DynamicViewModel` with `ValueBag` (indexer plus `INotifyPropertyChanged` for `Item[key]` and
  `Item[]`) and `ActionBag` (commands by name). Bindings: `{Binding Values[key]}`, `{Binding Actions[name]}`.
- `ActionRouter` resolution order: registered `local.*`, `device.*`, `nav.*` handlers > an error for
  unknown actions with those prefixes > sending to the server. An unknown local action must never
  reach the server.
- `IActionHandler` for extensions. Built in: `nav.push/back/replace`,
  `device.call/openUrl/share/camera/clipboard/geo`, `local.set/toggle/inc`.
- XAML loading: `LoadFromXaml` with a `ContentView` root. Before loading, XAML passes the client-side
  `XamlSanitizer` (a second line of defense, independent of the server).
- InteractiveClient: an own expression interpreter (no Emit) with comparisons, arithmetic, `len()`,
  `and`/`or`/`not` and access to `Values.*`. Rules `visible:`, `enabled:`, `calc:`, `validate:`.
  Rules are a preview; the server always makes the final decision.
- Optimistic updates and debounce for steppers are configured with an attached property in XAML
  (`xr:Action.Debounce="300"`).
- Control registry (`AddControl`) for xmlns and trimming protection (`ILLink.Descriptors.xml` or
  `[DynamicDependency]`, wired automatically through `buildTransitive`).

## 7. Security (mandatory)

1. An allow-list of elements, attributes and xmlns in the `XamlSanitizer`, on the server and on the
   client. Forbidden: `x:Code`, `ObjectDataProvider`-like constructs, unknown xmlns, non-https `Source`.
2. No executable code from the server, only declarative rules.
3. `device.openUrl` only for https and/or an allow-list of domains; `nav.native` only for an
   allow-list of routes.
4. Every event is authorized on the server; client values are untrusted.
5. HTTPS/WSS only; the token comes from `AccessTokenProvider`; an optional certificate pinning hook.

## 8. Versioning and compatibility

`ProtocolVersion` follows semver. The server must support protocol version N-1. A screen may declare
`[RequiresActions("device.camera")]`; if the client does not support it, the server sends a fallback
variant of the screen or an `Error` with the code `unsupported`.

## 9. Testing (definition of done for every stage)

- Protocol unit tests: serialization round trips, unknown types.
- `XamlR.Testing`: `ScreenTestHost` runs a screen with a `FakeResponder`, without a network. Cart test
  examples in the samples.
- Integration tests: `WebApplicationFactory` plus a real SignalR client for Static and
  InteractiveServer, including reconnect and `Resume`.
- Client tests: `ActionRouter`, `ValueBag`, the expression interpreter, `XamlSanitizer` (a set of malicious XAML).
- MAUI Release builds for Android and iOS with trimming on and no IL warnings; a smoke run of the sample.
- Coverage of the core (Protocol, Router, Sanitizer, Interpreter) of at least 80%.

## 10. Stages and acceptance criteria

1. **MVP, Static mode.** Protocol, `AddXamlR`/`UseXamlR`/`MapXamlR`, `Screen`, `BufferedResponder`,
   client `UseXamlR`, `HttpTransport`, `UiHost`, `ActionRouter`, `ValueBag`/`ActionBag`,
   `XamlSanitizer`, `nav.*`, `device.call/openUrl`. Acceptance: the "Login → Cart → Checkout" sample
   works on Android and iOS.
2. **InteractiveServer.** `AddInteractiveServer()` on both sides, hub, `HubResponder`, `Rev`, `Resume`,
   server push. Acceptance: a server timer updates a value on screen in the sample; after the network
   drops, the UI recovers without losing state.
3. **InteractiveClient.** Rules, `local.*`, the interpreter. Acceptance: the cart recalculates the total
   without a request; checkout goes to the server.
4. `ClientHello`, screen versioning, `RequiresActions`, Redis store, OpenTelemetry, rate limiting.
5. **Optional.** `ReplaceNode`, a library of ready-made controls for `AddControl`, a source generator for `[OnAction]`.

## 11. Working rules

- Follow the stages strictly; do not start stage N+1 until the acceptance criteria of stage N are met.
- The public API from section 3 must not change without explicit agreement; it may only be extended.
- Every public entity has an XML doc comment. The repository has a README with a quick start for the
  server and the client (the code from section 3).
- Do not add dependencies without need. Allowed: `Microsoft.AspNetCore.SignalR.*`, `System.Text.Json`,
  MessagePack (optional), Scriban (templates), StackExchange.Redis (only in the `.Redis` package).
- Each stage ends with a report: what is done, what is not, known limitations, the commands that run
  the sample and the tests.

## Appendix: what to verify first

Stage 1 on a real iOS device in Release with trimming on. This is the riskiest technical point:
dynamic XAML and bindings rely on reflection, and it is better to find problems before the rest is written.
