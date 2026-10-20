using System.Text;

namespace CoffeeMoon.StoreSync.Infrastructure.Storage;

/// <summary>
/// Write-then-replace file helpers.
/// A settings or credential file truncated by a power loss mid-write would leave the application
/// unconfigured, so every write goes to a temporary file first and is then swapped into place.
/// </summary>
public static class AtomicFile
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Writes bytes, replacing any existing file only once the data is fully on disk.</summary>
    public static void WriteAllBytes(string path, byte[] contents)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(contents);

        string directory = Path.GetDirectoryName(path)
            ?? throw new ArgumentException("Path has no directory component.", nameof(path));

        Directory.CreateDirectory(directory);

        string temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(contents, 0, contents.Length);
            stream.Flush(flushToDisk: true);
        }

        if (File.Exists(path))
        {
            // File.Replace keeps the destination's identity and is atomic on NTFS.
            File.Replace(temporary, path, destinationBackupFileName: null);
        }
        else
        {
            File.Move(temporary, path);
        }
    }

    /// <summary>Writes UTF-8 text without a byte-order mark.</summary>
    public static void WriteAllText(string path, string contents) =>
        WriteAllBytes(path, Utf8NoBom.GetBytes(contents ?? string.Empty));
}
