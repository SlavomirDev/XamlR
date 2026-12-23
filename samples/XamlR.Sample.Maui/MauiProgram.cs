using Microsoft.Extensions.Logging;
using XamlR.Client;
using XamlR.Protocol;
using XamlR.Sample.Controls;

namespace XamlR.Sample.Maui;

/// <summary>Configures the sample app: a XamlR client for the sample server, device actions, built-in controls and the sample control pack.</summary>
public static class MauiProgram
{
	/// <summary>Builds the MAUI app.</summary>
	public static MauiApp CreateMauiApp()
	{
		var builder = MauiApp.CreateBuilder();
		builder
			.UseMauiApp<App>()
			.ConfigureFonts(fonts =>
			{
				fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
				fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
			});

		builder
			.UseXamlR(o =>
			{
				o.BaseAddress = ServerAddress;
				o.DefaultRenderMode = RenderMode.Static;

				// device.openUrl opens only the server's own host unless more hosts are listed: the checkout receipt lives on
				// example.com, and the update banner opens the store pages.
				o.AllowedUrlHosts.Add("example.com");
				o.AllowedUrlHosts.Add("apps.apple.com");
				o.AllowedUrlHosts.Add("play.google.com");
#if DEBUG || XAMLR_SAMPLE_INSECURE
				// Plain http to the local sample server (http://10.0.2.2:5080 from the Android emulator). Development only.
				o.RequireHttps = false;
#endif
			})
			.AddInteractiveServer()
			.AddInteractiveClient()
			.AddDeviceActions()
			.AddBuiltInControls()
			.AddControlPack<SampleControlPack>();

#if DEBUG
		builder.Logging.AddDebug();
		builder.Logging.SetMinimumLevel(LogLevel.Debug);
#endif

		return builder.Build();
	}

	/// <summary>
	/// The sample server (samples/XamlR.Sample.Server) listens on http://0.0.0.0:5080 and https://0.0.0.0:5081.
	/// The Android emulator reaches the host machine at 10.0.2.2. Release builds use https, because the client refuses plain
	/// http while RequireHttps is on. Build with -p:XamlRSampleInsecure=true for a local smoke test of a trimmed build.
	/// </summary>
	private static Uri ServerAddress
	{
		get
		{
#if DEBUG || XAMLR_SAMPLE_INSECURE
			const string scheme = "http";
			const int port = 5080;
#else
			const string scheme = "https";
			const int port = 5081;
#endif
			var host = DeviceInfo.Platform == DevicePlatform.Android ? "10.0.2.2" : "localhost";
			return new Uri($"{scheme}://{host}:{port}");
		}
	}
}
