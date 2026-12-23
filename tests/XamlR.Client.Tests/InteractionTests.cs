using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using XamlR.Client.Actions;
using XamlR.Client.Rendering;
using XamlR.Client.Transport;
using XamlR.Client.Xaml;
using XamlR.Protocol;
using XamlR.Protocol.Animation;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;

namespace XamlR.Client.Tests;

/// <summary>Animations swap the static animator, so these tests do not run in parallel with each other.</summary>
[CollectionDefinition("Animations", DisableParallelization = true)]
public sealed class AnimationsCollection
{
}

/// <summary>The xr:Animate runtime (ARCHITECTURE §16).</summary>
[Collection("Animations")]
public sealed class AnimationTests : IDisposable
{
    private readonly RecordingAnimator _animator = new();
    private readonly IElementAnimator _previous = Animate.Animator;

    public AnimationTests()
    {
        Animate.Animator = _animator;
        Animate.ReduceMotion = false;
    }

    public void Dispose()
    {
        Animate.Animator = _previous;
        Animate.ReduceMotion = false;
    }

    [Fact]
    public async Task Parallel_entrance_starts_from_the_offset_and_ends_at_rest()
    {
        var view = new Label();
        Animate.SetAppear(view, "FadeIn(ms=10) & SlideIn(Up, 24, ms=10, ease=CubicOut)");

        var run = Animate.RunAsync(view, Animate.AnimationTrigger.Appear);
        Assert.Equal(0, view.Opacity);
        Assert.Equal(24, view.TranslationY);
        await run;

        Assert.Equal(1, view.Opacity);
        Assert.Equal(0, view.TranslationY);
        Assert.Contains("fade:1", _animator.Ops);
        Assert.Contains("translate:0,0", _animator.Ops);
    }

    [Fact]
    public async Task Repeats_and_nested_sequences_expand()
    {
        var shake = new Label();
        Animate.SetTap(shake, "Shake(ms=12) x2");
        await Animate.RunAsync(shake, Animate.AnimationTrigger.Tap);
        Assert.Equal(12, _animator.Ops.Count(o => o.StartsWith("translate:", StringComparison.Ordinal)));
        Assert.Equal(0, shake.TranslationX);

        _animator.Ops.Clear();
        var pulse = new Label();
        Animate.SetTap(pulse, "(Scale(0.95, 1, ms=10) then Pulse(ms=10)) x3");
        await Animate.RunAsync(pulse, Animate.AnimationTrigger.Tap);
        Assert.Equal(9, _animator.Ops.Count(o => o.StartsWith("scale:", StringComparison.Ordinal)));
        Assert.Equal(1, pulse.Scale);
    }

    [Fact]
    public async Task Restarting_a_trigger_cancels_its_running_forever_loop()
    {
        var spinner = new Label();
        Animate.SetAppear(spinner, "Rotate(360, ms=100, ease=Linear) forever");

        var first = Animate.RunAsync(spinner, Animate.AnimationTrigger.Appear);
        await Task.Delay(40);
        Assert.False(first.IsCompleted);

        var second = Animate.RunAsync(spinner, Animate.AnimationTrigger.Appear);
        await first.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(second.IsCompleted);

        Animate.Hide(spinner); // no Disappear spec: hides immediately and stops every trigger
        await second.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(spinner.IsVisible);
    }

    [Fact]
    public async Task Rules_hide_after_the_disappear_animation_and_show_cancels_it()
    {
        var banner = new Label();
        Animate.SetDisappear(banner, "FadeOut(ms=60)");
        var values = new ValueBag { ["show"] = true };
        using var engine = new Rules.RulesEngine(
            [new ScreenRule { Kind = RuleKind.Visible, Target = "banner", Expression = "Values.show" }], values, _ => banner, NullLogger.Instance);
        engine.Run();
        Assert.True(banner.IsVisible);

        values["show"] = false;
        Assert.True(banner.IsVisible);
        await Wait.UntilAsync(() => !banner.IsVisible);
        Assert.Equal(1, banner.Opacity);
        Assert.Contains("fade:0", _animator.Ops);

        values["show"] = true;
        Assert.True(banner.IsVisible);
        values["show"] = false;
        values["show"] = true;
        await Task.Delay(150);
        Assert.True(banner.IsVisible);
    }

    [Fact]
    public async Task Reduce_motion_skips_animations()
    {
        Animate.ReduceMotion = true;
        var view = new Label();
        Animate.SetAppear(view, "FadeIn(ms=200)");
        Animate.SetDisappear(view, "FadeOut(ms=200)");

        await Animate.RunAsync(view, Animate.AnimationTrigger.Appear);
        Animate.Hide(view);

        Assert.Empty(_animator.Ops);
        Assert.Equal(1, view.Opacity);
        Assert.False(view.IsVisible);
    }

    [Fact]
    public async Task OnChange_runs_on_later_changes_but_not_on_the_initial_binding()
    {
        var loader = new XamlLoader(new ControlRegistry([]), new XamlRClientOptions(), NullLogger<XamlLoader>.Instance);
        var result = loader.Load(Xaml.Screen(
            "<VerticalStackLayout><Border x:Name=\"card\" xr:Animate.OnChange=\"Shake(ms=12)\" xr:Animate.When=\"{Binding Values[error]}\" />" +
            "<Label x:Name=\"other\" xr:Animate.OnChange=\"Pulse(ms=10)\" xr:Animate.When=\"{Binding Values[count]}\" /></VerticalStackLayout>"));
        Assert.True(result.Success, result.Error);
        var vm = new DynamicViewModel("login", RenderMode.Static, (_, _, _) => Task.CompletedTask);
        vm.Values["count"] = 1;
        result.View.BindingContext = vm;
        await Task.Delay(30);
        Assert.Empty(_animator.Ops);

        vm.Values["error"] = "Wrong password";
        await Wait.UntilAsync(() => _animator.Ops.Count(o => o.StartsWith("translate:", StringComparison.Ordinal)) == 6);

        vm.Values["count"] = 2;
        await Wait.UntilAsync(() => _animator.Ops.Any(o => o.StartsWith("scale:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Tap_runs_on_button_press_and_invalid_specs_are_ignored()
    {
        var button = new Button();
        Animate.SetTap(button, "Pulse(ms=10)");
        ((IButtonController)button).SendPressed();
        await Wait.UntilAsync(() => _animator.Ops.Count == 2);

        var broken = new Label();
        Animate.SetAppear(broken, "Explode(ms=10)");
        await Animate.RunAsync(broken, Animate.AnimationTrigger.Appear);
        Assert.Equal(2, _animator.Ops.Count);
    }
}

/// <summary>Local list operations, item context, reorder and files (ARCHITECTURE §18–§19).</summary>
public class ListAndFileTests
{
    private static readonly PickedFile Photo = new("me.png", "image/png", 3, new byte[] { 1, 2, 3 });

    // ----- Local list operations -----

    [Fact]
    public async Task List_actions_change_the_observable_list_and_rules_rerun()
    {
        await using var harness = new HostHarness();
        var show = UiHostTests.Show("todo", 1, "<Label Text=\"todo\" />", RenderMode.InteractiveClient,
            new() { ["items"] = new List<object?> { "a", "b", "c" }, ["draft"] = new Dictionary<string, object?> { ["title"] = "new" } });
        show.Rules.Add(new ScreenRule { Kind = RuleKind.Calc, Target = "count", Expression = "len(Values.items)" });
        await harness.ApplyAsync(new HelloAck { SessionId = "s1" }, show);
        var values = harness.Host.CurrentViewModel!.Values;
        var list = (ValueList)values["items"]!;
        var events = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        list.CollectionChanged += (_, e) => events.Add(e.Action);

        await harness.Host.InvokeActionAsync("local.add", "items=Values.draft");
        await harness.Host.InvokeActionAsync("local.insert", "items,0='first'");
        await harness.Host.InvokeActionAsync("local.remove", "items,2");
        await harness.Host.InvokeActionAsync("local.move", "items,0,2");

        Assert.Same(list, values["items"]);
        Assert.Equal(["a", "c", "first"], list.Take(3));
        Assert.Equal("new", Assert.IsType<ValueBag>(list[3])["title"]);
        Assert.Equal(4m, values["count"]);
        Assert.Equal(
            [System.Collections.Specialized.NotifyCollectionChangedAction.Add, System.Collections.Specialized.NotifyCollectionChangedAction.Add,
             System.Collections.Specialized.NotifyCollectionChangedAction.Remove, System.Collections.Specialized.NotifyCollectionChangedAction.Move],
            events);

        await harness.Host.InvokeActionAsync("local.clear", "items");
        Assert.Empty(list);
        Assert.Equal(0m, values["count"]);

        await harness.Host.InvokeActionAsync("local.add", "fresh=1");
        Assert.Equal([1m], (ValueList)values["fresh"]!);
        Assert.Equal(ActionOutcome.Failed, await harness.Host.InvokeActionAsync("local.remove", "items,5"));
        Assert.Equal(ActionOutcome.Failed, await harness.Host.InvokeActionAsync("local.add", "count=1"));
        Assert.DoesNotContain(harness.Http.Sent, m => m is ClientEvent);
    }

    [Fact]
    public async Task Local_add_with_obj_and_list_function_rules_work_together()
    {
        await using var harness = new HostHarness();
        var show = UiHostTests.Show("cart", 1, "<Label Text=\"cart\" />", RenderMode.InteractiveClient,
            new() { ["lines"] = new List<object?>(), ["newTitle"] = "Tea", ["newPrice"] = 2.5m });
        show.Rules.Add(new ScreenRule { Kind = RuleKind.Calc, Target = "total", Expression = "sum(Values.lines, 'item.price * item.qty')" });
        await harness.ApplyAsync(new HelloAck { SessionId = "s1" }, show);
        var values = harness.Host.CurrentViewModel!.Values;

        await harness.Host.InvokeActionAsync("local.add", "lines=obj('title', Values.newTitle, 'price', Values.newPrice, 'qty', 2)");
        await harness.Host.InvokeActionAsync("local.add", "lines=obj('title', 'Cake', 'price', 4, 'qty', 1)");

        var lines = (ValueList)values["lines"]!;
        Assert.Equal("Tea", Assert.IsType<ValueBag>(lines[0])["title"]);
        Assert.Equal(9m, values["total"]);

        await harness.Host.InvokeActionAsync("local.remove", "lines,0");
        Assert.Equal(4m, values["total"]);
    }

    [Fact]
    public async Task Item_context_targets_the_current_item_and_feeds_expressions()
    {
        await using var harness = new HostHarness();
        await harness.ApplyAsync(new HelloAck { SessionId = "s1" },
            UiHostTests.Show("todo", 1, "<Label Text=\"todo\" />", RenderMode.InteractiveClient, new() { ["items"] = new List<object?> { "a", "b", "c" } }));
        var vm = harness.Host.CurrentViewModel!;
        var list = (ValueList)vm.Values["items"]!;

        await vm.InvokeAsync("local.move", "items,1", ActionOrigin.User, new ItemContext(list[0], 0, list));
        Assert.Equal(["b", "a", "c"], list);

        await vm.InvokeAsync("local.set", "picked=item + '#' + index", ActionOrigin.User, new ItemContext("c", 2, list));
        Assert.Equal("c#2", vm.Values["picked"]);

        await vm.InvokeAsync("local.remove", "items", ActionOrigin.User, new ItemContext("a", 0, list)); // stale index; found by value
        Assert.Equal(["b", "c"], list);

        Assert.Equal(ActionOutcome.Failed, await harness.Host.InvokeActionAsync("local.remove", "items"));
    }

    [Fact]
    public async Task List_actions_are_refused_on_static_screens()
    {
        await using var harness = new HostHarness();
        await harness.ApplyAsync(new HelloAck { SessionId = "s1" },
            UiHostTests.Show("todo", 1, "<Label Text=\"todo\" />", RenderMode.Static, new() { ["items"] = new List<object?> { "a" } }));

        Assert.Equal(ActionOutcome.Rejected, await harness.Host.InvokeActionAsync("local.add", "items='b'"));
        Assert.Single((ValueList)harness.Host.CurrentViewModel!.Values["items"]!);
    }

    [Fact]
    public void Elements_inside_item_templates_find_their_item_and_index()
    {
        var items = new ValueList(["x", new Dictionary<string, object?> { ["t"] = 1 }, "z"]);
        var collection = new CollectionView { ItemsSource = items };
        var button = new Button { BindingContext = items[1] };
        button.Parent = collection;

        var context = Client.Xaml.Action.FindItemContext(button);

        Assert.NotNull(context);
        Assert.Same(items[1], context.Item);
        Assert.Equal(1, context.Index);
        Assert.Same(items, context.List);
        Assert.Null(Client.Xaml.Action.FindItemContext(new Button { BindingContext = new DynamicViewModel("s", RenderMode.Static, (_, _, _) => Task.CompletedTask) }));
    }

    [Fact]
    public async Task Reordering_keeps_values_in_the_new_order_and_reorder_completed_sends_the_action()
    {
        await using var harness = new HostHarness();
        var show = UiHostTests.Show("todo", 1,
            "<CollectionView x:Name=\"list\" ItemsSource=\"{Binding Values[items]}\" CanReorderItems=\"True\" xr:Action.Name=\"todo.reordered\" />",
            RenderMode.InteractiveClient, new() { ["items"] = new List<object?> { "a", "b", "c" } });
        show.Rules.Add(new ScreenRule { Kind = RuleKind.Calc, Target = "first", Expression = "Values.items[0]" });
        await harness.ApplyAsync(new HelloAck { SessionId = "s1" }, show);
        var view = (CollectionView)harness.Host.Current!.FindByName("list")!;
        var list = (ValueList)view.ItemsSource;

        list.Move(0, 2); // what CollectionView does when the user drags an item
        view.SendReorderCompleted();

        await Wait.UntilAsync(() => harness.Http.Sent.OfType<ClientEvent>().Any());
        var sent = harness.Http.Sent.OfType<ClientEvent>().Single();
        Assert.Equal("todo.reordered", sent.Action);
        Assert.Equal(["b", "c", "a"], sent.Values["items"].EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("b", harness.Host.CurrentViewModel!.Values["first"]);
    }

    // ----- Files -----

    [Fact]
    public async Task Pick_file_without_upload_stores_metadata_and_keeps_bytes_in_memory()
    {
        await using var harness = new HostHarness();
        await ShowProfileAsync(harness);
        harness.Device.FilesToPick.Add(Photo);

        Assert.Equal(ActionOutcome.Handled, await harness.Host.InvokeActionAsync("device.pickFile", "avatar?types=image/*&maxSize=1MB&source=gallery"));

        var values = harness.Host.CurrentViewModel!.Values;
        var meta = Assert.IsType<ValueBag>(Assert.Single((ValueList)values["avatar"]!));
        Assert.Equal("me.png", meta["name"]);
        Assert.Equal(3m, meta["size"]);
        Assert.Equal("image/png", meta["contentType"]);
        Assert.Null(values["avatar:error"]);
        Assert.Equal(Protocol.Files.FilePickSource.Gallery, harness.Device.LastPick?.Source);
        Assert.Empty(harness.Http.Uploads);
        Assert.Contains("device.pickFile", harness.Host.CreateHello().SupportedActions);
    }

    [Theory]
    [InlineData("doc?types=.pdf", "type")]
    [InlineData("doc?maxSize=2B", "larger")]
    [InlineData("doc?maxCount=1", "Select one")]
    public async Task Files_violating_the_options_are_rejected_locally(string parameter, string messagePart)
    {
        await using var harness = new HostHarness();
        await ShowProfileAsync(harness);
        harness.Device.FilesToPick.Add(Photo);
        if (parameter.Contains("maxCount", StringComparison.Ordinal))
        {
            harness.Device.FilesToPick.Add(Photo with { Name = "b.png" });
        }

        await harness.Host.InvokeActionAsync("device.pickFile", parameter);

        var values = harness.Host.CurrentViewModel!.Values;
        Assert.Contains(messagePart, (string)values["doc:error"]!, StringComparison.Ordinal);
        Assert.Null(values["doc"]);
    }

    [Fact]
    public async Task Upload_posts_each_file_reports_progress_and_applies_the_reply()
    {
        await using var harness = new HostHarness(configure: o => o.MaxFileSizeBytes = 1000);
        await ShowProfileAsync(harness);
        harness.Device.FilesToPick.Add(Photo);
        harness.Http.OnUpload = (key, _, _) =>
        [
            new UpdateValues { ScreenId = "profile", Rev = 2, Values = JsonValues.FromDictionary([new(key, new Dictionary<string, object?> { ["url"] = "https://cdn.example.com/a.png" })]) },
        ];

        await harness.Host.InvokeActionAsync("device.camera", "avatar?maxSize=1MB&upload=avatar.upload");

        Assert.Equal(("profile", "avatar", "avatar.upload", "me.png"), Assert.Single(harness.Http.Uploads));
        Assert.Equal(Protocol.Files.FilePickSource.Camera, harness.Device.LastPick?.Source);
        Assert.Equal(1000, harness.Device.LastPick?.MaxBytes);
        var values = harness.Host.CurrentViewModel!.Values;
        await Wait.UntilAsync(() => Equals(values["avatar:progress"], 1d));
        Assert.Equal("https://cdn.example.com/a.png", Assert.IsType<ValueBag>(values["avatar"])["url"]);
    }

    [Fact]
    public async Task Camera_without_options_keeps_the_legacy_path_value()
    {
        await using var harness = new HostHarness();
        await ShowProfileAsync(harness);

        await harness.Host.InvokeActionAsync("device.camera", "photo");

        Assert.Equal("/tmp/photo.jpg", harness.Host.CurrentViewModel!.Values["photo"]);
        Assert.Null(harness.Device.LastPick);
    }

    [Fact]
    public async Task Http_upload_is_multipart_with_progress_and_retries_after_401()
    {
        var requests = new List<(string Uri, string? Auth, string Body, string? ContentType)>();
        var tokens = 0;
        var options = new XamlRClientOptions
        {
            BaseAddress = new Uri("https://bff.example.com"),
            AccessTokenProvider = _ => Task.FromResult<string?>("t" + ++tokens),
            HttpMessageHandlerFactory = () => new LambdaHandler(async r =>
            {
                requests.Add((r.RequestUri!.AbsoluteUri, r.Headers.Authorization?.Parameter, await r.Content!.ReadAsStringAsync(), r.Content.Headers.ContentType?.MediaType));
                return requests.Count == 1
                    ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ProtocolSerializer.SerializeBatch([new Back()])) };
            }),
        };
        var transport = new HttpTransport(options, new XamlRSession(), new IncomingChannel(), new ServiceCollection().BuildServiceProvider(), NullLogger<HttpTransport>.Instance);
        var reported = new List<double>();

        var answer = await transport.UploadAsync("profile", "avatar", "avatar.upload", Photo, new SyncProgress(reported.Add), CancellationToken.None);

        Assert.IsType<Back>(Assert.Single(ProtocolSerializer.DeserializeBatch(answer)));
        Assert.Equal(2, requests.Count);
        Assert.Equal("https://bff.example.com/_xamlr/upload/profile?key=avatar&handler=avatar.upload", requests[1].Uri);
        Assert.Equal(["t1", "t2"], requests.Select(r => r.Auth));
        Assert.Equal("multipart/form-data", requests[1].ContentType);
        Assert.Contains("name=file", requests[1].Body, StringComparison.Ordinal);
        Assert.Contains("filename=me.png", requests[1].Body, StringComparison.Ordinal);
        Assert.Contains("image/png", requests[1].Body, StringComparison.Ordinal);
        Assert.Equal(1d, reported[^1]);
    }

    private static async Task ShowProfileAsync(HostHarness harness) =>
        await harness.ApplyAsync(new HelloAck { SessionId = "s1" }, UiHostTests.Show("profile", 1, "<Label Text=\"me\" />", RenderMode.InteractiveClient));

    private sealed class SyncProgress(System.Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    private sealed class LambdaHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }
}

/// <summary>Records primitive animations and applies their end values after a tiny delay.</summary>
internal sealed class RecordingAnimator : IElementAnimator
{
    public System.Collections.Concurrent.ConcurrentQueue<string> OpsQueue { get; } = new();

    public List<string> Ops
    {
        get
        {
            lock (OpsQueue)
            {
                return _ops;
            }
        }
    }

    private readonly List<string> _ops = [];

    public Task FadeAsync(VisualElement view, double opacity, uint length, Easing easing) =>
        Run($"fade:{opacity:0.##}", () => view.Opacity = opacity);

    public Task TranslateAsync(VisualElement view, double x, double y, uint length, Easing easing) =>
        Run($"translate:{x:0.##},{y:0.##}", () =>
        {
            view.TranslationX = x;
            view.TranslationY = y;
        });

    public Task ScaleAsync(VisualElement view, double scale, uint length, Easing easing) =>
        Run($"scale:{scale:0.##}", () => view.Scale = scale);

    public Task RotateAsync(VisualElement view, double degrees, uint length, Easing easing) =>
        Run($"rotate:{degrees:0.##}", () => view.Rotation = degrees);

    public void Cancel(VisualElement view)
    {
    }

    private async Task Run(string op, System.Action apply)
    {
        lock (OpsQueue)
        {
            _ops.Add(op);
        }

        await Task.Delay(1);
        apply();
    }
}
