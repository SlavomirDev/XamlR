using XamlR.Client;

namespace XamlR.Sample.Controls;

/// <summary>
/// XamlR control pack of this stand-in vendor library, registered with <c>.AddControlPack&lt;SampleControlPack&gt;()</c>.
/// A real vendor pack (e.g. Syncfusion) has the same shape: it registers each control and runs the vendor setup on the
/// MAUI app builder. The app announces the controls and their allow-lists in hello, so the server and the designer need
/// no manifest file. Use <c>ControlRegistry.ExportManifest</c> when a server must know the controls in advance.
/// </summary>
public sealed class SampleControlPack : IControlPack
{
    /// <summary>Pack (manifest) name.</summary>
    public const string PackName = "sample";

    /// <summary>Pack (manifest) version.</summary>
    public const string PackVersion = "1.0.0";

    /// <inheritdoc />
    public string Name => PackName;

    /// <inheritdoc />
    public string Version => PackVersion;

    /// <inheritdoc />
    public void Register(XamlRClientBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // Vendor setup goes here, e.g. builder.AppBuilder?.ConfigureSyncfusionCore(); this stand-in needs none.
        // Alias, version and allowed attributes come from [XamlRControl] and the controls' bindable properties.
        builder
            .AddControl<RatingView>()
            .AddControl<DataTable>()
            .AddControl<DataTableColumn>();
    }
}

