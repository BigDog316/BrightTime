using System.Security.Cryptography;
using System.Text;
using BrightTime.Ui.Shared.Api;
using BrightTime.Ui.Shared.Platform;

namespace BrightTime.Mobile.Services;

/// <summary>The API client: the platform's own HTTP stack, and in development the region's Host header.</summary>
internal static class ApiClient
{
    public static HttpClient Create()
    {
#if ANDROID
#pragma warning disable CA2000 // The client disposes its handler, and the handler its inner one.
        HttpClient client = new(new JavaFailures(new Xamarin.Android.Net.AndroidMessageHandler()), disposeHandler: true) { Timeout = TimeSpan.FromSeconds(30) };
#pragma warning restore CA2000
#else
        HttpClient client = new() { Timeout = TimeSpan.FromSeconds(30) };
#endif

        // The local stack serves every region from one address and tells them apart by host
        // (TenantRequestMiddleware), which the emulator cannot name; a real region's address is its host.
        if (BuildConfig.HostHeader.Length > 0)
        {
            client.DefaultRequestHeaders.Host = BuildConfig.HostHeader;
        }

        return client;
    }

#if ANDROID
    /// <summary>
    /// Android's handler lets some network failures out as other exceptions: with no network at all
    /// (airplane mode), a refused connection is a <see cref="System.Net.WebException"/> ("Failed to
    /// connect"), and others can be Java's <c>IOException</c>. The shared client knows "offline" as
    /// <see cref="HttpRequestException"/>, so that's what they become here; unhandled, one stopped
    /// the app's renderer (found on the D139 walk).
    /// </summary>
    private sealed class JavaFailures(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            try
            {
                return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is System.Net.WebException or Java.IO.IOException)
            {
                throw new HttpRequestException(ex.Message, ex);
            }
        }
    }
#endif
}

/// <summary>Secrets in the iOS keychain or the Android Keystore (MAUI's SecureStorage).</summary>
internal sealed class DeviceSecretStore : ISecretStore
{
    public Task<string?> GetAsync(string key) => SecureStorage.Default.GetAsync(key);

    public Task SetAsync(string key, string value) => SecureStorage.Default.SetAsync(key, value);

    public Task RemoveAsync(string key)
    {
        SecureStorage.Default.Remove(key);
        return Task.CompletedTask;
    }
}

internal sealed class DevicePreferences : IAppPreferences
{
    public string? Get(string key) => Preferences.Default.Get<string?>(key, null);

    public void Set(string key, string? value)
    {
        if (value is null)
        {
            Preferences.Default.Remove(key);
        }
        else
        {
            Preferences.Default.Set(key, value);
        }
    }
}

/// <summary>
/// JSON files in the app's private data folder, which no other app can read. Saved listings are
/// public data plus the fact of saving them; nothing here needs the encrypted store (M3's rosters).
/// </summary>
internal sealed class DeviceOfflineStore : IOfflineStore
{
    private static string Folder => Path.Combine(FileSystem.AppDataDirectory, "offline");

    public async Task SaveAsync(string key, string json)
    {
        Directory.CreateDirectory(Folder);
        await File.WriteAllTextAsync(PathFor(key), json, Encoding.UTF8).ConfigureAwait(false);
    }

    public async Task<string?> LoadAsync(string key)
    {
        string path = PathFor(key);
        return File.Exists(path) ? await File.ReadAllTextAsync(path, Encoding.UTF8).ConfigureAwait(false) : null;
    }

    public Task ClearAsync()
    {
        if (Directory.Exists(Folder))
        {
            Directory.Delete(Folder, recursive: true);
        }

        return Task.CompletedTask;
    }

    // Keys are the app's own constants; hashed anyway, so no key can name a path outside the folder.
    private static string PathFor(string key) =>
        Path.Combine(Folder, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".json");
}

/// <summary>
/// The sealed store's ciphertext (D52), in its own folder of the app's private data, kept out of
/// the platform's cloud backups. Only ciphertext arrives here; the key is in the keychain.
/// </summary>
internal sealed class DeviceBlobStore : IBlobStore
{
    private static string Folder => Path.Combine(FileSystem.AppDataDirectory, "sealed");

    public async Task WriteAsync(string name, byte[] bytes)
    {
        Directory.CreateDirectory(Folder);
#if IOS
        // Android's backups are off (android:allowBackup="false"); iOS backs up app data unless told not to.
        Foundation.NSUrl.FromFilename(Folder).SetResource(Foundation.NSUrl.IsExcludedFromBackupKey, Foundation.NSNumber.FromBoolean(true));
#endif
        string path = PathFor(name);
        string temporary = path + ".tmp";
        await File.WriteAllBytesAsync(temporary, bytes).ConfigureAwait(false);
        File.Move(temporary, path, overwrite: true);
    }

    public async Task<byte[]?> ReadAsync(string name)
    {
        string path = PathFor(name);
        return File.Exists(path) ? await File.ReadAllBytesAsync(path).ConfigureAwait(false) : null;
    }

    public Task DeleteAsync(string name)
    {
        File.Delete(PathFor(name));
        return Task.CompletedTask;
    }

    public Task DeleteAllAsync()
    {
        if (Directory.Exists(Folder))
        {
            Directory.Delete(Folder, recursive: true);
        }

        return Task.CompletedTask;
    }

    private static string PathFor(string name) =>
        Path.Combine(Folder, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name))) + ".bin");
}

/// <summary>
/// The phone's position, asked for only when the person taps "near me" (docs/plan/06): the
/// when-in-use permission, a coarse fix, and nothing in the background.
/// </summary>
internal sealed class DeviceLocation : ILocationProvider
{
    public async Task<GeoPoint?> CurrentAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            PermissionStatus status = await Permissions.RequestAsync<Permissions.LocationWhenInUse>();
            if (status != PermissionStatus.Granted)
            {
                return null;
            }

            Location? here = await Geolocation.Default.GetLocationAsync(
                new GeolocationRequest(GeolocationAccuracy.Low, TimeSpan.FromSeconds(10)), cancellationToken);
            return here is null ? null : new GeoPoint(here.Latitude, here.Longitude);
        }
        catch (Exception ex) when (ex is FeatureNotSupportedException or FeatureNotEnabledException or PermissionException or TaskCanceledException)
        {
            return null;
        }
    }
}

/// <summary>
/// A field collector's position (D139), asked for only when they save a record or sort places by
/// distance: the when-in-use permission, the best fix the phone gives in fifteen seconds, and
/// nothing in the background.
/// </summary>
internal sealed class DeviceFieldLocation : IFieldLocation
{
    public async Task<GeoFix?> FixAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            PermissionStatus status = await Permissions.RequestAsync<Permissions.LocationWhenInUse>();
            if (status != PermissionStatus.Granted)
            {
                return null;
            }

            Location? here = await Geolocation.Default.GetLocationAsync(
                new GeolocationRequest(GeolocationAccuracy.Best, TimeSpan.FromSeconds(15)), cancellationToken);
            return here is null ? null : new GeoFix(here.Latitude, here.Longitude, here.Accuracy);
        }
        catch (Exception ex) when (ex is FeatureNotSupportedException or FeatureNotEnabledException or PermissionException or TaskCanceledException)
        {
            return null;
        }
    }
}

/// <summary>
/// The camera, for a field photo (D139): no larger than 2048 pixels on its long side, compressed on
/// the phone so it sends over a weak signal, and without its metadata, so no position or device
/// details ride along in it. The server scans it and makes it again from its pixels (D123).
/// </summary>
internal sealed class DevicePhotoCapture : IPhotoCapture
{
    /// <summary>The server's limit on a field photo.</summary>
    private const int MaxBytes = 5 * 1024 * 1024;

    public bool IsSupported => MediaPicker.Default.IsCaptureSupported;

    public async Task<byte[]?> TakeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (await Permissions.RequestAsync<Permissions.Camera>() != PermissionStatus.Granted)
            {
                return null;
            }

            FileResult? photo = await MediaPicker.Default.CapturePhotoAsync(new MediaPickerOptions
            {
                MaximumWidth = 2048,
                MaximumHeight = 2048,
                CompressionQuality = 80,
                RotateImage = true,
                PreserveMetaData = false,
            });
            if (photo is null)
            {
                return null;
            }

            await using Stream stream = await photo.OpenReadAsync();
            using MemoryStream bytes = new();
            await stream.CopyToAsync(bytes, cancellationToken);
            TryDelete(photo.FullPath);
            return bytes.Length is > 0 and <= MaxBytes ? bytes.ToArray() : null;
        }
        catch (Exception ex) when (ex is FeatureNotSupportedException or PermissionException or TaskCanceledException or IOException)
        {
            return null;
        }
    }

    /// <summary>The camera's own copy, in the app's cache: the sealed copy is the one kept.</summary>
    private static void TryDelete(string? path)
    {
        try
        {
            if (path is { Length: > 0 } && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal sealed class DeviceShare : IShareService
{
    public Task ShareAsync(string title, Uri link) =>
        Share.Default.RequestAsync(new ShareTextRequest { Title = title, Uri = link.AbsoluteUri });
}

/// <summary>
/// A file through the share sheet. It is written to its own folder in the app's cache, which is
/// emptied first, so the device keeps at most the last export; the receiving app reads it after
/// the sheet closes, so it can't be deleted then. Signing out empties the folder.
/// </summary>
internal sealed class DeviceFileShare : IFileShare
{
    private static string Folder => Path.Combine(FileSystem.CacheDirectory, "exports");

    public async Task ShareAsync(string title, DownloadedFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        await ForgetAsync().ConfigureAwait(false);
        Directory.CreateDirectory(Folder);
        string path = Path.Combine(Folder, Path.GetFileName(file.FileName));
        await File.WriteAllBytesAsync(path, file.Bytes).ConfigureAwait(false);
        await Share.Default.RequestAsync(new ShareFileRequest { Title = title, File = new ShareFile(path, file.ContentType) }).ConfigureAwait(false);
    }

    public Task ForgetAsync()
    {
        try
        {
            if (Directory.Exists(Folder))
            {
                Directory.Delete(Folder, recursive: true);
            }
        }
        catch (IOException)
        {
            // Another app still has it open: the next export or sign-out tries again.
        }
        catch (UnauthorizedAccessException)
        {
        }

        return Task.CompletedTask;
    }
}

/// <summary>Opens a link with the system: the browser, or the app that handles it (a calendar file).</summary>
internal sealed class DeviceLauncher : IExternalLauncher
{
    public Task OpenAsync(Uri link) => Launcher.Default.OpenAsync(link);
}
