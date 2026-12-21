using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Ocean.App.Services;

/// <summary>
/// Pictures made on this PC to send in a message: screenshots and pasted pictures. Saved as PNG files in
/// <c>Pictures\Ocean</c> and kept there: the other PC downloads a message's file from this PC while the message is
/// kept, so they can't live in a temporary folder.
/// </summary>
public static class ChatImages
{
    public static string Folder
    {
        get
        {
            var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            var dir = Path.Combine(string.IsNullOrEmpty(pictures) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ocean") : pictures, "Ocean");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>A picture saved as "<paramref name="what"/> 2026-12-21 081234.png" (a number added if that's taken); its path.</summary>
    public static string SavePng(BitmapSource image, string what) => Save(what, fs =>
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        encoder.Save(fs);
    });

    private static string Save(string what, Action<Stream> write)
    {
        var stamp = DateTime.Now.ToString("yyyy-MM-dd HHmmss");
        var dir = Folder;
        var path = Path.Combine(dir, $"{what} {stamp}.png");
        for (var i = 2; File.Exists(path); i++) path = Path.Combine(dir, $"{what} {stamp} ({i}).png");
        using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) write(fs);
        return path;
    }

    /// <summary>
    /// What's on the clipboard can go with a message as a file: a copied file (one), or a copied picture without words
    /// (with words too, as from a document, a paste is the words).
    /// </summary>
    public static bool CanPaste()
    {
        try { return CopiedFile() is not null || (Clipboard.ContainsImage() && !Clipboard.ContainsText()); }
        catch { return false; } // (another program holds the clipboard right now)
    }

    /// <summary>The file to send for what's on the clipboard: a copied file as it is, a copied picture saved as a PNG; null if neither.</summary>
    public static string? Paste()
    {
        if (CopiedFile() is { } file) return file;
        if (!Clipboard.ContainsImage()) return null;
        // the PNG a program put there (a screenshot tool, a browser) keeps transparency and exact colours
        if (Clipboard.GetData("PNG") is MemoryStream png && png.Length > 0)
        {
            var bytes = png.ToArray();
            return Save("Pasted image", fs => fs.Write(bytes));
        }
        if (Clipboard.GetImage() is not { } image) return null;
        // (the clipboard's own bitmap has no real transparency: its alpha would make it see-through)
        BitmapSource opaque = image.Format == PixelFormats.Bgra32 || image.Format == PixelFormats.Pbgra32 ? new FormatConvertedBitmap(image, PixelFormats.Bgr32, null, 0) : image;
        return SavePng(opaque, "Pasted image");
    }

    private static string? CopiedFile()
    {
        if (!Clipboard.ContainsFileDropList()) return null;
        var files = Clipboard.GetFileDropList();
        return files.Count == 1 && files[0] is { } f && File.Exists(f) ? f : null;
    }
}
