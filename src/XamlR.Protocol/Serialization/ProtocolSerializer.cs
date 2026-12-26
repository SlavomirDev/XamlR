using System.Text;
using System.Text.Json;
using XamlR.Protocol.Messages;

namespace XamlR.Protocol.Serialization;

/// <summary>
/// The only supported way to put protocol messages on the wire. Writes the <c>t</c> discriminator and,
/// when reading a batch of server messages, skips (and reports) messages of unknown type instead of
/// failing the whole batch.
/// </summary>
public static class ProtocolSerializer
{
    /// <summary>Upper bound for a single serialized payload accepted by the readers (4 MiB).</summary>
    public const int DefaultMaxPayloadBytes = 4 * 1024 * 1024;

    /// <summary>Serializer options backed by <see cref="XamlRJsonContext"/>.</summary>
    public static JsonSerializerOptions Options => XamlRJsonContext.Default.Options;

    /// <summary>Serializes one server message (with its discriminator).</summary>
    /// <param name="message">Message to serialize.</param>
    public static string Serialize(ServerMessage message)
    {
        ArgumentNullExceptionShim.ThrowIfNull(message, nameof(message));
        return JsonSerializer.Serialize(message, XamlRJsonContext.Default.ServerMessage);
    }

    // Client messages are read only by the server's JSON reader, never placed in HTML: text goes as it is. The default encoder writes
    // every letter outside ASCII as \uXXXX, three times the size of the same text in UTF-8.
    private static readonly XamlRJsonContext Plain = new(new JsonSerializerOptions(XamlRJsonContext.Default.Options)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    /// <summary>Serializes one client message (with its discriminator).</summary>
    /// <param name="message">Message to serialize.</param>
    public static string Serialize(ClientMessage message)
    {
        ArgumentNullExceptionShim.ThrowIfNull(message, nameof(message));
        return JsonSerializer.Serialize(message, Plain.ClientMessage);
    }

    /// <summary>Serializes a batch of server messages as a JSON array.</summary>
    /// <param name="messages">Messages in delivery order.</param>
    public static string SerializeBatch(IEnumerable<ServerMessage> messages)
    {
        ArgumentNullExceptionShim.ThrowIfNull(messages, nameof(messages));
        return JsonSerializer.Serialize(messages.ToArray(), XamlRJsonContext.Default.ServerMessageArray);
    }

    /// <summary>Serializes a batch of server messages as UTF-8 JSON.</summary>
    /// <param name="messages">Messages in delivery order.</param>
    public static byte[] SerializeBatchToUtf8Bytes(IEnumerable<ServerMessage> messages)
    {
        ArgumentNullExceptionShim.ThrowIfNull(messages, nameof(messages));
        return JsonSerializer.SerializeToUtf8Bytes(messages.ToArray(), XamlRJsonContext.Default.ServerMessageArray);
    }

    /// <summary>
    /// Reads a JSON array of server messages. Elements with an unknown or missing <c>t</c>, or that
    /// otherwise fail to bind, are skipped and reported through <paramref name="onSkipped"/>.
    /// </summary>
    /// <param name="json">JSON text: an array, or a single message object.</param>
    /// <param name="onSkipped">Receives the raw JSON of each skipped element and the reason.</param>
    /// <returns>The successfully read messages, in order.</returns>
    /// <exception cref="ProtocolException">The text is not valid JSON, not an object/array, or too large.</exception>
    public static IReadOnlyList<ServerMessage> DeserializeBatch(string json, Action<string, Exception>? onSkipped = null)
    {
        ArgumentNullExceptionShim.ThrowIfNull(json, nameof(json));

        // Every char is at least one UTF-8 byte: reject huge strings before allocating their encoding.
        if (json.Length > DefaultMaxPayloadBytes)
        {
            throw new ProtocolException($"Payload of {json.Length} characters exceeds the {DefaultMaxPayloadBytes} byte limit.");
        }

        return DeserializeBatch(Encoding.UTF8.GetBytes(json), onSkipped);
    }

    /// <summary>UTF-8 overload of <see cref="DeserializeBatch(string, Action{string, Exception})"/>.</summary>
    /// <param name="utf8Json">UTF-8 JSON: an array, or a single message object.</param>
    /// <param name="onSkipped">Receives the raw JSON of each skipped element and the reason.</param>
    /// <returns>The successfully read messages, in order.</returns>
    /// <exception cref="ProtocolException">The payload is not valid JSON, not an object/array, or too large.</exception>
    public static IReadOnlyList<ServerMessage> DeserializeBatch(ReadOnlyMemory<byte> utf8Json, Action<string, Exception>? onSkipped = null)
    {
        if (utf8Json.Length > DefaultMaxPayloadBytes)
        {
            throw new ProtocolException($"Payload of {utf8Json.Length} bytes exceeds the {DefaultMaxPayloadBytes} byte limit.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(utf8Json, new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException ex)
        {
            throw new ProtocolException("Server payload is not valid JSON.", ex);
        }

        using (document)
        {
            var result = new List<ServerMessage>();
            var root = document.RootElement;
            switch (root.ValueKind)
            {
                case JsonValueKind.Array:
                    foreach (var element in root.EnumerateArray())
                    {
                        if (TryReadServerMessage(element, onSkipped, out var message))
                        {
                            result.Add(message!);
                        }
                    }

                    break;
                case JsonValueKind.Object:
                    if (TryReadServerMessage(root, onSkipped, out var single))
                    {
                        result.Add(single!);
                    }

                    break;
                default:
                    throw new ProtocolException($"Server payload must be a JSON array or object, got {root.ValueKind}.");
            }

            return result;
        }
    }

    /// <summary>
    /// Reads one client message. Returns <see langword="false"/> (with a reason) for invalid JSON, a missing or
    /// unknown <c>t</c>, or a body that does not bind. Never throws for bad input.
    /// </summary>
    /// <param name="json">JSON text.</param>
    /// <param name="message">The message on success.</param>
    /// <param name="error">Reason on failure.</param>
    public static bool TryDeserializeClientMessage(string json, out ClientMessage? message, out string? error)
    {
        message = null;
        error = null;
        if (json is null)
        {
            error = "Body is empty.";
            return false;
        }

        if (Encoding.UTF8.GetByteCount(json) > DefaultMaxPayloadBytes)
        {
            error = "Body is too large.";
            return false;
        }

        try
        {
            message = JsonSerializer.Deserialize(json, XamlRJsonContext.Default.ClientMessage);
            if (message is null)
            {
                error = "Body is null.";
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or FormatException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Reads one client message from UTF-8 bytes; see <see cref="TryDeserializeClientMessage(string, out ClientMessage, out string)"/>.</summary>
    /// <param name="utf8Json">UTF-8 JSON.</param>
    /// <param name="message">The message on success.</param>
    /// <param name="error">Reason on failure.</param>
    public static bool TryDeserializeClientMessage(ReadOnlySpan<byte> utf8Json, out ClientMessage? message, out string? error) =>
        TryDeserializeClientMessage(utf8Json, DefaultMaxPayloadBytes, out message, out error);

    /// <summary>Reads one client message of at most <paramref name="maxBytes"/>, for a server with its own limit; see <see cref="TryDeserializeClientMessage(string, out ClientMessage, out string)"/>.</summary>
    /// <param name="utf8Json">UTF-8 JSON.</param>
    /// <param name="maxBytes">Largest accepted message.</param>
    /// <param name="message">The message on success.</param>
    /// <param name="error">Reason on failure.</param>
    public static bool TryDeserializeClientMessage(ReadOnlySpan<byte> utf8Json, long maxBytes, out ClientMessage? message, out string? error)
    {
        message = null;
        error = null;
        if (utf8Json.Length > maxBytes)
        {
            error = "Body is too large.";
            return false;
        }

        try
        {
            message = JsonSerializer.Deserialize(utf8Json, XamlRJsonContext.Default.ClientMessage);
            if (message is null)
            {
                error = "Body is null.";
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or FormatException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool TryReadServerMessage(JsonElement element, Action<string, Exception>? onSkipped, out ServerMessage? message)
    {
        message = null;
        try
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                throw new ProtocolException($"Message must be a JSON object, got {element.ValueKind}.");
            }

            message = element.Deserialize(XamlRJsonContext.Default.ServerMessage);
            if (message is null)
            {
                throw new ProtocolException("Message is null.");
            }

            return true;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or FormatException or ProtocolException)
        {
            onSkipped?.Invoke(element.GetRawText(), ex);
            return false;
        }
    }
}

/// <summary>Thrown when a payload violates the XamlR protocol.</summary>
public sealed class ProtocolException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">Description.</param>
    public ProtocolException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with an inner cause.</summary>
    /// <param name="message">Description.</param>
    /// <param name="innerException">Cause.</param>
    public ProtocolException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

internal static class ArgumentNullExceptionShim
{
    public static void ThrowIfNull(object? value, string name)
    {
        if (value is null)
        {
            throw new ArgumentNullException(name);
        }
    }
}
