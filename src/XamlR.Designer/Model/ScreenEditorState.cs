using System.Text.Json;
using System.Xml.Linq;
using XamlR.Management.Client;
using XamlR.Protocol;
using XamlR.Protocol.Authoring;
using XamlR.Protocol.Management;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Xaml;

namespace XamlR.Designer.Model;

/// <summary>Outcome of a save or delete from the editor.</summary>
public enum EditorOperationStatus
{
    /// <summary>The server accepted the request.</summary>
    Succeeded,

    /// <summary>Local validation failed; nothing was sent to the server.</summary>
    BlockedByValidation,

    /// <summary>The server rejected the XAML (HTTP 422); see <see cref="ScreenEditorState.ServerReport"/>.</summary>
    RejectedByServer,

    /// <summary>Someone else changed the screen since it was loaded (HTTP 409); see <see cref="ScreenEditorState.Conflict"/>.</summary>
    Conflict,

    /// <summary>Transport or HTTP failure; see <see cref="ScreenEditorState.StatusMessage"/>.</summary>
    Failed,

    /// <summary>The operation does not apply in the current state.</summary>
    NotApplicable,
}

/// <summary>
/// Editing state of one stored screen (ARCHITECTURE §11): the authoring XAML as a <see cref="XamlDocumentModel"/>, live
/// validation with <see cref="XamlLinter.ValidateAuthoring"/> against the server's allow-lists (plus designer content
/// checks), preview values, and save/delete with optimistic concurrency. Nothing that fails local validation is sent.
/// </summary>
public sealed class ScreenEditorState
{
    private string _loadedText = string.Empty;

    /// <summary>Creates the state.</summary>
    /// <param name="catalog">Catalog for the target server.</param>
    /// <param name="id">Screen id.</param>
    /// <param name="record">Stored record, or <see langword="null"/> for a new screen.</param>
    /// <param name="newTitle">Title for a new screen's <c>xr:Meta.Title</c>.</param>
    public ScreenEditorState(ElementCatalog catalog, string id, ScreenRecord? record, string? newTitle = null)
    {
        Catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Xaml = new XamlDocumentModel(record?.Xaml ?? AuthoringModel.NewScreenXaml(newTitle));
        Report = new ValidationReport();
        Compiled = new CompiledScreen();
        Load(record);
    }

    /// <summary>Raised after every change (edits, validation, server responses).</summary>
    public event Action? Changed;

    /// <summary>Catalog for the target server.</summary>
    public ElementCatalog Catalog { get; }

    /// <summary>Screen id.</summary>
    public string Id { get; }

    /// <summary>Stored record as last loaded or saved; <see langword="null"/> for a screen not saved yet.</summary>
    public ScreenRecord? Record { get; private set; }

    /// <summary>Whether the screen does not exist on the server yet.</summary>
    public bool IsNew => Record is null;

    /// <summary>Authoring XAML text/tree model.</summary>
    public XamlDocumentModel Xaml { get; private set; }

    /// <summary>Index path of the selected element, or <see langword="null"/>.</summary>
    public IReadOnlyList<int>? SelectedPath { get; private set; }

    /// <summary>The selected element in the current tree.</summary>
    public XElement? Selected => Xaml.Resolve(SelectedPath);

    /// <summary>Latest local validation report (with <see cref="ValidationReport.Meta"/>, rules and data sources).</summary>
    public ValidationReport Report { get; private set; }

    /// <summary>Latest compilation of the authoring XAML (values, data sources, metadata).</summary>
    public CompiledScreen Compiled { get; private set; }

    /// <summary>Metadata read from <c>xr:Meta.*</c>.</summary>
    public XamlScreenMeta Meta => Report.Meta ?? Compiled.Meta;

    /// <summary>Values for the preview: <c>xr:Values</c> plus the sample JSON of every referenced data source.</summary>
    public IReadOnlyDictionary<string, JsonElement> PreviewValues { get; private set; } = new Dictionary<string, JsonElement>();

    /// <summary>Latest report returned by the server (HTTP 422), or <see langword="null"/>.</summary>
    public ValidationReport? ServerReport { get; private set; }

    /// <summary>The record stored on the server when the last save hit a conflict (HTTP 409), or <see langword="null"/>.</summary>
    public ScreenRecord? Conflict { get; private set; }

    /// <summary>Whether the last save hit a conflict that is not resolved yet.</summary>
    public bool HasConflict { get; private set; }

    /// <summary>Status line for the UI (last operation result).</summary>
    public string? StatusMessage { get; private set; }

    /// <summary>Whether a server call is running.</summary>
    public bool IsBusy { get; private set; }

    /// <summary>Whether the XAML differs from the last loaded/saved version.</summary>
    public bool IsDirty => Xaml.Text != _loadedText;

    /// <summary>Whether the local report has errors.</summary>
    public bool HasErrors => !Report.IsValid;

    /// <summary>Save is possible: valid, not busy, and new or modified.</summary>
    public bool CanSave => !HasErrors && !IsBusy && (IsNew || IsDirty);

    /// <summary>Control aliases used in the XAML but missing from <c>xr:Meta.RequiresControls</c>.</summary>
    public IReadOnlyList<string> SuggestedRequiresControls
        => Xaml.UsedControlAliases().Where(a => !Meta.RequiresControls.Contains(a, StringComparer.Ordinal)).ToList();

    /// <summary><c>device.*</c> actions used in the XAML but missing from <c>xr:Meta.RequiresActions</c>.</summary>
    public IReadOnlyList<string> SuggestedRequiresActions
        => Xaml.UsedActions()
            .Where(a => a.StartsWith(XamlRConstants.Actions.DevicePrefix, StringComparison.Ordinal) && !Meta.RequiresActions.Contains(a, StringComparer.Ordinal))
            .ToList();

    /// <summary>Value keys known to the screen (bindings, <c>xr:Values</c>, data sources, calc/validate targets).</summary>
    public IReadOnlyList<string> KnownValueKeys
        => Xaml.BindingKeys()
            .Concat(Compiled.Values.Keys)
            .Concat(Compiled.DataSources.Select(d => d.Key))
            .Concat(Compiled.Rules.Where(r => r.Kind is RuleKind.Calc or RuleKind.Validate).Select(r => r.Target))
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// Loads a stored record, discarding local edits. With <see langword="null"/>, keeps the current text and treats it
    /// as a new, unsaved screen.
    /// </summary>
    /// <param name="record">Record to load.</param>
    public void Load(ScreenRecord? record)
    {
        Record = record;
        if (record is not null && record.Xaml != Xaml.Text)
        {
            Xaml = new XamlDocumentModel(record.Xaml);
        }

        _loadedText = record is null ? string.Empty : Xaml.Text;
        SelectedPath = Xaml.Root is null ? null : FirstContentPath();
        ServerReport = null;
        Conflict = null;
        HasConflict = false;
        Revalidate();
        Changed?.Invoke();
    }

    /// <summary>Selects an element (or clears the selection).</summary>
    /// <param name="element">Element of the current tree, or <see langword="null"/>.</param>
    public void Select(XElement? element)
    {
        SelectedPath = element is null ? null : XamlDocumentModel.PathOf(element);
        Changed?.Invoke();
    }

    /// <summary>Selects the element a diagnostic points at.</summary>
    /// <param name="diagnostic">Diagnostic.</param>
    /// <returns>The selected element, or <see langword="null"/> when the location does not map to an element.</returns>
    public XElement? SelectDiagnostic(XamlDiagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        var element = Xaml.ElementAt(diagnostic.Line, diagnostic.Position);
        if (element is not null)
        {
            Select(element);
        }

        return element;
    }

    /// <summary>Applies a tree edit and selects its result.</summary>
    /// <param name="edit">Edit on the model returning the element to select.</param>
    public void Edit(Func<XamlDocumentModel, XElement> edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        var selected = edit(Xaml);
        SelectedPath = XamlDocumentModel.PathOf(selected);
        Touch();
    }

    /// <summary>Applies an edit that should not move the selection (meta, rules, values, data blocks).</summary>
    /// <param name="edit">Edit on the model.</param>
    public void EditDocument(Action<XamlDocumentModel> edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        // Adding or removing a block shifts root-level child indexes. Remember the root-level index among non-authoring
        // children only and map it back afterwards.
        var path = SelectedPath?.ToArray();
        var rootIndex = -1;
        if (path is { Length: > 0 } && Xaml.Root is { } before)
        {
            var children = before.Elements().ToList();
            rootIndex = children.Take(path[0]).Count(e => !AuthoringModel.IsAuthoringElement(e));
            if (path[0] < children.Count && AuthoringModel.IsAuthoringElement(children[path[0]]))
            {
                rootIndex = -1;
            }
        }

        edit(Xaml);

        if (path is { Length: > 0 } && rootIndex >= 0 && Xaml.Root is { } after)
        {
            var mapped = after.Elements().Select((e, i) => (e, i)).Where(t => !AuthoringModel.IsAuthoringElement(t.e)).Skip(rootIndex).Select(t => t.i).FirstOrDefault(-1);
            if (mapped >= 0)
            {
                path[0] = mapped;
            }
        }

        SelectedPath = path is not null && Xaml.Resolve(path) is not null ? path : FirstContentPath();
        Touch();
    }

    /// <summary>Applies text from the raw XAML editor.</summary>
    /// <param name="text">New text.</param>
    public void SetXamlText(string text)
    {
        var path = SelectedPath;
        Xaml.SetText(text);
        SelectedPath = Xaml.Resolve(path) is not null ? path : FirstContentPath();
        Touch();
    }

    /// <summary>Undoes the last XAML change.</summary>
    public void Undo()
    {
        Xaml.Undo();
        SelectedPath = Xaml.Resolve(SelectedPath) is not null ? SelectedPath : FirstContentPath();
        Touch();
    }

    /// <summary>Redoes an undone XAML change.</summary>
    public void Redo()
    {
        Xaml.Redo();
        SelectedPath = Xaml.Resolve(SelectedPath) is not null ? SelectedPath : FirstContentPath();
        Touch();
    }

    /// <summary>Revalidates and raises <see cref="Changed"/>.</summary>
    public void Touch()
    {
        Revalidate();
        Changed?.Invoke();
    }

    /// <summary>Recomputes <see cref="Report"/>, <see cref="Compiled"/> and <see cref="PreviewValues"/>.</summary>
    public ValidationReport Revalidate()
    {
        var options = Catalog.SanitizerOptions;
        Report = Validate(Xaml.Text, Catalog, Xaml);
        Compiled = AuthoringXaml.Compile(Xaml.Text, options);
        PreviewValues = BuildPreviewValues(Compiled, Catalog.Manifest);
        return Report;
    }

    /// <summary>Validates authoring XAML exactly as the designer does before saving: <see cref="XamlLinter.ValidateAuthoring"/> + designer content checks.</summary>
    /// <param name="xaml">Authoring XAML.</param>
    /// <param name="catalog">Catalog with the server's allow-lists.</param>
    /// <param name="model">Parsed model of <paramref name="xaml"/> (parsed when <see langword="null"/>).</param>
    public static ValidationReport Validate(string xaml, ElementCatalog catalog, XamlDocumentModel? model = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var report = XamlLinter.ValidateAuthoring(xaml ?? string.Empty, catalog.SanitizerOptions);
        model ??= new XamlDocumentModel(xaml);
        if (model.IsInSync)
        {
            var knownSources = catalog.Manifest.DataSources.Select(d => d.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var source in AuthoringModel.GetDataSources(model.Root!))
            {
                if (knownSources.Count > 0 && source.Name.Length > 0 && !knownSources.Contains(source.Name))
                {
                    report.Diagnostics.Add(new XamlDiagnostic { Severity = DiagnosticSeverity.Warning, Code = "designer/data-source", Message = $"Data source '{source.Name}' is not registered on the server; '{source.Key}' will be null." });
                }
            }

            foreach (var element in model.Root!.Descendants())
            {
                if (!AuthoringModel.IsContentElement(element))
                {
                    continue;
                }

                var content = element.Elements().Count(AuthoringModel.IsContentElement);
                var policy = ElementCatalog.GetChildPolicy(element.Name);
                var line = XamlDocumentModel.LineOf(element);
                if (policy == ChildPolicy.None && content > 0)
                {
                    report.Diagnostics.Add(new XamlDiagnostic { Severity = DiagnosticSeverity.Warning, Code = "designer/content", Message = $"<{XamlDocumentModel.DisplayName(element)}> does not take child elements; MAUI will fail to load this XAML.", Line = line });
                }
                else if (policy == ChildPolicy.Single && content > 1)
                {
                    report.Diagnostics.Add(new XamlDiagnostic { Severity = DiagnosticSeverity.Warning, Code = "designer/content", Message = $"<{XamlDocumentModel.DisplayName(element)}> takes a single content element but has {content}; wrap them in a layout.", Line = line });
                }

                if (element.Attribute(AuthoringModel.Tx("Action.Name")) is not null && element.Name.NamespaceName == XamlNamespaces.Maui && !ElementCatalog.SupportsActions(element.Name))
                {
                    report.Diagnostics.Add(new XamlDiagnostic { Severity = DiagnosticSeverity.Warning, Code = "designer/action-trigger", Message = $"xr:Action.Name on <{element.Name.LocalName}> never fires (no trigger for this element); use a Button or a TapGestureRecognizer.", Line = line });
                }
            }
        }

        report.IsValid = report.Diagnostics.All(d => d.Severity != DiagnosticSeverity.Error);
        return report;
    }

    /// <summary>Saves (creates or replaces) the screen. Blocked (no request) when local validation fails.</summary>
    /// <param name="client">Management client.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public Task<EditorOperationStatus> SaveAsync(XamlRManagementClient client, CancellationToken cancellationToken = default)
        => SaveCoreAsync(client, IsNew ? string.Empty : Record!.ETag, cancellationToken);

    /// <summary>After a conflict: saves the editor content over whatever is stored now.</summary>
    /// <param name="client">Management client.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public Task<EditorOperationStatus> OverwriteAsync(XamlRManagementClient client, CancellationToken cancellationToken = default)
        => SaveCoreAsync(client, Conflict?.ETag, cancellationToken);

    /// <summary>After a conflict: discards local edits and loads the stored version.</summary>
    public void TakeServerVersion()
    {
        if (Conflict is { } current)
        {
            Load(current);
            StatusMessage = $"Loaded the server version (v{AuthoringXaml.ReadMeta(current.Xaml).Version}); your edits were discarded.";
            Changed?.Invoke();
        }
    }

    /// <summary>Deletes the screen on the server. Fails with a conflict when the stored screen changed since it was loaded.</summary>
    /// <param name="client">Management client.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<EditorOperationStatus> DeleteAsync(XamlRManagementClient client, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (IsNew)
        {
            return Finish(EditorOperationStatus.NotApplicable, "The screen is not saved yet.");
        }

        return await RunAsync(async () =>
        {
            var status = await client.DeleteScreenAsync(Id, Record!.ETag, cancellationToken).ConfigureAwait(false);
            switch (status)
            {
                case DeleteStatus.Conflict:
                    HasConflict = true;
                    Conflict = await client.GetScreenAsync(Id, cancellationToken).ConfigureAwait(false);
                    return Finish(EditorOperationStatus.Conflict, "Not deleted: someone changed the screen since you opened it.");
                default:
                    Record = null;
                    _loadedText = string.Empty;
                    return Finish(EditorOperationStatus.Succeeded, status == DeleteStatus.NotFound ? "The screen was already deleted." : $"Deleted '{Id}'.");
            }
        }).ConfigureAwait(false);
    }

    /// <summary>Clears <see cref="ServerReport"/>.</summary>
    public void DismissServerReport()
    {
        ServerReport = null;
        Changed?.Invoke();
    }

    /// <summary>Builds preview values: <c>xr:Values</c> first, then each data source's sample JSON from the manifest.</summary>
    /// <param name="compiled">Compiled screen.</param>
    /// <param name="manifest">Server manifest.</param>
    public static Dictionary<string, JsonElement> BuildPreviewValues(CompiledScreen compiled, DesignerManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(compiled);
        ArgumentNullException.ThrowIfNull(manifest);
        var values = new Dictionary<string, JsonElement>(compiled.Values, StringComparer.Ordinal);
        foreach (var source in compiled.DataSources)
        {
            var descriptor = manifest.DataSources.FirstOrDefault(d => d.Name == source.Name);
            if (descriptor?.SampleJson is not { Length: > 0 } sample)
            {
                continue;
            }

            try
            {
                using var document = JsonDocument.Parse(sample);
                values[source.Key] = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                // A broken sample only affects the preview.
            }
        }

        return values;
    }

    private async Task<EditorOperationStatus> SaveCoreAsync(XamlRManagementClient client, string? expectedETag, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (Revalidate() is { IsValid: false })
        {
            return Finish(EditorOperationStatus.BlockedByValidation, "Not saved: fix the errors first.");
        }

        return await RunAsync(async () =>
        {
            var result = await client.SaveScreenAsync(Id, Xaml.Text, expectedETag, cancellationToken).ConfigureAwait(false);
            switch (result.Status)
            {
                case SaveStatus.Invalid:
                    ServerReport = result.Report;
                    return Finish(EditorOperationStatus.RejectedByServer, "The server rejected the screen.");
                case SaveStatus.Conflict:
                    HasConflict = true;
                    Conflict = result.Current ?? await client.GetScreenAsync(Id, cancellationToken).ConfigureAwait(false);
                    return Finish(EditorOperationStatus.Conflict, IsNew
                        ? $"'{Id}' already exists on the server."
                        : "Someone else saved this screen after you opened it.");
            }

            var stored = result.Value!;
            var path = SelectedPath;
            Record = stored;
            if (stored.Xaml != Xaml.Text)
            {
                // The server sets xr:Meta.Version; keep undo history by applying it as a text change.
                Xaml.SetText(stored.Xaml);
            }

            _loadedText = Xaml.Text;
            SelectedPath = Xaml.Resolve(path) is not null ? path : FirstContentPath();
            ServerReport = null;
            Conflict = null;
            HasConflict = false;
            Revalidate();
            return Finish(EditorOperationStatus.Succeeded, $"{(result.Status == SaveStatus.Created ? "Created" : "Saved")} '{Id}' v{Meta.Version}.");
        }).ConfigureAwait(false);
    }

    private IReadOnlyList<int>? FirstContentPath()
    {
        if (Xaml.Root is not { } root)
        {
            return null;
        }

        var content = root.Elements().FirstOrDefault(AuthoringModel.IsContentElement);
        return content is null ? [] : XamlDocumentModel.PathOf(content);
    }

    private async Task<EditorOperationStatus> RunAsync(Func<Task<EditorOperationStatus>> operation)
    {
        IsBusy = true;
        Changed?.Invoke();
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (XamlRManagementException ex)
        {
            return Finish(EditorOperationStatus.Failed, ex.Message);
        }
        finally
        {
            IsBusy = false;
            Changed?.Invoke();
        }
    }

    private EditorOperationStatus Finish(EditorOperationStatus status, string message)
    {
        StatusMessage = message;
        Changed?.Invoke();
        return status;
    }
}
