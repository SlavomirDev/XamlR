namespace XamlR.Client.Actions;

/// <summary>
/// Device capabilities used by the built-in <c>device.*</c> actions. The default implementation uses .NET MAUI Essentials;
/// replace it in DI (or fake it in tests). Implementations are called on the UI thread with already validated input.
/// </summary>
public interface IDeviceServices
{
    /// <summary>Opens the phone dialer.</summary>
    /// <param name="number">Validated phone number.</param>
    Task DialAsync(string number);

    /// <summary>Opens an https URL in the system browser.</summary>
    /// <param name="uri">Validated https URI.</param>
    Task OpenUrlAsync(Uri uri);

    /// <summary>Shows the share sheet for text or a link.</summary>
    /// <param name="text">Text to share.</param>
    Task ShareTextAsync(string text);

    /// <summary>Captures a photo.</summary>
    /// <returns>Local file path of the photo, or <see langword="null"/> when the user cancelled or no camera exists.</returns>
    Task<string?> CapturePhotoAsync();

    /// <summary>Copies text to the clipboard.</summary>
    /// <param name="text">Text.</param>
    Task SetClipboardTextAsync(string text);

    /// <summary>Reads the current location.</summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>Latitude and longitude, or <see langword="null"/> when unavailable or not permitted.</returns>
    Task<(double Latitude, double Longitude)?> GetLocationAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Lets the user pick (or capture) files for <c>device.pickFile</c> / <c>device.camera</c> with options (ARCHITECTURE §19).
    /// Files are read into memory. A file larger than <paramref name="maxBytes"/> may be returned truncated to just over
    /// <paramref name="maxBytes"/> with its real <see cref="PickedFile.Size"/>, so the caller can reject it.
    /// </summary>
    /// <param name="options">Parsed options (types, count).</param>
    /// <param name="source">Where to pick from (camera for <c>device.camera</c>, otherwise <see cref="Protocol.Files.FilePickOptions.Source"/>).</param>
    /// <param name="maxBytes">Effective size limit per file.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The picked files; empty when the user cancelled.</returns>
    Task<IReadOnlyList<PickedFile>> PickFilesAsync(Protocol.Files.FilePickOptions options, Protocol.Files.FilePickSource source, long maxBytes, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PickedFile>>([]);
}

/// <summary>A file picked on the device, held in memory for the screen's lifetime.</summary>
/// <param name="Name">File name (no directories).</param>
/// <param name="ContentType">MIME type reported by the platform, if any.</param>
/// <param name="Size">Size in bytes.</param>
/// <param name="Content">The bytes.</param>
public sealed record PickedFile(string Name, string? ContentType, long Size, ReadOnlyMemory<byte> Content);

/// <summary>.NET MAUI Essentials implementation of <see cref="IDeviceServices"/>.</summary>
internal sealed class MauiDeviceServices : IDeviceServices
{
    public Task DialAsync(string number)
    {
        if (PhoneDialer.Default.IsSupported)
        {
            PhoneDialer.Default.Open(number);
        }

        return Task.CompletedTask;
    }

    public Task OpenUrlAsync(Uri uri) => Launcher.Default.OpenAsync(uri);

    public Task ShareTextAsync(string text) => Share.Default.RequestAsync(new ShareTextRequest(text));

    public async Task<string?> CapturePhotoAsync()
    {
        if (!MediaPicker.Default.IsCaptureSupported)
        {
            return null;
        }

        var photo = await MediaPicker.Default.CapturePhotoAsync().ConfigureAwait(true);
        return photo?.FullPath;
    }

    public Task SetClipboardTextAsync(string text) => Clipboard.Default.SetTextAsync(text);

    public async Task<(double Latitude, double Longitude)?> GetLocationAsync(CancellationToken cancellationToken)
    {
        var location = await Geolocation.Default.GetLocationAsync(
            new GeolocationRequest(GeolocationAccuracy.Medium, TimeSpan.FromSeconds(15)), cancellationToken).ConfigureAwait(true);
        return location is null ? null : (location.Latitude, location.Longitude);
    }

    // resize=: the platform scales the photo down and compresses it before it is read.
    private static MediaPickerOptions? Smaller(Protocol.Files.FilePickOptions options) =>
        options.Resize is { } side ? new MediaPickerOptions { MaximumWidth = side, MaximumHeight = side, CompressionQuality = 85, RotateImage = true } : null;

    public async Task<IReadOnlyList<PickedFile>> PickFilesAsync(Protocol.Files.FilePickOptions options, Protocol.Files.FilePickSource source, long maxBytes, CancellationToken cancellationToken)
    {
        var results = new List<FileResult>();
        switch (source)
        {
            case Protocol.Files.FilePickSource.Camera:
                if (MediaPicker.Default.IsCaptureSupported && await MediaPicker.Default.CapturePhotoAsync(Smaller(options)).ConfigureAwait(true) is { } photo)
                {
                    results.Add(photo);
                }

                break;
            case Protocol.Files.FilePickSource.Gallery:
                var gallery = Smaller(options) ?? new MediaPickerOptions();
                gallery.SelectionLimit = options.MaxCount;
                if (await MediaPicker.Default.PickPhotosAsync(gallery).ConfigureAwait(true) is { } picked)
                {
                    results.AddRange(picked.OfType<FileResult>());
                }

                break;
            default:
                var pickOptions = new PickOptions { FileTypes = KnownFileType(options) };
                if (options.MaxCount > 1)
                {
                    if (await FilePicker.Default.PickMultipleAsync(pickOptions).ConfigureAwait(true) is { } many)
                    {
                        results.AddRange(many.OfType<FileResult>());
                    }
                }
                else if (await FilePicker.Default.PickAsync(pickOptions).ConfigureAwait(true) is { } one)
                {
                    results.Add(one);
                }

                break;
        }

        var files = new List<PickedFile>(results.Count);
        foreach (var result in results)
        {
            await using var stream = await result.OpenReadAsync().ConfigureAwait(true);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(true)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > maxBytes)
                {
                    break;
                }
            }

            var size = stream.CanSeek ? stream.Length : buffer.Length;
            files.Add(new PickedFile(Path.GetFileName(result.FileName), result.ContentType, size, buffer.ToArray()));
        }

        return files;
    }

    // Platform file type filters only for the common cases; everything is re-validated against FilePickOptions afterwards.
    private static FilePickerFileType? KnownFileType(Protocol.Files.FilePickOptions options)
    {
        if (options.Types.Count == 0)
        {
            return null;
        }

        if (options.Types.All(t => t.StartsWith("image/", StringComparison.Ordinal)))
        {
            return FilePickerFileType.Images;
        }

        if (options.Types.All(t => t is "application/pdf" or ".pdf"))
        {
            return FilePickerFileType.Pdf;
        }

        return null;
    }
}
