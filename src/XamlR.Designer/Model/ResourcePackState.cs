using System.Xml;
using System.Xml.Linq;
using XamlR.Management.Client;
using XamlR.Protocol.Management;
using XamlR.Protocol.Xaml;

namespace XamlR.Designer.Model;

/// <summary>
/// Editing state of the server's resource pack (ARCHITECTURE §7). The <c>ResourceDictionary</c> XAML is validated
/// locally with <see cref="XamlLinter.ValidateResourcePack"/>, including the server's control packs, before it is sent,
/// and saved with optimistic concurrency.
/// </summary>
public sealed class ResourcePackState
{
    /// <summary>Starter pack.</summary>
    public const string StarterXaml =
        "<ResourceDictionary xmlns=\"" + XamlNamespaces.Maui + "\"\n" +
        "                    xmlns:x=\"" + XamlNamespaces.Xaml2009 + "\">\n" +
        "    <Color x:Key=\"Primary\">#512BD4</Color>\n" +
        "    <Style x:Key=\"CardStyle\" TargetType=\"Border\">\n" +
        "        <Setter Property=\"Padding\" Value=\"16\" />\n" +
        "        <Setter Property=\"StrokeShape\" Value=\"RoundRectangle 12\" />\n" +
        "    </Style>\n" +
        "</ResourceDictionary>\n";

    private readonly ElementCatalog _catalog;
    private string _loadedXaml = string.Empty;

    /// <summary>Creates the state.</summary>
    /// <param name="catalog">Catalog for the target server (its control packs are allowed in the pack).</param>
    public ResourcePackState(ElementCatalog catalog)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        Xaml = StarterXaml;
        Report = new ValidationReport();
        Revalidate();
    }

    /// <summary>Pack XAML being edited.</summary>
    public string Xaml { get; private set; }

    /// <summary>The pack as last loaded or saved, or <see langword="null"/> when the server has none.</summary>
    public ResourcePackRecord? Record { get; private set; }

    /// <summary>The pack stored on the server when the last save hit a conflict.</summary>
    public ResourcePackRecord? Conflict { get; private set; }

    /// <summary>Whether the last save hit a conflict that is not resolved yet.</summary>
    public bool HasConflict { get; private set; }

    /// <summary>Local validation report.</summary>
    public ValidationReport Report { get; private set; }

    /// <summary>Server report from the last rejected save, or <see langword="null"/>.</summary>
    public ValidationReport? ServerReport { get; private set; }

    /// <summary><c>x:Key</c>s defined at the top level of the pack.</summary>
    public IReadOnlyList<string> Keys { get; private set; } = [];

    /// <summary>Status line for the UI.</summary>
    public string? StatusMessage { get; private set; }

    /// <summary>Whether a server call is running.</summary>
    public bool IsBusy { get; private set; }

    /// <summary>Whether the text differs from the last loaded/saved pack.</summary>
    public bool IsDirty => Xaml != _loadedXaml;

    /// <summary>Whether the pack may be saved (valid, changed, not busy).</summary>
    public bool CanSave => Report.IsValid && !IsBusy && IsDirty;

    /// <summary>Replaces the text and revalidates.</summary>
    /// <param name="xaml">Pack XAML.</param>
    public void SetXaml(string xaml)
    {
        Xaml = xaml ?? string.Empty;
        Revalidate();
    }

    /// <summary>Validates <see cref="Xaml"/> and refreshes <see cref="Keys"/>.</summary>
    public ValidationReport Revalidate()
    {
        var report = XamlLinter.ValidateResourcePack(Xaml, _catalog.SanitizerOptions);
        var keys = new List<string>();
        try
        {
            var root = XamlDocumentModel.Parse(Xaml).Root;
            if (root is not null)
            {
                var xKey = XName.Get("Key", XamlNamespaces.Xaml2009);
                foreach (var element in root.Elements())
                {
                    if (element.Attribute(xKey)?.Value is { Length: > 0 } key)
                    {
                        if (keys.Contains(key, StringComparer.Ordinal))
                        {
                            report.Diagnostics.Add(new XamlDiagnostic { Severity = DiagnosticSeverity.Error, Code = "resources/duplicate-key", Message = $"x:Key '{key}' is defined more than once.", Line = XamlDocumentModel.LineOf(element) });
                        }
                        else
                        {
                            keys.Add(key);
                        }
                    }
                    else if (element.Name.LocalName != "Style")
                    {
                        report.Diagnostics.Add(new XamlDiagnostic { Severity = DiagnosticSeverity.Error, Code = "resources/missing-key", Message = $"<{element.Name.LocalName}> needs an x:Key (only implicit Styles may omit it).", Line = XamlDocumentModel.LineOf(element) });
                    }
                }
            }
        }
        catch (XmlException)
        {
            // Already reported by the sanitizer as sanitizer/malformed.
        }

        report.IsValid = report.Diagnostics.All(d => d.Severity != DiagnosticSeverity.Error);
        Keys = keys;
        Report = report;
        return report;
    }

    /// <summary>Loads the current pack from the server (keeps the starter text when the server has none).</summary>
    /// <param name="client">Management client.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task LoadAsync(XamlRManagementClient client, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        IsBusy = true;
        try
        {
            Record = await client.GetResourcePackAsync(cancellationToken).ConfigureAwait(false);
            if (Record is not null)
            {
                Xaml = Record.Xaml;
                _loadedXaml = Record.Xaml;
            }
            else
            {
                _loadedXaml = string.Empty;
            }

            Conflict = null;
            HasConflict = false;
            StatusMessage = Record is null ? "The server has no resource pack yet; the editor shows a starter pack." : $"Loaded pack version {Record.Version}.";
            Revalidate();
        }
        catch (XamlRManagementException ex)
        {
            StatusMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Saves the pack. Blocked (no request) when local validation fails.</summary>
    /// <param name="client">Management client.</param>
    /// <param name="overwrite">Ignore concurrent changes (after a conflict the user chose to overwrite).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<EditorOperationStatus> SaveAsync(XamlRManagementClient client, bool overwrite = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (!Revalidate().IsValid)
        {
            StatusMessage = "Not saved: fix the errors first.";
            return EditorOperationStatus.BlockedByValidation;
        }

        IsBusy = true;
        try
        {
            var expected = overwrite ? Conflict?.ETag : Record?.ETag;
            var result = await client.PutResourcePackAsync(Xaml, expected, cancellationToken).ConfigureAwait(false);
            switch (result.Status)
            {
                case SaveStatus.Invalid:
                    ServerReport = result.Report;
                    StatusMessage = "The server rejected the resource pack.";
                    return EditorOperationStatus.RejectedByServer;
                case SaveStatus.Conflict:
                    HasConflict = true;
                    Conflict = result.Current ?? await client.GetResourcePackAsync(cancellationToken).ConfigureAwait(false);
                    StatusMessage = "Someone else changed the resource pack after you loaded it.";
                    return EditorOperationStatus.Conflict;
            }

            ServerReport = null;
            Conflict = null;
            HasConflict = false;
            Record = result.Value!;
            Xaml = Record.Xaml.Length > 0 ? Record.Xaml : Xaml;
            _loadedXaml = Xaml;
            StatusMessage = $"Saved pack version {Record.Version}.";
            Revalidate();
            return EditorOperationStatus.Succeeded;
        }
        catch (XamlRManagementException ex)
        {
            StatusMessage = ex.Message;
            return EditorOperationStatus.Failed;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>After a conflict: discards local edits and takes the stored pack.</summary>
    public void TakeServerVersion()
    {
        if (Conflict is { } current)
        {
            Record = current;
            Xaml = current.Xaml;
            _loadedXaml = current.Xaml;
            Conflict = null;
            HasConflict = false;
            StatusMessage = $"Loaded the server's pack version {current.Version}.";
            Revalidate();
        }
    }
}
