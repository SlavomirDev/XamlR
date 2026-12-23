using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using XamlR.Protocol;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Xaml;
using XamlR.Server.Redis;

namespace XamlR.Server.Tests;

public sealed class TemplateEngineTests
{
    private const string Root = "<ContentView xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2009/xaml\">{0}</ContentView>";

    private static IXamlTemplateEngine CreateEngine() =>
        new ServiceCollection().AddXamlR().Services.BuildServiceProvider().GetRequiredService<IXamlTemplateEngine>();

    private static string Doc(string body) => string.Format(System.Globalization.CultureInfo.InvariantCulture, Root, body);

    [Fact]
    public void Substituted_values_are_xml_escaped()
    {
        var xaml = CreateEngine().RenderText(Doc("<Label Text=\"{{ name }}\" />"), new { name = "\"/><WebView Source=\"https://evil\"/><Label Text=\"&" });
        Assert.DoesNotContain("<WebView", xaml, StringComparison.Ordinal);
        Assert.Contains("&quot;/&gt;&lt;WebView", xaml, StringComparison.Ordinal);
        Assert.True(XamlSanitizer.Default.Sanitize(xaml).IsSafe);
    }

    [Theory]
    [InlineData("{Binding Values[password]}")]
    [InlineData("{x:Static sys:Environment.MachineName}")]
    [InlineData("Hello { StaticResource Secret}")]
    [InlineData("{:Static Foo}")]
    public void Braces_in_values_can_neither_inject_markup_nor_get_the_screen_rejected(string value)
    {
        var xaml = CreateEngine().RenderText(Doc("<Label Text=\"{{ value }}\" />"), new { value });
        Assert.True(XamlSanitizer.Default.Sanitize(xaml).IsSafe);
        Assert.DoesNotContain("Text=\"{Binding", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("{x:Static", xaml, StringComparison.Ordinal);
        Assert.Contains(XamlText.NeutralizedBrace.ToString(), xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void A_leading_format_brace_gets_the_xaml_escape_prefix()
    {
        Assert.Equal("{}{0} items", XamlText.Literal("{0} items"));
        Assert.Equal("a {0} b", XamlText.Literal("a {0} b"));
        var xaml = CreateEngine().RenderText(Doc("<Label Text=\"{{ value }}\" />"), new { value = "{0} items" });
        Assert.True(XamlSanitizer.Default.Sanitize(xaml).IsSafe);
    }

    [Fact]
    public void Numbers_are_invariant_booleans_are_xaml_and_control_characters_are_dropped()
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("ru-RU");
        try
        {
            var xaml = CreateEngine().RenderText("{{ a }}|{{ b }}|{{ c }}", new Dictionary<string, object?> { ["a"] = 1.5m, ["b"] = true, ["c"] = "x\u0001y\nz" });
            Assert.Equal("1.5|True|xy&#10;z", xaml);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public void Raw_fragments_are_not_escaped_and_loops_work()
    {
        var xaml = CreateEngine().RenderText(Doc("{{ for i in items }}<Label Text=\"{{ i }}\" />{{ end }}{{ extra | raw }}"), new { items = new[] { 1, 2 }, extra = "<Label Text=\"raw\" />" });
        Assert.Contains("<Label Text=\"1\" /><Label Text=\"2\" /><Label Text=\"raw\" />", xaml, StringComparison.Ordinal);
        Assert.True(XamlSanitizer.Default.Sanitize(xaml).IsSafe);
    }

    [Fact]
    public void Template_errors_and_unknown_variables_fail_loudly()
    {
        var engine = CreateEngine();
        Assert.Throws<InvalidOperationException>(() => engine.RenderText("{{ if }}"));
        Assert.ThrowsAny<Exception>(() => engine.RenderText("{{ missing }}", new { present = 1 }));
        Assert.Throws<FileNotFoundException>(() => engine.Render("does-not-exist"));
        Assert.Throws<ArgumentException>(() => engine.Render("../secrets"));
    }
}

public sealed class XamlBuilderTests
{
    [Fact]
    public void Builder_output_passes_the_sanitizer_and_escapes_literals()
    {
        var xaml = Xaml.ContentView(
            Xaml.VerticalStackLayout(
                Xaml.Label("<b>\"Tom & Jerry\"</b> {x:Static Foo}").FontSize(14.5).IsVisible(true),
                Xaml.Entry().Bind("Text", "email", twoWay: true).Placeholder("Email").Keyboard("Email"),
                Xaml.Button("Go").Action("cart.setQty", "qty1", 300).Optimistic("local.inc", "qty1,1").XName("go"),
                Xaml.Button("Receipt").Action("device.openUrl").ActionParameterBinding("receiptUrl"),
                Xaml.Grid("Auto,*", "*,*", Xaml.Label("a").Row(1).Column(1).ColumnSpan(1)),
                Xaml.Image("https://example.com/a.png"))
            .Padding("16").Spacing(8)).ToXaml();

        var result = XamlSanitizer.Default.Sanitize(xaml);
        Assert.True(result.IsSafe, result.ToString());
        Assert.Contains("FontSize=\"14.5\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsVisible=\"True\"", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding Values[email], Mode=TwoWay}", xaml, StringComparison.Ordinal);
        Assert.Contains("xr:Action.Debounce=\"300\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"go\"", xaml, StringComparison.Ordinal);
        Assert.Contains("&lt;b&gt;&quot;Tom &amp; Jerry&quot;", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("{x:Static", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void Builder_rejects_invalid_names_and_keys()
    {
        Assert.Throws<ArgumentException>(() => Xaml.Label().Bind("Text", "user.name"));
        Assert.Throws<ArgumentException>(() => Xaml.Label().XName("1bad"));
        Assert.Throws<ArgumentException>(() => new XamlElement("Label onclick"));
        Assert.Throws<ArgumentException>(() => Xaml.Label().Set("Text\" Clicked=\"x", "v"));
        Assert.Throws<ArgumentException>(() => Xaml.Label().SetMarkup("Text", "plain"));
        Assert.Throws<ArgumentException>(() => XamlText.Binding("a b"));
    }

    [Fact]
    public void Custom_controls_use_the_controls_namespace()
    {
        var xaml = Xaml.ContentView(Xaml.Control("rating").Set("Value", 3)).ToXaml();
        Assert.Contains("<c:rating Value=\"3\"", xaml, StringComparison.Ordinal);
        var options = XamlSanitizerOptions.CreateDefault();
        options.AllowedControls.Add("rating");
        Assert.True(new XamlSanitizer(options).Sanitize(xaml).IsSafe);
    }
}

public sealed class SessionStoreTests
{
    private static SessionData Sample() => new()
    {
        Id = "abc",
        UserKey = "alice",
        CreatedAt = DateTimeOffset.UnixEpoch,
        Client = new ClientHello { AppVersion = "1.2.3", SupportedRenderModes = [RenderMode.InteractiveServer], SupportedActions = ["device.camera"] },
        Rev = 7,
        ScreenId = "cart",
        ScreenRenderMode = RenderMode.InteractiveClient,
        ScreenBaseRev = 5,
        State = { ["n"] = System.Text.Json.JsonSerializer.SerializeToElement(3) },
        RecentEvents = [new CachedEventResult { EventId = "e1", Response = "[]" }],
    };

    [Fact]
    public void SessionData_round_trips()
    {
        var copy = SessionDataSerializer.Deserialize(SessionDataSerializer.Serialize(Sample()));
        Assert.Equal("alice", copy.UserKey);
        Assert.Equal(RenderMode.InteractiveServer, Assert.Single(copy.Client.SupportedRenderModes));
        Assert.Equal(RenderMode.InteractiveClient, copy.ScreenRenderMode);
        Assert.Equal(7, copy.Rev);
        Assert.Equal(3, copy.State["n"].GetInt32());
        Assert.Equal("e1", Assert.Single(copy.RecentEvents).EventId);
    }

    [Fact]
    public async Task InMemory_store_slides_expires_and_never_resurrects()
    {
        var clock = new ManualTimeProvider();
        using var store = new InMemorySessionStore(clock);
        await store.SaveAsync(Sample(), TimeSpan.FromMinutes(1), default);
        Assert.NotNull(await store.LoadAsync("abc", default));

        clock.Advance(TimeSpan.FromSeconds(50));
        await store.SaveAsync(Sample(), expiry: null, default);
        clock.Advance(TimeSpan.FromSeconds(20));
        Assert.Null(await store.LoadAsync("abc", default));

        await store.SaveAsync(Sample(), expiry: null, default);
        Assert.Null(await store.LoadAsync("abc", default));

        await store.SaveAsync(Sample(), TimeSpan.FromMinutes(1), default);
        await store.RemoveAsync("abc", default);
        Assert.Null(await store.LoadAsync("abc", default));
    }

    [Fact]
    public async Task Redis_store_round_trips_when_a_server_is_configured()
    {
        var configuration = Environment.GetEnvironmentVariable("XAMLR_REDIS");
        if (string.IsNullOrEmpty(configuration))
        {
            return; // Set XAMLR_REDIS=localhost:6379 to run against a real Redis.
        }

        using var redis = await ConnectionMultiplexer.ConnectAsync(configuration);
        var store = new RedisSessionStore(redis, Options.Create(new RedisSessionStoreOptions { KeyPrefix = "xamlr-test:" + Guid.NewGuid().ToString("N") + ":" }));
        var session = Sample();
        await store.SaveAsync(session, expiry: null, default);
        Assert.Null(await store.LoadAsync(session.Id, default));

        await store.SaveAsync(session, TimeSpan.FromMinutes(1), default);
        Assert.Equal(7, (await store.LoadAsync(session.Id, default))!.Rev);
        session.Rev = 8;
        await store.SaveAsync(session, expiry: null, default);
        Assert.Equal(8, (await store.LoadAsync(session.Id, default))!.Rev);
        await store.RemoveAsync(session.Id, default);
        Assert.Null(await store.LoadAsync(session.Id, default));
    }

    [Fact]
    public void Redis_store_registers_through_the_builder()
    {
        var services = new ServiceCollection();
        services.AddXamlR().AddRedisSessionStore("localhost:1,abortConnect=false", o => o.KeyPrefix = "x:");
        Assert.Single(services, d => d.ServiceType == typeof(ISessionStore) && d.ImplementationType == typeof(RedisSessionStore));
    }
}

public sealed class DiagnosticsTests(SampleAppFactory factory) : IClassFixture<SampleAppFactory>
{
    [Fact]
    public async Task Activities_and_metrics_are_published_under_XamlR()
    {
        var activities = new ConcurrentBag<string>();
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == XamlRDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity => activities.Add(activity.OperationName),
        };
        ActivitySource.AddActivityListener(activityListener);

        var measurements = new ConcurrentBag<string>();
        using var meterListener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == XamlRDiagnostics.MeterName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, _, _, _) => measurements.Add(instrument.Name));
        meterListener.SetMeasurementEventCallback<double>((instrument, _, _, _) => measurements.Add(instrument.Name));
        meterListener.Start();

        using var client = factory.CreateTnClient();
        await client.HelloAsync();
        await client.ScreenAsync("login");
        await client.EventAsync("login", "auth.login", values: new { email = "a@b.c", password = "demo" });

        Assert.Contains("XamlR.Hello", activities);
        Assert.Contains("XamlR.Screen", activities);
        Assert.Contains("XamlR.Event", activities);
        Assert.Contains("xamlr.sessions.created", measurements);
        Assert.Contains("xamlr.renders", measurements);
        Assert.Contains("xamlr.events", measurements);
        Assert.Contains("xamlr.event.duration", measurements);
    }
}
