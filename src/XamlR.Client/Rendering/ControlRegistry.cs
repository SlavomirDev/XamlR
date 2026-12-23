using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json;
using XamlR.Protocol;
using XamlR.Protocol.Serialization;
using XamlR.Protocol.Xaml;

namespace XamlR.Client.Rendering;

/// <summary>A custom control registered with <c>AddControl&lt;T&gt;("alias")</c>.</summary>
public sealed class ControlRegistration
{
    private ControlRegistration(XamlControlDescriptor descriptor, [DynamicallyAccessedMembers(ControlRegistry.ControlMemberTypes)] Type controlType, string? pack, IReadOnlySet<string> deferred)
    {
        Descriptor = descriptor;
        Deferred = deferred;
        ControlType = controlType;
        Pack = pack;
    }

    /// <summary>Element name used in XAML (<c>&lt;c:alias /&gt;</c>).</summary>
    public string Alias => Descriptor.Alias;

    /// <summary>The allow-list entry for the sanitizer, the server and the designer.</summary>
    public XamlControlDescriptor Descriptor { get; }

    /// <summary>The control type.</summary>
    [DynamicallyAccessedMembers(ControlRegistry.ControlMemberTypes)]
    public Type ControlType { get; }

    /// <summary>Name of the control pack that registered the control, if any.</summary>
    public string? Pack { get; }

    /// <summary>Property elements built only when the control first puts their content on the page (ARCHITECTURE §34); client-side only.</summary>
    public IReadOnlySet<string> Deferred { get; }

    /// <summary>The control's content property (<c>[ContentProperty]</c>), if any: its implicit content may be deferred too.</summary>
    internal string? ContentProperty => _contentProperty ??= (Attribute.GetCustomAttribute(ControlType, typeof(ContentPropertyAttribute), inherit: true) as ContentPropertyAttribute)?.Name ?? "";

    private string? _contentProperty;

    /// <summary>Creates a registration after validating the alias and the type.</summary>
    /// <typeparam name="TControl">A public, non-nested, non-generic <see cref="BindableObject"/> with a public parameterless constructor.</typeparam>
    /// <param name="alias">Alias: a letter followed by letters, digits, <c>_</c> or <c>-</c> (max 64; see <see cref="XamlSanitizerOptions.IsValidAlias"/>).</param>
    /// <param name="configure">Optional per-control allow-lists (extra attributes, property elements, URL attributes, designer metadata).</param>
    /// <param name="pack">Control pack name, when registered by a pack.</param>
    public static ControlRegistration Create<[DynamicallyAccessedMembers(ControlRegistry.ControlMemberTypes)] TControl>(
        string alias, Action<ControlDescriptorBuilder>? configure = null, string? pack = null)
        where TControl : BindableObject, new()
    {
        if (!XamlSanitizerOptions.IsValidAlias(alias))
        {
            throw new ArgumentException($"XamlR: control alias '{alias}' must be a letter followed by letters, digits, '_' or '-' (max 64).", nameof(alias));
        }

        var type = typeof(TControl);
        if (!type.IsPublic || type.IsNested || type.IsGenericType || string.IsNullOrEmpty(type.Namespace))
        {
            throw new ArgumentException($"XamlR: control type {type.FullName} must be public, non-nested, non-generic and in a namespace.", nameof(TControl));
        }

        var builder = new ControlDescriptorBuilder(alias);
        configure?.Invoke(builder);
        return new ControlRegistration(builder.Build(), type, pack, builder.BuildDeferred());
    }

    /// <summary>
    /// Creates a registration from the control's <see cref="XamlRControlAttribute"/>: alias, version and designer metadata from the
    /// attribute, allowed attributes from the public <see cref="BindableProperty"/> fields (see the attribute for the rules).
    /// </summary>
    /// <typeparam name="TControl">A public, non-nested, non-generic <see cref="BindableObject"/> with a public parameterless constructor and the attribute.</typeparam>
    /// <param name="configure">Optional additions to the derived allow-list.</param>
    /// <param name="pack">Control pack name, when registered by a pack.</param>
    /// <exception cref="ArgumentException">The type has no <see cref="XamlRControlAttribute"/> or is not usable.</exception>
    public static ControlRegistration FromAttribute<[DynamicallyAccessedMembers(ControlRegistry.ControlMemberTypes)] TControl>(
        Action<ControlDescriptorBuilder>? configure = null, string? pack = null)
        where TControl : BindableObject, new() => FromAttribute(typeof(TControl), configure, pack);

    /// <summary>Non-generic <see cref="FromAttribute{TControl}"/>; the type must keep its public members for trimming.</summary>
    /// <param name="controlType">Control type.</param>
    /// <param name="configure">Optional additions to the derived allow-list.</param>
    /// <param name="pack">Control pack name.</param>
    public static ControlRegistration FromAttribute(
        [DynamicallyAccessedMembers(ControlRegistry.ControlMemberTypes)] Type controlType, Action<ControlDescriptorBuilder>? configure = null, string? pack = null)
    {
        ArgumentNullException.ThrowIfNull(controlType);
        var attribute = (XamlRControlAttribute?)Attribute.GetCustomAttribute(controlType, typeof(XamlRControlAttribute), inherit: false)
            ?? throw new ArgumentException($"XamlR: {controlType.FullName} has no [XamlRControl(\"alias\")] attribute; use AddControl<T>(\"alias\") instead.", nameof(controlType));
        if (!XamlSanitizerOptions.IsValidAlias(attribute.Alias))
        {
            throw new ArgumentException($"XamlR: control alias '{attribute.Alias}' of {controlType.FullName} must be a letter followed by letters, digits, '_' or '-' (max 64).", nameof(controlType));
        }

        if (!typeof(BindableObject).IsAssignableFrom(controlType) || controlType.IsAbstract || !controlType.IsPublic || controlType.IsNested
            || controlType.IsGenericType || string.IsNullOrEmpty(controlType.Namespace) || controlType.GetConstructor(Type.EmptyTypes) is null)
        {
            throw new ArgumentException($"XamlR: control type {controlType.FullName} must be a public, non-nested, non-generic, non-abstract BindableObject in a namespace with a public parameterless constructor.", nameof(controlType));
        }

        if (attribute.Version is not null && !ProtocolVersion.TryParse(attribute.Version, out _))
        {
            throw new ArgumentException($"XamlR: version '{attribute.Version}' of control '{attribute.Alias}' is not a version (e.g. 2 or 1.3).", nameof(controlType));
        }

        var builder = new ControlDescriptorBuilder(attribute.Alias)
            .InheritCommonAttributes(attribute.InheritCommonAttributes);
        if (attribute.Category is not null)
        {
            builder.Category(attribute.Category);
        }

        if (attribute.Description is not null)
        {
            builder.Description(attribute.Description);
        }

        var exclude = new HashSet<string>(attribute.Exclude ?? [], StringComparer.Ordinal);
        var properties = controlType.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        foreach (var field in controlType.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy).OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            if (field.FieldType != typeof(BindableProperty) || !field.Name.EndsWith("Property", StringComparison.Ordinal) || field.Name.Length <= "Property".Length
                || field.DeclaringType?.Assembly.GetName().Name?.StartsWith("Microsoft.Maui", StringComparison.Ordinal) != false)
            {
                continue;
            }

            var name = field.Name[..^"Property".Length];
            var property = properties.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.Ordinal));
            if (property is null || exclude.Contains(name) || property.IsDefined(typeof(XamlRIgnoreAttribute), inherit: true))
            {
                continue;
            }

            if (property.IsDefined(typeof(XamlRPropertyElementAttribute), inherit: true))
            {
                builder.PropertyElements(name);
            }
            else if (typeof(ImageSource).IsAssignableFrom(property.PropertyType) || property.PropertyType == typeof(Uri) || property.IsDefined(typeof(XamlRUrlAttribute), inherit: true))
            {
                builder.UrlAttributes(name);
            }
            else
            {
                builder.Attributes(name);
            }
        }

        builder.Attributes(attribute.Attributes ?? []);
        builder.PropertyElements(attribute.PropertyElements ?? []);
        builder.UrlAttributes(attribute.UrlAttributes ?? []);
        builder.Deferred(attribute.Deferred ?? []);
        configure?.Invoke(builder);
        var descriptor = builder.Build();
        descriptor.Version = attribute.Version;
        return new ControlRegistration(descriptor, controlType, pack, builder.BuildDeferred());
    }
}

/// <summary>
/// Fluent per-control allow-list used by <c>AddControl&lt;T&gt;("alias", d =&gt; d.Attributes(...).PropertyElements(...))</c>.
/// Everything not listed stays forbidden; the common MAUI attributes are allowed unless <see cref="InheritCommonAttributes"/> is turned off.
/// </summary>
public sealed class ControlDescriptorBuilder
{
    private readonly XamlControlDescriptor _descriptor;
    private readonly HashSet<string> _deferred = new(StringComparer.Ordinal);

    internal ControlDescriptorBuilder(string alias)
    {
        _descriptor = new XamlControlDescriptor { Alias = alias };
    }

    /// <summary>Allows additional attributes (property names) on the control, e.g. <c>MappingName</c>.</summary>
    /// <param name="names">Property names.</param>
    public ControlDescriptorBuilder Attributes(params string[] names) => AddTo(_descriptor.Attributes, names);

    /// <summary>Allows property elements <c>&lt;c:alias.Property&gt;</c>, e.g. <c>Columns</c>.</summary>
    /// <param name="names">Property names.</param>
    public ControlDescriptorBuilder PropertyElements(params string[] names) => AddTo(_descriptor.PropertyElements, names);

    /// <summary>Marks attributes that hold URLs/image sources; they must be literal https URLs (or bundled file names).</summary>
    /// <param name="names">Property names.</param>
    public ControlDescriptorBuilder UrlAttributes(params string[] names)
    {
        AddTo(_descriptor.UrlAttributes, names);
        return AddTo(_descriptor.Attributes, names);
    }

    /// <summary>Whether the common MAUI attribute allow-list applies too (default <see langword="true"/>).</summary>
    /// <param name="inherit">Inherit the common attributes.</param>
    public ControlDescriptorBuilder InheritCommonAttributes(bool inherit = true)
    {
        _descriptor.InheritCommonAttributes = inherit;
        return this;
    }

    /// <summary>Designer palette category.</summary>
    /// <param name="category">Category, e.g. <c>Data</c>.</param>
    public ControlDescriptorBuilder Category(string category)
    {
        _descriptor.Category = category;
        return this;
    }

    /// <summary>Designer description.</summary>
    /// <param name="description">Short description.</param>
    public ControlDescriptorBuilder Description(string description)
    {
        _descriptor.Description = description;
        return this;
    }

    /// <summary>
    /// Property elements whose content is built only when the control first puts it on the page, e.g. the body of a closed sheet
    /// (ARCHITECTURE §34). Each is allowed as a property element too. Client-side only: the server and the designer see a property element.
    /// </summary>
    /// <param name="names">Property names.</param>
    public ControlDescriptorBuilder Deferred(params string[] names)
    {
        PropertyElements(names);
        _deferred.UnionWith(names);
        return this;
    }

    internal XamlControlDescriptor Build() => _descriptor.Clone();

    internal IReadOnlySet<string> BuildDeferred() => new HashSet<string>(_deferred, StringComparer.Ordinal);

    private ControlDescriptorBuilder AddTo(List<string> list, string[] names)
    {
        ArgumentNullException.ThrowIfNull(names);
        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsWhiteSpace) || name.Contains(':', StringComparison.Ordinal))
            {
                throw new ArgumentException($"XamlR: '{name}' is not a valid property name for control '{_descriptor.Alias}'.", nameof(names));
            }

            if (!list.Contains(name, StringComparer.Ordinal))
            {
                list.Add(name);
            }
        }

        return this;
    }
}

/// <summary>Registered custom controls by alias.</summary>
public sealed class ControlRegistry
{
    /// <summary>Members of a control type the runtime XAML loader reaches by reflection; preserved for trimming.</summary>
    public const DynamicallyAccessedMemberTypes ControlMemberTypes =
        DynamicallyAccessedMemberTypes.PublicParameterlessConstructor |
        DynamicallyAccessedMemberTypes.PublicProperties |
        DynamicallyAccessedMemberTypes.PublicFields |
        DynamicallyAccessedMemberTypes.PublicMethods |
        DynamicallyAccessedMemberTypes.PublicEvents;

    private readonly Dictionary<string, ControlRegistration> _byAlias = new(StringComparer.Ordinal);

    /// <summary>Creates the registry. Used by dependency injection.</summary>
    /// <param name="registrations">Registrations; a duplicate alias with a different type is an error.</param>
    public ControlRegistry(IEnumerable<ControlRegistration> registrations)
    {
        ArgumentNullException.ThrowIfNull(registrations);
        foreach (var registration in registrations)
        {
            if (_byAlias.TryGetValue(registration.Alias, out var existing))
            {
                if (existing.ControlType != registration.ControlType)
                {
                    throw new InvalidOperationException(
                        $"XamlR: control alias '{registration.Alias}' is registered for both {existing.ControlType.FullName} and {registration.ControlType.FullName}.");
                }

                continue;
            }

            _byAlias.Add(registration.Alias, registration);
        }
    }

    /// <summary>Registered aliases, for <c>ClientHello.SupportedControls</c> and the client sanitizer.</summary>
    public IReadOnlyCollection<string> Aliases => _byAlias.Keys.Order(StringComparer.Ordinal).ToArray();

    /// <summary>All registrations, ordered by alias.</summary>
    public IReadOnlyList<ControlRegistration> Registrations => _byAlias.Values.OrderBy(r => r.Alias, StringComparer.Ordinal).ToArray();

    /// <summary>Finds a registration by alias.</summary>
    /// <param name="alias">Alias.</param>
    /// <param name="registration">The registration when found.</param>
    public bool TryGet(string alias, [NotNullWhen(true)] out ControlRegistration? registration) => _byAlias.TryGetValue(alias, out registration);

    /// <summary>
    /// Exports the registered controls as a <see cref="ControlManifest"/> for the server (<c>AddControlManifest</c>) and the designer.
    /// </summary>
    /// <param name="name">Manifest (pack) name.</param>
    /// <param name="version">Manifest version.</param>
    /// <param name="pack">Only controls registered by this pack; <see langword="null"/> exports every control.</param>
    public ControlManifest ExportManifest(string name, string version, string? pack = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(version);
        return new ControlManifest
        {
            Name = name,
            Version = version,
            Controls = Registrations.Where(r => pack is null || r.Pack == pack).Select(r => r.Descriptor.Clone()).ToList(),
        };
    }

    /// <summary>Exports <see cref="ExportManifest"/> as indented JSON (the <c>*.controls.json</c> format).</summary>
    /// <param name="name">Manifest (pack) name.</param>
    /// <param name="version">Manifest version.</param>
    /// <param name="pack">Only controls registered by this pack; <see langword="null"/> exports every control.</param>
    public string ExportManifestJson(string name, string version, string? pack = null) =>
        ToJson(ExportManifest(name, version, pack));

    /// <summary>Serializes a manifest with the protocol's source-generated JSON metadata (indented).</summary>
    /// <param name="manifest">Manifest.</param>
    public static string ToJson(ControlManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var options = new JsonSerializerOptions(XamlRJsonContext.Default.Options) { WriteIndented = true };
        return JsonSerializer.Serialize(manifest, (System.Text.Json.Serialization.Metadata.JsonTypeInfo<ControlManifest>)options.GetTypeInfo(typeof(ControlManifest)));
    }
}
