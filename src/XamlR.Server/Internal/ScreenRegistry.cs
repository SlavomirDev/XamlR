using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using XamlR.Protocol;

namespace XamlR.Server.Internal;

/// <summary>A registered screen variant.</summary>
internal sealed class ScreenDescriptor
{
    private readonly RenderMode? _attributeMode;
    private readonly ScreenLifetime? _attributeLifetime;
    private readonly string? _attributeMinVersion;
    private readonly IReadOnlyList<string>? _attributeActions;

    public ScreenDescriptor(string id, Type type)
    {
        Id = id;
        Type = type;
        _attributeMode = type.GetCustomAttribute<RenderModeAttribute>()?.Mode;
        _attributeLifetime = type.GetCustomAttribute<ScreenLifetimeAttribute>()?.Lifetime;
        _attributeMinVersion = type.GetCustomAttribute<MinAppVersionAttribute>()?.Version;
        _attributeActions = type.GetCustomAttribute<RequiresActionsAttribute>()?.Actions;
        Authorize = type.GetCustomAttributes(inherit: true).OfType<IAuthorizeData>().ToArray();
        AllowAnonymous = type.GetCustomAttributes(inherit: true).OfType<IAllowAnonymous>().Any();
    }

    public string Id { get; }

    public Type Type { get; }

    public string Key => Type.FullName ?? Type.Name;

    public ScreenMeta Meta { get; } = new();

    public IReadOnlyList<IAuthorizeData> Authorize { get; }

    public bool AllowAnonymous { get; }

    public RenderMode? DeclaredRenderMode => _attributeMode ?? Meta.RenderMode;

    public ScreenLifetime Lifetime => _attributeLifetime ?? Meta.Lifetime ?? ScreenLifetime.Scoped;

    public Version? MinAppVersion
    {
        get
        {
            var text = _attributeMinVersion ?? Meta.MinAppVersion;
            return text is not null && ProtocolVersion.TryParse(text, out var version) ? version : null;
        }
    }

    public IReadOnlyList<string> RequiredActions => _attributeActions ?? Meta.RequiredActions.ToArray();

    public bool IsSatisfiedBy(ClientInfo client, string requiredDialect)
    {
        if (!Protocol.Xaml.XamlDialect.Satisfies(requiredDialect, client.DialectVersion))
        {
            return false;
        }

        if (MinAppVersion is { } min && client.AppVersion < min)
        {
            return false;
        }

        return RequiredActions.All(client.SupportsAction);
    }
}

/// <summary>All screens of the application, by id (several variants per id) and by type.</summary>
internal sealed partial class ScreenRegistry
{
    private readonly Dictionary<string, List<ScreenDescriptor>> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, ScreenDescriptor> _byType = [];
    private readonly Dictionary<string, ScreenDescriptor> _byKey = new(StringComparer.Ordinal);
    private readonly HashSet<RenderMode> _modes = [RenderMode.Static];
    private readonly HashSet<Assembly> _assemblies = [];
    private readonly Dictionary<string, ScreenDescriptor> _templateActions = new(StringComparer.Ordinal);

    public bool IsMapped { get; private set; }

    public IReadOnlyCollection<Assembly> Assemblies => _assemblies;

    public IEnumerable<ScreenDescriptor> All => _byType.Values;

    public static bool IsValidScreenId(string? id) => id is not null && ScreenIdRegex().IsMatch(id);

    public void MarkMapped()
    {
        if (IsMapped)
        {
            throw new InvalidOperationException("MapXamlR can be called only once per application.");
        }

        IsMapped = true;
    }

    public void AddAssembly(Assembly assembly)
    {
        _assemblies.Add(assembly);
        foreach (var type in assembly.GetTypes())
        {
            if (type is { IsAbstract: false, IsGenericTypeDefinition: false } && typeof(Screen).IsAssignableFrom(type)
                && type.GetCustomAttribute<ScreenAttribute>() is not null)
            {
                Add(type, null, null);
            }
        }
    }

    public ScreenDescriptor Add(Type type, string? id, Action<ScreenMeta>? configure)
    {
        if (!typeof(Screen).IsAssignableFrom(type) || type.IsAbstract)
        {
            throw new ArgumentException($"{type} is not a concrete XamlR Screen.", nameof(type));
        }

        if (!_byType.TryGetValue(type, out var descriptor))
        {
            var screenId = id ?? type.GetCustomAttribute<ScreenAttribute>()?.Id
                ?? throw new InvalidOperationException($"Screen {type} has no [Screen(\"id\")] attribute; pass an id to AddScreen.");
            if (!IsValidScreenId(screenId))
            {
                throw new InvalidOperationException($"Screen id '{screenId}' of {type} is invalid (letters, digits, '_', '-', '/').");
            }

            ActionMethodInvoker.GetActions(type);
            descriptor = new ScreenDescriptor(screenId, type);
            _byType[type] = descriptor;
            _byKey[descriptor.Key] = descriptor;
            if (!_byId.TryGetValue(screenId, out var variants))
            {
                variants = [];
                _byId[screenId] = variants;
            }

            variants.Add(descriptor);
            _assemblies.Add(type.Assembly);
        }

        configure?.Invoke(descriptor.Meta);
        return descriptor;
    }

    public void EnableMode(RenderMode mode) => _modes.Add(mode);

    public bool IsModeEnabled(RenderMode mode) => _modes.Contains(mode);

    public bool Contains(string screenId) => _byId.ContainsKey(screenId);

    public ScreenDescriptor? GetByKey(string? key) => key is not null && _byKey.TryGetValue(key, out var d) ? d : null;

    /// <summary>Registers a type whose <see cref="OnActionAttribute"/> methods handle events of a template-only screen.</summary>
    public void AddTemplateActions(Type type, string screenId)
    {
        if (!typeof(Screen).IsAssignableFrom(type) || type.IsAbstract)
        {
            throw new ArgumentException($"{type} is not a concrete XamlR Screen.", nameof(type));
        }

        if (!IsValidScreenId(screenId))
        {
            throw new ArgumentException($"Screen id '{screenId}' is invalid.", nameof(screenId));
        }

        ActionMethodInvoker.GetActions(type);
        _templateActions[screenId] = new ScreenDescriptor(screenId, type);
        _assemblies.Add(type.Assembly);
    }

    public ScreenDescriptor? GetTemplateActions(string screenId) => _templateActions.TryGetValue(screenId, out var d) ? d : null;

    /// <summary>Every server action name handled by a registered screen or template handler.</summary>
    public IEnumerable<string> ActionNames =>
        _byType.Values.Concat(_templateActions.Values).SelectMany(d => ActionMethodInvoker.GetActions(d.Type).Keys).Distinct(StringComparer.Ordinal);

    public IEnumerable<string> ScreenIds => _byId.Keys;

    public (ScreenDescriptor? Descriptor, bool IsFallback) Select(string screenId, ClientInfo client) => Select(screenId, client, Protocol.Xaml.XamlDialect.DefaultRequired);

    /// <summary>
    /// Picks the most specific variant the client satisfies (highest <c>MinAppVersion</c>, then most required
    /// actions). When none fits, returns the least demanding variant with <c>IsFallback=true</c>.
    /// </summary>
    public (ScreenDescriptor? Descriptor, bool IsFallback) Select(string screenId, ClientInfo client, string requiredDialect)
    {
        if (!_byId.TryGetValue(screenId, out var variants) || variants.Count == 0)
        {
            return (null, false);
        }

        var ordered = variants
            .OrderByDescending(v => v.MinAppVersion ?? new Version(0, 0, 0))
            .ThenByDescending(v => v.RequiredActions.Count)
            .ToList();
        foreach (var variant in ordered)
        {
            if (variant.IsSatisfiedBy(client, requiredDialect))
            {
                return (variant, false);
            }
        }

        return (ordered[^1], true);
    }

    [GeneratedRegex("^[A-Za-z0-9_][A-Za-z0-9_\\-/]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex ScreenIdRegex();
}

/// <summary>An <see cref="OnActionAttribute"/> handler method.</summary>
internal sealed class ActionMethod
{
    private readonly Func<UiEvent, IUiResponder, object?>[] _binders;

    public ActionMethod(MethodInfo method)
    {
        Method = method;
        if (method.ReturnType != typeof(void) && method.ReturnType != typeof(Task) && method.ReturnType != typeof(ValueTask))
        {
            throw new InvalidOperationException($"[OnAction] method {method.DeclaringType}.{method.Name} must return void, Task or ValueTask.");
        }

        _binders = method.GetParameters().Select(p => CreateBinder(method, p)).ToArray();
        Authorize = method.GetCustomAttributes(inherit: true).OfType<IAuthorizeData>().ToArray();
        AllowAnonymous = method.GetCustomAttributes(inherit: true).OfType<IAllowAnonymous>().Any();
    }

    public MethodInfo Method { get; }

    public IReadOnlyList<IAuthorizeData> Authorize { get; }

    public bool AllowAnonymous { get; }

    public async Task InvokeAsync(Screen screen, UiEvent e, IUiResponder ui)
    {
        var args = new object?[_binders.Length];
        for (var i = 0; i < args.Length; i++)
        {
            args[i] = _binders[i](e, ui);
        }

        object? result;
        try
        {
            result = Method.Invoke(screen, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }

        switch (result)
        {
            case Task task:
                await task.ConfigureAwait(false);
                break;
            case ValueTask valueTask:
                await valueTask.ConfigureAwait(false);
                break;
        }
    }

    private static Func<UiEvent, IUiResponder, object?> CreateBinder(MethodInfo method, ParameterInfo parameter)
    {
        var type = parameter.ParameterType;
        if (type == typeof(UiEvent))
        {
            return (e, _) => e;
        }

        if (type == typeof(IUiResponder))
        {
            return (_, ui) => ui;
        }

        if (type == typeof(ScreenContext))
        {
            return (e, _) => e.Context;
        }

        if (type == typeof(CancellationToken))
        {
            return (e, _) => e.CancellationToken;
        }

        if (type == typeof(ClaimsPrincipal))
        {
            return (e, _) => e.User;
        }

        throw new InvalidOperationException(
            $"[OnAction] method {method.DeclaringType}.{method.Name}: parameter '{parameter.Name}' of type {type} is not supported " +
            "(use UiEvent, IUiResponder, ScreenContext, ClaimsPrincipal or CancellationToken).");
    }
}

/// <summary>Reflection-based routing of actions to <see cref="OnActionAttribute"/> methods (cached per type).</summary>
internal static class ActionMethodInvoker
{
    private static readonly ConcurrentDictionary<Type, IReadOnlyDictionary<string, ActionMethod>> Cache = new();

    public static IReadOnlyDictionary<string, ActionMethod> GetActions(Type type) => Cache.GetOrAdd(type, Build);

    public static ActionMethod? Find(Type type, string action) =>
        GetActions(type).TryGetValue(action, out var method) ? method : null;

    public static Task InvokeAsync(Screen screen, UiEvent e, IUiResponder ui)
    {
        var method = Find(screen.GetType(), e.Action);
        return method is null
            ? ui.Error(ErrorCodes.BadRequest, $"Unknown action '{e.Action}'.")
            : method.InvokeAsync(screen, e, ui);
    }

    private static Dictionary<string, ActionMethod> Build(Type type)
    {
        var result = new Dictionary<string, ActionMethod>(StringComparer.Ordinal);
        for (var current = type; current is not null && current != typeof(Screen); current = current.BaseType)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            foreach (var method in current.GetMethods(flags))
            {
                foreach (var attribute in method.GetCustomAttributes<OnActionAttribute>(inherit: false))
                {
                    var name = attribute.Action;
                    if (string.IsNullOrWhiteSpace(name) || name.StartsWith(XamlRConstants.Actions.LocalPrefix, StringComparison.Ordinal)
                        || name.StartsWith(XamlRConstants.Actions.DevicePrefix, StringComparison.Ordinal)
                        || name.StartsWith(XamlRConstants.Actions.NavPrefix, StringComparison.Ordinal)
                        || name.StartsWith(XamlRConstants.Actions.DataPrefix, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            $"[OnAction(\"{name}\")] on {type}.{method.Name}: server actions must be non-empty and must not use the local./device./nav./data. prefixes.");
                    }

                    if (result.TryGetValue(name, out var existing))
                    {
                        // A derived override already handles the action declared on the base method.
                        if (existing.Method.GetBaseDefinition() == method.GetBaseDefinition())
                        {
                            continue;
                        }

                        throw new InvalidOperationException($"Action '{name}' is handled by more than one method of {type}.");
                    }

                    result[name] = new ActionMethod(method);
                }
            }
        }

        return result;
    }
}
