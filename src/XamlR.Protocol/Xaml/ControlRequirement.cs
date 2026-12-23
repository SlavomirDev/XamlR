using System;
using System.Collections.Generic;
using System.Linq;

namespace XamlR.Protocol.Xaml;

/// <summary>
/// An entry of <c>xr:Meta.RequiresControls</c>: a control alias, optionally with a minimum control version
/// (<c>video-card</c> or <c>video-card@2</c>). The server checks it against the controls the app announced in hello
/// (<c>ClientHello.SupportedControls</c> and the versions in <c>ClientHello.Controls</c>); a screen whose requirement is not met
/// is not sent to that app (its file variant or <c>unsupported</c> is used instead).
/// </summary>
public static class ControlRequirement
{
    /// <summary>Version assumed for a control that does not declare one.</summary>
    public const string DefaultVersion = "1";

    /// <summary>Splits a requirement into alias and minimum version.</summary>
    /// <param name="requirement">Requirement text, e.g. <c>video-card@2</c>.</param>
    /// <param name="alias">The alias.</param>
    /// <param name="minVersion">The minimum version, or <see langword="null"/> when any version will do.</param>
    /// <returns><see langword="false"/> when the alias or the version is malformed.</returns>
    public static bool TryParse(string? requirement, out string alias, out Version? minVersion)
    {
        alias = string.Empty;
        minVersion = null;
        if (requirement is null || string.IsNullOrWhiteSpace(requirement))
        {
            return false;
        }

        var text = requirement.Trim();
        var at = text.IndexOf('@');
        alias = at < 0 ? text : text.Substring(0, at);
        if (!XamlSanitizerOptions.IsValidAlias(alias))
        {
            return false;
        }

        if (at < 0)
        {
            return true;
        }

        if (!ProtocolVersion.TryParse(text.Substring(at + 1), out var parsed))
        {
            return false;
        }

        minVersion = parsed;
        return true;
    }

    /// <summary>Returns the alias part of a requirement (the whole text when it has no <c>@</c>).</summary>
    /// <param name="requirement">Requirement text.</param>
    public static string AliasOf(string requirement)
    {
        if (requirement is null)
        {
            throw new ArgumentNullException(nameof(requirement));
        }

        var at = requirement.IndexOf('@');
        return (at < 0 ? requirement : requirement.Substring(0, at)).Trim();
    }

    /// <summary>The version of a descriptor (<see cref="DefaultVersion"/> when unset or malformed).</summary>
    /// <param name="descriptor">Control descriptor.</param>
    public static Version VersionOf(XamlControlDescriptor? descriptor) =>
        descriptor?.Version is { } text && ProtocolVersion.TryParse(text, out var version) ? version : new Version(1, 0, 0);

    /// <summary>
    /// Checks a requirement against the controls an app announced: the alias must be in <paramref name="supportedControls"/>
    /// and, when a minimum version is given, the matching descriptor in <paramref name="descriptors"/> must have at least that
    /// version (an announced alias without a descriptor counts as version <see cref="DefaultVersion"/>).
    /// </summary>
    /// <param name="requirement">Requirement text, e.g. <c>video-card@2</c>.</param>
    /// <param name="supportedControls">Announced aliases.</param>
    /// <param name="descriptors">Announced descriptors (may be <see langword="null"/>).</param>
    public static bool IsSatisfied(string requirement, IEnumerable<string> supportedControls, IEnumerable<XamlControlDescriptor>? descriptors)
    {
        if (supportedControls is null)
        {
            throw new ArgumentNullException(nameof(supportedControls));
        }

        if (!TryParse(requirement, out var alias, out var minVersion))
        {
            return false;
        }

        var supported = supportedControls.Contains(alias, StringComparer.Ordinal)
            || (descriptors?.Any(d => string.Equals(d.Alias, alias, StringComparison.Ordinal)) ?? false);
        if (!supported)
        {
            return false;
        }

        if (minVersion is null)
        {
            return true;
        }

        var descriptor = descriptors?.FirstOrDefault(d => string.Equals(d.Alias, alias, StringComparison.Ordinal));
        return VersionOf(descriptor) >= minVersion;
    }
}
