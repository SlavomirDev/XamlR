using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using XamlR.Protocol;
using XamlR.Protocol.Caching;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;

namespace XamlR.Server.Tests;

/// <summary>Shared sources (ARCHITECTURE §28): tags, omission of what the client already has, stale-source notices from actions, and batched refetches.</summary>
public sealed class SharedSourceTests
{
    private const string Ns = "xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2009/xaml\" xmlns:xr=\"http://schemas.xamlr.dev/xaml/2026\"";

    private static string Screen(string sources, string meta = "") =>
        $"<ContentView {Ns} {meta}><xr:Values><xr:Value Key=\"mine\" Value=\"x\" /></xr:Values><xr:Data>{sources}</xr:Data><Label Text=\"x\" /></ContentView>";

    private static async Task<ShowScreen> GetAsync(TnClient client, string screen, string? have = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/_xamlr/screen/" + screen);
        request.Headers.Add(XamlRConstants.SessionHeader, client.SessionId);
        if (have is not null)
        {
            request.Headers.Add(XamlRConstants.HaveHeader, have);
        }

        using var response = await client.Http.SendAsync(request);
        return Assert.IsType<ShowScreen>(Assert.Single(client.Track(ProtocolSerializer.DeserializeBatch(await response.Content.ReadAsStringAsync()))));
    }

    [Fact]
    public async Task A_delegate_that_does_not_see_the_screen_is_shared()
    {
        await using var app = await ConventionTests.ConventionApp.StartAsync(
            files: new()
            {
                ["Board.xaml"] = Screen("<xr:Source Key=\"a\" Name=\"s.own\" /><xr:Source Key=\"b\" Name=\"s.screen\" /><xr:Source Key=\"c\" Name=\"s.request\" /><xr:Source Key=\"d\" Name=\"s.not\" /><xr:Source Key=\"e\" Name=\"s.class\" />"),
            },
            services: x => x.AddDataSource<ClassSource>("s.class"),
            map: a =>
            {
                a.MapXamlRData("s.own", (string? month, ClaimsPrincipal user) => "own");
                a.MapXamlRData("s.screen", (DataSourceContext screen) => screen.ScreenId);
                a.MapXamlRData("s.request", (Microsoft.AspNetCore.Http.HttpContext http) => http.Request.Method);
                a.MapXamlRData("s.not", () => 1).NotShared();
            });
        using var client = app.CreateClient("ann");
        await client.HelloAsync();
        var show = await GetAsync(client, "board");

        Assert.Equal(["a"], show.DataSources.Where(static d => d.Shared).Select(static d => d.Key));
        Assert.Equal(SourceTags.Of(show.Values["a"]), Assert.Single(show.Tags!).Value);
        Assert.NotNull(show.Tag);
        Assert.All(show.DataSources, d => Assert.False(d.NotSent));
    }

    [Fact]
    public async Task What_the_client_has_is_left_out()
    {
        var book = "one";
        await using var app = await ConventionTests.ConventionApp.StartAsync(
            files: new() { ["Board.xaml"] = Screen("<xr:Source Key=\"tasks\" Name=\"s.tasks\" /><xr:Source Key=\"book\" Name=\"s.book\" />", "xr:Meta.Title=\"Board\" xr:Meta.OfflineActions=\"a.b\"") },
            map: a =>
            {
                a.MapXamlRData("s.tasks", () => new[] { "bread" });
                a.MapXamlRData("s.book", () => book);
            });
        using var client = app.CreateClient();
        await client.HelloAsync();
        var first = await GetAsync(client, "board");
        string Have(ShowScreen s) => new SourceTags(s.Tag, s.Tags!).ToHeader()!;

        // Nothing changed: the response is under 500 bytes.
        var same = await GetAsync(client, "board", Have(first));
        Assert.True(same.Same);
        Assert.Equal(first.Tag, same.Tag);
        Assert.Equal(first.Tags, same.Tags);
        Assert.Empty(same.Values);
        Assert.Empty(same.Xaml);
        Assert.Empty(same.DataSources);
        Assert.Empty(same.OfflineActions);
        Assert.True(ProtocolSerializer.SerializeBatch([same]).Length < 500);

        // One source changed: only that source is sent.
        book = "two";
        var changed = await GetAsync(client, "board", Have(first));
        Assert.True(changed.Same);
        Assert.Equal("book", Assert.Single(changed.Values).Key);

        // A different screen tag: the full screen is sent, minus the values the client already has.
        var other = await GetAsync(client, "board", "other;" + Have(first).Split(';')[1]);
        Assert.False(other.Same);
        Assert.Equal("Board", other.Title);
        Assert.Equal(["book", "mine"], other.Values.Keys.Order());

        // An invalid header is treated as no cached state.
        Assert.Equal(["book", "mine", "tasks"], (await GetAsync(client, "board", "rubbish")).Values.Keys.Order());
    }

    [Fact]
    public async Task A_source_that_failed_has_no_tag()
    {
        await using var app = await ConventionTests.ConventionApp.StartAsync(
            files: new() { ["Board.xaml"] = Screen("<xr:Source Key=\"tasks\" Name=\"s.tasks\" />") },
            map: a => a.MapXamlRData("s.tasks", string () => throw new InvalidOperationException("down")));
        using var client = app.CreateClient();
        await client.HelloAsync();
        Assert.Empty((await GetAsync(client, "board")).Tags!);
        var asked = await SourcesAsync(client, new SourceRequest { ScreenId = "board", Key = "tasks", Tag = "t" });
        Assert.Equal((null, false, false), (asked[0].Value, asked[0].Same, asked[0].Gone));
    }

    [Fact]
    public async Task An_action_says_what_it_made_stale_before_its_values()
    {
        await using var app = await ConventionTests.ConventionApp.StartAsync(
            files: new() { ["Board.xaml"] = Screen("<xr:Source Key=\"tasks\" Name=\"s.tasks\" />", "xr:Meta.OfflineActions=\"t.add\"") },
            map: a =>
            {
                a.MapXamlRData("s.tasks", () => "bread");
                a.MapXamlRAction("t.add", async (IUiResponder ui) =>
                {
                    await ui.Update("tasks", "milk");
                    await ui.Stale("s.agenda", "s.tasks");
                }).Stales("s.board*", "s.tasks");
            });
        using var client = app.CreateClient();
        await client.HelloAsync();
        await GetAsync(client, "board");

        var batch = await client.EventAsync("board", "t.add");
        Assert.Equal(["s.agenda", "s.tasks", "s.board*"], Assert.IsType<StaleSources>(batch[0]).Names);
        var update = Assert.IsType<UpdateValues>(batch[1]);
        Assert.Equal(SourceTags.Of(update.Values["tasks"]), update.Tags!["tasks"]);

        // A replay of queued events reports stale sources once for the whole batch.
        var (_, replayed) = await client.PostAsync(XamlRConstants.ReplayPath, new ClientReplay
        {
            SessionId = client.SessionId!,
            Events = [.. Enumerable.Range(0, 3).Select(static i => new QueuedEvent { EventId = "q" + i, ScreenId = "board", Action = "t.add" })],
        });
        Assert.Equal(["s.agenda", "s.tasks", "s.board*"], Assert.IsType<StaleSources>(replayed[0]).Names);
        Assert.Equal(3, Assert.IsType<ReplayAck>(replayed[1]).Results.Count);
    }

    [Fact]
    public async Task Many_sources_are_asked_for_at_once_and_the_unchanged_cost_only_their_tags()
    {
        await using var app = await ConventionTests.ConventionApp.StartAsync(
            files: new()
            {
                ["Board.xaml"] = Screen("<xr:Source Key=\"tasks\" Name=\"s.tasks\" Parameters=\"month=$parameter\" /><xr:Source Key=\"own\" Name=\"s.own\" />"),
                ["Staff.xaml"] = Screen("<xr:Source Key=\"tasks\" Name=\"s.secret\" />"),
            },
            configure: s => s.Configure<XamlROptions>(o => o.ScreenPolicies["staff"] = "Admin"),
            map: a =>
            {
                a.MapXamlRData("s.tasks", (string? month) => "tasks of " + month);
                a.MapXamlRData("s.own", (DataSourceContext screen) => screen.ScreenId);
                a.MapXamlRData("s.secret", () => "secret");
            });
        using var client = app.CreateClient("ann");
        await client.HelloAsync();
        var show = await GetAsync(client, "board");

        var values = await SourcesAsync(
            client,
            new SourceRequest { ScreenId = "board", Key = "tasks", Parameter = "2026-11" },
            new SourceRequest { ScreenId = "board", Key = "tasks", Tag = show.Tags!["tasks"] },
            new SourceRequest { ScreenId = "board", Key = "own" },
            new SourceRequest { ScreenId = "board", Key = "none" },
            new SourceRequest { ScreenId = "nowhere", Key = "tasks" },
            new SourceRequest { ScreenId = "staff", Key = "tasks" });

        Assert.Equal("tasks of 2026-11", values[0].Value!.Value.GetString());
        Assert.Equal(SourceTags.Of(values[0].Value!.Value), values[0].Tag);
        Assert.True(values[1].Same);
        Assert.Null(values[1].Value);
        Assert.All(values.Skip(2), v => Assert.True(v.Gone));

        var (_, stranger) = await client.PostAsync(XamlRConstants.SourcesPath, new ClientSources { SessionId = "other", Items = [new SourceRequest { ScreenId = "board", Key = "tasks" }] });
        Assert.Equal(ErrorCodes.SessionExpired, Assert.IsType<ErrorMessage>(Assert.Single(stranger)).Code);
        var (_, many) = await client.PostAsync(XamlRConstants.SourcesPath, new ClientSources { SessionId = client.SessionId!, Items = [.. Enumerable.Repeat(new SourceRequest { ScreenId = "board", Key = "tasks" }, ClientSources.MaxItems + 1)] });
        Assert.Equal(ErrorCodes.BadRequest, Assert.IsType<ErrorMessage>(Assert.Single(many)).Code);
    }

    [Fact]
    public async Task Events_need_not_carry_the_data_back()
    {
        await using var app = await ConventionTests.ConventionApp.StartAsync(
            files: new() { ["Board.xaml"] = Screen("<xr:Source Key=\"tasks\" Name=\"s.tasks\" />") },
            configure: s => s.Configure<XamlROptions>(o => o.EventsCarryData = false),
            map: a => a.MapXamlRData("s.tasks", () => "bread"));
        using var client = app.CreateClient();
        await client.HelloAsync();
        Assert.True(Assert.Single((await GetAsync(client, "board")).DataSources).NotSent);
    }

    [Fact]
    public async Task Hello_says_whose_session_it_is()
    {
        await using var app = await ConventionTests.ConventionApp.StartAsync();
        async Task<string?> Of(string? user)
        {
            using var client = app.CreateClient(user);
            return (await client.HelloAsync()).OfType<HelloAck>().Single().Person;
        }

        Assert.Null(await Of(null));
        Assert.Equal(await Of("ann"), await Of("ann"));
        Assert.NotEqual(await Of("ann"), await Of("bob"));
        Assert.DoesNotContain("ann", (await Of("ann"))!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_apps_controls_travel_once_then_their_hash_is_enough()
    {
        await using var app = await ConventionTests.ConventionApp.StartAsync(
            files: new() { ["Stars.xaml"] = "<ContentView " + Ns + " xmlns:c=\"http://schemas.xamlr.dev/xaml/2026/controls\"><c:stars StarCount=\"5\" /></ContentView>" },
            configure: s => s.Configure<XamlROptions>(o => o.LearnControlsFromClients = true));
        var stars = new XamlR.Protocol.Xaml.XamlControlDescriptor { Alias = "stars", Attributes = ["StarCount"] };
        var hash = ControlsHash.Of([stars]);

        using var first = app.CreateClient();
        var ack = (await first.HelloAsync(h =>
        {
            h.SupportedControls.Add("stars");
            h.Controls.Add(stars);
        })).OfType<HelloAck>().Single();
        Assert.Equal(hash, ack.ControlsHash);

        using var next = app.CreateClient();
        Assert.Equal(hash, (await next.HelloAsync(h =>
        {
            h.SupportedControls.Add("stars");
            h.ControlsHash = hash;
        })).OfType<HelloAck>().Single().ControlsHash);
        Assert.Contains("StarCount", (await GetAsync(next, "stars")).Xaml, StringComparison.Ordinal);

        // An unknown controls hash (another app, or after a server restart): the server asks for the hello again, with the controls.
        using var stranger = app.CreateClient();
        var wanted = (await stranger.HelloAsync(h =>
        {
            h.SupportedControls.Add("stars");
            h.ControlsHash = "unknown";
        })).OfType<HelloAck>().Single();
        Assert.True(wanted.ControlsWanted);
        Assert.Empty(wanted.SessionId);
    }

    [Fact]
    public async Task A_photo_that_waited_offline_goes_to_the_screen_it_was_taken_on_once()
    {
        var got = new List<(string? Pet, DateTimeOffset? At, string? Parameter)>();
        await using var app = await ConventionTests.ConventionApp.StartAsync(
            files: new()
            {
                ["Pets.xaml"] = $"<ContentView {Ns} xr:Meta.OfflineActions=\"pet.photo\"><Button xr:Action.Name=\"device.camera\" xr:Action.Parameter=\"photo?resize=1200&amp;upload=pet.photo\" /></ContentView>",
                ["Other.xaml"] = $"<ContentView {Ns}><Button xr:Action.Name=\"device.camera\" xr:Action.Parameter=\"photo?upload=pet.photo\" /></ContentView>",
                ["Home.xaml"] = $"<ContentView {Ns}><Label Text=\"x\" /></ContentView>",
            },
            services: x => x.AddUploadHandler<PetPhoto>("pet.photo", o => o.AllowedTypes.Add("image/png")),
            configure: s => s.AddSingleton(got));
        using var client = app.CreateClient("ann");
        await client.HelloAsync();
        await GetAsync(client, "home");

        async Task<(HttpStatusCode, IReadOnlyList<ServerMessage>)> SendAsync(string screen, string id)
        {
            using var content = new MultipartFormDataContent();
            var part = new ByteArrayContent(SampleUploadTests.Png());
            part.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
            content.Add(part, "file", "pet.png");
            content.Add(new StringContent("{\"petId\":\"p7\",\"bad.key\":1}"), XamlRConstants.UploadValuesField);
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/_xamlr/upload/{screen}?key=photo&handler=pet.photo") { Content = content };
            request.Headers.Add(XamlRConstants.SessionHeader, client.SessionId);
            request.Headers.Add(XamlRConstants.QueuedHeader, id + ";2026-12-01T10:00:00.0000000+00:00;Bublik");
            using var response = await client.Http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, text.Length == 0 ? [] : ProtocolSerializer.DeserializeBatch(text));
        }

        // The session now shows another screen; the upload is accepted because the screen it was taken on allows it offline.
        var (status, batch) = await SendAsync("pets", "u1");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Empty(batch);
        Assert.Equal((HttpStatusCode.OK, 0), ((await SendAsync("pets", "u1")).Item1, (await SendAsync("pets", "u1")).Item2.Count));
        Assert.Equal([("p7", (DateTimeOffset?)new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero), (string?)"Bublik")], got);

        // A screen that does not allow the action offline: rejected.
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync("other", "u2")).Item1);
        Assert.Single(got);
    }

    private sealed class PetPhoto(List<(string? Pet, DateTimeOffset? At, string? Parameter)> got) : IUploadHandler
    {
        public Task<object?> HandleAsync(UploadContext context)
        {
            Assert.False(context.ScreenValues.ContainsKey("bad.key"));
            got.Add((context.ScreenValues["petId"].GetString(), context.QueuedAt, context.ScreenParameter));
            return Task.FromResult<object?>(null);
        }
    }

    private static async Task<List<SourceValue>> SourcesAsync(TnClient client, params SourceRequest[] items)
    {
        var (status, batch) = await client.PostAsync(XamlRConstants.SourcesPath, new ClientSources { SessionId = client.SessionId!, Items = [.. items] });
        Assert.Equal(HttpStatusCode.OK, status);
        return Assert.IsType<SourceValues>(Assert.Single(batch)).Items;
    }

    private sealed class ClassSource : IScreenDataSource
    {
        public Task<object?> LoadAsync(DataSourceContext context) => Task.FromResult<object?>("class");
    }
}
