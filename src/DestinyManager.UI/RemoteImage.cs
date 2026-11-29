using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;

namespace DestinyManager.App;

/// <summary>Attached property that loads an Image's source from a URL, with an in-memory cache.</summary>
public class RemoteImage
{
    static readonly HttpClient Http = new();
    static readonly ConcurrentDictionary<string, Task<Bitmap?>> Cache = new();

    public static readonly AttachedProperty<string?> UrlProperty =
        AvaloniaProperty.RegisterAttached<RemoteImage, Image, string?>("Url");

    static RemoteImage()
    {
        UrlProperty.Changed.AddClassHandler<Image>((image, e) => _ = LoadAsync(image, e.NewValue as string));
    }

    public static string? GetUrl(Image image) => image.GetValue(UrlProperty);
    public static void SetUrl(Image image, string? value) => image.SetValue(UrlProperty, value);

    static async Task LoadAsync(Image image, string? url)
    {
        image.Source = null;
        if (string.IsNullOrEmpty(url)) return;

        var bitmap = await Cache.GetOrAdd(url, Fetch);
        if (GetUrl(image) == url) image.Source = bitmap;
    }

    static async Task<Bitmap?> Fetch(string url)
    {
        try
        {
            var bytes = await Http.GetByteArrayAsync(url);
            return new Bitmap(new MemoryStream(bytes));
        }
        catch
        {
            return null;
        }
    }
}
