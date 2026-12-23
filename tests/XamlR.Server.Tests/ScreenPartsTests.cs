using XamlR.Server;

namespace XamlR.Server.Tests;

/// <summary>Screens written from parts (ARCHITECTURE §20).</summary>
public sealed class ScreenPartsTests
{
    private static readonly Dictionary<string, string> Parts = new(StringComparer.Ordinal)
    {
        ["_parts/head"] = "<Grid><Label Text=\"{{Title|—}}\" />{{Content}}</Grid>",
        ["_parts/card"] = "<Border><xr:Part Src=\"_parts/head\" Title=\"{{Title}}\">{{Content}}</xr:Part></Border>",
        ["_parts/loop"] = "<xr:Part Src=\"_parts/loop\" />",
        ["_widgets/b"] = "<B />",
        ["_widgets/a"] = "<A />",
        ["_widgets/deep/c"] = "<C />",
    };

    [Fact]
    public void A_part_takes_the_place_of_its_tag_with_its_values_and_defaults()
    {
        Assert.Equal(
            "<X><Grid><Label Text=\"{Binding [a]}\" /></Grid><Grid><Label Text=\"—\" /></Grid></X>",
            ScreenParts.Expand("<X><xr:Part Src=\"_parts/head\" Title=\"{Binding [a]}\" /><xr:Part Src='_parts/head'/></X>", Parts));
    }

    [Fact]
    public void Content_goes_through_parts_in_parts()
    {
        Assert.Equal(
            "<Border><Grid><Label Text=\"T\" /><Grid><Label Text=\"in\" /></Grid></Grid></Border>",
            ScreenParts.Expand("<xr:Part Src=\"_parts/card\" Title=\"T\"><xr:Part Src=\"_parts/head\" Title=\"in\"></xr:Part></xr:Part>", Parts));
    }

    [Fact]
    public void A_star_puts_in_every_part_of_the_folder_by_name()
    {
        Assert.Equal("<A /><B />", ScreenParts.Expand("<xr:Part Src=\"_widgets/*\" />", Parts));
    }

    [Fact]
    public void A_sign_in_a_value_and_a_comment_do_not_confuse_it()
    {
        Assert.Equal(
            "<!-- <xr:Part Src=\"none\" /> --><Grid><Label Text=\"a > b\" /></Grid>",
            ScreenParts.Expand("<!-- <xr:Part Src=\"none\" /> --><xr:Part Src=\"_parts/head\" Title=\"a > b\" />", Parts));
    }

    [Theory]
    [InlineData("<xr:Part Src=\"_parts/none\" />")]
    [InlineData("<xr:Part />")]
    [InlineData("<xr:Part Src=\"_parts/head\">")]
    [InlineData("<xr:Part Src=\"_parts/loop\" />")]
    public void What_cannot_be_put_in_is_said(string xaml)
    {
        Assert.Throws<FormatException>(() => ScreenParts.Expand(xaml, Parts));
    }

    [Fact]
    public void A_screen_without_parts_is_left_as_it_is()
    {
        const string xaml = "<ContentPage xr:Partial=\"x\"><Label Text=\"{{Title}}\" /></ContentPage>";
        Assert.Same(xaml, ScreenParts.Expand(xaml, Parts));
    }
}
