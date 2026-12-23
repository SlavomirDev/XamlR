using XamlR.Client.Rendering;
using XamlR.Protocol;

namespace XamlR.Client;

/// <summary>
/// A <see cref="ContentPage"/> that shows a server screen identified by <see cref="ScreenId"/>. The page title follows
/// <c>ShowScreen.Title</c>. Typical start: <c>MainPage = new NavigationPage(new XamlRPage("login"))</c>, or register Shell
/// routes with <c>Shell.RegisterXamlRRoute("cart", "cart")</c>. When the page reappears (e.g. after going back) it attaches to
/// the host again: its screen is loaded if another screen became current in the meantime, and re-requested in the background
/// when <see cref="XamlRClientOptions.RefreshOnReturn"/> is set.
/// </summary>
public class XamlRPage : ContentPage, IQueryAttributable
{
    private readonly XamlRView _view;

    /// <summary>Creates a page; set <see cref="ScreenId"/> before it appears. The host is resolved from the application's services.</summary>
    public XamlRPage()
    {
        _view = new XamlRView { AutoActivate = false };
        _view.TitleChanged += OnTitleChanged;
        Content = _view;
    }

    /// <summary>Creates a page for <paramref name="screenId"/>; the host is resolved from the application's services.</summary>
    /// <param name="screenId">Screen to show.</param>
    /// <param name="parameter">Navigation parameter.</param>
    public XamlRPage(string screenId, string? parameter = null)
        : this()
    {
        _view.Parameter = parameter;
        _view.ScreenId = screenId;
    }

    /// <summary>Creates a page that shows the root screen of an explicit host (for example an origin from <see cref="XamlROrigins"/>).</summary>
    /// <param name="host">The XamlR host.</param>
    public XamlRPage(UiHost host)
    {
        _view = new XamlRView(host) { AutoActivate = false };
        _view.TitleChanged += OnTitleChanged;
        Content = _view;
    }

    /// <summary>Creates a page bound to an explicit host.</summary>
    /// <param name="host">The XamlR host.</param>
    /// <param name="screenId">Screen to show.</param>
    /// <param name="parameter">Navigation parameter.</param>
    public XamlRPage(UiHost host, string screenId, string? parameter = null)
    {
        _view = new XamlRView(host, screenId, parameter) { AutoActivate = false };
        _view.TitleChanged += OnTitleChanged;
        Content = _view;
    }

    /// <summary>Screen id (route) to show.</summary>
    public string? ScreenId
    {
        get => _view.ScreenId;
        set => _view.ScreenId = value;
    }

    /// <summary>Navigation parameter.</summary>
    public string? Parameter
    {
        get => _view.Parameter;
        set => _view.Parameter = value;
    }

    /// <summary>The hosted surface.</summary>
    public XamlRView View => _view;

    /// <summary>Switches this page to another screen.</summary>
    /// <param name="screenId">Screen id.</param>
    /// <param name="parameter">Navigation parameter.</param>
    public void Navigate(string screenId, string? parameter) => _view.Navigate(screenId, parameter);

    /// <summary>Receives the <c>p</c> query parameter when the page is created by a Shell route.</summary>
    /// <param name="query">Shell query attributes.</param>
    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.TryGetValue(XamlRConstants.ScreenParameterQueryKey, out var value))
        {
            _view.Parameter = value?.ToString();
        }
    }

    /// <inheritdoc />
    protected override void OnAppearing()
    {
        base.OnAppearing();
        _view.Activate();
    }

    /// <inheritdoc />
    protected override void OnDisappearing()
    {
        _view.Deactivate();
        base.OnDisappearing();
    }

    private void OnTitleChanged(object? sender, string? title)
    {
        if (title is not null)
        {
            Title = title;
        }
    }
}
