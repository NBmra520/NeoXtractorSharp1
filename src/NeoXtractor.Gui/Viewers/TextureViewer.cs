using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Images;

namespace NeoXtractor.Gui.Viewers;

/// <summary>Texture preview (gui/widgets/viewers/texture_viewer.py).</summary>
public sealed class TextureViewer : ViewerBase
{
    private readonly TextBlock _message = new()
    {
        Text = "No image loaded",
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private readonly Image _image = new()
    {
        Stretch = Stretch.Uniform,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private readonly TextBlock _size = new();
    private readonly TextBlock _renderedSize = new();
    private readonly CheckBox _flip = new() { Content = "Flip Vertically" };
    private readonly CheckBox _channelR = new() { Content = "R", IsChecked = true };
    private readonly CheckBox _channelG = new() { Content = "G", IsChecked = true };
    private readonly CheckBox _channelB = new() { Content = "B", IsChecked = true };
    private readonly CheckBox _channelA = new() { Content = "A", IsChecked = true };
    private readonly Button _exportPng = new() { Content = "Export PNG...", IsEnabled = false };
    private byte[]? _previewPng;
    private string _pngName = "image.png";
    private ImageData? _texture;
    private Bitmap? _bitmap;
    private int _loadGeneration;

    public TextureViewer()
    {
        _image.IsVisible = false;
        _size.IsVisible = false;
        _renderedSize.IsVisible = false;

        _exportPng.Click += async (_, _) => await ExportPngAsync();
        ToolTip.SetTip(_exportPng, "Save at full resolution with the current channels and vertical flip.");
        _flip.IsCheckedChanged += (_, _) => ApplyModifiers();
        foreach (var channel in new[] { _channelR, _channelG, _channelB, _channelA })
        {
            channel.IsCheckedChanged += (_, _) => ApplyModifiers();
        }

        var sizes = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Spacing = 10,
        };
        sizes.Children.Add(_size);
        sizes.Children.Add(_renderedSize);

        var channels = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
        };
        channels.Children.Add(_channelR);
        channels.Children.Add(_channelG);
        channels.Children.Add(_channelB);
        channels.Children.Add(_channelA);

        var layout = new Grid { RowDefinitions = new RowDefinitions("*,Auto,Auto,Auto") };
        var viewport = new Grid();
        viewport.Children.Add(_message);
        viewport.Children.Add(_image);
        layout.Children.Add(viewport);
        Grid.SetRow(sizes, 1);
        layout.Children.Add(sizes);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        actions.Children.Add(_flip);
        actions.Children.Add(_exportPng);
        Grid.SetRow(actions, 2);
        layout.Children.Add(actions);
        Grid.SetRow(channels, 3);
        layout.Children.Add(channels);
        Content = layout;
    }

    internal Button DetachPngButton()
    {
        if (_exportPng.Parent is Panel panel)
        {
            panel.Children.Remove(_exportPng);
        }
        return _exportPng;
    }

    public override string ViewerName => "Texture Viewer";

    public override IReadOnlySet<string> AcceptedExtensions { get; } = new HashSet<string>
    {
        "png", "jpg", "jpeg", "bmp", "gif", "tga", "tiff", "webp",
        "dds", "pvr", "ktx", "ktx_low", "astc", "cbk",
    };

    public override void SetFile(ArchiveEntry entry)
    {
        var extension = BeginLoad(entry);
        _message.Text = "Loading image...";
        _message.IsVisible = true;
        try
        {
            _texture = ConvertEntry(entry.Data, extension);
        }
        catch (Exception exception)
        {
            ShowLoadError(exception);
            return;
        }

        ShowLoaded();
        ApplyModifiers();
    }

    public override async Task SetFileAsync(ArchiveEntry entry)
    {
        var extension = BeginLoad(entry);
        var generation = _loadGeneration;
        _message.Text = "Loading image...";
        _message.IsVisible = true;
        ImageData texture;
        try
        {
            texture = await Task.Run(() => ConvertEntry(entry.Data, extension));
        }
        catch (Exception exception)
        {
            if (generation == _loadGeneration)
            {
                ShowLoadError(exception);
            }
            return;
        }

        if (generation != _loadGeneration)
        {
            return;
        }
        _texture = texture;
        ShowLoaded();
        await ApplyModifiersAsync();
    }

    private string BeginLoad(ArchiveEntry entry)
    {
        UnloadFile();
        _pngName = Path.ChangeExtension(entry.Basename, ".png");
        var extension = entry.Extension.ToLowerInvariant();
        if (!AcceptedExtensions.Contains(extension))
        {
            throw new NotSupportedException($"Unsupported image format: {entry.Extension}");
        }
        return extension;
    }

    private void ShowLoadError(Exception exception)
    {
        _message.Text = $"Failed to load image: {exception.Message}";
        _message.IsVisible = true;
        _image.IsVisible = false;
    }

    private void ShowLoaded()
    {
        _message.IsVisible = false;
        _image.IsVisible = true;
        _size.IsVisible = true;
        _renderedSize.IsVisible = false;
        _size.Text = $"Size: {_texture!.Width} x {_texture.Height}";
    }

    public override void UnloadFile()
    {
        _loadGeneration++;
        _texture = null;
        _previewPng = null;
        _exportPng.IsEnabled = false;
        _bitmap?.Dispose();
        _bitmap = null;
        _image.Source = null;
        _image.IsVisible = false;
        _message.Text = "No image loaded";
        _message.IsVisible = true;
        _size.IsVisible = false;
        _renderedSize.IsVisible = false;
    }

    private async Task ExportPngAsync()
    {
        if (_previewPng is not { } png || TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        var generation = _loadGeneration;
        _exportPng.IsEnabled = false;
        try
        {
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export PNG",
                SuggestedFileName = _pngName,
                DefaultExtension = "png",
                FileTypeChoices = [new FilePickerFileType("PNG image") { Patterns = ["*.png"] }],
            });
            if (file is null || generation != _loadGeneration)
            {
                return;
            }

            await using var stream = await file.OpenWriteAsync();
            stream.SetLength(0);
            await stream.WriteAsync(png);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (generation == _loadGeneration)
            {
                _renderedSize.Text = $"PNG export failed: {error.Message}";
                _renderedSize.IsVisible = true;
            }
        }
        finally
        {
            if (generation == _loadGeneration)
            {
                _exportPng.IsEnabled = true;
            }
        }
    }

    internal static ImageData ConvertEntry(byte[] data, string extension)
    {
        var kernel = TextureConverter.Supports(data, extension);
        return kernel ? TextureConverter.Convert(data, extension) : DecodeStandardImage(data);
    }

    /// <summary>
    /// Decodes standard images (PNG/JPEG/GIF/BMP/WebP) with Avalonia's reader
    /// into the same RGBA buffer the kernel decoders produce, so the channel
    /// and flip modifiers keep working. Same pixel path as CocosViewer.DecodePng.
    /// </summary>
    private static ImageData DecodeStandardImage(byte[] data)
    {
        using var stream = new MemoryStream(data, writable: false);
        using var bitmap = new Bitmap(stream);
        var size = bitmap.PixelSize;
        var width = size.Width;
        var height = size.Height;
        if (width <= 0 || height <= 0)
        {
            throw new InvalidDataException("Image has no pixels");
        }

        using var target = new WriteableBitmap(size, new Vector(96, 96),
            PixelFormat.Bgra8888, AlphaFormat.Unpremul);
        using ILockedFramebuffer framebuffer = target.Lock();
        bitmap.CopyPixels(framebuffer);

        var bytesPerRow = width * 4;
        if (framebuffer.RowBytes < bytesPerRow)
        {
            throw new InvalidDataException("Image buffer stride is too small");
        }

        var bgra = new byte[bytesPerRow * height];
        var row = new byte[framebuffer.RowBytes];
        for (var y = 0; y < height; y++)
        {
            Marshal.Copy(IntPtr.Add(framebuffer.Address, y * framebuffer.RowBytes), row, 0, row.Length);
            Buffer.BlockCopy(row, 0, bgra, y * bytesPerRow, bytesPerRow);
        }

        return ImageData.FromBgra(width, height, bgra);
    }

    private void ApplyModifiers()
    {
        if (_texture is null)
        {
            return;
        }
        ShowBitmap(RenderModifiers(_texture, CaptureModifiers()));
    }

    private async Task ApplyModifiersAsync()
    {
        if (_texture is not { } texture)
        {
            return;
        }

        var generation = _loadGeneration;
        var modifiers = CaptureModifiers();
        var png = await Task.Run(() => RenderModifiers(texture, modifiers));
        if (generation == _loadGeneration && modifiers == CaptureModifiers())
        {
            ShowBitmap(png);
        }
    }

    private (bool ShowAlpha, double R, double G, double B, bool Flip) CaptureModifiers() =>
        (_channelA.IsChecked == true,
         _channelR.IsChecked == true ? 1.0 : 0.0,
         _channelG.IsChecked == true ? 1.0 : 0.0,
         _channelB.IsChecked == true ? 1.0 : 0.0,
         _flip.IsChecked == true);

    /// <summary>
    /// Channel filtering and PNG encoding for the current texture. The check
    /// states arrive as plain values so this stays safe to run on a worker.
    /// </summary>
    private static byte[] RenderModifiers(
        ImageData texture, (bool ShowAlpha, double R, double G, double B, bool Flip) modifiers)
    {
        // Same semantics as core image modifiers: unchecking a colour channel
        // zeroes it, while unchecking alpha forces full opacity (the alpha
        // channel is ignored rather than made transparent).
        var rgba = new byte[texture.Rgba.Length];
        var stride = texture.Width * 4;
        for (var y = 0; y < texture.Height; y++)
        {
            var sourceRow = modifiers.Flip ? texture.Height - 1 - y : y;
            Buffer.BlockCopy(texture.Rgba, sourceRow * stride, rgba, y * stride, stride);
        }
        for (var i = 0; i + 3 < rgba.Length; i += 4)
        {
            rgba[i] = (byte)(rgba[i] * modifiers.R);
            rgba[i + 1] = (byte)(rgba[i + 1] * modifiers.G);
            rgba[i + 2] = (byte)(rgba[i + 2] * modifiers.B);
            rgba[i + 3] = modifiers.ShowAlpha ? rgba[i + 3] : (byte)255;
        }

        return new ImageData(texture.Width, texture.Height, rgba).ToPngBytes();
    }

    private void ShowBitmap(byte[] png)
    {
        using var stream = new MemoryStream(png);
        _bitmap?.Dispose();
        _bitmap = new Bitmap(stream);
        _image.Source = _bitmap;
        _previewPng = png;
        _exportPng.IsEnabled = true;
    }
}
