# Custom and third-party controls in server-driven XAML

XamlR's XAML dialect is an allow-list (ARCHITECTURE §3). Your own controls and vendor controls (Syncfusion, Telerik,
DevExpress, in-house libraries) have their own element names, attributes and nested property elements, so the app declares
them. Since ARCHITECTURE §20 this needs **no JSON manifest**:

1. **Client**: mark the control with `[XamlRControl("alias")]` and register it (`AddControl<T>()`, the generated
   `AddXamlRControls()` or `AddControlsFromAssembly(...)`). The allowed attributes are the control's public
   `BindableProperty` fields. Vendor types you cannot annotate are registered with `AddControl<T>("alias", d => ...)`.
2. **Hello**: the app sends the descriptors (alias, attributes, property elements, URL attributes, version) in
   `ClientHello.Controls`. The server sanitizes that session's XAML with them, and the designer palette learns them.
3. **Versions**: bump `Version` when a control changes; screens require a minimum with `xr:Meta.RequiresControls="alias@2"`,
   older apps get the screen's fallback (file variant) or `unsupported`.

The client's own sanitizer stays authoritative: whatever the server believes, the device only loads aliases and attributes it
registered itself. XamlR never references vendor packages: the pack lives in your app (or in a small
`YourCompany.XamlR.Syncfusion` library) next to the vendor package.

## 1. Your own control

```csharp
[XamlRControl("video-card", Version = "2", Category = "Media")]
public sealed class VideoCard : ContentView
{
    public static readonly BindableProperty TitleProperty = BindableProperty.Create(nameof(Title), typeof(string), typeof(VideoCard));
    public static readonly BindableProperty CoverProperty = BindableProperty.Create(nameof(Cover), typeof(ImageSource), typeof(VideoCard));

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public ImageSource Cover { get => (ImageSource)GetValue(CoverProperty); set => SetValue(CoverProperty, value); }
}

// MauiProgram.cs — pick one:
builder.UseXamlR("https://api.example.com").AddControl<VideoCard>();        // one line per control, trimming-safe
builder.UseXamlR("https://api.example.com").AddXamlRControls();          // every [XamlRControl] of the app, generated, trimming-safe
builder.UseXamlR("https://api.example.com").AddControlsFromAssembly(typeof(App).Assembly); // reflection, NOT trimming-safe
```

```xml
<c:video-card Title="{Binding [title]}" Cover="https://cdn.example.com/1.jpg" />
```

Derivation rules: every public static `XxxProperty` field of type `BindableProperty` declared by the control or by a non-MAUI
base class, with a public `Xxx` property, becomes an allowed attribute; `ImageSource` and `Uri` properties become URL attributes
(literal https or bundled file names only). Fine-tune on the attribute (`Exclude`, `Attributes`, `PropertyElements`,
`UrlAttributes`, `InheritCommonAttributes`) or on properties (`[XamlRIgnore]`, `[XamlRUrl]`,
`[XamlRPropertyElement]`). Properties inherited from MAUI (`BackgroundColor`, ...) stay governed by the common allow-list.

`AddXamlRControls()` is produced by the `XamlR.Client.Generators` source generator, which ships inside the
`XamlR.Client` package; it emits plain `AddControl<T>()` calls, so the trimmer sees every control.
`AddControlsFromAssembly` is marked `[RequiresUnreferencedCode]` (like reflection-based System.Text.Json): fine for debug builds
and tests, avoid it in trimmed Release apps.

## 2. The working example in this repository

`samples/XamlR.Sample.Controls` is a stand-in "vendor" library with real MAUI controls, each marked with
`[XamlRControl]`:

| Alias | Type | Allow-list beyond the common attributes |
|---|---|---|
| `rating` | `RatingView` | its bindable properties (`StarSize`, `Value`, `Maximum`, `Color`, `IsReadOnly`) |
| `datatable` | `DataTable` | property element `Columns` (from the attribute) |
| `datatable-column` | `DataTableColumn` | `Title`, `Field`, `Width` |

```csharp
public sealed class SampleControlPack : IControlPack
{
    public string Name => "sample";
    public string Version => "1.0.0";

    public void Register(XamlRClientBuilder builder) => builder
        .AddControl<RatingView>()
        .AddControl<DataTable>()
        .AddControl<DataTableColumn>();
}
```

```xml
<ContentView xmlns="http://schemas.microsoft.com/dotnet/2021/maui"
             xmlns:c="http://schemas.xamlr.dev/xaml/2026/controls">
  <VerticalStackLayout>
    <c:rating Value="{Binding Values[rating], Mode=TwoWay}" StarSize="28" />
    <c:datatable ItemsSource="{Binding Values[items]}">
      <c:datatable.Columns>
        <c:datatable-column Title="Product" Field="name" Width="2*" />
        <c:datatable-column Title="Qty" Field="qty" Width="Auto" />
      </c:datatable.Columns>
    </c:datatable>
  </VerticalStackLayout>
</ContentView>
```

The sample server registers nothing for these controls: it learns them from the MAUI sample's hello.

## 3. Wrapping Syncfusion (illustrative, not compiled in this repository)

Vendor types cannot carry your attribute, so a pack registers them with explicit allow-lists and performs the vendor setup:

```csharp
using Syncfusion.Maui.Core.Hosting;
using Syncfusion.Maui.DataGrid;
using Syncfusion.Maui.Inputs;
using XamlR.Client;

public sealed class SyncfusionControlPack : IControlPack
{
    public string Name => "syncfusion";
    public string Version => "1.0.0";

    public void Register(XamlRClientBuilder builder)
    {
        // Vendor setup on the MAUI builder (handlers, licensing). AppBuilder is null only with AddXamlRClient().
        builder.AppBuilder?.ConfigureSyncfusionCore();

        builder
            .AddControl<SfDataGrid>("datagrid", d => d
                .Attributes("AutoGenerateColumnsMode", "ColumnWidthMode", "SelectionMode", "GridLinesVisibility",
                            "HeaderRowHeight", "RowHeight", "AllowSorting")
                .PropertyElements("Columns")
                .Category("Data")
                .Description("Syncfusion data grid"))
            // Children of a property element must be allowed themselves: register each column type as its own alias.
            .AddControl<DataGridTextColumn>("datagrid-text-column", d => d.Attributes("MappingName", "HeaderText", "Format"))
            .AddControl<DataGridNumericColumn>("datagrid-numeric-column", d => d.Attributes("MappingName", "HeaderText", "Format"))
            .AddControl<SfComboBox>("combobox", d => d.Attributes("DisplayMemberPath", "TextMemberPath", "IsEditable"));
    }
}

// MauiProgram.cs
builder.UseXamlR("https://api.example.com").AddControlPack<SyncfusionControlPack>();
```

```xml
<c:datagrid ItemsSource="{Binding Values[orders]}" ColumnWidthMode="Fill" AllowSorting="True">
  <c:datagrid.Columns>
    <c:datagrid-text-column MappingName="number" HeaderText="Order" />
    <c:datagrid-numeric-column MappingName="total" HeaderText="Total" Format="C" />
  </c:datagrid.Columns>
</c:datagrid>
```

Items in `Values[...]` lists are `ValueBag`s (string indexer), so use grid columns that read by key (a dictionary-aware value
converter, or project the data on the server into flat keys). Event-handler attributes stay forbidden; route interactions
through `Command`/`xr:Action`.

## 4. Server and designer

Nothing to register: descriptors arrive in hello. The server

- sanitizes each session's XAML with that session's descriptors (a manifest registered on the server wins for the same alias);
- caps what it accepts (≤ 256 controls per hello, ≤ 64 attributes, ≤ 32 property elements, names ≤ 128 characters, a parseable
  version; invalid entries are dropped);
- while `o.LearnControlsFromClients` is on (**default off**) also remembers them (at most 512 aliases, newest version wins), compiles
  stored and file screens with them, so a screen using `<c:video-card>` is served once an app that has it said hello, and shows them
  in the designer manifest as the pack `apps`. Any client, anonymous ones included, can add entries there, so enable it for
  development or a trusted fleet and register a manifest (below) in production.

A manifest is still supported when the server or the designer must know controls before any app connects:

```csharp
var json = registry.ExportManifestJson("syncfusion", "1.0.0", pack: "syncfusion"); // client side, once
builder.Services.AddXamlR().AddControlManifest("Controls/syncfusion.controls.json"); // server side
```

## 5. Rules and pitfalls

- **Aliases**: a letter, then letters, digits, `_` or `-` (max 64), no dots. They are rewritten to `clr-namespace` prefixes after
  sanitization, so the CLR type must be public, non-nested and non-generic with a public parameterless constructor.
- **Trimming/NativeAOT**: `AddControl<T>` (both forms) carries `[DynamicallyAccessedMembers]` (public constructor, properties,
  fields, methods, events) so the members the runtime XAML loader needs survive trimming. Types that are only reachable *inside*
  a control (e.g. a column collection type) need their own preservation (`[DynamicDependency]`), as `DataTable` does for
  `DataTableColumnCollection`.
- **URLs**: image/URL attributes must be literal https URLs (or bundled file names); bindings are not allowed there.
- **Common attributes**: `InheritCommonAttributes = false` restricts a control to exactly its own list.
- **Versions**: bump the control's `Version` whenever screens could notice the change and gate screens with `alias@version`.
- **Deferred content** (ARCHITECTURE §34): `Deferred = [nameof(Body)]` on the attribute (or `d.Deferred("Body")`) lets the client
  build that property element's content only when the control first puts it on the page. The control must keep the value off the
  page until then (set it as content when the sheet opens, the layer is first shown); the value it receives is a `Deferred`
  standing for the content, which builds it as soon as it gets a parent.
