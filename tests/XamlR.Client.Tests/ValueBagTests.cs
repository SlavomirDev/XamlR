using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using XamlR.Client.Actions;
using XamlR.Client.Rendering;
using XamlR.Protocol;

namespace XamlR.Client.Tests;

public class ValueBagTests
{
    [Fact]
    public void Setting_a_value_raises_item_key_and_item_all()
    {
        var bag = new ValueBag();
        var names = new List<string?>();
        ((INotifyPropertyChanged)bag).PropertyChanged += (_, e) => names.Add(e.PropertyName);

        bag["email"] = "a@b.c";

        Assert.Equal(["Item[email]", "Item[]"], names);
        Assert.Equal("a@b.c", bag["email"]);
    }

    [Fact]
    public void Setting_the_same_value_does_not_notify()
    {
        var bag = new ValueBag { ["n"] = 1m };
        var count = 0;
        bag.PropertyChanged += (_, _) => count++;

        bag["n"] = 1m;

        Assert.Equal(0, count);
    }

    [Fact]
    public void Missing_keys_read_as_null()
    {
        Assert.Null(new ValueBag()["nope"]);
    }

    [Fact]
    public void Nested_json_objects_become_bags_and_arrays_become_lists()
    {
        var json = JsonDocument.Parse("""{"items":[{"title":"Tea","price":3.5},{"title":"Cake","price":5}],"user":{"name":"Ann"},"n":2}""").RootElement;
        var bag = new ValueBag();
        bag.Merge(json.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone()));

        var items = Assert.IsType<ValueList>(bag["items"]);
        var first = Assert.IsType<ValueBag>(items[0]);
        Assert.Equal("Tea", first["title"]);
        Assert.Equal(3.5m, first["price"]);
        Assert.Equal("Ann", Assert.IsType<ValueBag>(bag["user"])["name"]);
        Assert.Equal(2m, bag["n"]);
    }

    [Fact]
    public void Merge_with_json_null_removes_the_key()
    {
        var bag = new ValueBag { ["a"] = "x", ["b"] = "y" };
        bag.Merge(new Dictionary<string, JsonElement> { ["a"] = JsonDocument.Parse("null").RootElement.Clone() });

        Assert.False(bag.ContainsKey("a"));
        Assert.True(bag.ContainsKey("b"));
    }

    [Fact]
    public void ToJson_round_trips_values()
    {
        var bag = new ValueBag { ["s"] = "text", ["n"] = 12.5m, ["b"] = true, ["nested"] = new Dictionary<string, object?> { ["k"] = 1 } };
        var json = bag.ToJson();

        Assert.Equal("text", json["s"].GetString());
        Assert.Equal(12.5m, json["n"].GetDecimal());
        Assert.True(json["b"].GetBoolean());
        Assert.Equal(1, json["nested"].GetProperty("k").GetInt32());
    }

    [Fact]
    public void ActionBag_maps_colon_to_dot_and_caches_commands()
    {
        var calls = new List<(string, string?)>();
        var actions = new ActionBag((name, parameter) =>
        {
            calls.Add((name, parameter));
            return Task.CompletedTask;
        });

        var command = actions["nav:push"];
        Assert.Same(command, actions["nav.push"]);
        command.Execute("cart");
        actions["cart:setQty"].Execute(3);

        Assert.Equal([("nav.push", (string?)"cart"), ("cart.setQty", "3")], calls);
        Assert.Equal("a.b.c", ActionBag.ToActionName(" a:b:c "));
    }

    [Fact]
    public void Indexer_bindings_update_from_the_bag_and_two_way_bindings_write_back()
    {
        var loader = new XamlLoader(new ControlRegistry([]), new XamlRClientOptions(), NullLogger<XamlLoader>.Instance);
        var result = loader.Load(Xaml.Screen(
            "<VerticalStackLayout><Label x:Name=\"title\" Text=\"{Binding Values[title]}\" />" +
            "<Entry x:Name=\"email\" Text=\"{Binding Values[email], Mode=TwoWay}\" />" +
            "<Label x:Name=\"err\" Text=\"{Binding Values[email:error]}\" /></VerticalStackLayout>"));
        Assert.True(result.Success, result.Error);

        var vm = new DynamicViewModel("s", RenderMode.Static, (_, _, _) => Task.CompletedTask);
        vm.Values["title"] = "Hello";
        result.View.BindingContext = vm;

        var title = (Label)result.View.FindByName("title");
        var email = (Entry)result.View.FindByName("email");
        var err = (Label)result.View.FindByName("err");
        Assert.Equal("Hello", title.Text);

        vm.Values["title"] = "Changed";
        vm.Values["email:error"] = "Required";
        Assert.Equal("Changed", title.Text);
        Assert.Equal("Required", err.Text);

        email.Text = "me@example.com";
        Assert.Equal("me@example.com", vm.Values["email"]);
    }

    [Fact]
    public void Command_bindings_with_colon_keys_reach_the_action()
    {
        var loader = new XamlLoader(new ControlRegistry([]), new XamlRClientOptions(), NullLogger<XamlLoader>.Instance);
        var result = loader.Load(Xaml.Screen("<Button x:Name=\"go\" Text=\"Go\" Command=\"{Binding Actions[nav:push]}\" CommandParameter=\"cart\" />"));
        Assert.True(result.Success, result.Error);

        var calls = new List<(string, string?, ActionOrigin)>();
        result.View.BindingContext = new DynamicViewModel("s", RenderMode.Static, (n, p, o) =>
        {
            calls.Add((n, p, o));
            return Task.CompletedTask;
        });

        ((Button)result.View.FindByName("go")).SendClicked();

        Assert.Equal(("nav.push", (string?)"cart", ActionOrigin.User), Assert.Single(calls));
    }
}
