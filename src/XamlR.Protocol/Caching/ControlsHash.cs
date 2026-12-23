using System.Security.Cryptography;
using System.Text;
using XamlR.Protocol.Serialization;
using XamlR.Protocol.Xaml;

namespace XamlR.Protocol.Caching;

/// <summary>
/// Hash of a client's control descriptors (<see cref="Messages.ClientHello.Controls"/>). A server that already knows the
/// descriptors for a hash needs only the hash in the next hello (ARCHITECTURE §28).
/// </summary>
public static class ControlsHash
{
    /// <summary>Computes the hash of the given descriptors.</summary>
    /// <param name="controls">Descriptors, in the order they are announced.</param>
    public static string Of(IEnumerable<XamlControlDescriptor> controls)
    {
        ArgumentNullExceptionShim.ThrowIfNull(controls, nameof(controls));
        var text = new StringBuilder();
        foreach (var control in controls)
        {
            Part(control.Alias);
            Part(control.Version).Append(control.InheritCommonAttributes ? '1' : '0');
            List(control.Attributes);
            List(control.PropertyElements);
            List(control.UrlAttributes);
        }

        return Convert.ToBase64String(Sha256(Encoding.UTF8.GetBytes(text.ToString())), 0, 18).Replace('+', '-').Replace('/', '_');

        StringBuilder Part(string? part) => text.Append(part?.Length ?? -1).Append(':').Append(part).Append('\n');

        void List(IReadOnlyCollection<string>? parts)
        {
            text.Append(parts?.Count ?? 0).Append('[');
            foreach (var part in parts ?? [])
            {
                Part(part);
            }
        }
    }

    private static byte[] Sha256(byte[] data)
    {
        using var sha = SHA256.Create();
        return sha.ComputeHash(data);
    }
}
