namespace XamlR.Client.Controls;

/// <summary>
/// A rounded card with an optional title and a body. Register with <c>.AddControl&lt;XamlRCard&gt;("card")</c> (or
/// <c>AddBuiltInControls()</c>) and use as <c>&lt;c:card Title="Order"&gt;&lt;Label Text="..." /&gt;&lt;/c:card&gt;</c>.
/// </summary>
[ContentProperty(nameof(Body))]
public class XamlRCard : Border
{
    /// <summary>Bindable property for <see cref="Title"/>.</summary>
    public static readonly BindableProperty TitleProperty =
        BindableProperty.Create(nameof(Title), typeof(string), typeof(XamlRCard), null, propertyChanged: (b, _, n) => ((XamlRCard)b).OnTitleChanged((string?)n));

    /// <summary>Bindable property for <see cref="Body"/>.</summary>
    public static readonly BindableProperty BodyProperty =
        BindableProperty.Create(nameof(Body), typeof(View), typeof(XamlRCard), null, propertyChanged: (b, _, n) => ((XamlRCard)b).OnBodyChanged((View?)n));

    private readonly Label _title = new() { FontAttributes = FontAttributes.Bold, FontSize = 16, IsVisible = false };
    private readonly ContentView _body = new();

    /// <summary>Creates the card.</summary>
    public XamlRCard()
    {
        StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 12 };
        StrokeThickness = 1;
        Padding = new Thickness(16);
        var stack = new VerticalStackLayout { Spacing = 8 };
        stack.Children.Add(_title);
        stack.Children.Add(_body);
        Content = stack;
    }

    /// <summary>Optional title shown above the body.</summary>
    public string? Title
    {
        get => (string?)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    /// <summary>Card body (the XAML content of the element).</summary>
    public View? Body
    {
        get => (View?)GetValue(BodyProperty);
        set => SetValue(BodyProperty, value);
    }

    private void OnTitleChanged(string? title)
    {
        _title.Text = title;
        _title.IsVisible = !string.IsNullOrEmpty(title);
    }

    private void OnBodyChanged(View? body) => _body.Content = body;
}

/// <summary>
/// A small pill with text, e.g. a status or a counter. Register with <c>.AddControl&lt;XamlRBadge&gt;("badge")</c>; use as
/// <c>&lt;c:badge Text="{Binding Values[count]}" BackgroundColor="#E53935" TextColor="White" /&gt;</c>. Hidden when the text is empty.
/// </summary>
public class XamlRBadge : Border
{
    /// <summary>Bindable property for <see cref="Text"/>.</summary>
    public static readonly BindableProperty TextProperty =
        BindableProperty.Create(nameof(Text), typeof(string), typeof(XamlRBadge), null, propertyChanged: (b, _, n) => ((XamlRBadge)b).OnTextChanged((string?)n));

    /// <summary>Bindable property for <see cref="TextColor"/>.</summary>
    public static readonly BindableProperty TextColorProperty =
        BindableProperty.Create(nameof(TextColor), typeof(Color), typeof(XamlRBadge), Colors.White, propertyChanged: (b, _, n) => ((XamlRBadge)b)._label.TextColor = (Color)n);

    private readonly Label _label = new() { FontSize = 12, FontAttributes = FontAttributes.Bold, TextColor = Colors.White };

    /// <summary>Creates the badge.</summary>
    public XamlRBadge()
    {
        StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 10 };
        StrokeThickness = 0;
        Padding = new Thickness(8, 2);
        BackgroundColor = Color.FromArgb("#512BD4");
        HorizontalOptions = LayoutOptions.Start;
        IsVisible = false;
        Content = _label;
    }

    /// <summary>Badge text; the badge is hidden when empty.</summary>
    public string? Text
    {
        get => (string?)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    /// <summary>Text color (default white).</summary>
    public Color TextColor
    {
        get => (Color)GetValue(TextColorProperty);
        set => SetValue(TextColorProperty, value);
    }

    private void OnTextChanged(string? text)
    {
        _label.Text = text;
        IsVisible = !string.IsNullOrEmpty(text);
    }
}

/// <summary>
/// A form field: a caption above an input and an error/hint line below that is hidden when empty. Pairs with validate rules:
/// <c>&lt;c:field Title="Email" Text="{Binding Values[email:error]}"&gt;&lt;Entry Text="{Binding Values[email]}" /&gt;&lt;/c:field&gt;</c>.
/// Register with <c>.AddControl&lt;XamlRField&gt;("field")</c>.
/// </summary>
[ContentProperty(nameof(Body))]
public class XamlRField : ContentView
{
    /// <summary>Bindable property for <see cref="Title"/>.</summary>
    public static readonly BindableProperty TitleProperty =
        BindableProperty.Create(nameof(Title), typeof(string), typeof(XamlRField), null, propertyChanged: (b, _, n) => ((XamlRField)b).OnTitleChanged((string?)n));

    /// <summary>Bindable property for <see cref="Text"/>.</summary>
    public static readonly BindableProperty TextProperty =
        BindableProperty.Create(nameof(Text), typeof(string), typeof(XamlRField), null, propertyChanged: (b, _, n) => ((XamlRField)b).OnTextChanged((string?)n));

    /// <summary>Bindable property for <see cref="Body"/>.</summary>
    public static readonly BindableProperty BodyProperty =
        BindableProperty.Create(nameof(Body), typeof(View), typeof(XamlRField), null, propertyChanged: (b, _, n) => ((XamlRField)b)._body.Content = (View?)n);

    private readonly Label _title = new() { FontSize = 13, IsVisible = false };
    private readonly ContentView _body = new();
    private readonly Label _text = new() { FontSize = 12, TextColor = Color.FromArgb("#C62828"), IsVisible = false };

    /// <summary>Creates the field.</summary>
    public XamlRField()
    {
        var stack = new VerticalStackLayout { Spacing = 4 };
        stack.Children.Add(_title);
        stack.Children.Add(_body);
        stack.Children.Add(_text);
        Content = stack;
    }

    /// <summary>Caption above the input.</summary>
    public string? Title
    {
        get => (string?)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    /// <summary>Error or hint text below the input; hidden when empty.</summary>
    public string? Text
    {
        get => (string?)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    /// <summary>The input (the XAML content of the element).</summary>
    public View? Body
    {
        get => (View?)GetValue(BodyProperty);
        set => SetValue(BodyProperty, value);
    }

    private void OnTitleChanged(string? title)
    {
        _title.Text = title;
        _title.IsVisible = !string.IsNullOrEmpty(title);
    }

    private void OnTextChanged(string? text)
    {
        _text.Text = text;
        _text.IsVisible = !string.IsNullOrEmpty(text);
    }
}
