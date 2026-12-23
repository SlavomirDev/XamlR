using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using XamlR.Client.Actions;
using XamlR.Client.Rendering;
using XamlR.Client.Transport;
using XamlR.Protocol;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;

namespace XamlR.Client.Tests;

/// <summary>In-memory transport: records what is sent and delivers responses through <see cref="Incoming"/> like a real transport.</summary>
internal sealed class FakeTransport(string name = "fake", bool canRequestScreens = true) : IUiTransport
{
    private readonly Channel<string> _channel = Channel.CreateUnbounded<string>();

    public string Name { get; } = name;

    public ChannelReader<string> Incoming => _channel.Reader;

    public bool IsConnected { get; set; } = true;

    public bool CanRequestScreens { get; } = canRequestScreens;

    public ConcurrentQueue<ClientMessage> Sent { get; } = new();

    public ConcurrentQueue<(string ScreenId, string? Parameter)> ScreenRequests { get; } = new();

    /// <summary>Produces the response to a sent message (null for no response).</summary>
    public Func<ClientMessage, IEnumerable<ServerMessage>?>? OnSend { get; set; }

    /// <summary>Produces the response to a screen request.</summary>
    public Func<string, string?, IEnumerable<ServerMessage>?>? OnScreen { get; set; }

    /// <summary>Throws instead of sending, the given number of times.</summary>
    public int FailNextSends { get; set; }

    public int StartCount { get; private set; }

    public event EventHandler? Reconnected;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        StartCount++;
        return Task.CompletedTask;
    }

    /// <summary>Simulates an unresponsive server: sends and screen requests wait until <see cref="Release"/> fails them.</summary>
    public bool Hang { get; set; }

    private readonly TaskCompletionSource _hung = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Release(Exception error) => _hung.TrySetException(error);

    public async Task<string?> SendForAnswerAsync(ClientMessage message, CancellationToken cancellationToken)
    {
        await SendAsync(message, cancellationToken);
        return _last;
    }

    private string? _last;

    public Task SendAsync(ClientMessage message, CancellationToken cancellationToken)
    {
        Sent.Enqueue(message);
        _last = null;
        if (Hang)
        {
            return _hung.Task;
        }

        if (FailNextSends > 0)
        {
            FailNextSends--;
            throw new TransportException("simulated failure");
        }

        if (Gate is { } gate)
        {
            return GatedAsync(message, gate);
        }

        Answer(message);
        return Task.CompletedTask;
    }

    /// <summary>A slow server: the answer to a message is given only when the returned task completes (a faulted task fails the send).</summary>
    public Func<ClientMessage, Task>? Gate { get; set; }

    private async Task GatedAsync(ClientMessage message, Func<ClientMessage, Task> gate)
    {
        await gate(message).ConfigureAwait(false);
        Answer(message);
    }

    private void Answer(ClientMessage message)
    {
        if (OnSend?.Invoke(message)?.ToList() is { } answer)
        {
            _last = ProtocolSerializer.SerializeBatch(answer);
            Push(answer);
        }
    }

    public Task RequestScreenAsync(string screenId, string? parameter, bool templateCacheMiss, CancellationToken cancellationToken)
    {
        ScreenRequests.Enqueue((screenId, parameter));
        if (Hang)
        {
            return _hung.Task;
        }

        if (templateCacheMiss)
        {
            CacheMissRequests.Enqueue(screenId);
        }

        if (OnScreen?.Invoke(screenId, parameter) is { } answer)
        {
            Push(answer);
        }

        return Task.CompletedTask;
    }

    /// <summary>The <c>have</c> value of each <see cref="RequestScreenHavingAsync"/> call.</summary>
    public ConcurrentQueue<(string ScreenId, string? Have)> Haves { get; } = new();

    public Task RequestScreenHavingAsync(string screenId, string? parameter, string? have, CancellationToken cancellationToken)
    {
        Haves.Enqueue((screenId, have));
        return RequestScreenAsync(screenId, parameter, templateCacheMiss: false, cancellationToken);
    }

    /// <summary>Responds to shared-source refetch requests (default: fails).</summary>
    public Func<ClientSources, SourceValues>? OnSources { get; set; }

    /// <summary>Received shared-source refetch requests.</summary>
    public ConcurrentQueue<ClientSources> SourceRequests { get; } = new();

    public Task<string> FetchSourcesAsync(ClientSources sources, CancellationToken cancellationToken)
    {
        SourceRequests.Enqueue(sources);
        return Hang || OnSources is not { } answer
            ? throw new TransportException("simulated failure")
            : Task.FromResult(ProtocolSerializer.SerializeBatch([answer(sources)]));
    }

    /// <summary>Screen requests sent with <c>XamlR-Template-Cache: miss</c>.</summary>
    public ConcurrentQueue<string> CacheMissRequests { get; } = new();

    /// <summary>Hashes requested from the template endpoint.</summary>
    public ConcurrentQueue<string> TemplateRequests { get; } = new();

    /// <summary>Responds to template endpoint requests (default: 404).</summary>
    public Func<string, TemplateFetchResult>? OnTemplate { get; set; }

    /// <summary>Data requests: screen id, key, parameters.</summary>
    public ConcurrentQueue<(string ScreenId, string Key, IReadOnlyDictionary<string, string> Parameters)> DataRequests { get; } = new();

    /// <summary>Responds to data requests (default: empty batch).</summary>
    public Func<string, string, IReadOnlyDictionary<string, string>, IEnumerable<ServerMessage>>? OnData { get; set; }

    /// <summary>Uploads: screen id, key, handler, file name.</summary>
    public ConcurrentQueue<(string ScreenId, string Key, string Handler, string FileName)> Uploads { get; } = new();

    /// <summary>Responds to uploads (default: empty batch).</summary>
    public Func<string, string, Actions.PickedFile, IEnumerable<ServerMessage>>? OnUpload { get; set; }

    /// <summary>The screen values and the queued header of every upload.</summary>
    public ConcurrentQueue<(string? Values, string? Queued)> UploadExtras { get; } = new();

    /// <summary>Uploads fail as if the server were unreachable.</summary>
    public bool UploadsFail { get; set; }

    public Task<string> UploadAsync(string screenId, string key, string handler, Actions.PickedFile file, string? values, string? queued, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (UploadsFail)
        {
            throw new TransportException("simulated failure");
        }

        UploadExtras.Enqueue((values, queued));
        return UploadAsync(screenId, key, handler, file, progress, cancellationToken);
    }

    public Task<string> UploadAsync(string screenId, string key, string handler, Actions.PickedFile file, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        Uploads.Enqueue((screenId, key, handler, file.Name));
        progress?.Report(0.5);
        progress?.Report(1);
        return Task.FromResult(ProtocolSerializer.SerializeBatch(OnUpload?.Invoke(key, handler, file) ?? []));
    }

    public Task<string> FetchDataAsync(string screenId, string key, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellationToken)
    {
        DataRequests.Enqueue((screenId, key, parameters));
        return Task.FromResult(ProtocolSerializer.SerializeBatch(OnData?.Invoke(screenId, key, parameters) ?? []));
    }

    public Task<TemplateFetchResult> FetchTemplateAsync(string hash, string? ifNoneMatch, CancellationToken cancellationToken)
    {
        TemplateRequests.Enqueue(hash);
        return Task.FromResult(OnTemplate?.Invoke(hash) ?? new TemplateFetchResult(TemplateFetchStatus.NotFound));
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Push(IEnumerable<ServerMessage> messages) => _channel.Writer.TryWrite(ProtocolSerializer.SerializeBatch(messages));

    public void PushRaw(string json) => _channel.Writer.TryWrite(json);

    public void RaiseReconnected() => Reconnected?.Invoke(this, EventArgs.Empty);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class InlineDispatcher : IUiDispatcher
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task InvokeAsync(Func<Task> action)
    {
        await _gate.WaitAsync();
        try
        {
            await action();
        }
        finally
        {
            _gate.Release();
        }
    }
}

internal sealed class FakeNavigator : INavigator
{
    public List<string> Calls { get; } = [];

    public Task PushAsync(string screenId, string? parameter) => Record($"push:{screenId}:{parameter}");

    public Task ReplaceAsync(string screenId, string? parameter) => Record($"replace:{screenId}:{parameter}");

    public Task SetRootAsync(string screenId, string? parameter) => Record($"root:{screenId}:{parameter}");

    public Task BackAsync(int count) => Record($"back:{count}");

    public Task NavigateNativeAsync(string route) => Record($"native:{route}");

    private Task Record(string call)
    {
        lock (Calls)
        {
            Calls.Add(call);
        }

        return Task.CompletedTask;
    }
}

internal sealed class FakeDevice : IDeviceServices
{
    public List<string> Calls { get; } = [];

    /// <summary>Files returned by <see cref="PickFilesAsync"/>.</summary>
    public List<PickedFile> FilesToPick { get; } = [];

    /// <summary>Source and limit of the last pick.</summary>
    public (Protocol.Files.FilePickSource Source, long MaxBytes)? LastPick { get; private set; }

    public Task<IReadOnlyList<PickedFile>> PickFilesAsync(Protocol.Files.FilePickOptions options, Protocol.Files.FilePickSource source, long maxBytes, CancellationToken cancellationToken)
    {
        LastPick = (source, maxBytes);
        return Task.FromResult<IReadOnlyList<PickedFile>>(FilesToPick.ToList());
    }

    public Task DialAsync(string number) => Record("dial:" + number);

    public Task OpenUrlAsync(Uri uri) => Record("open:" + uri.AbsoluteUri);

    public Task ShareTextAsync(string text) => Record("share:" + text);

    public Task<string?> CapturePhotoAsync()
    {
        Calls.Add("camera");
        return Task.FromResult<string?>("/tmp/photo.jpg");
    }

    public Task SetClipboardTextAsync(string text) => Record("clip:" + text);

    public Task<(double Latitude, double Longitude)?> GetLocationAsync(CancellationToken cancellationToken)
    {
        Calls.Add("geo");
        return Task.FromResult<(double, double)?>((55.75, 37.6175));
    }

    private Task Record(string call)
    {
        Calls.Add(call);
        return Task.CompletedTask;
    }
}

internal sealed class FakeSurface(string screenId, string? parameter = null) : IScreenSurface
{
    public string? ScreenId { get; private set; } = screenId;

    public string? Parameter { get; private set; } = parameter;

    public Page? HostPage => null;

    public View? Content { get; private set; }

    public string? Title { get; private set; }

    public string? Error { get; private set; }

    public int PresentCount { get; private set; }

    public void Present(string screenId, View content, string? title)
    {
        ScreenId = screenId;
        Content = content;
        Title = title;
        Error = null;
        PresentCount++;
    }

    public void PresentError(string message, System.Action? retry) => Error = message;

    public XamlRProblem? Problem { get; private set; }

    public void PresentProblem(XamlRProblem problem)
    {
        Problem = problem;
        Error = problem.Message;
    }

    /// <summary>Called after <see cref="Navigate"/>, like a real view that reloads (tests set it to <c>host.AttachAsync</c>).</summary>
    public Action<FakeSurface>? OnNavigate { get; set; }

    public void Navigate(string screenId, string? parameter)
    {
        ScreenId = screenId;
        Parameter = parameter;
        OnNavigate?.Invoke(this);
    }
}

internal sealed class FakeScope(RenderMode mode = RenderMode.Static) : IActionScope
{
    public string ScreenId { get; set; } = "test";

    public RenderMode RenderMode { get; set; } = mode;

    public ValueBag Values { get; } = new();

    public List<(string Action, string? Parameter)> SentToServer { get; } = [];

    public Task SendToServerAsync(string action, string? parameter, CancellationToken cancellationToken)
    {
        SentToServer.Add((action, parameter));
        return Task.CompletedTask;
    }
}

/// <summary>Captures log messages so tests can assert that something was logged.</summary>
internal sealed class ListLogger<T> : ILogger<T>
{
    public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Entries.Enqueue((logLevel, formatter(state, exception)));
}

/// <summary>Builds a <see cref="UiHost"/> over fakes.</summary>
internal sealed class HostHarness : IAsyncDisposable
{
    public HostHarness(bool interactiveClient = true, bool interactiveServer = false, Action<XamlRClientOptions>? configure = null, IEnumerable<ControlRegistration>? controls = null)
    {
        Options = new XamlRClientOptions { BaseAddress = new Uri("https://example.test"), EventRetryCount = 2 };
        configure?.Invoke(Options);
        Features = new XamlRClientFeatures { InteractiveClient = interactiveClient, InteractiveServer = interactiveServer, DeviceActions = true };
        Http = new FakeTransport("http");
        Hub = interactiveServer ? new FakeTransport("hub", canRequestScreens: false) : null;
        var handlers = new List<IActionHandler> { new NavigationActionHandler(Navigator, Options), new DeviceActionHandler(Device, Options, () => Host), new DataActionHandler(() => Host) };
        if (interactiveClient)
        {
            handlers.Add(new LocalActionHandler());
        }

        Router = new ActionRouter(handlers, Options, NullLogger<ActionRouter>.Instance);
        Controls = new ControlRegistry(controls ?? []);
        Loader = new XamlLoader(Controls, Options, NullLogger<XamlLoader>.Instance);
        TemplateCache = new TemplateCache(TemplateStore, Options, NullLogger<TemplateCache>.Instance);
        Host = new UiHost(Options, Features, Session, Http, Hub, Router, Loader, Controls, Navigator, Dispatcher, ResourceCache, TemplateCache, Logger, Tickets);

        // Default server behaviour: respond to hello with HelloAck.
        Http.OnSend = message => message is ClientHello ? [new HelloAck { SessionId = "s1" }] : null;
    }

    public XamlRClientOptions Options { get; }

    internal XamlRClientFeatures Features { get; }

    public XamlRSession Session { get; } = new();

    public XamlRTicketHolder Tickets { get; } = new(new InMemoryTicketStore(), NullLogger<XamlRTicketHolder>.Instance);

    public FakeTransport Http { get; }

    public FakeTransport? Hub { get; }

    public FakeNavigator Navigator { get; } = new();

    /// <summary>The host's dispatcher: a test runs a touch through it when the touch must not interleave with applying an answer, as on a real UI thread.</summary>
    public InlineDispatcher Dispatcher { get; } = new();

    public MemoryResourceCache ResourceCache { get; } = new();

    public MemoryFileStore TemplateStore { get; } = new();

    public TemplateCache TemplateCache { get; private set; } = null!;

    public FakeDevice Device { get; } = new();

    public ActionRouter Router { get; }

    public ControlRegistry Controls { get; }

    public XamlLoader Loader { get; }

    public ListLogger<UiHost> Logger { get; } = new();

    public UiHost Host { get; }

    /// <summary>Applies messages synchronously through the host's processing path.</summary>
    public Task ApplyAsync(params ServerMessage[] messages) => Host.ProcessPayloadAsync(ProtocolSerializer.SerializeBatch(messages));

    public ValueTask DisposeAsync() => Host.DisposeAsync();
}

internal static class Wait
{
    public static async Task UntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition was not met in time.");
            }

            await Task.Delay(10);
        }
    }
}

internal static class Xaml
{
    public const string Header =
        "xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2009/xaml\" " +
        "xmlns:xr=\"http://schemas.xamlr.dev/xaml/2026\" xmlns:c=\"http://schemas.xamlr.dev/xaml/2026/controls\"";

    public static string Screen(string body) => $"<ContentView {Header}>{body}</ContentView>";
}

internal sealed class MemoryResourceCache : IResourcePackCache
{
    public Protocol.Messages.ResourcePack? Stored { get; set; }

    public int SaveCount { get; private set; }

    public Protocol.Messages.ResourcePack? Load() => Stored;

    public void Save(Protocol.Messages.ResourcePack pack)
    {
        Stored = pack;
        SaveCount++;
    }
}

/// <summary>In-memory <see cref="ITemplateFileStore"/>.</summary>
internal sealed class MemoryFileStore : ITemplateFileStore
{
    public ConcurrentDictionary<string, string> Files { get; } = new(StringComparer.Ordinal);

    public int Writes { get; private set; }

    public IEnumerable<string> ListFiles() => Files.Keys.ToList();

    public string? ReadText(string name) => Files.TryGetValue(name, out var text) ? text : null;

    public void WriteTextAtomic(string name, string content)
    {
        Writes++;
        Files[name] = content;
    }

    public void Delete(string name) => Files.TryRemove(name, out _);
}
