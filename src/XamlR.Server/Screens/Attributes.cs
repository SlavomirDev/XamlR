using XamlR.Protocol;

namespace XamlR.Server;

/// <summary>Declares the identifier (route) of a <see cref="Screen"/>, e.g. <c>[Screen("cart")]</c>.</summary>
/// <param name="id">Screen identifier: letters, digits, <c>_</c>, <c>-</c> and <c>/</c>.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class ScreenAttribute(string id) : Attribute
{
    /// <summary>Screen identifier.</summary>
    public string Id { get; } = id;
}

/// <summary>
/// Sets the render mode of a screen. Takes precedence over <see cref="ScreenMeta.RenderMode"/> and
/// <see cref="XamlROptions.DefaultRenderMode"/>. Falls back to <see cref="RenderMode.Static"/> when the
/// client or the server endpoint does not support the mode.
/// </summary>
/// <param name="mode">Render mode.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class RenderModeAttribute(RenderMode mode) : Attribute
{
    /// <summary>Render mode.</summary>
    public RenderMode Mode { get; } = mode;
}

/// <summary>How long a screen instance lives.</summary>
public enum ScreenLifetime
{
    /// <summary>A new instance (from the request's DI scope) for every render and every event. Default.</summary>
    Scoped = 0,

    /// <summary>
    /// One instance per session, kept in server memory until the session expires; fields keep state between
    /// events and reconnects. Typical for <see cref="RenderMode.InteractiveServer"/> screens with timers.
    /// The instance is node-local: in a multi-node deployment keep durable state in <see cref="ISessionState"/>.
    /// </summary>
    Session = 1,
}

/// <summary>Sets the <see cref="ScreenLifetime"/> of a screen.</summary>
/// <param name="lifetime">Lifetime.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class ScreenLifetimeAttribute(ScreenLifetime lifetime) : Attribute
{
    /// <summary>Lifetime.</summary>
    public ScreenLifetime Lifetime { get; } = lifetime;
}

/// <summary>
/// This screen variant needs at least the given client application version (<c>ClientHello.AppVersion</c>).
/// Several screens may share one id; the most specific satisfied variant is rendered.
/// </summary>
/// <param name="version">Minimum version, e.g. <c>1.2</c> or <c>1.2.3</c>.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class MinAppVersionAttribute(string version) : Attribute
{
    /// <summary>Minimum version text.</summary>
    public string Version { get; } = version;
}

/// <summary>
/// This screen variant needs client-side actions (from <c>ClientHello.SupportedActions</c>), e.g.
/// <c>[RequiresActions("device.camera")]</c>. Without them the server renders another variant,
/// <see cref="Screen.RenderFallbackAsync"/>, or responds with <c>ErrorMessage{code:"unsupported"}</c>.
/// </summary>
/// <param name="actions">Required action names.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class RequiresActionsAttribute(params string[] actions) : Attribute
{
    /// <summary>Required action names.</summary>
    public IReadOnlyList<string> Actions { get; } = actions;
}

/// <summary>
/// Routes a client action to this method of a <see cref="Screen"/> (used by the default
/// <see cref="Screen.OnEventAsync"/>). The method may return <see cref="Task"/>, <see cref="ValueTask"/> or
/// <see langword="void"/> and take any of: <see cref="UiEvent"/>, <see cref="IUiResponder"/>,
/// <see cref="ScreenContext"/>, <see cref="System.Security.Claims.ClaimsPrincipal"/>, <see cref="CancellationToken"/>. Standard <c>[Authorize]</c> attributes on the method apply.
/// </summary>
/// <param name="action">Action name, e.g. <c>cart.setQty</c>.</param>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true, Inherited = true)]
public sealed class OnActionAttribute(string action) : Attribute
{
    /// <summary>Action name.</summary>
    public string Action { get; } = action;
}
