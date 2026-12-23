using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using XamlR.Client.Actions;
using XamlR.Client.Controls;
using XamlR.Client.Rendering;
using XamlR.Client.Transport;

namespace XamlR.Client;

/// <summary>
/// Fluent configuration returned by <c>UseXamlR(...)</c>:
/// <c>.AddInteractiveServer().AddInteractiveClient().AddDeviceActions().AddAction&lt;T&gt;().AddControl&lt;T&gt;("alias")</c>.
/// </summary>
public sealed class XamlRClientBuilder
{
    private string? _currentPack;

    internal XamlRClientBuilder(IServiceCollection services, XamlRClientFeatures features, MauiAppBuilder? appBuilder)
    {
        Services = services;
        Features = features;
        AppBuilder = appBuilder;
    }

    /// <summary>The application's service collection.</summary>
    public IServiceCollection Services { get; }

    /// <summary>
    /// The MAUI app builder when configured through <c>UseXamlR</c> (<see langword="null"/> with <c>AddXamlRClient</c>).
    /// Control packs use it for vendor setup, e.g. <c>builder.AppBuilder?.ConfigureSyncfusionCore()</c>.
    /// </summary>
    public MauiAppBuilder? AppBuilder { get; internal set; }

    internal XamlRClientFeatures Features { get; }

    /// <summary>
    /// Enables <see cref="Protocol.RenderMode.InteractiveServer"/>: a SignalR (WebSocket) connection to the hub with automatic
    /// reconnect and <c>Resume</c>. Screens the server renders in this mode send events over the hub and receive pushes.
    /// </summary>
    public XamlRClientBuilder AddInteractiveServer()
    {
        if (!Features.InteractiveServer)
        {
            Features.InteractiveServer = true;
            Services.TryAddSingleton<SignalRTransport>();
        }

        return this;
    }

    /// <summary>
    /// Enables <see cref="Protocol.RenderMode.InteractiveClient"/>: declarative rules (<c>visible</c>, <c>enabled</c>, <c>calc</c>,
    /// <c>validate</c>) evaluated on the device and the built-in <c>local.*</c> actions (<c>set</c>, <c>toggle</c>, <c>inc</c> and the list actions).
    /// </summary>
    public XamlRClientBuilder AddInteractiveClient()
    {
        if (!Features.InteractiveClient)
        {
            Features.InteractiveClient = true;
            Services.AddSingleton<IActionHandler, LocalActionHandler>();
        }

        return this;
    }

    /// <summary>
    /// Adds the built-in device actions <c>device.call</c>, <c>device.openUrl</c>, <c>device.share</c>, <c>device.camera</c>,
    /// <c>device.clipboard</c> and <c>device.geo</c>, implemented with .NET MAUI Essentials (replaceable via <see cref="IDeviceServices"/>).
    /// </summary>
    public XamlRClientBuilder AddDeviceActions()
    {
        if (!Features.DeviceActions)
        {
            Features.DeviceActions = true;
            Services.TryAddSingleton<IDeviceServices, MauiDeviceServices>();
            Services.AddSingleton<IActionHandler, DeviceActionHandler>();
        }

        return this;
    }

    /// <summary>
    /// Registers a custom client action handler (normally for <c>device.*</c> or <c>local.*</c> names). Custom handlers
    /// take precedence over built-in handlers for the same name.
    /// </summary>
    /// <typeparam name="THandler">Handler type, created by dependency injection as a singleton.</typeparam>
    public XamlRClientBuilder AddAction<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>()
        where THandler : class, IActionHandler
    {
        Services.AddSingleton<IActionHandler, THandler>();
        Services.AddSingleton(new CustomActionHandlerMarker(typeof(THandler)));
        return this;
    }

    /// <summary>
    /// Registers a custom control usable in server XAML as <c>&lt;c:alias /&gt;</c> (namespace
    /// <c>http://schemas.xamlr.dev/xaml/2026/controls</c>). The alias is announced in <c>ClientHello.SupportedControls</c>,
    /// allowed by the client sanitizer and rewritten to the CLR type before loading. The members the XAML loader needs are
    /// preserved for trimming. Attributes on the control must still be on the sanitizer's attribute allow-list
    /// (extend it with <see cref="XamlRClientOptions.ConfigureSanitizer"/> if needed).
    /// </summary>
    /// <typeparam name="TControl">A public, non-nested, non-generic <see cref="BindableObject"/> type with a public parameterless constructor.</typeparam>
    /// <param name="alias">Element name used in XAML: a letter followed by letters, digits, <c>_</c> or <c>-</c> (max 64).</param>
    public XamlRClientBuilder AddControl<[DynamicallyAccessedMembers(ControlRegistry.ControlMemberTypes)] TControl>(string alias)
        where TControl : BindableObject, new() => AddControl<TControl>(alias, null);

    /// <summary>
    /// Registers a custom control with its own allow-list, for controls with vendor-specific attributes or nested property
    /// elements: <c>AddControl&lt;SfDataGrid&gt;("datagrid", d =&gt; d.Attributes("AutoGenerateColumnsMode").PropertyElements("Columns"))</c>.
    /// Children of property elements must themselves be allowed (register column types as their own aliases).
    /// </summary>
    /// <typeparam name="TControl">A public, non-nested, non-generic <see cref="BindableObject"/> type with a public parameterless constructor.</typeparam>
    /// <param name="alias">Element name used in XAML: a letter followed by letters, digits, <c>_</c> or <c>-</c> (max 64).</param>
    /// <param name="configure">Per-control allow-lists and designer metadata; <see langword="null"/> allows the common attributes only.</param>
    public XamlRClientBuilder AddControl<[DynamicallyAccessedMembers(ControlRegistry.ControlMemberTypes)] TControl>(string alias, Action<ControlDescriptorBuilder>? configure)
        where TControl : BindableObject, new()
    {
        Services.AddSingleton(ControlRegistration.Create<TControl>(alias, configure, _currentPack));
        return this;
    }

    /// <summary>
    /// Registers a control marked with <see cref="XamlRControlAttribute"/>: the alias, version and designer metadata come from the
    /// attribute, the allowed attributes from the control's public <see cref="BindableProperty"/> fields. Trimming-safe.
    /// <code>builder.UseXamlR("https://api.example.com").AddControl&lt;VideoCard&gt;();</code>
    /// </summary>
    /// <typeparam name="TControl">A public, non-nested, non-generic <see cref="BindableObject"/> with a public parameterless constructor and the attribute.</typeparam>
    public XamlRClientBuilder AddControl<[DynamicallyAccessedMembers(ControlRegistry.ControlMemberTypes)] TControl>()
        where TControl : BindableObject, new()
    {
        Services.AddSingleton(ControlRegistration.FromAttribute<TControl>(null, _currentPack));
        return this;
    }

    /// <summary>
    /// Registers every public control of <paramref name="assembly"/> marked with <see cref="XamlRControlAttribute"/> (see
    /// <see cref="AddControl{TControl}()"/>). Uses reflection over the assembly's types, so it is <b>not</b> trimming-safe: in a trimmed
    /// (Release) app the trimmer may remove controls or members it cannot see being used. Prefer the generated
    /// <c>AddXamlRControls()</c> or <see cref="AddControl{TControl}()"/> per control there.
    /// </summary>
    /// <param name="assembly">Assembly to scan, e.g. <c>typeof(App).Assembly</c>.</param>
    [RequiresUnreferencedCode("Scans the assembly with reflection; controls and their members may be trimmed. Use AddControl<T>() or the generated AddXamlRControls() in trimmed apps.")]
    public XamlRClientBuilder AddControlsFromAssembly(System.Reflection.Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        foreach (var type in assembly.GetExportedTypes().OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            if (type.IsDefined(typeof(XamlRControlAttribute), inherit: false))
            {
                Services.AddSingleton(ControlRegistration.FromAttribute(type, null, _currentPack));
            }
        }

        return this;
    }

    /// <summary>
    /// Adds a control pack: it registers its controls (tagged with the pack name for
    /// <see cref="ControlRegistry.ExportManifest"/>) and performs any vendor setup on <see cref="AppBuilder"/>.
    /// </summary>
    /// <param name="pack">The pack.</param>
    public XamlRClientBuilder AddControlPack(IControlPack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        if (_currentPack is not null)
        {
            throw new InvalidOperationException("XamlR: control packs cannot add other packs.");
        }

        _currentPack = pack.Name;
        try
        {
            pack.Register(this);
        }
        finally
        {
            _currentPack = null;
        }

        Services.AddSingleton(pack);
        return this;
    }

    /// <summary>Adds a control pack created with its parameterless constructor (see <see cref="AddControlPack(IControlPack)"/>).</summary>
    /// <typeparam name="TPack">Pack type.</typeparam>
    public XamlRClientBuilder AddControlPack<TPack>()
        where TPack : IControlPack, new() => AddControlPack(new TPack());

    /// <summary>
    /// Registers the small built-in control library: <c>card</c> (<see cref="XamlRCard"/>), <c>badge</c>
    /// (<see cref="XamlRBadge"/>) and <c>field</c> (<see cref="XamlRField"/>).
    /// </summary>
    public XamlRClientBuilder AddBuiltInControls()
    {
        AddControl<XamlRCard>("card");
        AddControl<XamlRBadge>("badge");
        AddControl<XamlRField>("field");
        return this;
    }
}

/// <summary>
/// A set of custom controls registered together, typically a wrapper around a third-party control vendor package
/// (e.g. Syncfusion). Add it with <c>AddControlPack&lt;TPack&gt;()</c>; export its manifest for the server with
/// <see cref="ControlRegistry.ExportManifest"/>.
/// </summary>
public interface IControlPack
{
    /// <summary>Pack name, used as the manifest name (e.g. <c>syncfusion</c>).</summary>
    string Name { get; }

    /// <summary>Pack version (semver), used as the manifest version.</summary>
    string Version { get; }

    /// <summary>
    /// Registers the pack's controls with <see cref="XamlRClientBuilder.AddControl{TControl}(string, Action{ControlDescriptorBuilder})"/>
    /// and performs vendor setup on <see cref="XamlRClientBuilder.AppBuilder"/> when needed.
    /// </summary>
    /// <param name="builder">The XamlR builder.</param>
    void Register(XamlRClientBuilder builder);
}

/// <summary>Which optional features were enabled on the builder.</summary>
internal sealed class XamlRClientFeatures
{
    public bool InteractiveServer { get; set; }

    public bool InteractiveClient { get; set; }

    public bool DeviceActions { get; set; }
}

/// <summary>Marks handler types registered with <c>AddAction&lt;T&gt;()</c> so they win over built-ins.</summary>
internal sealed class CustomActionHandlerMarker(Type handlerType)
{
    public Type HandlerType { get; } = handlerType;
}
