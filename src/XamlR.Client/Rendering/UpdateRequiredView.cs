using XamlR.Protocol.Messages;

namespace XamlR.Client.Rendering;

/// <summary>
/// Blocking view shown when the server reports <see cref="AppCompatibility.UpdateRequired"/>. Built in code (no server
/// markup); the update button opens <see cref="HelloAck.UpdateUrl"/> under the same rules as <c>device.openUrl</c>.
/// </summary>
public sealed class UpdateRequiredView : ContentView
{
    /// <summary>Creates the view.</summary>
    /// <param name="message">Message from the server; a built-in default is used when empty.</param>
    /// <param name="openStore">Opens the update page; <see langword="null"/> hides the button.</param>
    public UpdateRequiredView(string? message, System.Action? openStore)
    {
        var layout = new VerticalStackLayout
        {
            Spacing = 16,
            Padding = new Thickness(24),
            VerticalOptions = LayoutOptions.Center,
        };
        layout.Children.Add(new Label
        {
            Text = "Update required",
            FontSize = 22,
            FontAttributes = FontAttributes.Bold,
            HorizontalTextAlignment = TextAlignment.Center,
        });
        layout.Children.Add(new Label
        {
            Text = string.IsNullOrWhiteSpace(message) ? "This version of the app is no longer supported. Please install the latest version." : message,
            HorizontalTextAlignment = TextAlignment.Center,
        });

        if (openStore is not null)
        {
            var button = new Button { Text = "Update", HorizontalOptions = LayoutOptions.Center, AutomationId = "XamlRUpdate" };
            button.Clicked += (_, _) => openStore();
            layout.Children.Add(button);
        }

        AutomationId = "XamlRUpdateRequired";
        Content = layout;
    }
}
