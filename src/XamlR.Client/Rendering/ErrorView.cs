namespace XamlR.Client.Rendering;

/// <summary>
/// Fallback view shown when a screen's XAML was rejected or failed to load, or the server is unreachable.
/// Built in code (no server markup); shows only a generic, non-sensitive message and an optional retry button.
/// </summary>
public sealed class ErrorView : ContentView
{
    /// <summary>Creates the view.</summary>
    /// <param name="message">Non-sensitive, human-readable message.</param>
    /// <param name="retry">Optional retry callback; shows a "Retry" button when set.</param>
    public ErrorView(string message, System.Action? retry = null)
    {
        Message = message;
        var layout = new VerticalStackLayout
        {
            Spacing = 12,
            Padding = new Thickness(24),
            VerticalOptions = LayoutOptions.Center,
        };
        layout.Children.Add(new Label
        {
            Text = "Something went wrong",
            FontSize = 20,
            FontAttributes = FontAttributes.Bold,
            HorizontalTextAlignment = TextAlignment.Center,
        });
        layout.Children.Add(new Label
        {
            Text = message,
            HorizontalTextAlignment = TextAlignment.Center,
        });

        if (retry is not null)
        {
            var button = new Button { Text = "Retry", HorizontalOptions = LayoutOptions.Center, AutomationId = "XamlRRetry" };
            button.Clicked += (_, _) => retry();
            layout.Children.Add(button);
        }

        AutomationId = "XamlRError";
        Content = layout;
    }

    /// <summary>The message shown.</summary>
    public string Message { get; }
}
