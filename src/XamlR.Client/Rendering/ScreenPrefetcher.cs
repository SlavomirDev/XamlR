using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using XamlR.Client.Transport;
using XamlR.Protocol;
using XamlR.Protocol.Caching;
using XamlR.Protocol.Messages;
using XamlR.Protocol.Serialization;

namespace XamlR.Client.Rendering;

/// <summary>
/// Prefetches screens into the offline store and the template cache off the UI thread (ARCHITECTURE §27). Uses its own session
/// because the server tracks one current screen per session and the user's session must not change underneath them. Nothing is
/// built or shown.
/// </summary>
internal sealed class ScreenPrefetcher(IUiTransport http, XamlRSession session, ChannelReader<string> answers, ILogger<ScreenPrefetcher> logger) : IDisposable
{
    // pack takes the resource pack answered to the hello: the screens saved here are built with its styles later.
    public async Task<IReadOnlyList<ShowScreen>> RunAsync(
        ClientHello hello, IReadOnlyList<(string ScreenId, string? Parameter)> screens, IOfflineStore store, SourceCache sources, ITemplateCache templates, XamlLoader loader, CancellationToken cancellationToken,
        Func<ResourcePack, Task>? pack = null)
    {
        var saved = new List<ShowScreen>();
        try
        {
            await http.SendAsync(hello, cancellationToken).ConfigureAwait(false);
            var answer = Messages(await NextAsync(cancellationToken).ConfigureAwait(false));
            if (answer.OfType<HelloAck>().FirstOrDefault() is not { SessionId.Length: > 0 } ack
                || ack.Compatibility == AppCompatibility.UpdateRequired)
            {
                // No usable ack: forget the stored controls hash so the next hello sends the full control list.
                store.SaveNote(UiHost.ControlsNote, null);
                return saved;
            }

            session.Start(ack.SessionId);
            if (pack is not null && answer.OfType<ResourcePack>().LastOrDefault() is { } resources)
            {
                await pack(resources).ConfigureAwait(false);
            }

            if (ack.ControlsHash is { } known && store.LoadNote(UiHost.ControlsNote) != known)
            {
                store.SaveNote(UiHost.ControlsNote, known);
            }

            if (screens.Count == 0)
            {
                if (!Actions.NavigationActionHandler.IsValidScreenId(ack.RootScreen))
                {
                    return saved;
                }

                store.SaveRoot(ack.RootScreen!);
                screens = [(ack.RootScreen!, null)];
            }

            foreach (var (screenId, parameter) in screens)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (await FetchAsync(screenId, parameter, store, sources, templates, loader, cancellationToken).ConfigureAwait(false) is { } show)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    store.SaveSnapshot(SourceCache.Own(show));
                    saved.Add(show);
                }
            }
        }
        catch (Exception ex) when (ex is TransportException or OperationCanceledException or ArgumentException or ChannelClosedException)
        {
            logger.LogInformation("XamlR: fetching screens ahead stopped after {Count} ({Reason}).", saved.Count, ex.Message);
        }

        return saved;
    }

    public void Dispose() => (http as IDisposable)?.Dispose();

    private async Task<ShowScreen?> FetchAsync(string screenId, string? parameter, IOfflineStore store, SourceCache sources, ITemplateCache templates, XamlLoader loader, CancellationToken cancellationToken)
    {
        // At most two attempts: the second requests the full screen when the server omitted a template or values this device lacks.
        for (var miss = false; ; miss = true)
        {
            // The first request declares what the device already has so the server can omit it; the retry declares nothing.
            SourceCache.Had? had = null;
            if (miss)
            {
                await http.RequestScreenAsync(screenId, parameter, templateCacheMiss: true, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                had = sources.Have(store.LoadSnapshot(screenId, parameter));
                await http.RequestScreenHavingAsync(screenId, parameter, had.Header, cancellationToken).ConfigureAwait(false);
            }

            var show = Messages(await NextAsync(cancellationToken).ConfigureAwait(false)).OfType<ShowScreen>().FirstOrDefault(s => s.ScreenId == screenId);
            if (show is not null)
            {
                show.Parameter ??= parameter;
                if (!sources.Complete(show, had, keepPending: true))
                {
                    if (miss)
                    {
                        return null;
                    }

                    continue;
                }
            }

            if (show is null || show.RenderMode == RenderMode.InteractiveServer || !TemplateHash.IsValid(show.XamlHash))
            {
                return null;
            }

            if (string.IsNullOrEmpty(show.Xaml))
            {
                if (templates.TryGet(show.XamlHash!, out _))
                {
                    return Kept(show, parameter);
                }

                if (miss)
                {
                    return null;
                }

                continue;
            }

            if (!string.Equals(TemplateHash.Compute(show.Xaml, show.Rules), show.XamlHash, StringComparison.Ordinal)
                || loader.Sanitizer.Sanitize(show.Xaml) is not { IsSafe: true, Xaml: { } safe })
            {
                logger.LogWarning("XamlR: '{Screen}' fetched ahead is not markup this app takes; not kept.", screenId);
                return null;
            }

            templates.Set(new CachedTemplate(show.XamlHash!, safe, [.. show.Rules]));
            return Kept(show, parameter);
        }
    }

    // Same shape the host stores for a shown screen: the template by hash in the template cache, the values in the snapshot.
    private static ShowScreen Kept(ShowScreen show, string? parameter) => new()
    {
        ScreenId = show.ScreenId, Rev = show.Rev, RenderMode = show.RenderMode, Title = show.Title, Parameter = show.Parameter ?? parameter,
        XamlHash = show.XamlHash, Xaml = string.Empty, Rules = [], Values = show.Values, DataSources = show.DataSources ?? [], OfflineActions = show.OfflineActions ?? [],
        Tag = show.Tag,
    };

    // The transport writes the response into the channel before the request completes; an empty batch means no response.
    private ValueTask<string> NextAsync(CancellationToken cancellationToken) =>
        answers.TryRead(out var answer) ? ValueTask.FromResult(answer) : ValueTask.FromResult("[]");

    private static IReadOnlyList<ServerMessage> Messages(string payload)
    {
        try
        {
            return ProtocolSerializer.DeserializeBatch(payload, static (_, _) => { });
        }
        catch (ProtocolException)
        {
            return [];
        }
    }
}
