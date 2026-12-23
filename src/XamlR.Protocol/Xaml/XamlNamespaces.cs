namespace XamlR.Protocol.Xaml;

/// <summary>XML namespaces allowed in server-driven XAML.</summary>
public static class XamlNamespaces
{
    /// <summary>Default .NET MAUI namespace (no prefix).</summary>
    public const string Maui = "http://schemas.microsoft.com/dotnet/2021/maui";

    /// <summary>XAML 2009 language namespace, conventionally prefixed <c>x:</c>. Only <c>x:Name</c>, <c>x:Key</c> and <c>{x:Null}</c> are allowed.</summary>
    public const string Xaml2009 = "http://schemas.microsoft.com/winfx/2009/xaml";

    /// <summary>
    /// XamlR attached properties, conventionally prefixed <c>xr:</c> (e.g. <c>xr:Action.Name</c>,
    /// <c>xr:Action.Debounce</c>). Mapped on the client to the <c>XamlR.Client.Xaml</c> CLR namespace.
    /// </summary>
    public const string XamlR = "http://schemas.xamlr.dev/xaml/2026";

    /// <summary>
    /// Custom controls registered with <c>AddControl&lt;T&gt;("alias")</c>, conventionally prefixed <c>c:</c>
    /// (e.g. <c>&lt;c:card /&gt;</c>). The client rewrites aliases to CLR types after sanitization.
    /// </summary>
    public const string Controls = "http://schemas.xamlr.dev/xaml/2026/controls";
}
