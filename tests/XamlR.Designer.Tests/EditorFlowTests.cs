using System.Net;
using System.Text.Json;
using XamlR.Designer.Model;
using XamlR.Protocol.Authoring;
using XamlR.Protocol.Management;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;
using XamlR.Protocol.Xaml;

namespace XamlR.Designer.Tests;

public class EditorFlowTests
{
    private const string Root = "/_xamlr/admin";
    private const string Header = "<ContentView xmlns=\"" + XamlNamespaces.Maui + "\" xmlns:x=\"" + XamlNamespaces.Xaml2009 + "\" xmlns:xr=\"" + XamlNamespaces.XamlR + "\" xmlns:c=\"" + XamlNamespaces.Controls + "\">";

    private static readonly ElementCatalog Catalog = CreateCatalog();

    private static ElementCatalog CreateCatalog()
    {
        var manifest = ElementCatalogTests.ManifestWithControls();
        manifest.DataSources.Add(new DataSourceDescriptor { Name = "videos.list", Parameters = ["page"], SampleJson = "[{\"title\":\"Intro\"},{\"title\":\"Deep dive\"}]" });
        return new ElementCatalog(manifest);
    }

    private static string Screen(string body) => Header + body + "</ContentView>";

    private static ScreenEditorState NewState(string body = "<VerticalStackLayout><Label Text=\"{Binding Values[title]}\" /></VerticalStackLayout>")
    {
        var state = new ScreenEditorState(Catalog, "promo", null);
        state.SetXamlText(Screen(body));
        return state;
    }

    /// <summary>Server stand-in for the v2 screen API with ETag concurrency and version bumping.</summary>
    private sealed class FakeStore
    {
        public Dictionary<string, ScreenRecord> Records { get; } = new(StringComparer.Ordinal);

        public FakeHttpHandler Handler { get; } = new();

        private int _etag;

        public FakeStore(params string[] ids)
        {
            foreach (var id in ids)
            {
                Handler.On("PUT", $"{Root}/screens/{id}", r => Put(id, r));
                Handler.On("GET", $"{Root}/screens/{id}", _ => Records.TryGetValue(id, out var rec) ? FakeHttpHandler.Json(rec, XamlRJsonContext.Default.ScreenRecord) : FakeHttpHandler.Status(HttpStatusCode.NotFound));
                Handler.On("DELETE", $"{Root}/screens/{id}", r => Delete(id, r));
            }
        }

        public ScreenRecord Seed(string id, string xaml)
        {
            var record = new ScreenRecord { Id = id, Xaml = AuthoringXaml.WithVersion(xaml, 1), ETag = "e" + ++_etag, UpdatedAt = DateTimeOffset.UnixEpoch, UpdatedBy = "someone" };
            Records[id] = record;
            return record;
        }

        private HttpResponseMessage Put(string id, RecordedRequest r)
        {
            var request = JsonSerializer.Deserialize(r.Body!, XamlRJsonContext.Default.SaveScreenRequest)!;
            Records.TryGetValue(id, out var existing);
            if ((request.ExpectedETag == string.Empty && existing is not null) || (request.ExpectedETag is { Length: > 0 } e && existing?.ETag != e))
            {
                return existing is null ? FakeHttpHandler.Status(HttpStatusCode.Conflict) : FakeHttpHandler.Json(existing, XamlRJsonContext.Default.ScreenRecord, HttpStatusCode.Conflict);
            }

            var report = XamlLinter.ValidateAuthoring(request.Xaml);
            if (!report.IsValid)
            {
                return FakeHttpHandler.Json(report, XamlRJsonContext.Default.ValidationReport, HttpStatusCode.UnprocessableEntity);
            }

            var version = existing is null ? 1 : AuthoringXaml.ReadMeta(existing.Xaml).Version + 1;
            var record = new ScreenRecord { Id = id, Xaml = AuthoringXaml.WithVersion(request.Xaml, version), ETag = "e" + ++_etag, UpdatedAt = DateTimeOffset.UnixEpoch, UpdatedBy = "admin" };
            Records[id] = record;
            return FakeHttpHandler.Json(record, XamlRJsonContext.Default.ScreenRecord, existing is null ? HttpStatusCode.Created : HttpStatusCode.OK);
        }

        private HttpResponseMessage Delete(string id, RecordedRequest r)
        {
            if (!Records.TryGetValue(id, out var existing))
            {
                return FakeHttpHandler.Status(HttpStatusCode.NotFound);
            }

            if (r.Headers.TryGetValue("If-Match", out var ifMatch) && ifMatch.Trim('"') != existing.ETag)
            {
                return FakeHttpHandler.Status(HttpStatusCode.Conflict);
            }

            Records.Remove(id);
            return FakeHttpHandler.Status(HttpStatusCode.NoContent);
        }
    }

    [Fact]
    public void New_screen_from_a_name_starts_valid_with_title_meta()
    {
        var request = new NewScreenRequest(ScreenIds.FromName("MachineInfoPage"), "Machine info");

        var state = new ScreenEditorState(Catalog, request.Id, null, request.Title);

        Assert.Equal("machine-info", state.Id);
        Assert.True(state.IsNew);
        Assert.Equal("Machine info", state.Meta.Title);
        Assert.True(state.Report.IsValid, string.Join("; ", state.Report.Diagnostics.Select(d => d.Message)));
        Assert.True(state.CanSave);
        Assert.Equal("VerticalStackLayout", state.Selected!.Name.LocalName);
    }

    [Theory]
    [InlineData("<VerticalStackLayout><Label Text=\"{Binding Values[a.b]}\" /></VerticalStackLayout>", "lint/dotted-key")]
    [InlineData("<VerticalStackLayout><WebView /></VerticalStackLayout>", "sanitizer/element")]
    [InlineData("<Label /><Label />", "authoring/content")]
    [InlineData("<xr:Rules><xr:Calc Target=\"t\" Expression=\"1 +\" /></xr:Rules><Label />", "rule/expression")]
    public void Authoring_errors_block_saving(string body, string codePrefix)
    {
        var state = NewState(body);

        Assert.Contains(state.Report.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Code.StartsWith(codePrefix, StringComparison.Ordinal));
        Assert.False(state.CanSave);
    }

    [Fact]
    public async Task Invalid_xaml_is_never_sent()
    {
        var store = new FakeStore("promo");
        var state = NewState("<VerticalStackLayout><WebView /></VerticalStackLayout>");

        Assert.Equal(EditorOperationStatus.BlockedByValidation, await state.SaveAsync(store.Handler.CreateClient()));
        Assert.Empty(store.Handler.Requests);
    }

    [Fact]
    public async Task First_save_creates_with_empty_etag_then_replaces_with_loaded_etag()
    {
        var store = new FakeStore("promo");
        var client = store.Handler.CreateClient();
        var state = NewState();

        Assert.Equal(EditorOperationStatus.Succeeded, await state.SaveAsync(client));
        Assert.False(state.IsNew);
        Assert.False(state.IsDirty);
        Assert.Equal(1, state.Meta.Version);
        Assert.Contains("xr:Meta.Version=\"1\"", state.Xaml.Text, StringComparison.Ordinal);
        Assert.Equal(string.Empty, JsonSerializer.Deserialize(store.Handler.Requests[0].Body!, XamlRJsonContext.Default.SaveScreenRequest)!.ExpectedETag);

        state.Edit(m => m.AddChild(m.Root!.Elements().Last(), ElementCatalog.Maui("Button")));
        Assert.True(state.IsDirty);
        var etag = state.Record!.ETag;
        Assert.Equal(EditorOperationStatus.Succeeded, await state.SaveAsync(client));
        Assert.Equal(etag, JsonSerializer.Deserialize(store.Handler.Requests[1].Body!, XamlRJsonContext.Default.SaveScreenRequest)!.ExpectedETag);
        Assert.Equal(2, state.Meta.Version);
        Assert.Contains("<Button />", store.Records["promo"].Xaml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Concurrent_edit_is_a_conflict_that_can_be_resolved_either_way()
    {
        var store = new FakeStore("promo");
        var client = store.Handler.CreateClient();
        var original = store.Seed("promo", Screen("<VerticalStackLayout><Label Text=\"v1\" /></VerticalStackLayout>"));
        var mine = new ScreenEditorState(Catalog, "promo", original);
        var theirs = new ScreenEditorState(Catalog, "promo", original);

        theirs.SetXamlText(theirs.Xaml.Text.Replace("v1", "theirs", StringComparison.Ordinal));
        Assert.Equal(EditorOperationStatus.Succeeded, await theirs.SaveAsync(client));

        mine.SetXamlText(mine.Xaml.Text.Replace("v1", "mine", StringComparison.Ordinal));
        Assert.Equal(EditorOperationStatus.Conflict, await mine.SaveAsync(client));
        Assert.True(mine.HasConflict);
        Assert.Contains("theirs", mine.Conflict!.Xaml, StringComparison.Ordinal);
        Assert.True(mine.IsDirty);

        Assert.Equal(EditorOperationStatus.Succeeded, await mine.OverwriteAsync(client));
        Assert.False(mine.HasConflict);
        Assert.Contains("mine", store.Records["promo"].Xaml, StringComparison.Ordinal);
        Assert.Equal(3, mine.Meta.Version);

        // Now "theirs" is stale: take the server version instead of overwriting.
        theirs.SetXamlText(theirs.Xaml.Text.Replace("theirs", "again", StringComparison.Ordinal));
        Assert.Equal(EditorOperationStatus.Conflict, await theirs.SaveAsync(client));
        theirs.TakeServerVersion();
        Assert.False(theirs.HasConflict);
        Assert.False(theirs.IsDirty);
        Assert.Contains("mine", theirs.Xaml.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Creating_an_id_that_exists_is_a_conflict()
    {
        var store = new FakeStore("promo");
        store.Seed("promo", Screen("<Label />"));
        var state = NewState();

        Assert.Equal(EditorOperationStatus.Conflict, await state.SaveAsync(store.Handler.CreateClient()));
        Assert.NotNull(state.Conflict);
        Assert.Contains("already exists", state.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Server_rejection_is_shown_as_server_report()
    {
        var handler = new FakeHttpHandler().OnReport("PUT", Root + "/screens/promo", new XamlDiagnostic { Severity = DiagnosticSeverity.Error, Code = "server/policy", Message = "no" });
        var state = NewState();

        Assert.Equal(EditorOperationStatus.RejectedByServer, await state.SaveAsync(handler.CreateClient()));
        Assert.Equal("server/policy", state.ServerReport!.Diagnostics.Single().Code);
        Assert.True(state.IsNew);
    }

    [Fact]
    public async Task Transport_failure_is_reported_not_thrown()
    {
        var handler = new FakeHttpHandler().On("PUT", Root + "/screens/promo", _ => FakeHttpHandler.Status(HttpStatusCode.Unauthorized));
        var state = NewState();

        Assert.Equal(EditorOperationStatus.Failed, await state.SaveAsync(handler.CreateClient()));
        Assert.Contains("401", state.StatusMessage, StringComparison.Ordinal);
        Assert.False(state.IsBusy);
    }

    [Fact]
    public async Task Delete_uses_the_loaded_etag()
    {
        var store = new FakeStore("promo");
        var client = store.Handler.CreateClient();
        var record = store.Seed("promo", Screen("<Label />"));
        var stale = new ScreenEditorState(Catalog, "promo", record);
        var fresh = new ScreenEditorState(Catalog, "promo", record);
        fresh.SetXamlText(fresh.Xaml.Text.Replace("<Label />", "<Button />", StringComparison.Ordinal));
        await fresh.SaveAsync(client);

        Assert.Equal(EditorOperationStatus.Conflict, await stale.DeleteAsync(client));
        Assert.True(store.Records.ContainsKey("promo"));

        Assert.Equal(EditorOperationStatus.Succeeded, await fresh.DeleteAsync(client));
        Assert.False(store.Records.ContainsKey("promo"));
        Assert.True(fresh.IsNew);
        Assert.Equal(EditorOperationStatus.NotApplicable, await NewState().DeleteAsync(client));
    }

    [Fact]
    public void Meta_rules_values_and_data_editing_goes_through_the_xaml()
    {
        var state = NewState();
        state.Select(state.Xaml.Root!.Descendants().First(e => e.Name.LocalName == "Label"));

        state.EditDocument(m => AuthoringModel.SetMeta(m, "RenderMode", "InteractiveClient"));
        state.EditDocument(m => AuthoringModel.SetValues(m, [new ValueEntry("title", null, "Hello")]));
        state.EditDocument(m => AuthoringModel.SetRules(m, [new RuleEntry(RuleKind.Calc, "len", "len(Values.title)")]));
        state.EditDocument(m => AuthoringModel.SetDataSources(m, [new DataSourceEntry("videos", "videos.list", "page=1")]));

        Assert.Equal("Label", state.Selected!.Name.LocalName);
        Assert.Equal(XamlR.Protocol.RenderMode.InteractiveClient, state.Meta.RenderMode);
        Assert.Single(state.Compiled.Rules);
        Assert.Equal("Hello", state.PreviewValues["title"].GetString());
        Assert.Equal(2, state.PreviewValues["videos"].GetArrayLength());
        Assert.Contains("videos", state.KnownValueKeys);
        Assert.True(state.Report.IsValid, string.Join("; ", state.Report.Diagnostics.Select(d => d.Message)));
        Assert.True(state.IsDirty);
    }

    [Fact]
    public void Unknown_data_source_is_a_warning()
    {
        var state = NewState("<xr:Data><xr:Source Key=\"x\" Name=\"nope.list\" /></xr:Data><Label />");

        Assert.Contains(state.Report.Diagnostics, d => d.Code == "designer/data-source" && d.Severity == DiagnosticSeverity.Warning);
        Assert.True(state.Report.IsValid);
    }

    [Fact]
    public void Requires_controls_and_actions_are_suggested_from_usage()
    {
        var state = NewState("<VerticalStackLayout><c:rating Value=\"3\" /><Button xr:Action.Name=\"device.camera\" /></VerticalStackLayout>");

        Assert.Equal(["rating"], state.SuggestedRequiresControls);
        Assert.Equal(["device.camera"], state.SuggestedRequiresActions);
        Assert.Contains(state.Report.Diagnostics, d => d.Code == "meta/requires-controls");

        state.EditDocument(m => AuthoringModel.SetMeta(m, "RequiresControls", "rating"));
        Assert.Empty(state.SuggestedRequiresControls);
        Assert.DoesNotContain(state.Report.Diagnostics, d => d.Code == "meta/requires-controls");
    }

    [Fact]
    public void Designer_content_checks_ignore_authoring_blocks()
    {
        var state = NewState("<xr:Values><xr:Value Key=\"a\" Value=\"1\" /></xr:Values><VerticalStackLayout><Label><Button /></Label><Border><Label /><Label /></Border></VerticalStackLayout>");

        Assert.Equal(2, state.Report.Diagnostics.Count(d => d.Code == "designer/content"));
        Assert.True(state.Report.IsValid);
    }

    [Fact]
    public void Clicking_a_diagnostic_selects_its_element()
    {
        var state = NewState("<VerticalStackLayout>\n<Label />\n<Button Text=\"{Binding Values[x.y]}\" />\n</VerticalStackLayout>");
        var diagnostic = state.Report.Diagnostics.First(d => d.Code == "lint/dotted-key" && d.Line > 0);

        Assert.Equal("Button", state.SelectDiagnostic(diagnostic)!.Name.LocalName);
    }

    [Fact]
    public async Task Resource_pack_is_validated_locally_and_saved_with_etag()
    {
        // Server stand-in: the store's concurrency token travels only in GET's ETag header.
        var current = (Version: "v1", Tag: "t1", Xaml: ResourcePackState.StarterXaml);
        var handler = new FakeHttpHandler()
            .On("GET", Root + "/resources", _ =>
            {
                var response = FakeHttpHandler.Json(new ResourcePack { Version = current.Version, Xaml = current.Xaml }, XamlRJsonContext.Default.ResourcePack);
                response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"" + current.Tag + "\"");
                return response;
            })
            .On("PUT", Root + "/resources", r =>
            {
                var request = JsonSerializer.Deserialize(r.Body!, XamlRJsonContext.Default.SaveScreenRequest)!;
                if (request.ExpectedETag != current.Tag)
                {
                    return FakeHttpHandler.Json(new ResourcePack { Version = current.Version, Xaml = current.Xaml }, XamlRJsonContext.Default.ResourcePack, HttpStatusCode.Conflict);
                }

                current = ("v2", "t2", request.Xaml);
                return FakeHttpHandler.Json(new ResourcePack { Version = current.Version, Xaml = current.Xaml }, XamlRJsonContext.Default.ResourcePack);
            });
        var client = handler.CreateClient();
        var state = new ResourcePackState(Catalog);
        await state.LoadAsync(client);
        Assert.Equal(["Primary", "CardStyle"], state.Keys);

        state.SetXaml(Screen("<Label />"));
        Assert.Contains(state.Report.Diagnostics, d => d.Code == "sanitizer/root");
        Assert.Equal(EditorOperationStatus.BlockedByValidation, await state.SaveAsync(client));
        Assert.Single(handler.Requests);

        state.SetXaml(ResourcePackState.StarterXaml.Replace("CardStyle", "Primary", StringComparison.Ordinal));
        Assert.Contains(state.Report.Diagnostics, d => d.Code == "resources/duplicate-key");

        state.SetXaml(ResourcePackState.StarterXaml.Replace("#512BD4", "#000000", StringComparison.Ordinal));
        Assert.Equal(EditorOperationStatus.Succeeded, await state.SaveAsync(client));
        Assert.Equal(("v2", "t2"), (state.Record!.Version, state.Record.ETag));
        Assert.False(state.IsDirty);

        current = ("v3", "t3", ResourcePackState.StarterXaml);   // someone else saves
        state.SetXaml(ResourcePackState.StarterXaml.Replace("#512BD4", "#111111", StringComparison.Ordinal));
        Assert.Equal(EditorOperationStatus.Conflict, await state.SaveAsync(client));
        Assert.Equal(("v3", "t3"), (state.Conflict!.Version, state.Conflict.ETag));
        state.TakeServerVersion();
        Assert.False(state.IsDirty);
        Assert.False(state.HasConflict);
    }
}
