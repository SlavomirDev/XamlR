using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace XamlR.Client;

/// <summary>
/// Commands by action name, bound from server XAML as <c>Command="{Binding Actions[cart:setQty]}"</c>.
/// Because MAUI binding paths cannot contain <c>.</c> inside an indexer, a <c>:</c> in the key is read as <c>.</c>
/// (<c>Actions[nav:push]</c> is the action <c>nav.push</c>). The command parameter is passed as the action parameter.
/// </summary>

public sealed class ActionBag
{
    private readonly Func<string, string?, Task> _invoke;
    private readonly Dictionary<string, ActionCommand> _commands = new(StringComparer.Ordinal);

    /// <summary>Creates a bag that runs actions through <paramref name="invoke"/>.</summary>
    /// <param name="invoke">Receives the action name (with <c>.</c>) and the parameter text.</param>
    public ActionBag(Func<string, string?, Task> invoke)
    {
        ArgumentNullException.ThrowIfNull(invoke);
        _invoke = invoke;
    }

    /// <summary>Gets the command for an action. The same instance is returned for the same name.</summary>
    /// <param name="name">Action name; <c>:</c> is read as <c>.</c>.</param>
    [IndexerName("Item")]
    public ICommand this[string name] => Get(name);

    /// <summary>Maps a binding key to an action name: <c>:</c> becomes <c>.</c> and surrounding whitespace is removed.</summary>
    /// <param name="key">Key from <c>Actions[...]</c>.</param>
    public static string ToActionName(string key) => (key ?? string.Empty).Trim().Replace(':', '.');

    /// <summary>Gets the command for an action. The same instance is returned for the same name.</summary>
    /// <param name="name">Action name; <c>:</c> is read as <c>.</c>.</param>
    public ICommand Get(string name)
    {
        var actionName = ToActionName(name);
        if (!_commands.TryGetValue(actionName, out var command))
        {
            command = new ActionCommand(actionName, _invoke);
            _commands[actionName] = command;
        }

        return command;
    }

    /// <summary>Converts a command parameter to the action parameter text (invariant culture).</summary>
    /// <param name="parameter">Command parameter.</param>
    public static string? ParameterToString(object? parameter) => parameter switch
    {
        null => null,
        string s => s,
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => parameter.ToString(),
    };

    private sealed class ActionCommand(string name, Func<string, string?, Task> invoke) : ICommand
    {
        public event EventHandler? CanExecuteChanged
        {
            add { }
            remove { }
        }

        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter) => _ = invoke(name, ParameterToString(parameter));
    }
}
