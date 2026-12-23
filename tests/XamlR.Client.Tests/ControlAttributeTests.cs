using Microsoft.Extensions.DependencyInjection;
using XamlR.Client.Rendering;
using XamlR.Client.Tests.AttributedControls;
using XamlR.Protocol;
using XamlR.Protocol.Xaml;
using XamlR.Sample.Controls;

namespace XamlR.Client.Tests
{
    /// <summary>[XamlRControl] controls without a manifest, every registration style, and the short UseXamlR overload (ARCHITECTURE §20).</summary>
    public class ControlAttributeTests
    {
        [Fact]
        public void The_descriptor_comes_from_the_attribute_and_the_bindable_properties()
        {
            var registration = ControlRegistration.FromAttribute<AttributedCard>();
            var d = registration.Descriptor;

            Assert.Equal(("attributed-card", "2.1", "Media", "A card"), (d.Alias, d.Version, d.Category, d.Description));
            Assert.Equal(["Caption", "Cover", "Extra", "Link", "Subtitle"], d.Attributes.Order(StringComparer.Ordinal));
            Assert.Equal(["Cover", "Link"], d.UrlAttributes.Order(StringComparer.Ordinal));
            Assert.Equal(["Items"], d.PropertyElements);
            Assert.DoesNotContain("Secret", d.Attributes);
            Assert.DoesNotContain("Hidden", d.Attributes);

            // Inherited MAUI properties (BackgroundColor, ...) stay with the common allow-list, not the descriptor.
            Assert.DoesNotContain("BackgroundColor", d.Attributes);
            Assert.Equal(typeof(AttributedCard), registration.ControlType);
        }

        [Fact]
        public void The_derived_descriptor_lets_the_sanitizer_accept_the_controls_attributes()
        {
            var options = XamlSanitizerOptions.CreateDefault().AddControl(ControlRegistration.FromAttribute<AttributedCard>().Descriptor);
            const string ns = "xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\" xmlns:c=\"http://schemas.xamlr.dev/xaml/2026/controls\"";
            Assert.True(new XamlSanitizer(options).Sanitize($"<ContentView {ns}><c:attributed-card Caption=\"Hi\" Cover=\"https://cdn.example.com/a.png\" /></ContentView>").IsSafe);
            Assert.False(new XamlSanitizer(options).Sanitize($"<ContentView {ns}><c:attributed-card Cover=\"http://insecure.example.com/a.png\" /></ContentView>").IsSafe);
            Assert.False(new XamlSanitizer(options).Sanitize($"<ContentView {ns}><c:attributed-card Secret=\"x\" /></ContentView>").IsSafe);
        }

        [Fact]
        public void A_control_without_the_attribute_is_rejected_with_a_hint()
        {
            var error = Assert.Throws<ArgumentException>(() => ControlRegistration.FromAttribute<RatingViewWithoutAttribute>());
            Assert.Contains("AddControl<T>(\"alias\")", error.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task AddControl_without_an_alias_uses_the_attribute_and_hello_carries_the_descriptor()
        {
            var builder = MauiApp.CreateBuilder();
            builder.UseXamlR("https://api.example.com").AddControl<AttributedCard>();
            await using var provider = builder.Services.BuildServiceProvider();

            var hello = provider.GetRequiredService<UiHost>().CreateHello();
            Assert.Equal(["attributed-card"], hello.SupportedControls);
            var descriptor = Assert.Single(hello.Controls);
            Assert.Equal(("attributed-card", "2.1"), (descriptor.Alias, descriptor.Version));
        }

#pragma warning disable IL2026 // AddControlsFromAssembly is the documented reflection path; tests are not trimmed.
        [Fact]
        public async Task AddControlsFromAssembly_registers_every_attributed_control_of_the_assembly()
        {
            var builder = MauiApp.CreateBuilder();
            builder.UseXamlR("https://api.example.com").AddControlsFromAssembly(typeof(RatingView).Assembly);
            await using var provider = builder.Services.BuildServiceProvider();
            Assert.Equal(["datatable", "datatable-column", "rating"], provider.GetRequiredService<ControlRegistry>().Aliases);
        }
#pragma warning restore IL2026

        [Fact]
        public async Task The_generated_AddXamlRControls_registers_the_attributed_controls_of_this_assembly()
        {
            var builder = MauiApp.CreateBuilder();
            builder.UseXamlR("https://api.example.com").AddXamlRControls();
            await using var provider = builder.Services.BuildServiceProvider();
            Assert.Equal(["attributed-card", "generated-badge"], provider.GetRequiredService<ControlRegistry>().Aliases);
        }

        [Fact]
        public async Task The_short_UseXamlR_takes_a_url_and_enables_only_static_screens()
        {
            var builder = MauiApp.CreateBuilder();
            builder.UseXamlR("https://api.example.com", o => o.AppVersion = "3.0");
            await using var provider = builder.Services.BuildServiceProvider();

            var options = provider.GetRequiredService<XamlRClientOptions>();
            Assert.Equal(new Uri("https://api.example.com"), options.BaseAddress);
            var hello = provider.GetRequiredService<UiHost>().CreateHello();
            Assert.Equal("3.0", hello.AppVersion);
            Assert.DoesNotContain(RenderMode.InteractiveClient, hello.SupportedRenderModes);
            Assert.DoesNotContain(RenderMode.InteractiveServer, hello.SupportedRenderModes);

            Assert.Throws<ArgumentException>(() => MauiApp.CreateBuilder().UseXamlR("not a url"));
        }
    }

    /// <summary>A plain control (no attribute).</summary>
    public class RatingViewWithoutAttribute : ContentView
    {
    }
}

namespace XamlR.Client.Tests.AttributedControls
{
    /// <summary>Exercises every rule of the descriptor derivation.</summary>
    [XamlRControl("attributed-card", Version = "2.1", Category = "Media", Description = "A card", Exclude = ["Secret"], Attributes = ["Extra"], UrlAttributes = ["Link"])]
    public class AttributedCard : ContentView
    {
        /// <summary>Allowed (string).</summary>
        public static readonly BindableProperty CaptionProperty = BindableProperty.Create(nameof(Caption), typeof(string), typeof(AttributedCard));

        /// <summary>Allowed (string).</summary>
        public static readonly BindableProperty SubtitleProperty = BindableProperty.Create(nameof(Subtitle), typeof(string), typeof(AttributedCard));

        /// <summary>URL attribute (ImageSource).</summary>
        public static readonly BindableProperty CoverProperty = BindableProperty.Create(nameof(Cover), typeof(ImageSource), typeof(AttributedCard));

        /// <summary>Excluded through the attribute.</summary>
        public static readonly BindableProperty SecretProperty = BindableProperty.Create(nameof(Secret), typeof(string), typeof(AttributedCard));

        /// <summary>Excluded through <see cref="XamlRIgnoreAttribute"/>.</summary>
        public static readonly BindableProperty HiddenProperty = BindableProperty.Create(nameof(Hidden), typeof(string), typeof(AttributedCard));

        /// <summary>Property element.</summary>
        public static readonly BindableProperty ItemsProperty = BindableProperty.Create(nameof(Items), typeof(IList<View>), typeof(AttributedCard));

        /// <summary>Caption.</summary>
        public string? Caption { get => (string?)GetValue(CaptionProperty); set => SetValue(CaptionProperty, value); }

        /// <summary>Subtitle.</summary>
        public string? Subtitle { get => (string?)GetValue(SubtitleProperty); set => SetValue(SubtitleProperty, value); }

        /// <summary>Cover image.</summary>
        public ImageSource? Cover { get => (ImageSource?)GetValue(CoverProperty); set => SetValue(CoverProperty, value); }

        /// <summary>Hidden from servers through <see cref="XamlRControlAttribute.Exclude"/>.</summary>
        public string? Secret { get => (string?)GetValue(SecretProperty); set => SetValue(SecretProperty, value); }

        /// <summary>Hidden from servers through <see cref="XamlRIgnoreAttribute"/>.</summary>
        [XamlRIgnore]
        public string? Hidden { get => (string?)GetValue(HiddenProperty); set => SetValue(HiddenProperty, value); }

        /// <summary>Children.</summary>
        [XamlRPropertyElement]
        public IList<View>? Items { get => (IList<View>?)GetValue(ItemsProperty); set => SetValue(ItemsProperty, value); }

        /// <summary>A plain CLR property allowed through <see cref="XamlRControlAttribute.Attributes"/>.</summary>
        public string? Extra { get; set; }

        /// <summary>A plain CLR URL property allowed through <see cref="XamlRControlAttribute.UrlAttributes"/>.</summary>
        public string? Link { get; set; }
    }

    /// <summary>Picked up by the source generator.</summary>
    [XamlRControl("generated-badge")]
    public class GeneratedBadge : ContentView
    {
    }
}
