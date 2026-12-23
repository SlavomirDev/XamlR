using System.Text.Json;
using XamlR.Protocol;
using XamlR.Protocol.Files;
using XamlR.Server;

namespace XamlR.Sample.Server;

/// <summary>
/// Wishlist (InteractiveClient, dialect 1.1): a reorderable <c>CollectionView</c> with local <c>local.add</c>/<c>local.remove</c>
/// and a <c>len()</c> calc rule. The client edits the list on its own; <c>wishlist.reorder</c> sends the new order, which
/// the server validates and keeps in session state.
/// </summary>
[Screen("wishlist")]
[RenderMode(RenderMode.InteractiveClient)]
public sealed class WishlistScreen(IXamlTemplateEngine templates, ISessionState state) : Screen
{
    /// <summary>Session state key of the item titles.</summary>
    public const string ItemsKey = "wishlist";

    /// <summary>Maximum number of items accepted from the client.</summary>
    public const int MaxItems = 50;

    /// <summary>Maximum length of one title.</summary>
    public const int MaxTitleLength = 80;

    /// <summary>Items of a new session.</summary>
    public static IReadOnlyList<string> DefaultItems { get; } = ["Coffee", "Mug", "Beans"];

    /// <inheritdoc />
    public override Task<ScreenView> RenderAsync(ScreenContext ctx)
    {
        var xaml = templates.Render("wishlist", new { Title = "Wishlist" });
        var items = state.Get<string[]>(ItemsKey) ?? [.. DefaultItems];
        var view = new ScreenView(xaml)
            .WithTitle("Wishlist")
            .WithValue("items", ToValues(items))
            .WithValue("newTitle", string.Empty)
            .WithValue("count", items.Length)
            .WithValue("error", string.Empty)
            .Calc("count", "len(Values.items)");
        return Task.FromResult(view);
    }

    /// <summary>The user reordered the list. The whole list arrives in <c>Values.items</c> and is untrusted input.</summary>
    [OnAction("wishlist.reorder")]
    public async Task ReorderAsync(UiEvent e, IUiResponder ui)
    {
        if (!TryReadTitles(e, out var titles, out var error))
        {
            await ui.Update("error", error);
            return;
        }

        state.Set(ItemsKey, titles);
        await ui.Update(new Dictionary<string, object?> { ["count"] = titles.Length, ["error"] = string.Empty });
    }

    private static List<Dictionary<string, object?>> ToValues(IEnumerable<string> titles) =>
        [.. titles.Select(t => new Dictionary<string, object?>(StringComparer.Ordinal) { ["title"] = t })];

    private static bool TryReadTitles(UiEvent e, out string[] titles, out string error)
    {
        titles = [];
        if (!e.TryGetValue("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            error = "The list is missing.";
            return false;
        }

        if (items.GetArrayLength() > MaxItems)
        {
            error = $"At most {MaxItems} items.";
            return false;
        }

        var result = new List<string>();
        foreach (var item in items.EnumerateArray())
        {
            var title = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String
                ? t.GetString()!.Trim()
                : null;
            if (string.IsNullOrEmpty(title) || title.Length > MaxTitleLength)
            {
                error = $"Every item needs a title of 1–{MaxTitleLength} characters.";
                return false;
            }

            result.Add(title);
        }

        titles = [.. result];
        error = string.Empty;
        return true;
    }
}

/// <summary>
/// Profile (InteractiveClient, dialect 1.1): an avatar picker. <c>device.pickFile</c> with <c>upload=avatar.upload</c>
/// sends the picked image to <see cref="AvatarUploadHandler"/>, whose response sets <c>avatar</c> and <c>avatarStatus</c>.
/// </summary>
[Screen("profile")]
[RenderMode(RenderMode.InteractiveClient)]
[Microsoft.AspNetCore.Authorization.Authorize]
public sealed class ProfileScreen(IXamlTemplateEngine templates, ISessionState state) : Screen
{
    /// <inheritdoc />
    public override Task<ScreenView> RenderAsync(ScreenContext ctx)
    {
        var xaml = templates.Render("profile", new { Title = "Profile" });
        var avatar = state.Get<AvatarInfo>(AvatarUploadHandler.AvatarKey);
        var view = new ScreenView(xaml)
            .WithTitle("Profile")
            .WithValue("user", ctx.User.Identity?.Name ?? "Guest")
            .WithValue("avatar", avatar is null ? null : AvatarUploadHandler.ToValue(avatar))
            .WithValue("avatar:progress", 0)
            .WithValue("avatar:error", string.Empty)
            .WithValue("avatarStatus", avatar is null ? "No avatar yet." : AvatarUploadHandler.Status(avatar));
        return Task.FromResult(view);
    }

    /// <summary>Signs out (the client forgets its ticket) and starts over at the login screen.</summary>
    [OnAction("auth.logout")]
    public Task LogoutAsync(IUiResponder ui) => ui.SignOut("login");
}

/// <summary>Stored avatar metadata (the sample keeps no image bytes).</summary>
/// <param name="Name">File name as sent by the client (display only).</param>
/// <param name="Size">Size in bytes.</param>
/// <param name="ContentType">Content type detected by the server.</param>
public sealed record AvatarInfo(string Name, long Size, string ContentType);

/// <summary>
/// <c>avatar.upload</c>: receives an image already validated by XamlR (type by signature, size, count, screen
/// declaration) and responds with <c>{ name, size }</c> plus a status text.
/// </summary>
public sealed class AvatarUploadHandler(ISessionState state, ILogger<AvatarUploadHandler> logger) : IUploadHandler
{
    /// <summary>Handler name used in <c>upload=</c>.</summary>
    public const string Name = "avatar.upload";

    /// <summary>Maximum avatar size (matches <c>maxSize=5MB</c> in profile.xaml).</summary>
    public const long MaxSize = 5 * 1024 * 1024;

    /// <summary>Session state key of the stored <see cref="AvatarInfo"/>.</summary>
    public const string AvatarKey = "avatar";

    /// <summary>Status text shown for an avatar.</summary>
    /// <param name="avatar">The avatar.</param>
    public static string Status(AvatarInfo avatar)
    {
        ArgumentNullException.ThrowIfNull(avatar);
        return $"Uploaded {avatar.Name} ({FilePickOptions.FormatSize(avatar.Size)})";
    }

    /// <summary>The <c>avatar</c> screen value: <c>{ name, size }</c>.</summary>
    /// <param name="avatar">The avatar.</param>
    public static Dictionary<string, object?> ToValue(AvatarInfo avatar)
    {
        ArgumentNullException.ThrowIfNull(avatar);
        return new Dictionary<string, object?>(StringComparer.Ordinal) { ["name"] = avatar.Name, ["size"] = avatar.Size };
    }

    /// <inheritdoc />
    public Task<object?> HandleAsync(UploadContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var avatar = new AvatarInfo(context.FileName, context.Size, context.ContentType);
        state.Set(AvatarKey, avatar);
        context.Values["avatarStatus"] = Status(avatar);
        logger.LogInformation("Avatar uploaded: {Size} bytes, {ContentType}.", avatar.Size, avatar.ContentType);
        return Task.FromResult<object?>(ToValue(avatar));
    }
}
