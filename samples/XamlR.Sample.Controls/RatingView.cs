using XamlR.Client;

namespace XamlR.Sample.Controls;

/// <summary>
/// Star rating control (stand-in for a vendor control). <see cref="Value"/> binds two-way; tapping a star sets it unless
/// <see cref="IsReadOnly"/> is set. <see cref="StarSize"/> is a vendor-specific attribute, allowed because it is a
/// bindable property of the control.
/// </summary>
[XamlRControl("rating", Category = "Input", Description = "Star rating with two-way Value.")]
public class RatingView : ContentView
{
    /// <summary>Bindable property for <see cref="Value"/>.</summary>
    public static readonly BindableProperty ValueProperty =
        BindableProperty.Create(nameof(Value), typeof(double), typeof(RatingView), 0d, BindingMode.TwoWay, propertyChanged: (b, _, _) => ((RatingView)b).Render());

    /// <summary>Bindable property for <see cref="Maximum"/>.</summary>
    public static readonly BindableProperty MaximumProperty =
        BindableProperty.Create(nameof(Maximum), typeof(double), typeof(RatingView), 5d, propertyChanged: (b, _, _) => ((RatingView)b).Rebuild());

    /// <summary>Bindable property for <see cref="StarSize"/>.</summary>
    public static readonly BindableProperty StarSizeProperty =
        BindableProperty.Create(nameof(StarSize), typeof(double), typeof(RatingView), 24d, propertyChanged: (b, _, _) => ((RatingView)b).Render());

    /// <summary>Bindable property for <see cref="Color"/>.</summary>
    public static readonly BindableProperty ColorProperty =
        BindableProperty.Create(nameof(Color), typeof(Color), typeof(RatingView), Color.FromArgb("#FFB300"), propertyChanged: (b, _, _) => ((RatingView)b).Render());

    /// <summary>Bindable property for <see cref="IsReadOnly"/>.</summary>
    public static readonly BindableProperty IsReadOnlyProperty =
        BindableProperty.Create(nameof(IsReadOnly), typeof(bool), typeof(RatingView), false);

    private readonly HorizontalStackLayout _stars = new() { Spacing = 4 };

    /// <summary>Creates the control.</summary>
    public RatingView()
    {
        Content = _stars;
        Rebuild();
    }

    /// <summary>Current rating (0..<see cref="Maximum"/>).</summary>
    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    /// <summary>Number of stars (1..10).</summary>
    public double Maximum
    {
        get => (double)GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    /// <summary>Star font size.</summary>
    public double StarSize
    {
        get => (double)GetValue(StarSizeProperty);
        set => SetValue(StarSizeProperty, value);
    }

    /// <summary>Star color.</summary>
    public Color Color
    {
        get => (Color)GetValue(ColorProperty);
        set => SetValue(ColorProperty, value);
    }

    /// <summary>When <see langword="true"/>, taps do not change the value.</summary>
    public bool IsReadOnly
    {
        get => (bool)GetValue(IsReadOnlyProperty);
        set => SetValue(IsReadOnlyProperty, value);
    }

    private void Rebuild()
    {
        _stars.Children.Clear();
        var count = (int)Math.Clamp(Math.Round(Maximum), 1, 10);
        for (var i = 1; i <= count; i++)
        {
            var star = new Label { AutomationId = "RatingStar" + i };
            var rating = i;
            var tap = new TapGestureRecognizer();
            tap.Tapped += (_, _) =>
            {
                if (!IsReadOnly)
                {
                    Value = rating;
                }
            };
            star.GestureRecognizers.Add(tap);
            _stars.Children.Add(star);
        }

        Render();
    }

    private void Render()
    {
        for (var i = 0; i < _stars.Children.Count; i++)
        {
            if (_stars.Children[i] is Label star)
            {
                star.Text = i < Math.Round(Value) ? "★" : "☆";
                star.FontSize = StarSize;
                star.TextColor = Color;
            }
        }
    }
}
