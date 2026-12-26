# XamlR — architecture and contracts

This is the binding contract between the parts of XamlR. It refines the original specification in
[`docs/spec.md`](spec.md); section numbers like §3.1 that refer to the specification point there.
Public API from §3 must not change; it may only be extended.

## 1. Repository layout

| Path | What it is |
|---|---|
| `src/XamlR.Protocol/` | DTOs, `ProtocolSerializer`, `JsonValues`, `XamlSanitizer`, `RuleExpression` |
| `src/XamlR.Server/`, `src/XamlR.Server.Redis/`, `src/XamlR.Server.Storage*/`, `src/XamlR.Testing/` | The ASP.NET Core side, its session store, screen storage and test host |
| `src/XamlR.Client/`, `src/XamlR.Client.Generators/` | The .NET MAUI side; the generator (`AddXamlRControls`, §20) ships inside the client package |
| `src/XamlR.Management.Client/`, `src/XamlR.Designer/` | Management API client and the UI constructor (§9) |
| `samples/` | Server, app, admin UI and a stand-in "third-party" control pack (§8) |
| `tests/` | Tests of the protocol, server, client, designer and storage providers |

Rules:
- Server and Client never reference each other; both reference only Protocol.
- `TreatWarningsAsErrors` and nullable are on. Package versions live in `Directory.Packages.props`.
- Every public type and member under `src/` has an XML doc comment.
- Client code is trimming- and NativeAOT-safe (`IsAotCompatible=true` on net8+ TFMs). The server may use reflection.

## 2. Wire protocol

All payloads are JSON produced by `ProtocolSerializer` (source-generated `XamlRJsonContext`, camelCase,
string enums, discriminator `t`). Never serialize protocol types any other way.

Server messages (`t`): `show` ShowScreen, `update` UpdateValues, `navigate` Navigate, `back` Back,
`device` DeviceCall, `replace` ReplaceNode, `error` ErrorMessage, `resumeAck` ResumeAck, `helloAck` HelloAck,
`resources` ResourcePack, `ticket` SetTicket (since 1.1, §12.1).
Client messages (`t`): `hello` ClientHello, `event` ClientEvent, `resume` Resume.

`HelloAck` and `ClientHello.SupportedRenderModes` are extensions of §4 (allowed: extend only).

### 2.1 HTTP (Static and InteractiveClient)

Prefix default `/_xamlr` (configurable). Every request carries `XamlR-Protocol: 1.1.0` and, after hello,
`XamlR-Session: {sessionId}`; `XamlR-Ticket: {ticket}` when the server signed the user in (§12.1); `Authorization: Bearer {token}`
when `AccessTokenProvider` returns one. Header names carry no `X-` prefix (RFC 6648).

| Request | Body | Response (`application/json`) |
|---|---|---|
| `POST {prefix}/hello` | `ClientHello` as `ClientMessage` | `ServerMessage[]`: `[HelloAck]` |
| `GET {prefix}/screen/{**id}?p={parameter}` | — | `ServerMessage[]`, normally `[ShowScreen]` |
| `POST {prefix}/event` | `ClientEvent` as `ClientMessage` | `ServerMessage[]` |

HTTP status is 200 for every protocol-level outcome (errors travel as `ErrorMessage`). Non-200 is reserved for
transport failures: 400 unreadable body, 401 when auth middleware rejects, 413 too large, 429 rate limited
(body still contains `[ErrorMessage{code:"rate_limited"}]`).

Rate limits (`XamlROptions.RateLimit`, fixed window, default 1 s): every request under the prefix except the management API
draws from a per-remote-address budget (`RequestPermitLimitPerAddress`, default 1000, generous because CGNAT/office NAT put many devices behind one address) — the session header is client-chosen, so
per-session limits alone are bypassed by rotating it; events/data/uploads also from a per-session budget (`EventPermitLimit`);
hello from a per-address one (`HelloPermitLimit`). The hub applies the same: `Hello` and `Resume` per address, `Event` per address
and per session. Behind a proxy call `UseForwardedHeaders` first, and raise the per-address limit for clients sharing a NAT.
A distributed session store that detects a concurrent save from another node (`SessionConcurrencyException`, the Redis store
does) answers 200 `[ErrorMessage{code:"stale_rev"}]`, so the client reloads its screen.

### 2.2 SignalR (InteractiveServer)

Hub at `{prefix}/hub`. All arguments/returns are JSON strings from `ProtocolSerializer` (so SignalR's own
serializer settings never matter and the client stays AOT-safe).

| Direction | Method | Payload |
|---|---|---|
| client→server | `Task<string> Hello(string)` | `ClientHello` → returns `ServerMessage[]` (`[HelloAck]`) |
| client→server | `Task<string> Event(string)` | `ClientEvent` → returns `ServerMessage[]` |
| client→server | `Task<string> Resume(string)` | `Resume` → returns `[ResumeAck, ...current state...]` |
| server→client | `Receive(string)` | `ServerMessage[]` pushed at any time |

The client puts returned arrays and pushed arrays into the same `Incoming` channel as HTTP responses (§6).

### 2.3 Sessions, revisions, idempotency

- A session is created by `hello` (HTTP or hub). The id is an opaque random 128-bit base64url string. Session data
  (hello capabilities, current screen, revision counter, stateful screen state, recent event results) lives in
  `ISessionStore` with sliding expiry `SessionTimeout`.
- `Rev` is a per-session monotonically increasing counter. Every `ShowScreen`, `UpdateValues` and `ReplaceNode` gets
  the next value. The client ignores any message whose `Rev` is lower than the last applied `Rev`.
- Each `ShowScreen` sets the session's *screen base revision*. The server rejects (`ErrorMessage{code:"stale_rev"}`)
  an event whose `ScreenId` is not the session's current screen or whose `Rev` is lower than the screen base
  revision. Value pushes (`UpdateValues`) do not invalidate events, so a server timer does not break user input.
- Idempotency: the server keeps the response batch of the last 64 `EventId`s per session. A repeated `EventId`
  returns the cached batch without running the handler (this check happens before the stale-rev check).
- Unknown/expired session → `ErrorMessage{code:"session_expired", sessionId}`; the client says hello again and reloads its
  current screen, unless it has already moved to another session id (then the error is about the old one and ignored).
- A session belongs to its user (key `issuer|NameIdentifier`, else `sub`, else the name claim; an authenticated principal with none
  of them gets no session). It is never handed over: a request whose user does not own the session — another user, an anonymous
  caller on a user's session, or a user on an anonymous session (fixation) — gets `session_expired` and starts its own.
- Resume (hub): `Resume{sessionId,lastRev,screenId}`. If the session exists: bind the connection to it, reply
  `[ResumeAck{resumed:true, rev}, ShowScreen(current screen re-rendered from server state)]`. Otherwise
  `[ResumeAck{resumed:false}]` and the client starts over with hello. Server state survives reconnects; the
  client restores the UI from the fresh `ShowScreen`.

### 2.4 Render mode resolution

Screen attribute `[RenderMode]` > `ScreenMeta.RenderMode` > `XamlROptions.DefaultRenderMode`. Then capability
check: if the client did not announce the mode in `ClientHello.SupportedRenderModes` (or the mode was not enabled
with `.AddInteractive*RenderMode()` on the server), fall back to `Static` (conservative; logged).

Client behaviour per mode, decided only by `ShowScreen.RenderMode` (the host page does not know modes):
- `Static`: events via HTTP; values travel with each event.
- `InteractiveClient`: as Static, plus `Rules` are evaluated locally and `local.*` actions are enabled.
- `InteractiveServer`: after the `ShowScreen` arrives (it may arrive over HTTP), the client connects the hub
  (if not connected), calls `Resume(sessionId, rev, screenId)` to bind, and from then on sends events over the hub.
  The server pushes via `Receive` (timers etc.).

### 2.5 Versioning

`ProtocolVersion.IsSupported` accepts the same major and N-1. Mismatch → `ErrorMessage{code:"protocol_mismatch"}`.
Screens may declare `[MinAppVersion("1.2")]` and `[RequiresActions("device.camera")]`; when the client's
`ClientHello` does not satisfy them the server renders a fallback variant (`Screen.RenderFallbackAsync` /
a screen registered as the fallback) or returns `ErrorMessage{code:"unsupported"}`.

## 3. XAML dialect (server templates ⇄ client)

Root: `<ContentView xmlns="http://schemas.microsoft.com/dotnet/2021/maui" xmlns:x="http://schemas.microsoft.com/winfx/2009/xaml" xmlns:xr="http://schemas.xamlr.dev/xaml/2026" xmlns:c="http://schemas.xamlr.dev/xaml/2026/controls">`.
Only these four namespaces are allowed. The `BindingContext` of the root is the client's `DynamicViewModel`.

Allow-lists are in `XamlSanitizerOptions.CreateDefault()` (both sides use the same class). Rejected by construction:
DTD, processing instructions, `x:Code`, `x:Class`, `x:Static`, `x:Type`, `x:Reference`, `x:Arguments`,
`x:FactoryMethod`, `x:DataType`, `clr-namespace:` xmlns, event-handler attributes (`Clicked="..."`), `WebView`,
non-https `Source` (bare bundled file names like `logo.png` are allowed), bound `Source` values,
`ResourceDictionary Source="..."` (it would load another XAML file past the sanitizer).

Further value rules (both sides):
- `x:Name`/`x:Key` are identifiers (`[A-Za-z_][A-Za-z0-9_]*`, max 128); regexes anchor with `\z`, so a trailing
  newline (`x:Name="a&#10;"`) is rejected.
- `FontFamily` (attribute or `Setter`) uses only letters, digits, space, `-`, `_`, `.`, `#` (plus `{ } = ,` for
  `{StaticResource}`/`{OnPlatform}` markup): no URL, no binding.
- `TextType` is the literal `Text` or `Html`. With `Html` the platform HTML parser renders the text (iOS fetches `img`
  sources), so `Text` must be a literal (never a binding) whose tags are plain formatting tags without attributes
  (`b i u s em strong br p span div small big sub sup ul ol li h1–h6 …`); `img`, `a`, `link`, `iframe`, `src=`, `href=`
  are rejected. A `Setter` may not set `TextType` to `Html`, and in a document with an `Html` label every `Text`
  setter must pass the same literal check.
- **App resources are not the server's.** `{StaticResource}`/`{DynamicResource}` resolve against the host app's
  `Application.Resources` too, so server XAML can read any app resource. Values sent back to the server must not
  reference resources: `xr:Action.Parameter`, `xr:Action.OptimisticParameter` and every `*CommandParameter` (attribute or
  `Setter`) reject them. This does not stop a resource from being *displayed* (and its key is guessable), so **never keep
  secrets (API keys, tokens, user data) in `Application.Resources`**; use secure storage or DI services.

**Values.** `{Binding Values[key]}`. Keys must not contain `.` (MAUI's binding path parser splits on dots even inside
indexers — verified with MAUI 10.0.101; `FormatException`). Use letters, digits, `_`, `:` and `$`.
Two-way bindings (Entry.Text etc.) write back into the bag. Nested objects/arrays from JSON become value bags /
lists, so item templates bind with `{Binding [title]}`.

**Actions.** Two equivalent forms:
1. Preferred: attached properties on the element:
   `xr:Action.Name="cart.setQty"`, `xr:Action.Parameter="qty1"` (may be a binding),
   `xr:Action.Debounce="300"` (ms; coalesce repeated triggers, send only the last),
   `xr:Action.Optimistic="local.inc"` + `xr:Action.OptimisticParameter="qty1,1"` (run this local action
   immediately on every trigger, before the — possibly debounced — real action).
   Trigger per element: Button/ImageButton `Clicked`; SwipeItem `Invoked`; TapGestureRecognizer `Tapped`;
   Entry `Completed`; SearchBar `SearchButtonPressed`; Switch `Toggled`; CheckBox `CheckedChanged`;
   Stepper/Slider `ValueChanged`; Picker `SelectedIndexChanged`; DatePicker `DateSelected`; RadioButton
   `CheckedChanged` (only when checked); others: not supported (ignored with a log entry).
   A command trigger (button, tap, swipe) without a debounce that fires while its previous run is still on its way is a double
   tap and is ignored — one checkout, one page pushed. The exception is an action the screen lists as queueable
   (`xr:Meta.OfflineActions`, §23): every tap of it is taken at once, with its optimistic part, and reaches the server after the
   one before it (§31), so two taps on "+1" are two "+1".
2. Binding: `Command="{Binding Actions[cart:setQty]}" CommandParameter="qty1"`. Because of the dot limitation,
   `:` in an `Actions[...]` key is read as `.` (`Actions[nav:push]` ≡ `nav.push`). Action names never contain `:`.

**Shared elements.** `xr:Shared="dev_42"` (any element, may be a binding) marks an element that flies to its place on the next
screen when the screen changes (§29).

**Scroll effects.** `xr:Scroll.Source` + `xr:Scroll.Effect` (an element follows a scroller of the screen), `xr:Scroll.Snap` (a `ScrollView`
stops at points) — dialect 1.3, `xr:Scroll.Pull` (a `ScrollView` pulled down runs its `xr:Action`) — dialect 1.4; decorative (§33).

**Held.** `xr:Hold.Name` + `xr:Hold.Parameter` (any visual element: a finger that stays on it runs the action, and that touch is not
a tap) — dialect 1.5, decorative (§35).

**Custom controls.** `<c:card .../>` where `card` was registered with `.AddControl<MyCard>("card")`. The client
sanitizer allows only registered aliases, then rewrites them to a generated `clr-namespace` prefix before
`LoadFromXaml`. The server learns aliases from `ClientHello.SupportedControls`.

**Rules (InteractiveClient).** `ShowScreen.Rules` (`ScreenRule{kind,target,expression,message}`):
- `visible` / `enabled`: target is an `x:Name`; sets `IsVisible` / `IsEnabled`. The client finds the target by name in the
  screen (`ScreenState.FindByName`), so **only elements of the screen itself can be targets — never an element inside a
  `DataTemplate`, `ControlTemplate` or any other `*Template`** (`CollectionView.ItemTemplate`, `BindableLayout.ItemTemplate`, …):
  template content is created per item in a name scope of its own. Such a rule is skipped on the device with the log entry
  "rule target element '…' not found; the rule is skipped …", and `AuthoringXaml.Compile` / `XamlLinter` report it as the
  warning `rule/in-template` (logged at startup for `Screens/` files, shown by the designer and `admin/validate`). Inside a
  row, bind the property to a field of the item instead: `IsVisible="{Binding [flag]}"`, the field set by the server or by a
  `calc` rule (`map(Values.items, 'merge(item, obj(\'flag\', item.kind == \'a\'))')`).
- `calc`: target is a value key; the value is set to the expression result.
- `validate`: target is a value key; sets `{target}:error` to `message` when false, else `null`;
  `$valid` is true iff all validate rules pass.
Rules re-run after every value change (calc first, in declaration order, at most 8 passes until stable;
then validate; then visible/enabled). Expression errors are logged and leave the target unchanged.
Expression language: `RuleExpression` (comparisons, arithmetic, `len()`, `and`/`or`/`not`, `Values.key`,
`Values['key']`). Rules are a preview; the server re-validates everything on events.

**Local actions** (enabled only for InteractiveClient screens, never sent to the server):
`local.set` param `key=expression`, or several separated by `;` (outside quotes and parentheses: `open=false; id=newid()`) — set in
order, each sees the ones before; all are parsed first, so a mistake in one sets none; `local.toggle` param `key`; `local.inc` param
`key` or `key,delta`.

## 4. Action routing (client)

Order (§6): registered handlers for `local.*`, `device.*`, `nav.*` (built-in and `AddAction<T>()`) → if the
name has one of these prefixes but no handler: log an error, do **not** send → otherwise send to the server as a
`ClientEvent`. A `DeviceCall` from the server goes through the same handlers (and their allow-lists).
- **No device access without the user.** A server `DeviceCall` (origin `Server`) for `device.*` (built-in or custom) or
  `nav.native` is refused unless the action is listed in `XamlRClientOptions.AllowedServerInitiatedActions` (default
  empty). Otherwise a malicious or intercepted server could open URLs, dial, read the location, overwrite the clipboard
  or open a file picker by itself. The same actions triggered by the user on a screen (`xr:Action`, commands,
  optimistic actions) or by the app's code (`UiHost.InvokeActionAsync`, default origin `User`) are unaffected.
  `local.*`, `data.*` and `nav.push/replace/back/root` from the server stay allowed (the server can do that anyway).
- `device.openUrl`: https only, no user info; host must match `AllowedUrlHosts` (`*.example.com` also matches
  sub-domains). When the list is empty only the host of `BaseAddress` is allowed, unless `AllowAnyUrlHost = true`
  (the old "any host" behaviour). Add store hosts if the update page should open `UpdateUrl`.
- `device.call`: digits, spaces, `+ - ( )`; `*` and `#` (USSD/MMI codes such as `*#06#`) only with
  `AllowPhoneServiceCodes = true`.
- `nav.native`: only routes in `AllowedNativeRoutes`.

## 5. Sample application contract

Server screens (`samples/XamlR.Sample.Server`) used by the MAUI sample and integration tests:

| Screen id | Mode | Purpose |
|---|---|---|
| `login` | Static | Entries `email`, `password` (two-way), button `auth.login`. Any non-empty email with password `demo` succeeds → `Navigate(cart, mode Root)`; otherwise sets `error`. |
| `cart` | InteractiveClient | Items flattened into values `name{i}`, `price{i}`, `qty{i}` (i = 1..3); +/- buttons use `xr:Action.Optimistic="local.inc"` + debounced `cart.setQty` (param `qty{i}`); `calc` rule for `total`; `enabled` rule on `checkoutButton` (`Values.total > 0`); button `cart.checkout` → server validates quantities and recomputes total → `Navigate(checkout)`. Link to `clock` via `nav.push`. |
| `checkout` | Static | Shows the server-computed total and an order number; `order.pay` → confirmation values; `device.openUrl` to an https receipt; `nav.back`. |
| `clock` | InteractiveServer | Server timer pushes `now` (HH:mm:ss) every second via `UpdateValues`; `clock.inc` increments a server-side counter `count`; state survives reconnect + `Resume`. |

Sample server listens on `http://0.0.0.0:5080` and `https://0.0.0.0:5081`. The Android emulator reaches it at
`http://10.0.2.2:5080`; plain HTTP is possible only when `RequireHttps` is switched off (sample: DEBUG / Development only).

**`RequireHttps` (both sides, default `true`, set in the DI registration).**
- Client: `UseXamlR(o => o.RequireHttps = true)`. When true, `BaseAddress` must be `https` (checked at
  startup, `InvalidOperationException` otherwise), the hub uses `wss`, and absolute URLs the client fetches
  (template endpoint, images) must be https. When false, a warning is logged once at startup.
- Server: `AddXamlR(o => o.RequireHttps = true)`. When true, every XamlR endpoint (hello/screen/event/
  template/hub/management) rejects non-HTTPS requests (`Request.IsHttps`, so put `UseForwardedHeaders` first behind
  a TLS-terminating proxy) with 400 `[ErrorMessage{code:"bad_request", message:"HTTPS required"}]` (hub: negotiate
  refused). No redirect: API clients must not silently follow http→https. `UseHsts`/`UseHttpsRedirection` stay the
  host app's choice. When false, a warning is logged at startup.
- This replaces the earlier `AllowInsecureTransport` name; there is no second flag.

## 6. Versioning and startup compatibility (extension)

Four independent version axes, all checked at startup in the hello exchange:

| Axis | Where declared | Rule |
|---|---|---|
| Protocol | `ClientHello.ProtocolVersion` / `HelloAck.ProtocolVersion` | Same major or N-1 (`ProtocolVersion.IsSupported`), else `ErrorMessage{protocol_mismatch}`. |
| App version | `ClientHello.AppVersion` | Server options `Compatibility.MinAppVersion` / `LatestAppVersion` / `UpdateUrl` (optionally per platform). Below min → `HelloAck.Compatibility = UpdateRequired` and every screen/event request is answered with `ErrorMessage{update_required}`; below latest → `UpdateRecommended`. |
| XAML dialect | `ClientHello.DialectVersion` (`XamlDialect.Version`: "1.2" — 1.1 added `xr:Animate.*`, 1.2 `xr:Shared`) | The server never sends XAML needing a newer dialect (`XamlDialect.Satisfies`): it picks another template variant or answers `unsupported`. A screen needs `XamlDialect.DefaultRequired` ("1.1") unless it declares `xr:Meta.Dialect`; decorative attributes of newer dialects (`xr:Shared`) are removed from what an older client receives (`XamlDialect.ForClient`, §29). `HelloAck.DialectVersion` is the dialect used for the session. |
| Capabilities | `SupportedActions`, `SupportedControls`, `SupportedRenderModes`, `Platform`, `MauiVersion` | `[RequiresActions]`, `[MinAppVersion]`, template `RequiresControls`/`Platforms`; fallback variant or `unsupported`; render mode falls back to Static. |

Client behaviour: `UpdateRequired` → the host shows a blocking, non-server-driven update page (built into the client,
text from `HelloAck.Message`, button opens `UpdateUrl` through the `device.openUrl` rules) and loads no screens;
`UpdateRecommended` → raises a `XamlRClient.UpdateAvailable` event (the app decides; the sample shows a dismissible banner).

Template variants (§9) and code screens use the same selection: `TemplateVariantSelector.Select` picks, among
published variants, the one with the highest `MinAppVersion` that the client satisfies (then platform-specific,
then newest). So old apps keep receiving the old variant while new apps get new XAML.

## 7. Resource packs: preset MAUI parts (extension)

`ResourcePack{version, xaml}` server message (`t: "resources"`), XAML root `ResourceDictionary`, validated with
`XamlSanitizerOptions.CreateForResources()` (default allow-lists + `ControlTemplate`/`ContentPresenter`).
Contains styles (implicit and keyed), colors, `DataTemplate`s / `ControlTemplate`s shared by screens
(`{StaticResource CardStyle}`).
- **Packs must not change the host app's own pages.** The pack is merged into `Application.Current.Resources`, so its
  implicit styles (no `x:Key`, including `Class` styles) also apply to the app's native pages. They may restyle
  (colors, fonts, sizes, spacing, opacity…) but must not set properties that change what a control shows, accepts or
  does: `XamlSanitizerOptions.ForbiddenStyleSetterProperties` (filled by `CreateForResources()` from
  `DefaultForbiddenPackStyleSetters`: `IsPassword`, `IsVisible`, `Text`, `IsEnabled`, `InputTransparent`, `IsReadOnly`,
  `TextType`, `Placeholder`, `Content`, `ControlTemplate`, `ItemsSource`, `ItemTemplate`, `Source`, `ImageSource` and
  every `*Command`/`*CommandParameter`). The check covers setters inside the style's triggers and every keyed style
  of the pack that an implicit style names in `BasedOn` (transitively); `BasedOn` of an implicit pack style must be a
  plain `{StaticResource Key}`/`{DynamicResource Key}`. Keyed styles that no implicit style builds on may set anything:
  they only apply where a screen references them. (Keys are identifiers, so a key cannot pose as an implicit style's
  type-name key.) Screens' own `Resources` are not restricted; they only reach the screen's subtree.
- **Value resources.** A pack (and a screen's own `Resources`) may hold keyed values next to styles and colors:
  `<x:String x:Key="Look.Night">bg:#0A0B09;text:#F3F6EA</x:String>`, also `x:Double`, `x:Int32` and `x:Boolean`. A screen
  refers to one with `{StaticResource Key}`, so a value shared by many screens (a palette string a custom control
  takes, a radius, a column count) lives in one place. The sanitizer accepts them only directly inside a
  `ResourceDictionary` or a `*.Resources` property element, with `x:Key` (an identifier) as the only attribute and
  literal text as the only content (rule `value-resource`; numbers and booleans must parse; the text is at most
  `XamlSanitizerOptions.MaxValueResourceLength` characters, default 4096). XAML does not evaluate markup extensions in
  element content, so the text is data. Every other element of the `x:` namespace (`x:Array`, `x:Static`, `x:Type`…)
  stays refused, and URL attributes still take literals only, so a value resource cannot carry a URL into them.
- Hello: the client sends `ClientHello.ResourcePackVersion` (from its cache); the server's hello response is
  `[HelloAck, ResourcePack]` when its pack version differs, `[HelloAck]` otherwise.
- The server may push a new pack over the hub at any time; HTTP clients get it on their next hello.
- Client: sanitize → `LoadFromXaml` into a `ResourceDictionary` → replace the previous XamlR dictionary in
  `Application.Current.Resources.MergedDictionaries` (on the UI thread, before the next screen loads) → persist
  version + XAML in the app cache (`FileSystem.AppDataDirectory`) so the next cold start applies it immediately and
  works offline. A pack that fails sanitization/loading is ignored (the previous one stays) and logged.
- **A screen ahead of its pack.** MAUI resolves `{StaticResource Key}` inside a `DataTemplate` only when the template is
  realized, during layout, where no caller can catch the failure. So before loading a screen the client checks every
  `{StaticResource Key}` of it against the keys the screen defines itself and the application's resources
  (`XamlLoader.MissingResources`); a key nothing defines fails the load like any other invalid markup (the problem view with
  retry) instead of the app.
- Server: `AddXamlR(...).AddResourcePack("Resources/theme.xaml")` (file; version = content hash) or set at
  runtime through the management API (§9). The designer lists the pack's `x:Key`s for `StaticResource` pickers.

## 8. Custom and third-party controls (extension)

Problem: vendor controls (Syncfusion, Telerik, DevExpress, in-house controls) need their own attribute names and
nested property elements, e.g. `SfDataGrid.Columns` with `DataGridTextColumn MappingName="..."`.

- Data model (Protocol): `XamlControlDescriptor{alias, attributes, propertyElements, urlAttributes,
  inheritCommonAttributes, category, description}` grouped into a versioned `ControlManifest{name, version, controls}`
  (JSON via `XamlRJsonContext`). `XamlSanitizerOptions.AddControl/AddManifest` enable them; the sanitizer then
  allows `<c:alias ...>` with common + descriptor attributes and `<c:alias.Prop>` property elements listed in the
  descriptor. Children of property elements must themselves be allowed (register column types as their own
  aliases, e.g. `datagrid-text-column`).
- Client: `AddControl<T>("alias", d => d.Attributes(...).PropertyElements(...))` and
  `AddControlPack(IControlPack)` / `AddControlPack<TPack>()`, where a pack registers many controls *and* performs the
  vendor setup on the `MauiAppBuilder` (e.g. `builder.ConfigureSyncfusionCore()`). Types are preserved for trimming
  through `[DynamicallyAccessedMembers]` on the generic parameter. `registry.ExportManifest(name, version)` writes the
  pack as JSON for the server and the designer. Aliases are rewritten to clr-namespace prefixes after sanitization (§3).
- Server: `AddXamlR(...).AddControlManifest("Controls/vendor.controls.json")` (or an instance). The server
  sanitizes outgoing XAML with the manifests of the controls the client announced in `SupportedControls`; templates
  that use a control the client lacks are not served to it (variant selection / `unsupported`). Since §20 the manifest is
  optional: apps send the descriptors in hello (`ClientHello.Controls`) and controls carry `[XamlRControl]`.
- XamlR itself never references vendor packages. `samples/XamlR.Sample.Controls` is a stand-in vendor
  library (real MAUI controls marked with `[XamlRControl]`, e.g. `RatingView` and a simple `DataTable` with `Columns`)
  plus its pack class, demonstrating the pattern a Syncfusion pack uses (`docs/CONTROL-PACKS.md` shows
  the Syncfusion example).

## 9. Template store, management API and the designer (SUPERSEDED by §11–§15 — kept for history; `TemplateDocument`, `TemplateVariantSelector`, `ITemplateStore` and the `admin/templates` API are removed)

Goal: build screens visually in a web UI constructor, validate them with exactly the rules the client enforces,
and publish them to the server without redeploying, with app-version targeting.

- Protocol: `TemplateDocument` (screenId, server-assigned version, status Draft/Published/Archived, xaml, rules,
  defaultValues, title, renderMode, min/maxAppVersion, dialectVersion, requiresActions, requiresControls,
  platforms, comment, updatedAt/By), `TemplateSummary`, `ValidationReport`/`XamlDiagnostic`, `DesignerManifest`,
  `XamlLinter` (sanitizer + XamlR lint: dotted binding keys, `xr:Action.*` values, duplicate `x:Name`, rule
  expressions and targets, version constraints, undeclared `RequiresControls`), `TemplateVariantSelector`.
- Server: `ITemplateStore` (InMemory + file-system JSON store) holding all versions; `IXamlTemplateEngine` resolves
  a template name first from published store variants (via `TemplateVariantSelector` for the current client), then
  from files. A screen id that has published store templates but no code screen is served as a *template-only*
  screen (XAML + `DefaultValues` + rules; events go to `[OnAction]` handlers registered elsewhere or are answered
  `not_found`). `MapXamlRManagement()` maps the endpoints in `XamlRConstants.Management` and always requires an
  authorization policy (never mapped implicitly). Validation with `XamlLinter` before save and publish → HTTP 422 with
  the report on errors. The manifest is built from the server's sanitizer options, control manifests, registered
  screens, `[OnAction]` names and resource pack keys. The sample uses an API-key policy in Development only.
- `XamlR.Management.Client`: `XamlRManagementClient(HttpClient)` with typed methods for every endpoint.
- `XamlR.Designer` (Razor Class Library, interactive server components, no JS frameworks):
  `AddXamlRDesigner(o => o.ServerUrl/ApiKey)` + `MapXamlRDesigner("/designer")`. Pages: template list; editor
  with palette (MAUI elements + control packs from the manifest), element tree with add/move/delete, property grid
  (attributes allowed for the selected element, binding helpers `Values[...]`/`xr:Action.*` with known actions), raw
  XAML editor kept in sync, live diagnostics from `XamlLinter` against the server manifest, rules editor,
  version-constraint editor, approximate HTML preview, a "which variant would app X.Y on platform P get" check,
  save draft / publish / archive, resource pack editor.
- `samples/XamlR.Sample.Designer`: hosts the designer pointing at the sample server (`http://localhost:5080`).

## 10. Template caching: hashes, ETags, client cache (extension)

Screen = static *template* (XAML + rules) + dynamic *values*. Only templates are cached; values are always fresh.

- **Content hash.** `Caching.TemplateHash.Compute(xaml, rules)` → `sha256-<base64url>`; identical on both sides.
  Resource pack versions use `TemplateHash.ComputeContent(xaml)`.
- **Announce.** `ClientHello.CachedTemplateHashes` lists up to 256 hashes from the client's persistent cache (most
  recently used first). The server keeps per session `KnownTemplateHashes` = announced ∪ every hash it has sent in
  full during the session (bounded, e.g. 512, LRU).
- **Send.** Every `ShowScreen`/`ReplaceNode` carries `XamlHash`. If the hash is known for the session, `Xaml` is
  empty and `Rules` empty (skips both the bytes and the server-side sanitizer cost — the server caches sanitized
  output per hash too). Works identically over HTTP and the hub.
- **Client apply.** `Xaml` present → verify `TemplateHash.Compute(xaml, rules) == XamlHash` (mismatch → treat as
  invalid markup, never cache), sanitize, show, store in cache. `Xaml` empty → take from cache by hash. Cache miss →
  `GET {prefix}/template/{hash}` (immutable, `ETag`, `Cache-Control: private, max-age=31536000, immutable` — it requires a valid
  session, so shared caches/CDNs must not store it; 304 on `If-None-Match`; the server keeps the last `TemplateCacheSize`
  templates, least recently used evicted first), verify with `TemplateHash.Verify`, then apply; if that fails, re-request the screen
  with header `XamlR-Template-Cache: miss` (server sends full XAML and forgets that hash for the session).
- **Client cache** (`ITemplateCache`): memory LRU over a persistent store under `FileSystem.AppDataDirectory/
  xamlr/templates/{hash}.json` (file name = validated hash only), bounded by count and bytes (defaults 200
  entries / 8 MB), atomic writes, corrupted entries deleted. The cache namespace is keyed by app version + dialect +
  registered-controls fingerprint and is cleared when any of them changes (sanitizer results could differ). Entries
  store the *sanitized* XAML, and a cache hit is **sanitized again** before loading (`XamlLoader.LoadCached`): app
  data is not a trust boundary (rooted devices, backup restore), so a planted or edited entry must not reach
  `LoadFromXaml` unchecked. A rejected entry is removed and the template is fetched as on a miss.
  Resource packs are cached the same way (§7) and are always sanitized when applied, cached or not.
- **HTTP.** `GET screen` and `POST event` responses are `Cache-Control: no store` (they contain values). Management
  GETs (`admin/manifest`, `admin/templates/...`, `admin/resources`) return `ETag` and honour `If-None-Match` → 304 so
  the designer polls cheaply. Response compression for XamlR JSON is an opt-in server option (default off because
  of BREACH-style risks when secrets and attacker-controlled text share a compressed HTTPS response).

## 11. Storage: screens as plain XAML (replaces §9)

User decisions: store **only XAML**, metadata in the root element; **save = live immediately, no history**;
storage provider is pluggable per database, one package each.

**Authoring format** (`Protocol/Authoring/AuthoringXaml.cs`, verified by a smoke test): the stored XAML is a normal screen
whose root `ContentView` carries `xr:Meta.*` attributes (`Title`, `Description`, `Version`, `RenderMode`,
`MinAppVersion`, `MaxAppVersion`, `Platforms`, `RequiresActions`, `RequiresControls`, `Dialect`) and may contain, as direct
children of the root, `<xr:Rules>` (`xr:Calc` / `xr:Validate` / `xr:Visible` / `xr:Enabled` with `Target`, `Expression`,
`Message`), `<xr:Values>` (`xr:Value Key Value Type`) and `<xr:Data>` (§13). Any element of the screen may carry `xr:Rule.Visible` /
`xr:Rule.Enabled` (an `x:Name` is generated when missing) — except elements inside a `DataTemplate`/`ControlTemplate`/`*Template`
(list rows), which rules never reach (§3); there, and for an `<xr:Visible>`/`<xr:Enabled>` whose `Target` is named only inside a
template, the compiler reports the warning `rule/in-template` (the screen is still served; bind to an item field instead). `AuthoringXaml.Compile` turns it into the wire format
(`Xaml` without authoring constructs, sanitized; `Rules`; `Values`; `DataSources`; `Meta`) — **clients never see authoring
constructs and do not change**. `XamlLinter.ValidateAuthoring` = compile + lint (used by the server and the designer).
`AuthoringXaml.WithVersion` sets `xr:Meta.Version` (the server does it on save: previous + 1, 1 for new).
Screen ids: `ScreenIds.FromName("MachineInfoPage") == "machine-info"`, `ScreenIds.IsValid` (lower-case kebab segments,
`/` allowed). The resource pack is stored under the reserved key `ScreenIds.ResourcePackKey` (`_resources`).

**Storage abstraction** (`src/XamlR.Server.Storage`, no database dependencies): `IXamlStore` with
`GetAsync(key)`, `ListAsync()`, `SaveAsync(key, xaml, expectedETag, updatedBy)`, `DeleteAsync(key, expectedETag)`;
`XamlRecord(Key, Xaml, ETag, UpdatedAt, UpdatedBy)`; ETag = `XamlStoreKeys.ComputeETag(xaml)` (content hash);
`expectedETag`: `null` unconditional, `""` create-only, otherwise must match → `XamlStoreConflictException` (HTTP 409).
Built in: `InMemoryXamlStore` (default), `FileSystemXamlStore`. `IXamlRServerBuilder { IServiceCollection Services }`
is implemented by the server builder so providers add fluent extensions without referencing the server package:
`AddXamlStore<TBuilder, TStore>()`, `AddXamlStore(factory)`, `AddFileSystemStorage(dir)`.
The exact behaviour is the contract test base `tests/XamlR.Server.Storage.Tests/XamlStoreContractTests.cs`
(10 tests; every provider derives from it and must pass all of them against a real database).

**Providers** (one package each, referencing only `XamlR.Server.Storage` + its driver; plain ADO.NET, no EF Core):
| Package | Extension | Notes |
|---|---|---|
| `XamlR.Server.Storage.PostgreSQL` (Npgsql) | `.AddPostgreSqlStorage(cs, o => …)` | table `xamlr_xaml(key varchar(256) pk, xaml text, etag varchar(64), updated_at timestamptz, updated_by varchar(256))` |
| `XamlR.Server.Storage.MSSQL` (Microsoft.Data.SqlClient) | `.AddSqlServerStorage(cs, o => …)` | `nvarchar(max)` body, `datetimeoffset` |
| `XamlR.Server.Storage.MySQL` (MySqlConnector) | `.AddMySqlStorage(cs, o => …)` | `longtext` utf8mb4, `datetime(6)` UTC |
| `XamlR.Server.Storage.MongoDB` (MongoDB.Driver) | `.AddMongoDbStorage(cs, database, o => …)` | one document per key, `_id = key`, conditional replace on `etag` |
| `XamlR.Server.Storage.S3` (AWSSDK.S3) | `.AddS3Storage(o => { BucketName; Prefix; … })` | object per key `{prefix}{key}.xaml`, metadata `updated-by`; conditional writes via `If-Match` / `If-None-Match: *` (S3 conditional PUT); S3-compatible endpoints (MinIO, Yandex) through `ServiceUrl` |
Shared options: table/collection name or prefix, schema, `AutoCreate` (create table/index/bucket if missing, default true).
A shared ADO.NET base (`DbXamlStore` in `XamlR.Server.Storage/Relational/`, `System.Data.Common` only) does the
SQL work; providers supply dialect SQL. Tests: `tests/XamlR.Server.Storage.Sql.Tests`, `...NoSql.Tests`; databases from
`tests/docker-compose.storage.yml`; connection strings from `XAMLR_TEST_POSTGRES`, `_MSSQL`, `_MYSQL`, `_MONGO`, `_S3`.

**Server use of the store**: a cached view over `IXamlStore` (memory cache with short TTL, default 5 s, invalidated
locally on save/delete) feeds rendering: a screen id with a stored record and no code screen is a *stored screen*
(compiled XAML + values + rules + data sources); a code screen may render a stored record by id through
`IXamlTemplateEngine` (store first, then files/embedded). `xr:Meta.MinAppVersion/MaxAppVersion/Platforms/Requires*/Dialect`
gate serving; when the client does not satisfy them the server falls back to the file/embedded template of the same
name, else `ErrorMessage{unsupported}`. The resource pack is read from and saved to the store (`_resources`), so it
survives restarts. Compiled results are cached per ETag; the wire hash (§10) is computed from the compiled XAML + rules.

**Management API v2** (`XamlRConstants.Management`, always behind an authorization policy):
`GET admin/manifest` → `DesignerManifest` (+ `DataSources`, `RootScreen`); `GET admin/screens` → `ScreenSummary[]`;
`GET/PUT/DELETE admin/screens/{**id}` (`ScreenRecord`, `SaveScreenRequest{xaml, expectedETag}` or `If-Match`;
201 created / 200 replaced / 422 `ValidationReport` / 409 conflict with the current `ScreenRecord` / 404; replacing or deleting
an existing record with neither `expectedETag` nor `If-Match` is **428** — `*` overwrites any version on purpose, creation needs
no condition; the same applies to `PUT admin/resources`);
`POST admin/validate` (`ValidateScreenRequest`) → `ValidationReport` (with `Meta`, `Rules`, `DataSources`);
`GET/PUT admin/resources`. ETag/304 on GETs as before. The server validates with `XamlLinter.ValidateAuthoring` using the
same sanitizer options it serves with, sets `xr:Meta.Version`, saves with the user name from `ClaimsPrincipal`.

## 12. Authorization and customizable responses

- **Authentication** is the host's ASP.NET Core authentication (cookies, JWT bearer, …); XamlR reads `ClaimsPrincipal`
  from `HttpContext`/the hub. The client sends `Authorization: Bearer` from `AccessTokenProvider` (HTTP and hub).
- **Authorization**: `[Authorize]`, `[Authorize(Policy = "...")]`, `[Authorize(Roles = "...")]` and `[AllowAnonymous]` on screen
  classes, `[OnAction]` methods and data sources (§13) are evaluated with the standard `IAuthorizationService`;
  `MapXamlR<TRoot>().RequireAuthorization(...)` applies to all XamlR endpoints; `o.RequireAuthenticatedUser` stays.
  XAML screens (store records and `Screens/` files) carry no attributes: they get a default policy through `o.StoredScreenPolicy`
  (**null = anyone with a session may open them**) and per-id overrides `o.ScreenPolicies["admin/*"] = "Admin"`.
  Pattern rules (`ScreenPolicyMatcher`): `*` matches any characters including `/`; `admin/*` also matches `admin` itself, while
  `admin*` is a plain prefix and also matches `administrator`; the winner is an exact id, then the most literal characters, then
  the longer pattern, then ordinal order (deterministic). A `ScreenPolicies` match is required for code screens too, **even
  `[AllowAnonymous]` ones** (the attribute only drops the class's own `[Authorize]`). `UseXamlR` fails fast when a policy name in
  `ScreenPolicies`/`StoredScreenPolicy` is not registered, and `MapXamlR` logs a warning for screens whose first id segment is
  `admin`, `internal`, `private`, `debug`, `manage` or `management` but that anyone can open (code screens and files; stored
  records are not listed). `RequireAuthenticatedUser` does not apply to `admin/…` (the management API always has its own policy,
  possibly with a non-default scheme).
- **Wire format never changes**: every response body is `ServerMessage[]`. Status codes: 200 protocol outcomes;
  **401** not authenticated → `[ErrorMessage{unauthorized}]`; **403** authenticated but denied → `[ErrorMessage{forbidden}]`;
  400/413/429 as before. Over the hub the same messages are returned (no status codes).
- **Customizable responses** (`o.Responses`): `OnUnauthorized`, `OnForbidden`, `OnNotFound`, `OnError`, `OnUpdateRequired`
  — each a `Func<XamlRResponseContext, ValueTask<IReadOnlyList<ServerMessage>?>>` (`null` = default). Example: on 401
  return `[ErrorMessage{unauthorized}, Navigate("login", Root)]`. Context: `HttpContext`, user, screen id, event, services.
- **The app's own `IAuthorizationMiddlewareResultHandler` keeps working.** XamlR registers a *decorator*: it answers
  endpoint-authorization failures on XamlR protocol paths (hello/screen/event/data/template/upload) with 401/403 +
  `[ErrorMessage]` and passes everything else (successes, other endpoints, the hub, the management API) to the handler
  the app registered before `AddXamlR()` (or ASP.NET Core's default). A handler registered *after* `AddXamlR()`
  replaces the decorator (DI takes the last registration); `UseXamlR()` then logs a warning. Tests:
  `AuthorizationHandlerDecorationTests`.
- **App-specific data** to the client: `ui.Device("app.something", jsonText)` → a client handler from `AddAction<T>()`.
- **Client 401 handling**: on 401 (HTTP or `unauthorized` error) a client with an `AccessTokenProvider` calls it once more (the
  app refreshes the token there) and repeats the request once; then it raises `XamlRClient.Unauthorized` (args: screen id, server
  message). Messages in the same batch are applied (a `Navigate` to the login screen); without one, a screen being loaded shows
  "Sign in required". 403/`forbidden` raises `XamlRClient.Forbidden` without retry. `o.LoginScreen` makes the server add
  `Navigate(login, Replace)` to every `unauthorized` answer (unless `OnUnauthorized` replaced it).

### 12.1 XamlR Ticket (sign-in from screens)

The protocol's cookie: an ASP.NET Core authentication scheme (`AddAuthentication().AddXamlRTicket(o => …)`, handler
`XamlRTicketHandler : SignInAuthenticationHandler`), so `[Authorize]`, policies, roles and `HttpContext.User` work unchanged.
- **Sign-in**: `ui.SignIn(principal)` / `ui.SignIn(userId, name, roles)` / `HttpContext.SignInAsync(XamlRTicketDefaults.AuthenticationScheme, …)`
  inside an event or render. After the handler returns the engine moves the session to a new id bound to the user (state kept, the
  idempotency cache dropped, the old id deleted) and puts `SetTicket{ticket, expiresAt, sessionId}` first in the response.
  `ui.SignOut()` does the same with an anonymous session (state cleared) and `SetTicket{ticket:null, sessionId}`.
- **Ticket**: `AuthenticationTicket` protected by DataProtection (purpose `XamlR.Ticket`/scheme/`v1`), `IssuedUtc`/`ExpiresUtc`
  (`ExpireTimeSpan`, default 14 days, or an explicit `ExpiresUtc` at sign-in). Sliding expiration renews a ticket used after half
  its lifetime with its properties and the lifetime it was issued with (a one-hour sign-in stays one hour; `AllowRefresh = false`
  is never renewed) (`SetTicket` without
  `sessionId` in that response; over the hub, once per connection, in the first answer after the connection's ticket passed half
  its lifetime); `Events.OnValidatePrincipal` can reject or replace the principal. A forged, expired or rejected
  ticket makes the request anonymous and the response carries `SetTicket{ticket:null}` (forget it; over the hub in its first
  answer). Sign-in/out works only in screen rendering and events: a data source, upload handler or push that calls it throws.
- **Transport**: header `XamlR-Ticket` on every HTTP request and the hub connection. `UseXamlR` authenticates it on XamlR paths even
  when another scheme is the default. The hub uses `CloseOnAuthenticationExpiration`; on a sign-in/out the client reconnects the hub
  with the new ticket and `Resume`s the new session id.
- **Return**: an `unauthorized` screen/event remembers the requested screen in the session; `ui.ReturnToRequested(fallback)` navigates
  there (Replace) after the sign-in.
- **Client**: `ITicketStore` (default `SecureTicketStore`: MAUI SecureStorage, one entry per server authority; replaceable in DI),
  `XamlRTicketHolder`, `UiHost.SignInChanged` / `UiHost.IsSignedIn` (`IsSignedInAsync()` at app start reads the stored ticket
  first). The ticket is sent only to `BaseAddress` endpoints. Sessions stored by earlier versions with a bare user id are accepted
  once for the same user and upgraded to the `issuer|id` key.

## 13. Data sources: filling screens with backend data

Data always flows through the server (the application hosting XamlR); the client never calls other backends directly.
- Server: `AddXamlR(...).AddDataSource<TSource>("videos.list", d => d.Description(...).Parameters("page","size").Sample(json))`
  where `TSource : IScreenDataSource` (`Task<object?> LoadAsync(DataSourceContext ctx)`; DI-scoped; `ctx.User`,
  `ctx.Parameters`, `ctx.ScreenId`, `ctx.ScreenParameter`, `ctx.Values`, `ctx.Services`, `ctx.HttpContext?`,
  `ctx.CancellationToken`). Authorization attributes on the source class apply (403/401 as §12). The result is converted
  with `JsonValues.FromObject` (server may use reflection for POCOs).
- Authoring XAML: `<xr:Data><xr:Source Key="videos" Name="videos.list" Parameters="page=1&amp;size=20&amp;id=$parameter" /></xr:Data>`
  → `CompiledScreen.DataSources` / `ShowScreen.DataSources`. Code screens can declare the same via `ScreenView.DataSources`
  or call `ctx.LoadDataAsync(name, parameters)`.
- Rendering (all modes): the server loads every declared source (in parallel, each with its own authorization) and puts the
  results into `Values[key]` before sending `ShowScreen`. A failing source → that key is `null` plus a logged warning,
  unless authorization failed (then the whole screen answers 401/403).
- Client reloads (InteractiveClient screens; also allowed for Static): actions `data.load` / `data.append`, parameter
  `key` or `key?page=2&q=x` → `GET {prefix}/data/{screenId}?key=videos&page=2` → server finds the source by key **in the
  session's current screen** (clients cannot call arbitrary sources), overrides only declared parameters →
  `[UpdateValues{values:{videos: data}}]`; `data.append` appends the returned array to the existing list on the client
  (paging with `RemainingItemsThresholdReachedCommand`). `data.*` is a client-handled prefix (never sent as an event).
- Designer: `DesignerManifest.DataSources` (name, parameters, sample JSON) for pickers and previews with sample data.

## 14. Root screen

`AddXamlR(o => o.RootScreen = "home")` → `HelloAck.RootScreen` and `DesignerManifest.RootScreen`. Client:
`new XamlRPage()` / `XamlRView` without a screen id waits for the hello and shows the root screen; an explicit id
still wins. The server falls back to `o.RootScreen` when a client requests the empty screen id.

## 15. Designer: components + admin inside the sample server

- `XamlR.Designer` is a **Razor class library of components only**, render-mode agnostic: it must work in
  InteractiveWebAssembly, InteractiveServer and InteractiveAuto (no `AddRazorComponents`/`MapRazorComponents` inside, no
  server-only APIs, no `FrameworkReference Microsoft.AspNetCore.App`; package `Microsoft.AspNetCore.Components.Web`).
  It talks to the server only through `XamlRManagementClient` (HttpClient; works in WebAssembly). Public components with
  parameters/events, e.g. `<ScreenList>`, `<ScreenEditor ScreenId=…>` (XAML editor + live validation via
  `XamlLinter.ValidateAuthoring` in-process + approximate preview with data-source samples + meta editor + Save), `<NewScreenDialog>`
  (name → id via `ScreenIds.FromName`), `<ResourcePackEditor>`, `<DesignerManifestProvider>`. Registration:
  `services.AddXamlRDesigner(o => o.ServerUrl…)` registers only the management client and state services.
- `samples/XamlR.Sample.Server` hosts the admin as part of the server (one system with the MAUI sample): Blazor Web App
  under `/admin` with InteractiveWebAssembly components from `samples/XamlR.Sample.Admin.Client` (a
  `Microsoft.NET.Sdk.BlazorWebAssembly` project that references `XamlR.Designer`). Admin pages require the management
  policy. `samples/XamlR.Sample.Designer` is removed.

## 16. Animations (declarative, executed by the client)

No code comes from the server, so animations are a closed set implemented in the client and described by a small
language that the Protocol parses (`Protocol/Animation/AnimationSpec.cs`, shared by client, server lint and designer).

**Attached properties** (`xr:` namespace, allowed by the sanitizer, validated by `XamlLinter`):
`xr:Animate.Appear` (element loaded / becomes visible), `xr:Animate.Disappear` (before a rule hides it; hide happens
after the animation), `xr:Animate.Tap` (pressed), `xr:Animate.OnChange` + `xr:Animate.When="{Binding Values[x]}"` (runs
when the bound value changes, not on the first assignment), `xr:Animate.Easing` (default for steps),
`xr:Animate.Delay` (ms before the first run). Values are animation specs:

```
spec     := sequence
sequence := group ('then' group)*                      -- one after another
group    := repeat ('&' repeat)*                       -- in parallel
repeat   := step ('x' INT | 'forever')?                -- repeat count (max 20) or until unloaded
step     := NAME ('(' args ')')? | '(' sequence ')'    -- parentheses nest sequences
args     := arg (',' arg)*        arg := value | NAME '=' value   (named: ms, delay, ease)
```
Steps: `FadeIn`, `FadeOut`, `FadeTo(opacity)`, `SlideIn(Up|Down|Left|Right[, distance])`, `SlideOut(dir[, distance])`,
`TranslateTo(x, y)`, `ScaleTo(s)`, `Scale(from, to)`, `RotateTo(deg)`, `Rotate(deg)` (relative), `Pulse`, `Shake`,
`Bounce`, `Wait(ms)`. Every step takes optional `ms=` (default 250, max 5000), `delay=`, `ease=` (`Linear`, `SinIn`,
`SinOut`, `SinInOut`, `CubicIn`, `CubicOut`, `CubicInOut`, `BounceIn`, `BounceOut`, `SpringIn`, `SpringOut`).
Limits: ≤ 32 steps after expansion, total finite duration ≤ 10 s, nesting ≤ 4. Examples:
`FadeIn(ms=200) & SlideIn(Up, 24, ms=300, ease=CubicOut)`, `Shake x2`, `(Scale(0.95, 1, ms=120) then Pulse) x3`,
`FadeIn then Wait(1500) then FadeOut`, `Rotate(360, ms=1000, ease=Linear) forever` (spinners).
**Named animations** in authoring XAML: `<xr:Animations><xr:Animation Name="cardIn" Value="FadeIn & SlideIn(Up,24)" />
</xr:Animations>` (root child) and `xr:Animate.Appear="@cardIn"`; the compiler inlines references, so the wire XAML
contains only literal specs. Resource packs may not define animations (keep it simple; screens own them).
Client: runs on the element with MAUI animation APIs, cancels running animations of the same trigger before restarting,
stops `forever` loops on unload, and skips all animations when `XamlRClientOptions.ReduceMotion` is true. The app may change
`ReduceMotion` on the options it configured while it runs (a person chose calmer motion in its settings): animations, scroll effects
(§33) and screen changes (§32) read it at each use, so the change takes effect at once.

**Speed.** `XamlRClientOptions.MotionSpeed` (default 1) divides every length of a motion XamlR runs: the steps and delays of
`xr:Animate` (`ms=`, `delay=`, `Wait`, `xr:Animate.Delay`), a flight of shared elements (§29), `ScreenFadeIn` (§30) and a change of
screens (§32). 0.25 is four times slower, 2 twice as fast; values beyond 0.1…4 are taken as the nearest end. Screens and the dialect
do not change: it is the app's setting (a person's taste, or slow motion to look at a transition). Like `ReduceMotion` it is read at
each motion, so a change on the same options instance is in effect with the next one. All lengths pass through one place,
`XamlR.Client.Xaml.Pace`. What follows the finger (scroll effects, §33) and what the platform moves itself (a scroller coming to rest
on a point, the platform's own push of a page) has no length of XamlR's and keeps its speed.

## 17. Rule language functions

`RuleExpression` gains functions (pure, deterministic, invariant culture; argument errors → `RuleExpressionException`):
- Lists: `sum(list, 'expr')`, `count(list[, 'predicate'])`, `avg(list, 'expr')`, `min(list, 'expr')`, `max(list, 'expr')`,
  `any(list, 'predicate')`, `all(list, 'predicate')`, `join(list, separator[, 'expr'])`. The quoted `'expr'` is parsed once
  (literal string required) and evaluated per element with `item` (the element; `item.price`, `item['x:y']`) and `index`.
- Numbers: `min(a, b, …)`, `max(a, b, …)`, `round(x[, digits])` (away from zero), `floor(x)`, `ceil(x)`, `abs(x)`.
- Text: `upper(s)`, `lower(s)`, `trim(s)`, `contains(s, sub)`, `contains(list, value)`, `startsWith(s, p)`,
  `endsWith(s, p)`, `substring(s, start[, length])`, `format(x, 'F2' | 'N0' | 'P1' | '0.00')` (invariant).
- Logic: `if(cond, a, b)` (lazy), `coalesce(a, b, …)`, `isEmpty(x)`.
- Objects: `obj('name', value, …)` builds a dictionary (for `local.add`); `merge(a, b, …)` joins objects left to right (a later name
  wins, `null` skipped).
- Lists that change on the device (an optimistic record, §23): `where(list, 'predicate')` keeps the elements it holds for,
  `map(list, 'expr')` gives the list of results, `first(list, 'predicate')` the first element it holds for (or `null`),
  `append(list, value)` / `prepend(list, value)` a new list with the value at the end / in front. With `local.set` they
  add, change (`map(…, 'if(item.id == Values.id, merge(item, obj(…)), item)')`) and remove (`where(…, 'item.id != Values.id')`) one
  element of a list the server sent; with `calc` they show part of it (`where(Values.entries, 'item.meal == \'lunch\'')`).
- `newid()`: a new random id (32 hex characters) — for local actions (the id a device gives a record it makes, the server takes it as
  the record's idempotency key); not deterministic, so never in `calc`/`validate`.
- The device's clock: `today()` (`yyyy-MM-dd`), `hour()` (0–23), `daysTo('yyyy-MM-dd')` (days from today to that day, negative for a
  past one; `null`/empty → `null`) — a screen shown from its saved version later, without the server, still greets by the hour and
  counts the days. They may stand in `calc` (they change with the hour or the day; rules see it at their next run).
Calc results are compared by content (`RuleExpression.DeepEquals`): a list built anew with the same elements is no change, so nothing
bound to it is drawn again and the calc loop reaches its fixed point.
Limits: list functions iterate at most 10 000 elements; nested list functions ≤ 3 deep. `len` stays.

## 18. Local list operations and reorder

- New local actions (InteractiveClient screens only — on Static/InteractiveServer screens list changes are server actions
  handled by screen code, which is the "server confirms when rendering is not local" rule):
  `local.add` `key=expression` (append; e.g. `items=obj('title', Values.newTitle, 'qty', 1)`),
  `local.insert` `key,index=expression`, `local.remove` `key` (inside an item template: removes the current item) or
  `key,index`, `local.move` `key,delta` (current item ±n) or `key,from,to`, `local.clear` `key`.
  Inside a `DataTemplate`, actions see the implicit context `item` (the element) and `index` — also in expressions of
  `local.set`/`local.add` and in `xr:Action.Parameter` bindings as usual. Lists in the value bag are observable collections
  so `CollectionView` updates incrementally. Rules re-run after every list change.
- Reorder: `CanReorderItems` (and `ReorderCompleted` as a `xr:Action.Name` trigger on `CollectionView`) are allowed. The
  client keeps `Values[key]` in the new order; with `xr:Action.Name` the action is sent (server screens: the new order
  travels in `Values`). Custom drag-and-drop beyond list reorder → custom controls (control packs).

## 19. File picking and upload

- Action `device.pickFile` (also `device.camera` gains the same options), parameter = `key?query`:
  `types=image/*,.pdf` (MIME patterns and/or extensions), `maxSize=5MB` (B, KB, MB; default 10 MB, hard cap from client
  options), `maxCount=3` (default 1), `upload=avatar.upload` (server upload handler; optional), `source=gallery|camera|files`.
  Parsed by `Protocol/Files/FilePickOptions.cs` (`TryParse`, validation shared by client, server and designer).
- Client: MAUI `FilePicker`/`MediaPicker`; rejects files violating type/size/count locally (`Values[key:error]` gets a
  message); without `upload` it stores metadata only (`[{name, size, contentType}]`) in `Values[key]` and keeps the file
  in memory for the screen lifetime; with `upload` it posts each file to `POST {prefix}/upload/{screenId}?key=…&handler=…`
  (multipart, session + auth headers) with progress in `Values[key:progress]` (0..1), then applies the server reply.
- Server: `AddUploadHandler<T>("avatar.upload", o => { o.MaxSize; o.AllowedTypes; o.MaxCount; })`, `T : IUploadHandler`
  (`Task<object?> HandleAsync(UploadContext ctx)`: stream, file name, content type, size, user, screen, services),
  authorization attributes like data sources (§12), re-validates every limit (never trusts the client) and sniffs magic
  bytes for common image/PDF types; reply `[UpdateValues{values:{key: result}}]` or `[ErrorMessage]` (413 too large,
  415 type, 401/403). Uploads must target a handler the current screen's XAML references (`upload=` in an action).

## 20. The short path: conventions over registration

Goal: the first screen in ~20 lines on the server and 2–3 lines in the app, without giving up anything from §1–§19. Everything
here is an extension; the explicit API (`MapXamlR<TRoot>()`, `IScreenRoot`, `AddDataSource<T>`, `[OnAction]`,
`AddControl<T>("alias", ...)`, `AddControlManifest`, `AddResourcePack`) keeps working unchanged.

There is no separate "BFF" and "backend": XamlR runs inside the user's ASP.NET Core application, next to its own DbContext,
services and authentication. Data sources and actions are ordinary code of that application.

**Screens from files.** Every `*.xaml` under `Screens/` (`XamlROptions.ScreensPath`) is a screen in the storage format of §11
(metadata in the root, `xr:Values`/`xr:Rules`/`xr:Data`, compiled with `AuthoringXaml`). The id comes from the path through
`ScreenIds.FromName`: `Screens/MachineInfo.xaml` → `machine-info`, `Screens/Settings/ProfilePage.xaml` → `settings/profile`.
Files and folders starting with `_` are not screens; `Screens/_theme.xaml` is the default resource pack (§7), used when neither
the store nor `AddResourcePack` provides one. Every other `_` file is a **part** (`ScreenParts`): `<xr:Part Src="_parts/head" Sub="…"/>` in a
screen is replaced by the file with its `{{Sub}}` (`{{Sub|default}}`) filled, `<xr:Part Src="…">…</xr:Part>` fills `{{Content}}`, `Src="_widgets/*"`
puts in every file of the folder by name; parts may use parts (8 deep). It is text work done when the files are read — before parsing, compiling
and sanitizing — so the client gets one ordinary screen and its ETag covers the parts. Sources (`ScreenFileCatalog`):
- the content root (development: edit and reload, re-scanned at most every `StoreCacheTtl`, changes detected by timestamp/size);
- embedded resources of the screen assemblies named `XamlR/Screens/{path}` — produced automatically by the package's
  `buildTransitive/XamlR.Server.targets` (`EmbeddedResource Include="$(XamlRScreensFolder)\**\*.xaml"` with that logical
  name; opt out with `XamlREmbedScreens=false`, rename the folder with `XamlRScreensFolder`), or any resource whose name
  contains `.Screens.` (a plain `EmbeddedResource`). Content-root files win over embedded ones.
Screen assemblies: the application assembly (`IHostEnvironment.ApplicationName`), assemblies passed to `MapXamlR(...)` or
`MapXamlR<TRoot>()`, and `o.ScreenAssemblies`.

**Precedence** for one id: screen class (§2) > store record (§11, edited in the admin) > `Screens/` file. A store record whose
`xr:Meta` the client does not satisfy falls back to the file of the same id, then to the `Templates/` file. File screens are
"XAML screens" like stored ones: `StoredScreenPolicy`/`ScreenPolicies` apply, events go to `AddTemplateActions` handlers and then
to mapped actions. The store and the admin are an optional layer on top: the management API lists file-only screens with
`Source = "Screens/…"` and an empty ETag, so saving one creates a store override (create-only) and deleting that record brings the
file back. `MapXamlR()` compiles every file once at startup and logs those that do not compile yet (controls learned from
hello may make them compile later), instead of failing.

**`app.MapXamlR()`** (no `TRoot`, optional `params Assembly[]`): scans the screen assemblies, calls `UseXamlR()` when the
app did not, maps the endpoints, and enables the render modes whose services were added — `AddInteractiveClient()` →
InteractiveClient, `AddInteractiveServer()` → InteractiveServer and the hub; Static always. As with Razor components nothing
interactive is on unless the app asked for it in services. `Add*RenderMode()` on the result still works. `MapXamlR<TRoot>()`
keeps its old behaviour (explicit `UseXamlR`, explicit modes).

**Minimal-API data sources and actions** (`XamlRDelegateEndpointExtensions`, `DelegateHandler`):
- `app.MapXamlRData("videos.list", (int page, AppDbContext db) => ...)` registers a data source (§13). Simple parameters
  (string, numbers, bool, Guid, dates, `TimeSpan`, `Uri`, enums; optional when nullable or with a default) bind by name
  (case-insensitive) from the source parameters the screen declares (overridable by `data.load`/`data.append` as before);
  `DataSourceContext`, `ClaimsPrincipal`, `CancellationToken`, `HttpContext`, `IServiceProvider` bind to the call; other types
  come from DI (a scope per load; checked with `IServiceProviderIsService` at mapping time — an unbindable parameter fails the
  mapping). `Task<T>`/`ValueTask<T>` results are awaited. The designer descriptor lists the simple parameters; `.WithDescription`,
  `.WithParameters`, `.WithSample` refine it.
- `app.MapXamlRAction("cart.add", (string id, ICart cart, IUiResponder ui) => ...)` handles an action on every screen that
  has no own handler for it: a screen class with an `[OnAction]` method for the name, or one that overrides `OnEventAsync`, and
  `AddTemplateActions` handlers win. Simple parameters bind from a query-style parameter (`id=5&qty=2`), then from the event's
  values; with exactly one simple parameter (or one named `parameter`) the raw `xr:Action.Parameter` fills it. `IUiResponder`,
  `UiEvent`, `ScreenContext`, the values dictionary, the user, the token and `HttpContext` bind to the event; other types come
  from DI or, when not a service, are deserialized from the value of the same name. A missing or malformed parameter answers
  `bad_request`. Unknown actions still answer `not_found`/`bad_request` as before.
- Authorization: `[Authorize]`/`[AllowAnonymous]` on the lambda, `.RequireAuthorization(policies...)` (no policy = authenticated
  user), `.AllowAnonymous()`. Actions additionally require the screen's policy (class `[Authorize]`, `ScreenPolicies`,
  `StoredScreenPolicy` for XAML screens) unless anonymous; 401/403 as in §12. Mapped actions appear in `KnownActions`.

**Controls without a manifest (client).** `[XamlRControl("video-card", Version = "2")]` on a MAUI control; the allowed
attributes are its public `BindableProperty` fields declared by the control or non-MAUI base classes (`XxxProperty` + public
`Xxx`); `ImageSource`/`Uri` properties are URL attributes; `Exclude`/`Attributes`/`PropertyElements`/`UrlAttributes` on the
attribute and `[XamlRIgnore]`/`[XamlRUrl]`/`[XamlRPropertyElement]` on properties adjust it
(`ControlRegistration.FromAttribute`). Registration styles: `AddControl<T>()` (trimming-safe), the generated
`AddXamlRControls()` (source generator `XamlR.Client.Generators`, shipped in the client package as an analyzer, emits
`AddControl<T>()` per marked public class of the consuming assembly; trimming-safe), `AddControlsFromAssembly(assembly)`
(reflection, `[RequiresUnreferencedCode]`). The explicit `AddControl<T>("alias", d => ...)` stays for vendor types.

**Controls in hello (server).** `ClientHello.Controls` carries the descriptors (extension of §4; older clients send none);
`XamlControlDescriptor.Version` (semver, default 1) is new. The server normalizes them (≤ 256 controls; valid aliases, first wins;
≤ 64 attributes, ≤ 32 property elements, ≤ 64 URL attributes; names 1–128 chars without whitespace or `:`; description/category
cut to 256; parseable version; invalid entries dropped) and:
- sanitizes that session's outgoing XAML with server manifest descriptors first, then the session's own descriptors (cache key
  includes the descriptor content). A client can only widen what it is itself sent; its own sanitizer remains authoritative;
- remembers learned controls (≤ 512 aliases, newest version wins, never overriding a server manifest) so stored and file screens
  that use them compile (compile cache key includes the learned-set version);
- lists them in `DesignerManifest.ControlPacks` as the pack `apps`.

Remembering (the two points above) happens only while `XamlROptions.LearnControlsFromClients` is on — **default off**: any client,
anonymous ones included, could add palette entries and squat aliases. Turn it on for development (the sample does, in Development
only) or a trusted fleet; in production register server manifests. The learned-set version (part of the compile cache key) changes
only when an alias is new or its descriptor content changes, not on version bumps alone. Per-session sanitizing with the session's
own descriptors does not depend on the switch.

**Control versions.** `xr:Meta.RequiresControls` entries are `alias` or `alias@minVersion` (`ControlRequirement`). A screen whose
requirement the session does not meet is not sent: the file fallback, then `unsupported` (§6). The linter reports malformed
entries as errors and still warns about used controls missing from the list (by alias).

**Client short form.** `builder.UseXamlR("https://api.example.com", o => ...)` = `UseXamlR(o => o.BaseAddress = ...)`.
Only Static is on; `.AddInteractiveClient()`, `.AddInteractiveServer()`, `.AddDeviceActions()` stay explicit. `new XamlRPage()`
shows the server's root screen (§14).

Tests: `tests/XamlR.Server.Tests/ConventionTests.cs` (files, theme, precedence, live edit, embedded resources via the targets,
modes, delegates, authorization, hello descriptors, versions, management), `tests/XamlR.Client.Tests/ControlAttributeTests.cs`
(derivation, all registration styles including the generator, short `UseXamlR`),
`tests/XamlR.Protocol.Tests/ControlRequirementTests.cs`.

## 21. Several servers in one app (origins)

One app may show screens of several servers, e.g. a portal and its shop, each a separate ASP.NET Core app with its own
`Screens/`, data sources and actions. There is no aggregating BFF: each server serves its own screens.

- The server registered with `UseXamlR` is the **default origin** (`XamlROrigins.Default`, the DI `UiHost`); nothing changes for
  single-server apps.
- `XamlROrigins` (DI singleton) adds **named origins** at runtime: `GetOrAdd(name, configure)` copies the default
  `XamlRClientOptions` (`Clone()`: token provider, https rule, app version, timeouts, sanitizer…), applies `configure` (at least
  `BaseAddress`) and sets `Options.Origin = name`. Names: `^[a-z0-9][a-z0-9-]{0,62}$`. `configure` runs once; to change an
  origin, `RemoveAsync` it (stops the host, closes HTTP and the hub) and add it again. A failing origin (e.g. http while
  `RequireHttps`) throws and is not added. `ForgetAsync(name)` removes it **and deletes what it kept on the device**: saved screens and
  the offline queue (§23) and, when the origin is open, its ticket (§12.1). Call it on a sign-out or a change of account, so the next
  person on the device sees nothing of the previous one, even offline; it also finds the saved screens of an origin not opened since start.
- Per origin: options, `XamlRSession`, `IncomingChannel`, `HttpTransport`, `SignalRTransport` (when InteractiveServer is on),
  `ActionRouter` with its own `NavigationActionHandler` and `DataActionHandler` and the origin's options (what its server may start on
  the device, §4), a `MauiNavigator` that pushes pages bound to that origin's host (an app-provided `INavigator` is shared as is), a
  resource pack cache file `xamlr/resources.{origin}.json`, an offline store (§23) and a ticket (`XamlRTicketHolder` over a
  `SecureTicketStore` keyed by the origin's authority, sent only to that origin).
- Shared: `ControlRegistry`, `XamlLoader`, `IUiDispatcher`, `ITemplateCache` (content-addressed by hash, so safe to share), the
  app's own action handlers (`local.*`, `device.*`, custom). Every origin's hello announces the same actions and controls.
- Showing a screen: `new XamlRPage(host)` (root screen of that server), `new XamlRPage(host, screenId)`, `new XamlRView(host, …)`.
  Going to another origin from a screen is the app's job: `nav.native` to an app route that opens the other origin.
- Resource packs: each origin's pack is merged into `Application.Current.Resources` (each host replaces only its own dictionary), in
  arrival order; one key in two packs → the later one wins. Convention: implicit styles only in the default origin's pack, other
  origins prefix their keys (`Home.Card`).
- Tests: `tests/XamlR.Client.Tests/OriginsTests.cs`.

## 22. Fresh screens on return (client option)

`XamlRClientOptions.RefreshOnReturn` (default false). When a surface attaches again to the screen it already shows (a tab chosen again,
a page uncovered by going back), the host asks the server for that screen again in the background: the fresh `ShowScreen` replaces the
one on display; a transport failure keeps it (logged, no error view). InteractiveServer screens are not asked again (the server keeps
them fresh; the hub is re-bound as before). Tests: `tests/XamlR.Client.Tests/RefreshOnReturnTests.cs`.

## 23. Working without the server (offline)

Goal: an app stays usable without a line to its server (the house is far, the phone is on a plane) and nothing the person did is lost.
Render modes are chosen accordingly: `Static` and `InteractiveClient` by default, `InteractiveServer` only where a live server state
is the point (a camera stream).

- **Saved screens.** After every `ShowScreen` the host stores it in its `IOfflineStore` (`Offline`; files under
  `xamlr/offline/{origin}/` in the app data folder, memory without one): values, rules, data source references, offline actions and the
  template hash; the template itself stays in the template cache (§10). A screen without a hash keeps its XAML in the snapshot. When
  loading a screen fails on transport, the saved version is shown instead of the error view, with `Values[$offline] = true`. With
  `XamlRClientOptions.OfflineFirst` the saved version is shown at once and the fresh one replaces it when it arrives. The id of the root
  screen is saved on every hello, so the app opens offline on its root screen too.
- **Offline actions.** A screen lists the server actions that may wait: `xr:Meta.OfflineActions="shop.cart.add,shop.order.note"`
  (authoring) → `ShowScreen.OfflineActions` (code screens: `ScreenView.OfflineActions`). When such an action cannot reach the server
  (hello or event fails on transport, after the usual retries) the event is queued — values at that moment, a new or the original
  `EventId`, `QueuedAt` — no error is shown, and `Values[$queued]` counts what waits. The screen shows the change itself with local or
  optimistic actions (§3, §17, §18). Other actions fail as before. When an event is queued, the screen is saved as it shows now (values
  changed on the device included; `$offline`, `$queued`, `$error` left out), so after the app restarts without the server the record
  made offline is still on it. A handler of an offline action that creates something must be idempotent by an id the device gave it
  (`newid()` in the optimistic `local.set`, sent with the values): the same touch replayed twice, or sent and then queued, makes one record.
  Queueable actions are sent one after another in the order of the touches, never past one that still waits, and the server's
  values do not undo a change whose action is still on its way (§31).
- **Replay.** After every hello (and whenever the app calls `UiHost.FlushOutboxAsync()`, e.g. when the network returns) the queue is sent
  as `ClientReplay` to `POST {prefix}/replay`, in parts of at most 200 events and 256 KB of values (a larger event goes alone), each
  delivered part leaving the queue; the answer is one `ReplayAck` per part with a `ReplayResult` per event. A request may take
  `RequestTimeout` plus the time its body needs at 32 KB/s. The server replays each event
  in order through the mapped action (`MapXamlRAction`) with `UiEvent.QueuedAt` set, only if the screen it came from lists the action in
  its offline actions (else `forbidden`), with the screen policy and the action's own authorization. The queue belongs to the session's
  user (§2.3): a replay by anybody else on that session id gets `session_expired` and runs nothing. An event id is applied once
  (`OfflineReceipts`, in memory and bounded: handlers of offline actions stay idempotent across server restarts). The client drops events
  that were applied or refused for good; `internal`, `unauthorized` and `rate_limited` stay for the next try.
- **What waited goes first.** Before a screen is requested, a non-empty queue is replayed (or a replay already on its way is waited
  for), so the answer already holds what waited and the optimistic record does not vanish in between. A queue that is not through in
  `QuickTry` (3 s) goes on being sent while the screen is asked for. After a `ReplayAck` that applied
  events, the screen on display (not InteractiveServer, no load in progress) is requested again and updated in place (§26).
- `UiHost.OutboxChanged` reports the queue length to the app (a badge, a "waiting to send" line); `UiHost.OutboxSent` the number of
  queued events a replay applied (counted once even if a racing flush sent them twice) — the app may say «sent».
- Tests: `tests/XamlR.Client.Tests/OfflineTests.cs`, `ConventionTests.Queued_offline_actions_are_replayed_once…`.

## 24. The app's own error view (client option)

When a screen cannot be shown (no connection and no saved version, invalid markup, sign-in required, the app is too old, the live
session lost, a server error), the host calls `IScreenSurface.PresentProblem(XamlRProblem)` with a `XamlRProblemKind`
(`Offline`, `CannotDisplay`, `NoScreen`, `SignInRequired`, `UpdateRequired`, `SessionLost`, `Failed`), the client's English message
(the server's for `Failed`) and `Retry` when trying again can help. `XamlRView` draws `XamlRClientOptions.ErrorView(problem)` when the
app set it (per origin, §21: each server's screens fail in that section's own design and language) and the built-in `ErrorView`
otherwise or when the factory returns null. `PresentProblem` has a default implementation that calls `PresentError`, so existing
surfaces keep working. Tests: `OfflineTests.A_screen_never_seen_without_the_server_still_shows_the_error`.

## 25. Loading inside a view: keep the screen, the app draws the first wait (client)

Going from one screen to another in the same `XamlRView` (`nav.replace`, the tabs of a section) no longer puts a spinner over the whole view: the screen on display stays — with the app's own controls in it, a tab bar, say — but takes no touches (`InputTransparent`, cascading) until the next screen is presented; an answer slower than 400 ms dims it a little (0.85). A saved version of the next screen (§23, `OfflineFirst`) still shows at once. Going back to a page keeps its old content as before (dimmed, disabled).

With nothing to keep — the first screen of a page or a view — the view shows `XamlRClientOptions.LoadingView` (`Func<View?>`, per origin like `ErrorView`, §24): the app's own skeleton in its colours; `null` keeps the built-in spinner. Tests: `HostingTests.Going_to_another_screen_keeps_the_screen_on_display…`, `The_apps_loading_view_shows_while_there_is_nothing_to_keep`.

## 26. Built once: values in place, kept screens (client)

Measured in an app with tabs (iOS simulator, Debug): a screen of ~1100 lines took ~0.2 s to parse, ~1.3 s to bind (lists in sheets drawn while closed — an app matter) and its custom board ~2 s to draw; with `OfflineFirst` all of it happened twice per tab — the saved version, then the server's answer built anew.

- **Same template, new values.** A `ShowScreen` for the screen on display (same id, parameter, render mode and `XamlHash`, the same surface) is not built again: its values are set in place. A key is set only when the server's value changed since it last sent it (`ScreenState.ServerValues`, kept from every `ShowScreen`, `UpdateValues` and `data.load`); for a key that is not a data source of the screen, also only when the screen still shows the server's last value there — otherwise the person changed it (a sheet opened, a field typed into) and it stays. Keys the server no longer sends leave the same way. Unchanged values are not touched, so nothing is bound again. The snapshot (§23) is saved, `$offline` is false, rules run. This serves `OfflineFirst` (saved version → fresh one) and `RefreshOnReturn` (§22) alike.
- **The saved version and the server at once.** The fresh screen is requested as soon as the load starts; the saved version is built while the answer travels. A saved version never replaces the screen already there (kept, or the answer was quicker).
- **Kept screens.** `XamlRClientOptions.KeepScreens` (default 0): a Static or InteractiveClient screen built from a hashed template is kept (view, values, rules) when another one takes the view, up to that many, the least recently shown dropped first. Going to it again (`nav.replace` to a tab seen before, a page uncovered) presents it at once as it was left, re-enabled, and the fresh answer updates it in place. A late answer for another screen or another parameter of the same screen is dropped.
- **`XamlRClientOptions.ScreenFadeIn`** (default zero): a newly presented screen fades in over this time (not a kept one, §27); values set in place never fade.

Tests: `KeepScreensTests`.

## 27. Like a browser's cache (client)

Asked for in an app that has to open at once and work without its server: what was shown once is there, the fresh version comes behind it, and a slow or dead server never holds the screen.

- **The root.** With `OfflineFirst` the saved root screen shows at once, before any hello; the load behind it says hello. A server that names another root by then moves the surface there.
- **A saved screen comes only from the device.** The template cache and the last resource pack are ready before it is built (a style of the pack missing made the saved screen fail). A saved screen that cannot be shown — its template is gone, or the sanitizer of an updated app refuses it — is as if it had never been saved: no error of its own, the server's answer (or the offline problem) instead. The template cache keeps its entries when the app or its controls change: every hit is sanitized again by the rules of the running app.
- **One view, any surface.** A new surface for the screen already built (a section opened again in a new page) takes the same view at once. The saved version is also shown for another parameter of the screen on display (`home` → `home?room`).
- **Nothing lost on a dead line.** An action the screen lets wait (§23) is written to the queue before it is sent and leaves it when the server took it; without a session it tries the server `QuickTry` (3 s) and then waits. What is on its way is neither counted as waiting nor replayed. An event of a saved or kept screen waits for the answer to the screen's own request (up to `QuickTry`), so it never meets `stale_rev`.
- **A dead line is not a sign-out.** When `AccessTokenProvider` fails for the network (`HttpRequestException`, `IOException`, timeouts) the request fails on transport; it is not sent without a token. A session that cannot be restored leaves the screen on display (`$offline`).
- **An answer renews what is saved.** After a server's `UpdateValues` for a screen its saved version takes the values of the data sources the answer changed (a moment later, many answers are one write), so an entry deleted online does not come back after a restart without the server. The screen's own values (an open sheet, a typed field) stay as the screen starts with them. An answer that comes after the person left renews the saved version of the kept screen too.
- **`RememberedActions`** (default empty): read-only actions (a device's sheet) whose answer is kept per screen and parameter, put on the screen at once the next time and replaced by the server's own; keys that did not change are not set again. Without the server the remembered answer stays. `UpdateValues` of one screen that follow one another in an answer are applied as one.
- **A fresh screen (§26) takes back only what the server changed since it last showed the screen**: values an action's answer put there (the device of an open sheet) stay.
- **`UiHost.PrefetchAsync(screens)`**: screens fetched ahead into the cache over a session of their own (`ScreenPrefetcher`; the server keeps one current screen per session), without building anything; an empty list fetches the root. Origins only. `UiHost.ScreenSaved` tells the app what was kept. The resource pack answered to its hello is applied and kept before the first screen is fetched: a screen saved ahead is built later with the styles it was made for (before, the pack was dropped and a cold start built the saved screen without it).
- **`UiHost.Prepare(screen)`** builds a saved screen among the kept ones (§26) before anybody goes to it; `UiHost.Discard()` lets built screens go (the app's look changed).
- **Bounds.** Saved screens and remembered answers: `OfflineMaxEntries` (200) and `OfflineMaxBytes` (24 MiB) per origin, the least recently used dropped first; written behind the UI thread. `ForgetAsync` also drops what was on its way to the disk.
- **`XamlRView`**: a kept screen replaces the one on display without a loading view between and without `ScreenFadeIn` (which is for a first showing); `Presented` tells whether a screen or a problem is shown.

Tests: `BrowserCacheTests`.

## 28. One cache for every screen, fresh and small (client and server)

Asked for after §27: a screen saved earlier still showed an entry deleted online on another screen (the agenda of a calendar after the task
was deleted in the list of tasks), and an unchanged screen cost its whole data again. As a browser: an address is kept once, whoever shows
it; a server may say what it made stale; what has not changed costs a tag.

- **Shared sources.** `DataSourceRef.Shared` (set by the server): the value depends on the person, the source's name and its parameters
  only. A `MapXamlRData` delegate that takes neither `DataSourceContext` nor `HttpContext` is shared by default; `.NotShared()` opts out,
  `.Shared()` opts in (a class source: `DataSourceBuilder.Shared()`). The client keeps one value per address — name plus the parameters as
  the screen resolves them (`SourceCache.IdOf`) — in the origin's offline store (`IOfflineStore.LoadNote/SaveNote`, `sources/…`, an index
  `sources`), versioned, bounded with the screens (`OfflineMaxEntries`, at most 12 MiB in memory), the least used first. A screen's saved
  version (§23) keeps only its own values; the values of its shared sources come from that cache when it is shown, so every screen that
  shows `shop.tasks` shows its newest value at once, with a line or without. A saved screen whose shared value is not there is as if it had
  never been saved. Screens saved by an older app (values inside, no flags) are shown as they were; a value or an index that cannot be read
  is dropped, never an error.
- **Every answer renews the address.** `ShowScreen`, `UpdateValues` (an action's answer, `data.load`) and the prefetcher put what they
  carry for a shared key into the cache, and every built screen that shows that address — kept or on display — shows it in place.
  `data.load` with other parameters, and `data.append`, are the screen's own (`ScreenState.Elsewhere`).
- **What waits on the device is everywhere.** When an action waits for the line (§23) the shown values of its screen's shared sources that
  differ from the cache are kept as *pending* and shown on every screen with that address — after a restart too — until the server's next
  value. A screen showing what waited takes the server's word even where the server's value did not change (a record it refused leaves).
- **Stale.** `StaleSources { Names }` (`shop.agenda`, `shop.*`): an action names what it changed — `MapXamlRAction(...).Stales(...)` or
  `ui.Stale(...)` — before its values in the answer; a replay says it once for all its events. The client marks those addresses stale and,
  when nothing is loading and nothing waits, asks for them again in one request: `POST sources` (`ClientSources { Items: [{ScreenId,
  Parameter, Key, Tag}] }` → `SourceValues`, at most 64; per item the value with its tag, `Same` — the client's is the newest, `Gone` —
  the screen no longer declares it or the person may not see it, the client forgets it). The server checks each item against a XAML screen
  that declares the source and its policy (screen classes say their sources when they render: no answer); not locked, the person may touch
  meanwhile. Not reachable — they stay stale and are asked for after the next hello.
- **Tags and «have».** The server tags every shared value (`SourceTags.Of`, a hash of its JSON) and the screen as a whole (`ShowScreen.Tag`:
  everything but its revision and its shared values). The client says what it has with the screen request: `XamlR-Have: {screen tag};{key}=
  {tag},…`. Values the client has are left out (their tags stay in `ShowScreen.Tags`); when the screen's tag matches too (and its template is
  one the client has) the answer is `ShowScreen { Same, Rev, Tag, Tags, changed values }` — a few hundred bytes. A source that failed on the
  server has no tag: the client keeps the value it had and marks it stale. Anything the client counts on and no longer has → the screen is
  asked for again, whole (`XamlR-Template-Cache: miss`).
- **Smaller requests.** `XamlROptions.EventsCarryData = false`: the screen's data sources are marked `NotSent` and events (and queued events)
  carry only the screen's own values, without the lists and objects `calc` rules compute (copies of the same data). `ClientHello.ControlsHash` (`ControlsHash.Of`): a server that answered with the same hash before gets
  no descriptors again (it keeps them per hash while it runs; when every control is in a server manifest it needs none); a server that does
  not know the hash answers `HelloAck.ControlsWanted` and the hello is said again with them. Responses: `EnableResponseCompression` (br/gzip),
  the app's handler decompresses.
- **Whose.** `HelloAck.Person` — a hash of the person's id. A client that kept screens, values or a queue of another person forgets them all.
- **Uploads that wait** (§19, §23). A screen that lists an upload handler in `xr:Meta.OfflineActions` lets its files wait: without the line
  they go to the store (`PendingUploads`, `uploads/…`) with the screen, its parameter and its own values, `{key}:waiting` is true, and they
  are sent after the actions that waited before them, with `XamlR-Queued: {id};{when};{parameter}`. The server checks the screen named (not
  the session's current one), applies each id once and answers nothing. Every upload carries the screen's own values (multipart field
  `values` → `UploadContext.ScreenValues`). `resize=1200` makes a photo of the camera or the gallery a JPEG of that longest side on the
  device first.
- **Speed.** `UiHost.PrepareRoot()` builds the saved root ahead (§26). The log (Information) says for every screen how it came — `kept`,
  `saved`, `fresh` — how long it took to parse and build and when it was laid out; `UseXamlR` keeps the app's logging (it was replaced by a
  null logger when the app configured logging after it).

Tests: `SourceCacheTests` (client), `SharedSourceTests` (server).


## 29. Shared elements: the same thing flies between screens (client)

When the same object is on screen before and after a change of screen, it does not disappear and reappear: it flies from where it
was to where it is now. The key is the object's id, the same one a website can use (`data-shared="dev_42"`).

- **Markup (dialect 1.2).** `xr:Shared="dev_42"` on any element; a part of an object is `dev_42:title`. It may be a binding, so the
  rows of a list carry their id: `xr:Shared="{Binding [id]}"`, `xr:Shared="{Binding [id], StringFormat='{0}:title'}"`. Unlike the
  other `xr:` attributes it has no owner type in its name: the loader rewrites it to the attached property `SharedFlight.Key`
  (`XamlR.Client.Xaml`), which C# code can set with `SharedFlight.SetKey(view, "dev_42")`. The sanitizer allows it on every element;
  `XamlLinter` checks literal keys (`lint/shared-key`: letters, digits, `_ - . :`, at most 128). It is dialect 1.2 and **decorative**
  (`XamlDialect.Decorative`): a client of dialect 1.1 still gets the screen, with every `xr:Shared` removed (`XamlDialect.ForClient`,
  applied by the server to each `ShowScreen`/`ReplaceNode` after sanitizing; the stripped XAML is a template of its own with its own
  hash), so it shows the screen without flights. Screens therefore still require dialect 1.1 by default (`XamlDialect.DefaultRequired`
  for `xr:Meta.Dialect` and `XamlROptions.ScreenDialectVersion`); only a screen that declares `xr:Meta.Dialect="1.2"` is refused to a
  1.1 client (its fallback, or `unsupported`). Resource packs take no `xr:Shared` (they are not adapted per client).
- **When it flies.** Whenever a `XamlRView` replaces its screen: `nav.replace`, `Navigate(screen, parameter)` (tabs), kept screens
  coming back (§26), a saved screen replaced by the fresh one, `nav.push` / `nav.back` / the root change performed by the engine's
  `MauiNavigator` (it captures the screen on display before it pushes or pops and hands the capture to the `XamlRPage` that comes to
  the front). When the screen on display has shared elements, the engine pushes and pops without the native slide: the frame stays,
  the shared elements fly and the rest fades in (a sliding page would carry the flight sideways). Without keys pages slide as before.
  Going back flies the same way: the keys simply match again. Pages the app pushes or pops itself (a back swipe, the
  navigation bar's back button, the app's own `PushAsync`) do not fly unless the app uses the helpers below.
- **How.** FLIP, no snapshots, so it works the same on iOS, Android and Windows: before the old screen goes, the window bounds of its
  keyed elements are recorded (for each key the first visible, laid-out element in tree order that overlaps the screen; transforms
  included, so an element caught mid-flight counts where it is seen). The matching elements of the new screen are hidden until its
  first layout; then each starts with `TranslationX/Y` and `ScaleX/Y` that put it exactly over the old bounds (around its
  `AnchorX/Y`) and returns to its resting transform on a spring — response 0.4 s, damping 1 (critically damped, about 540 ms;
  `SpringCurve.Base`, a MAUI `Animation` whose easing is the spring itself). An element inside another flying element is planned
  relative to it. Everything else of a new screen fades in with `ScreenFadeIn` as before (the flying elements and their ancestors do
  not fade). Not visible, not laid out, outside the screen, no match, or an element with its own `xr:Animate.Appear`: it does not fly.
  Window bounds come from the MAUI layout (positions, scroll offsets, transforms) up to the page, or up to an item of a
  `CollectionView`/`CarouselView`, whose window position is read from the platform view. A capture older than 1.5 s is not flown from.
- **Interrupting.** A new navigation, a problem view or the view being deactivated completes the running flight: every element ends at
  its resting transform and opacity. A new screen captured during a flight starts from where the elements are seen.
- **Options.** `XamlRClientOptions.SharedFlights` (default `true`) turns flights off per host (per origin, §21).
  `XamlRClientOptions.ReduceMotion` turns them off too: the new screen only fades in.
- **For the app's own transitions.** `SharedFlight.Capture(root)` before the change, `SharedFlight.Fly(capture, newRoot, fadeOthers)`
  after it (it waits for the first layout itself) → `SharedFlightRun` (`Keys`, `Complete()`, `Completion`); `SharedFlight.Complete(root)`.
  For a page with a `XamlRView`: `xamlrPage.View.FlyFrom(capture)` before pushing or popping to it — the view flies when it shows its
  screen (at once if it already shows it). `SpringCurve` gives the same spring (`Progress`, `Duration`, `ToEasing()`) for other motion.

Tests: `SharedFlightTests` (client), `SharedElementTests` (protocol), `DialectTests` (server).

## 30. Smooth showing: native views made ahead, preparing in steps, the fade after layout (client)

Measured on the iOS simulator (Release, `managed-static` registrar as on a device), in a real app with screens of 300–1600 lines.
When a screen is shown for the first time, most of the time on the UI thread is not XAML: it is the creation of the platform views
(`VisualElement.Handler`), then the first layout. Parsing (`LoadFromXaml`) is 80–380 ms per screen, but `Prepare` (§27) already does it
when the app is idle; sanitizing and rewriting are 1–12 ms and stay on the UI thread.

- **Native views made ahead.** `Prepare` (and `PrepareRoot`) now also realizes the kept screen: it creates the handler of every view
  of the tree with the `IMauiContext` of the surface on display (`ScreenRealizer`, post-order over `ILayout` children and
  `IContentView.PresentedContent`). When the screen is shown, MAUI finds the handlers already there (same context) and only attaches
  them. A view whose handler cannot be made outside a window is left to be made when the screen is shown, as before. Showing a
  realized kept screen takes 4–7 ms instead of 150–450 ms; its first layout remains (100–250 ms on the simulator for the largest
  screens). `XamlRClientOptions.RealizeAhead` (default `true`) turns it off. Without a platform (tests, `net10.0`) nothing is realized.
- **Preparing in steps.** `PrepareAsync(screen, parameter, ct)` / `PrepareRootAsync(ct)` do the same as `Prepare` / `PrepareRoot`,
  but in steps with a turn of the UI thread between them: resolving the template (parsing), building and binding, then realizing in
  slices of `PrepareSlice` (default 6 ms). Before each step they check again that the screen is still worth preparing (not on display,
  not kept, room in the kept list) and stop otherwise; a realization stops when the kept screen is retired. The turn is
  `XamlRClientOptions.PrepareTurn` when the app gives one (for example: wait until no finger is on the screen and the last
  navigation has settled); by default a 1 ms dispatcher timer, so a frame can be drawn between the steps. Cancelling `ct` throws
  `OperationCanceledException` and keeps nothing. Parsing one screen is still one step: it cannot be cut.
- **The fade after layout.** `ScreenFadeIn` used to start as soon as the new screen was set, so its first frames were spent inside
  the frame that laid the screen out, and the screen showed as a blank, then almost opaque. Now, on iOS and Mac Catalyst, the fade is
  a Core Animation `opacity` animation on the screen's layer (MAUI `Opacity` stays 1): Core Animation begins it with the first frame
  that shows the screen and runs it outside the UI thread. On other platforms the screen starts at `Opacity` 0 and the MAUI fade
  starts after its first layout (`SizeChanged`, then one dispatch), at the latest after 400 ms.

Measured, first show of a screen (worst frame, simulator, Release): a section with a large board 582 → 233 ms; a page of a section
298 → 182 ms, 249 → 150 ms; a section with a list of devices 433 → 233 ms. Preparation in idle time no longer freezes the UI for
0.2–1.6 s in one block: steps of one parse or a few milliseconds of realizing.

Tests: `BrowserCacheTests` (`A_screen_built_ahead…`).

- **A frame before building** (speed work, step 2). A surface asked for a screen that must be built (not the one on display, not kept)
  waits one turn of the UI thread before it builds it: what stands meanwhile (the screen kept and dimmed, the loading view, the
  touched tab of the app) is drawn first, and a later request in between wins. Before, the saved copy was built inside `Navigate`
  itself and the loading view never got a frame. The time of a screen is counted from the request (`UiHost.Asked`).
- **Parts built one a turn ahead.** While `PrepareAsync` binds the screen and runs its rules, the deferred parts the rules show
  (§34) are queued instead of built in that block, then built one per `PrepareTurn`; a screen shown before they are all built
  builds the rest first (`ScreenState.BuildQueued`).

## 31. Queueable actions keep their order; what is on its way is not undone (client)

A screen that counts things by touch (a counter, a cart, a checklist) shows each touch at once with an optimistic local action
and tells the server with a queueable action (`xr:Meta.OfflineActions`, §23). Three things used to go wrong on a slow line: a
second tap while the first event was in flight was dropped as a double tap, with its optimistic part; an answer, a reload or a
refresh that was older than the last touch put the older number back on the screen; an action sent directly could arrive before
one that still waited in the offline queue. The rules below apply to queueable actions on screens that are not
`InteractiveServer` and not listed in `XamlRClientOptions.RememberedActions`; every other action keeps the direct path of §3.

**Taken at the touch.** `UiHost.SendEventAsync` takes a queueable action synchronously: a new `EventId`, the values of that
moment (`ScreenState.EventValues()`), the write-ahead copy in the offline queue with the same values, and one more unsettled
action for its screen. Nothing the person changes afterwards gets into this event. The `xr:Action` trigger does not hold back
repeated taps of such an action (§3). Other actions also read their values before the first wait (the session, the screen's own
answer), not after it.

**One at a time, oldest first.** Taken actions stand in one line per host. The line sends one event, waits until the send
returns, then sends the next. For each: the session is ensured (at most `QuickTry`), the screen's own first answer is awaited
(§23), then
- if older actions wait in the offline queue, or the person has left the screen (the server takes a plain event only for the
  screen it shows), the action joins the queue and the whole queue goes as one `ClientReplay`, oldest first;
- otherwise a `ClientEvent` goes with the values of the touch, the revision known at the send and the same `EventId` on every
  retry; when the line fails, the action waits in the queue (`$queued`, `OutboxChanged`, the screen saved as shown — all as in §23).

The task of the action completes when it was answered or put to wait. An action taken on a screen is delivered after the
person left that screen. When the host is disposed, what was not sent stays in the stored queue and goes with the next start.

**What is on its way is not undone.** A screen is *pending* while it has unsettled actions, or shows queued changes and the
queue is not empty. While it is pending, a value from the server is not put on the screen for a key that shows the person's own
change (it differs from what the server last said for that key): the value is recorded as the server's last word
(`ScreenState.ServerValues`) and the key is *held* (`ScreenState.Held`). This applies to `UpdateValues`, to `data.load` answers
(not to an appended page), to the data sources of a refreshed `ShowScreen` (§26) and to a shared source heard on another
screen (§28). A key the person did not touch, and a key the server never sent before, take the server's value at once.

**Settling.** An action sent as an event is settled after the send returned and the pump applied what the transport had
written by then (the built-in transport writes the answer before the send returns), on the dispatcher. An action that waited
is settled by its `ReplayAck` result (applied, duplicate or refused for good). When the screen is no longer pending, every held
key takes the server's last word, or is removed if the server removed it, and the rules run. After a replay that applied
events the screen on display is refreshed anyway (§23); its held keys are just let go, so the screen moves from the person's
change straight to the refreshed value. The result is the same in either order of answer and settling; with the usual order
the screen never shows an intermediate older value: five quick taps show 2, 3, 4, 5, 6 and then the server's final number.

Limits:
- Answers are not matched to events by id; the protocol and `IUiTransport` are unchanged. A custom transport that delivers the
  answer after its send returned still converges, but the screen may show the server's previous word for a moment.
- An event already in flight when the person leaves the screen can be refused by the server as stale (§2); actions taken
  after it go by replay and are not affected.
- While actions wait without the server, the held keys keep the person's changes until the replay is acknowledged.
- One slow action delays the ones taken after it; they are shown at once (optimistic) and nothing is dropped.

Tests: `tests/XamlR.Client.Tests/OrderedActionsTests.cs` — `A_second_tap_on_a_queueable_action_is_not_dropped…`,
`A_second_tap_on_a_plain_command_is_still_dropped…`, `An_event_carries_the_values_of_the_moment_of_the_touch`,
`An_answer_to_an_earlier_action_does_not_undo_a_later_one_and_the_last_answer_wins`,
`The_screen_never_shows_an_earlier_answer_while_a_later_action_is_on_its_way`, `Loaded_data_does_not_undo_an_action_on_its_way`,
`A_refreshed_screen_with_a_newer_value_does_not_undo…`, `A_shared_source_heard_elsewhere_does_not_undo…`,
`An_action_never_overtakes_one_that_waits_without_the_server`, `Actions_reach_the_server_one_after_another…`,
`An_action_is_delivered_after_the_person_left_its_screen`, `A_refused_replay_gives_the_servers_value_back`.

## 32. Screens change places in motion: out of the touched element, back into it, from the side of a tab (client)

When a view replaces its screen, the change may move, so the eye follows where it goes. Only translation, scale, opacity and a clip
move; nothing is snapshotted; every motion starts from what is on display and a new change of screen ends the running one where it
would end (`ScreenTransition.Complete`).

- **Out of the touched element (a container transform).** A navigation (`nav.replace`, `nav.push`) started by a touch on an element
  with an `xr:Shared` key (the element itself or the nearest keyed one around it, up to the page) remembers that element
  (`ScreenMotion.Touched`; the app gives one for its own navigations with `ScreenMotion.From(element)`). When the view then presents
  the next screen and that screen has **no** element of the same key, the next screen grows out of the element: both screens stand on a
  stage (a `Grid` that is the view's content for the time of the change), the old under the new; the new one is clipped to the
  element's window bounds and corner (the `RoundRectangle` of the element's `Border`, or of the child that fills it) and the clip opens
  to the whole view while the corner goes to 0; it fades in within the first 45 %; the old one steps back to `ScreenMotion.Under` (0.93,
  anchored at 30 % of its height). When the new screen has an element of the key, that element flies instead (§29). A touch older
  than 1.5 s does not count.
- **Back into it.** The view remembers that its screen grew out of an element of the screen before it (screen id and parameter). When
  it presents that screen again (any navigation: a tab, `nav.replace`, back), the screen on display goes back into the element (found
  again on the returning screen by its key where it is now, else where it was), closing its clip and fading out in its last third,
  while the returning screen comes forward from 0.93.
- **Turned back where it stands.** A change cut short by the next one ends where it would end, but where it stood is kept: when the
  next one goes the other way between the same screens (back while the screen grows, or the element touched again while the screen
  goes back into it), it starts at the point of its own time at which it is as open as the other was (`ScreenMotion.ReturnFrom`,
  `ScreenMotion.GrowFrom`) and runs only the time left; on iOS its layer animations begin that far in the past. A screen going back
  before it had fully shown keeps the opacity it had (`ScreenMotion.ShownAt`) until it fades. While a change runs,
  a navigation to a screen that has to load keeps the stage (no loading view in its place), so the coming screen can turn it.
- **From the side of a tab.** `XamlRView.EnterNext(direction)` before a navigation: the next screen slides in from 56 pt on the side of
  its tab (1: from the right, a tab further on; -1: from the left) while it fades in. Ignored when shared elements fly.
- **Pushed for a flight that does not happen.** A page is pushed in place, without the platform's slide, when the screen on display has shared elements (§29): a sliding page would carry them
  sideways. Whether any has its pair is known only when the pushed screen has come; when none has, that screen comes from the right as a tab further on does, instead of standing there at once.
  Going back, the page to be uncovered is known: without a pair on it the platform's own pop runs.
- **The clip on iOS** is a mask whose path both ends draw as the same figure (four sides and four corner curves, a corner never quite 0):
  Core Animation morphs between paths of other elements (a plain rectangle, UIKit's continuous corners) through blobs.
- **Timing and curve.** `ScreenMotion.Length` (350 ms, divided by `XamlRClientOptions.MotionSpeed`, §16); growth and slides on cubic-bezier(.22, 1, .3, 1) (quick out, a long soft
  landing), going back on cubic-bezier(.3, 0, .2, 1); `ScreenMotion.Bezier` evaluates any such curve.
- **Reduce motion.** With `XamlRClientOptions.ReduceMotion` the screens simply change places.
- **What is leaving.** `ScreenMotion.Leaving(element)`: the element stands on a screen a change is moving off. Such a screen may be
  put on the stage after the coming one (going back into an element) and so be loaded last; what it asks of the app around it (a bar,
  a title) is no longer the screen's. `ScreenMotion.Moving` also counts a screen that has just landed.
- **For the app's own changes.** `ScreenMotion.LastTouch()`: the element the person just touched to run an action — any action, not only a navigation — as the nearest
  one with an `xr:Shared` key (or the one given to `ScreenMotion.From`): the element, its bounds in the window, its corner, its key. An app that answers an action by changing what
  its window shows (a screen of another server in another view, a page of its own) grows that out of the touched element by itself; reading does not use the touch up, and a touch
  older than a moment answers null.
- Precedence when a screen comes: back into the element, out of the touched element, shared flights (§29), the tab's slide, the fade.

Tests: `ScreenMotionTests`.

## 33. Scroll effects: elements follow a scroller, a scroller stops at points (client)

Animations of §16 run when something happens (an element appears, is pressed, a value changes). A scroll effect is a different kind:
the value of a property **is a function of how far a scroller has moved**. A picture under a page shrinks and fades while the page goes
up, a large title fades out, a narrow header fades in, a scrim over the top edge appears — and everything goes back when the page goes
back down, at the speed of the finger, also when the finger stops halfway.

- **Markup (dialect 1.3).** On any element of the screen:
  `xr:Scroll.Source="page"` — the `x:Name` of a `ScrollView` or `CollectionView` of the same screen (not inside a template); the element
  may stand anywhere in the screen: inside the scroller, under it or over it.
  `xr:Scroll.Effect="…"` — what it does:
  ```
  effect := track ('&' track)*
  track  := PROPERTY '(' FROM '..' TO ':' stop (',' stop)* ')'      PROPERTY: Opacity | TranslateX | TranslateY | Scale
  stop   := PERCENT '%' VALUE
  ```
  `FROM..TO` is a range of the scroller's offset in device-independent units, the stops are places inside the range, the values in
  between are linear. Before the range the value of its start, after it the value of its end. A missing `0%` or `100%` stop is the
  element's own value (as a missing first or last keyframe in CSS): `Opacity(160..216: 100% 1)` on an element with `Opacity="0"` fades it
  in from 160 to 216. One track per property, at most 8 stops, ranges within 0..100 000, opacity 0..1, scale 0..10, translations within
  ±10 000. Scale turns around the element's `AnchorX`/`AnchorY`. Example, a picture of 440 under the page, anchored at its top:
  `xr:Scroll.Effect="Scale(0..216: 0% 1.14, 45% 1) & TranslateY(0..216: 45% -34, 100% -120) & Opacity(0..216: 45% 1, 62% 0.9, 100% 0)"`.
  On a `ScrollView`: `xr:Scroll.Snap="0, 100, 216"` — points it stops at (at most 16, going up). Released so that it would come to rest
  not further than half the last gap beyond the last point (one point: 64), it comes to rest on the nearest point; further down it
  scrolls freely.
- **Pulled down (dialect 1.4).** On a `ScrollView`: `xr:Scroll.Pull="60" xr:Action.Name="local.set" xr:Action.Parameter="find=true"` — a finger
  that comes down while the page stands at its top and goes 60 units down runs the scroller's action: once in a pull, while the finger is
  still down, with whatever the screen means by it (opens a search, asks for fresh data, shows what is behind the page). `RefreshView` is
  the platform's spinner and shows it; this shows nothing of its own. The distance is the finger's way (20..400), not the scroller's,
  which gives less the further it is pulled. A page flung to its top does nothing. iOS: the scroller's own pan is watched, and a page
  shorter than the screen gives way too (`AlwaysBounceVertical`); Android: the scroller's touches; elsewhere nothing happens. A client of
  an older dialect gets the page without it, so the same action should also be reachable by a touch. Lint: `lint/scroll-pull` (error),
  `lint/scroll-pull-target`, `lint/scroll-pull-without-action` (warnings).
- **Parsing and checks.** `ScrollEffect` and `ScrollSnap` (`Protocol/Animation/ScrollEffect.cs`) are shared by the client, the server's
  lint and the designer. `XamlLinter`: `lint/scroll-effect`, `lint/scroll-snap` (errors: the text does not parse), `lint/scroll-source`
  (error: not a name; warning: no such element outside templates, or it is not a `ScrollView`/`CollectionView`),
  `lint/scroll-effect-without-source`, `lint/scroll-source-without-effect`, `lint/scroll-snap-target` (warnings).
- **Decorative.** The three attributes are `XamlDialect.Decorative` since 1.3 (`XamlDialect.Version` is 1.3; screens still require
  `XamlDialect.DefaultRequired` 1.1): a client of dialect 1.1 or 1.2 gets the screen without them (`XamlDialect.ForClient`), not a
  fallback, and shows it without the effects — so the elements stand as their own values say (a header with `Opacity="0"` stays hidden).
- **Client.** `XamlR.Client.Xaml.Scroll` (attached properties `Scroll.Source`, `Scroll.Effect`, `Scroll.Snap`; C# code can set them with
  `Scroll.SetSource(view, "page")` and so on). An element finds its scroller by name when it is loaded or its parent changes, and follows
  nothing while it is off the screen. The scroller's `Scrolled` event (a `ScrollView` raises it on every frame it moves, also while it
  decelerates; a `CollectionView` with its `VerticalOffset`) sets the values directly: no server, no rules, no rebuilding of the markup.
  The values at rest are the element's own when the effect is first given (as the markup sets them), not those of the moment it finds
  its scroller, when the showing of the screen may be fading or moving it. An effect taken away (an empty binding, or one that does not parse) leaves the element as its own values say. `Scroll.OffsetOf(scroller)` is the offset counted from the
  resting top: on iOS a scroller that keeps the safe area clear (content inset) is at 0 at rest, as on the other platforms.
- **Stopping at points.** On iOS and Mac Catalyst the scroller's own target of deceleration is changed when the finger lifts
  (`UIScrollView.WillEndDragging`): the scroller glides to the point instead of stopping and then moving. Elsewhere (and on iOS if the
  scroller has a delegate of its own) it is taken to the point with `ScrollToAsync` once it stood still for 120 ms with no finger on it
  (Android watches the finger on the native view). `CollectionView` does not stop at points.
- **Less motion.** With `XamlRClientOptions.ReduceMotion` translation and scale stay at the element's own values; opacity still
  follows (a header still appears, a picture still fades away).

Tests: `ScrollEffectTests` (protocol), `ScrollTests` (client), `DialectTests` (server: a 1.2 client gets a screen with scroll effects
without them).

## 34. Deferred parts: what a control keeps off the page is not built (client)

A screen used to be built whole: the body of every closed sheet, every hidden layer of a picture, was made by `LoadFromXaml` together with what is seen, and `LoadFromXaml` is the largest part of showing a screen (stage 0 of the speed work: 300–700 ms on the iPhone simulator, growing with the number of elements). A control can now say which of its property elements holds content that it puts on the page only later: `[XamlRControl(..., Deferred = [nameof(Body)])]`, or `AddControl<T>("alias", d => d.Deferred("Body"))`. A deferred property is a property element too; the server and the designer see nothing new, and screens are written as before.

- **Cut on the client.** After the sanitizer and the rewrite, the loader cuts the content of each deferred property element out of the screen and puts `<Deferred Part="n" />` (`XamlR.Client.Xaml.Deferred`, a `ContentView`) in its place. The implicit content of a deferred content property (`[ContentProperty]`) is treated as its property element. The part keeps the screen's namespace declarations; parts inside parts are cut inner first. The sanitizer never sees `Deferred`: it is added after it and is not in the allow-list, so a server cannot write one.
- **Built when needed.** The content is built the first time the control puts the `Deferred` on the page (its parent is set), with `LoadFromXaml` into a `ContentView` of its own that sees the screen's own resources while it loads. A control keeps a deferred value off the page until it is needed: a sheet sets its body when it first opens. A part that still fails to load is left empty and logged; the screen itself was accepted whole before.
- **Left in place:** content inside a `DataTemplate`/`ControlTemplate` (made per item, later, outside the load of the screen), content holding a name used outside it or using a name defined outside it (a part has a name scope of its own: `xr:Scroll.Source` outside would not find a scroller inside it, nor the other way) and content using a `StaticResource` defined somewhere other than itself, the screen's own resources or the app's (a key of an element around it would not resolve in a part of its own). `x:Reference` needs no rule: the sanitizer rejects it.
- **Hidden by a rule.** An element that a `visible` rule of the screen hides (the rules the client runs, `xr:Rule.Visible` among them) is cut whole too: a `Deferred` with its name, its place in a `Grid`, `AbsoluteLayout` or `FlexLayout`, its `ZIndex`, `Margin`, `HorizontalOptions` and `VerticalOptions` (so its frame is the element's own) stands for it, hidden until the rule runs, and builds it the first time the rule shows it (the tabs of a screen: only the shown one is built). Left in place when it holds fewer than 12 elements (when shown, every part is one more load), sets `IsVisible` itself, has an `xr:Animate.*` of its own (the rule shows and hides the stand-in, which has no animation), `InputTransparent`/`CascadeInputTransparent` (the stand-in would take the touches) or any other attached property, or its name is used anywhere else in the screen (`xr:Scroll.Source`…), which would then find the stand-in. When no compiled rule governs it after all, the stand-in is shown, as the element was before the rule existed. The stand-in and the wrapper of its content are layouts that take no touches of their own (`InputTransparent`, not cascading): an element may place itself in its own code (a panel at the bottom of the page), and the stand-in, which knows only what the XAML says, is then larger than it. The element is told when the rule hides and shows it (its own `IsVisible` follows the stand-in's), so a control that acts on it still does.
- **Names and rules.** The names inside each part are known from the start. A name inside a part inside a part (a sheet in a closed tab) builds both. A rule on an element of a part not built yet (`xr:Rule.Visible` compiles to such rules) waits and applies when the part is built; any other search for such a name (`ReplaceNode`, `xr:Scroll.Source`) builds the part first. Built parts are searched like fragments inserted by `ReplaceNode`.
- **Measured** by `ScreenProbe`: `part.cut` counts the parts of a show, a `probe 'part' built` line tells what building one cost.

## 35. Held: an element held under the finger runs an action (client)

A touch runs an element's `xr:Action` (§3). A finger that **stays** on the element runs another one: what a long press does everywhere —
a menu of the thing, its settings, a mode in which things are moved.

- **Markup (dialect 1.5).** On any visual element: `xr:Hold.Name="nav.push" xr:Hold.Parameter="device.menu?id=7"` — the action and its
  parameter, as `xr:Action.Name` and `xr:Action.Parameter` are (the parameter may be a binding and is read when the action runs; in an
  item template the action gets the item and its index, §18). Any action a touch can run: `local.*`, `device.*`, `nav.*`, or one the
  server takes. There is no debounce and no optimistic pair: a hold is one deliberate act.
- **When.** The finger has been down for 450 ms (`Hold.Milliseconds`) and has not gone further than 10 units from where it came down
  (`Hold.Slop`). The action runs then, while the finger is still down, once a press. A disabled element (`IsEnabled`) is not held.
- **Not a tap as well.** The touch that held does not run an `xr:Action` of the element itself or of anything inside it (its
  `TapGestureRecognizer`, a button in it): neither when the finger lifts nor while it stays. The next touch is a touch again.
- **The page still scrolls.** A finger that moves on before the time is up is a scroll, as without the hold.
- **Out of the held element.** A `nav.push`/`nav.replace` run by a hold remembers the element as a touch does: the screen may grow out of
  it (§32).
- **Platforms.** iOS and Mac Catalyst: a `UILongPressGestureRecognizer` on the element's native view; once it has begun, UIKit gives the
  same finger neither to a tap of the view nor to a control inside it, so holding a button in a held card holds the card. Android: the
  native view's touches and a timer; a view that takes its own touches (a button) goes on taking them, any other takes the finger's
  coming down to hear where it goes — so what is under it no longer gets that touch, and a control inside the element that takes its
  touches itself keeps them (holding it does not hold the element around it: give it the same `xr:Hold`). Elsewhere nothing happens.
- **Decorative.** `Hold.Name` and `Hold.Parameter` are `XamlDialect.Decorative` since 1.5 (`XamlDialect.Version` is 1.5; screens still
  require `XamlDialect.DefaultRequired` 1.1): a client of an older dialect gets the screen without them (`XamlDialect.ForClient`) and
  shows it as before, so what a hold does should also be reachable another way.
- **Checks.** The sanitizer allows the two attributes; `XamlLinter`: `lint/action-name` (error: not an action name),
  `lint/hold-without-name`, `lint/hold-target` (warnings: a parameter with no action; on a gesture recognizer or a swipe item, which has
  no place of its own under the finger — the hold belongs on the element).
- **Client.** `XamlR.Client.Xaml.Hold` (attached properties `Hold.Name`, `Hold.Parameter`; C# code can set them with
  `Hold.SetName(view, "nav.push")`). The element follows its handler: the recognizer or the touch handler is put on each native view it
  gets and taken off the one it leaves.

Tests: `HoldTests` (protocol), `ActionTriggerTests` (client).

## 36. Exact type names

The runtime XAML inflater of MAUI looks up every type by its xmlns. The MAUI xmlns is mapped to several CLR namespaces, so for each use
of `Label` it tries them one after another, first as `LabelExtension`, and it keeps no answers. A screen pays for it once, a `DataTemplate`
for every item, because its content is inflated anew each time.

- **Rewrite.** When the client rewrites the aliases of controls (`XamlLoader.Rewrite`), it also writes the elements of the MAUI xmlns by
  their CLR namespace (`KnownTypes`): types derived from `Element` in `Microsoft.Maui.Controls` and `Microsoft.Maui.Controls.Shapes`,
  their property elements, and `{Binding …}`. Everything else (the root, templates, styles, setters, resource dictionaries, attached
  attributes) stays as the author wrote it: the inflater knows some of these by the MAUI xmlns itself.
- **`x:DataType`.** For every binding the inflater looks for `x:DataType` on each element up to the root. A screen has none (the sanitizer
  does not let it through), so an element with a binding gets `x:DataType` with a null, and the search ends there.
- **After the sanitizer.** The rewrite works on markup that is already sanitized; a screen from a server still may not name a CLR
  namespace. The cache keeps the sanitized text, not the rewritten one.

Tests: `KnownTypesTests` (client).

## 37. Rules whose values did not change are not evaluated again

Rules run after every value change (§3), and a screen may have a `calc` over a long list beside a text field: each letter typed built the
whole list anew only to find it the same. `RulesEngine` remembers for each rule what it read (the keys asked for during the evaluation)
and its result.

- **Skipped.** A rule none of whose keys changed since keeps its result. A `calc` rule also looks at its target: a value written there by
  someone else is replaced as before. Element rules apply the remembered result again, so an element built later gets it too.
- **Changes in place.** An object or a list inside a value can change without `ValueChanged` of its key (a two-way binding to a field of an
  item). A rule that read an object or a list is evaluated again after any such change.
- **Always evaluated.** Expressions with `today()`, `hour()`, `daysTo()` or `newid()`, and those that failed.

Order, passes and results are those of §3. Tests: `RulesEngineTests` (client).
