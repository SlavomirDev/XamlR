using XamlR.Client;
using XamlR.Protocol;

namespace XamlR.Sample.Maui;

/// <summary>The sample application: everything on screen comes from the XamlR server, starting at its root screen (<c>HelloAck.RootScreen</c>, <c>login</c> in the sample server).</summary>
public partial class App : Application
{
	private readonly XamlRClient _client;

	/// <summary>Creates the app (resolved from DI by <c>UseMauiApp&lt;App&gt;()</c>).</summary>
	/// <param name="client">The XamlR client registered by <c>UseXamlR</c>.</param>
	public App(XamlRClient client)
	{
		_client = client;
		InitializeComponent();

		// The client handles UpdateRequired with a blocking page; the app decides how to handle UpdateRecommended.
		_client.UpdateAvailable += OnUpdateAvailable;
	}

	/// <inheritdoc />
	protected override Window CreateWindow(IActivationState? activationState) =>
		new(new NavigationPage(new XamlRPage()));

	private async void OnUpdateAvailable(object? sender, XamlRUpdateEventArgs e)
	{
		var page = Windows.FirstOrDefault()?.Page;
		if (page is null)
		{
			return;
		}

		var message = e.Message ?? $"Version {e.LatestAppVersion} is available.";
		var update = await page.DisplayAlertAsync("Update available", message, "Update", "Later");
		if (update && e.UpdateUrl is { } url)
		{
			// Go through the action router so the https and host rules of device.openUrl apply to the server-provided URL.
			await _client.Host.InvokeActionAsync(XamlRConstants.Actions.DeviceOpenUrl, url);
		}
	}
}
