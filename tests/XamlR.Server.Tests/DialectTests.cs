using XamlR.Protocol;
using XamlR.Protocol.Messages;
using XamlR.Server;

namespace XamlR.Server.Tests;

/// <summary>
/// Dialect 1.2 adds only xr:Shared, which is decorative: a 1.1 client still gets every screen, without the shared keys
/// (ARCHITECTURE §6, §29). Only a screen that declares xr:Meta.Dialect="1.2" is refused to it.
/// </summary>
public sealed class DialectTests
{
    private const string Ns = "xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2009/xaml\" xmlns:xr=\"http://schemas.xamlr.dev/xaml/2026\"";

    private static string Page(string body, string meta = "") => $"<ContentView {Ns} {meta}>{body}</ContentView>";

    [Fact]
    public async Task A_one_point_one_client_gets_file_screens_and_shared_keys_are_left_out_for_it()
    {
        await using var app = await ConventionTests.ConventionApp.StartAsync(files: new()
        {
            ["Plain.xaml"] = Page("<Label Text=\"plain\" />"),
            ["Card.xaml"] = Page("<Label Text=\"card\" xr:Shared=\"dev_42\" />"),
            ["Newest.xaml"] = Page("<Label Text=\"newest\" xr:Shared=\"dev_42\" />", "xr:Meta.Dialect=\"1.2\""),
        });
        using var old = app.CreateClient();
        await old.HelloAsync(h => h.DialectVersion = "1.1");
        using var current = app.CreateClient();
        await current.HelloAsync();

        // Without xr:Shared: exactly what a current client gets.
        var oldPlain = Assert.IsType<ShowScreen>(Assert.Single(await old.ScreenAsync("plain")));
        var currentPlain = Assert.IsType<ShowScreen>(Assert.Single(await current.ScreenAsync("plain")));
        Assert.Equal(currentPlain.Xaml, oldPlain.Xaml);
        Assert.Equal(currentPlain.XamlHash, oldPlain.XamlHash);

        // With xr:Shared: the same screen without the key (a template of its own), not a fallback.
        var oldCard = Assert.IsType<ShowScreen>(Assert.Single(await old.ScreenAsync("card")));
        var currentCard = Assert.IsType<ShowScreen>(Assert.Single(await current.ScreenAsync("card")));
        Assert.Contains("Text=\"card\"", oldCard.Xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Shared", oldCard.Xaml, StringComparison.Ordinal);
        Assert.Contains("xr:Shared=\"dev_42\"", currentCard.Xaml, StringComparison.Ordinal);
        Assert.NotEqual(currentCard.XamlHash, oldCard.XamlHash);

        // A screen that declares the newer dialect is refused (it has no fallback here).
        Assert.Equal(ErrorCodes.Unsupported, Assert.IsType<ErrorMessage>(Assert.Single(await old.ScreenAsync("newest"))).Code);
        Assert.IsType<ShowScreen>(Assert.Single(await current.ScreenAsync("newest")));
    }

    [Fact]
    public async Task A_one_point_one_client_gets_code_screens_without_shared_keys()
    {
        await using var app = await TestApp.StartAsync(configureMap: map => map.AddScreen<SharedScreen>());
        using var old = app.CreateClient();
        await old.HelloAsync(h => h.DialectVersion = "1.1");
        using var current = app.CreateClient();
        await current.HelloAsync();

        var oldShow = Assert.IsType<ShowScreen>(Assert.Single(await old.ScreenAsync("shared-code")));
        Assert.Contains("Text=\"lamp\"", oldShow.Xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Shared", oldShow.Xaml, StringComparison.Ordinal);
        Assert.Contains("xr:Shared=\"dev_42\"", Assert.IsType<ShowScreen>(Assert.Single(await current.ScreenAsync("shared-code"))).Xaml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_one_point_two_client_gets_a_screen_with_scroll_effects_without_them_and_is_not_refused()
    {
        const string body =
            "<Grid><Grid x:Name=\"art\" AnchorY=\"0\" xr:Scroll.Source=\"page\" xr:Scroll.Effect=\"Scale(0..216: 0% 1.14, 45% 1) &amp; Opacity(0..216: 100% 0)\" />" +
            "<ScrollView x:Name=\"page\" xr:Scroll.Snap=\"0, 100, 216\"><Label Text=\"summary\" xr:Shared=\"day\" /></ScrollView></Grid>";
        await using var app = await ConventionTests.ConventionApp.StartAsync(files: new() { ["Summary.xaml"] = Page(body) });
        using var older = app.CreateClient();
        await older.HelloAsync(h => h.DialectVersion = "1.2");
        using var current = app.CreateClient();
        await current.HelloAsync();

        // The screen requires 1.1 (DefaultRequired), so a 1.2 client gets it: without xr:Scroll.*, with what 1.2 knows (xr:Shared).
        var olderShow = Assert.IsType<ShowScreen>(Assert.Single(await older.ScreenAsync("summary")));
        Assert.Contains("Text=\"summary\"", olderShow.Xaml, StringComparison.Ordinal);
        Assert.Contains("xr:Shared=\"day\"", olderShow.Xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Scroll.", olderShow.Xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"page\"", olderShow.Xaml, StringComparison.Ordinal);

        var currentShow = Assert.IsType<ShowScreen>(Assert.Single(await current.ScreenAsync("summary")));
        Assert.Contains("xr:Scroll.Source=\"page\"", currentShow.Xaml, StringComparison.Ordinal);
        Assert.Contains("xr:Scroll.Snap=\"0, 100, 216\"", currentShow.Xaml, StringComparison.Ordinal);
        Assert.NotEqual(currentShow.XamlHash, olderShow.XamlHash);

        // A 1.1 client gets it too, without both.
        using var oldest = app.CreateClient();
        await oldest.HelloAsync(h => h.DialectVersion = "1.1");
        var oldestShow = Assert.IsType<ShowScreen>(Assert.Single(await oldest.ScreenAsync("summary")));
        Assert.DoesNotContain("Scroll.", oldestShow.Xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Shared", oldestShow.Xaml, StringComparison.Ordinal);
    }

    [Screen("shared-code")]
    public sealed class SharedScreen : Screen
    {
        public override Task<ScreenView> RenderAsync(ScreenContext ctx) =>
            Task.FromResult(new ScreenView(Page("<Label Text=\"lamp\" xr:Shared=\"dev_42\" />")));
    }
}
