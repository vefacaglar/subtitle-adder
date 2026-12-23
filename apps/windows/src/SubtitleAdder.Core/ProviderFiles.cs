using System.Globalization;
using System.Text;

namespace SubtitleAdder.Core;

/// <summary>What <see cref="ProviderFiles.Read"/> found.</summary>
internal enum ProviderFileState
{
    Missing,

    /// <summary>It exists but cannot be read now (locked, no access); never to be treated as missing.</summary>
    Unreadable,

    Content,
}

/// <summary>
/// File access of the translation provider stores. Unlike <see cref="AtomicFileStore"/> it tells a missing file from an
/// unreadable one, flushes to disk before the swap and can set a damaged file aside.
/// </summary>
internal static class ProviderFiles
{
    private const int MaxAttempts = 5;
    private const int FileExists = unchecked((int)0x80070050);

    public static ProviderFileState Read(string path, out byte[] content)
    {
        content = [];
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                content = buffer.ToArray();
                return ProviderFileState.Content;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return ProviderFileState.Missing;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == MaxAttempts) return ProviderFileState.Unreadable;
                Thread.Sleep(15 * attempt);
            }
        }
    }

    /// <summary>The text of a file, UTF-8 unless a byte order mark says otherwise.</summary>
    public static string Decode(byte[] content)
    {
        using var reader = new StreamReader(new MemoryStream(content), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Writes a temporary file next to <paramref name="path"/> and moves it into place, so that readers never see half a
    /// file. With <paramref name="overwrite"/> off, an existing file stays and the result is <c>false</c>.
    /// </summary>
    public static bool Write(string path, byte[] content, bool overwrite = true)
    {
        var temp = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(temp, path, overwrite);
                    return true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < MaxAttempts)
                {
                    if (!overwrite && File.Exists(path)) return false;
                    Thread.Sleep(15 * attempt);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// Keeps a copy of <paramref name="path"/> next to it as <c>name.corrupt-yyyyMMdd-HHmmss[-N].ext</c> before it is
    /// overwritten. <c>false</c> when no copy could be made: the file must then stay as it is.
    /// </summary>
    public static bool SetAside(string path)
    {
        var stem = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path));
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        for (var n = 0; n < 1000; n++)
        {
            var suffix = n == 0 ? "" : string.Create(CultureInfo.InvariantCulture, $"-{n}");
            try
            {
                File.Copy(path, $"{stem}.corrupt-{stamp}{suffix}{Path.GetExtension(path)}", overwrite: false);
                return true;
            }
            catch (FileNotFoundException)
            {
                return true; // Gone meanwhile: nothing left to keep.
            }
            catch (IOException ex) when (ex.HResult == FileExists)
            {
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
        return false;
    }
}
