using System.Diagnostics;

namespace SubtitleAdder.Core;

/// <summary>A media file below a folder, with its path from that folder (<c>Series\Season 1\Ep1.mp4</c>).</summary>
internal sealed record SubtreeMediaFile(IndexedMediaFile File, string RelativePath);

/// <summary>
/// Lists the media files in all folders below one folder, for the explorer's search: breadth-first (the nearest
/// folders come first), with bounded depth, folder and file counts, delivering what was found so far at a steady pace.
/// A folder reached a second time through a link or junction is not listed again, so links cannot form a loop.
/// It only reads through the listing function it is given and keeps nothing.
/// </summary>
internal sealed class MediaSubtreeWalker(
    Func<string, CancellationToken, Task<DirectorySnapshot>> list,
    Func<string, string?>? linkTarget = null,
    TimeSpan? batchInterval = null)
{
    /// <summary>How many folder levels below the root are listed.</summary>
    public const int MaxDepth = 16;

    /// <summary>Folders listed at most, the root included.</summary>
    public const int MaxFolders = 5000;

    /// <summary>Media files kept at most.</summary>
    public const int MaxFiles = 20_000;

    private readonly Func<string, string?> _linkTarget = linkTarget ?? ReadLinkTarget;
    private readonly TimeSpan _batchInterval = batchInterval ?? TimeSpan.FromMilliseconds(150);

    /// <summary>
    /// Walks the folders below <paramref name="root"/> and awaits <paramref name="deliver"/> with each new batch. The
    /// root's own files are not delivered (they are the current listing). Throws when cancelled.
    /// </summary>
    public async Task WalkAsync(string root, Func<IReadOnlyList<SubtreeMediaFile>, Task> deliver, CancellationToken cancellationToken)
    {
        // RealPath is where the folder really is, so the same folder is recognized behind a link.
        var queue = new Queue<(string Path, string RealPath, string Relative, int Depth)>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        queue.Enqueue((root, ResolveRealPath(root), "", 0));

        var folders = 0;
        var found = 0;
        var batch = new List<SubtreeMediaFile>();
        var sinceDelivery = Stopwatch.StartNew();
        while (folders < MaxFolders && found < MaxFiles && queue.TryDequeue(out var folder))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(folder.RealPath)) continue;
            folders++;

            var snapshot = await list(folder.Path, cancellationToken).ConfigureAwait(false);
            if (folder.Depth > 0)
            {
                foreach (var file in snapshot.MediaFiles.Take(MaxFiles - found))
                {
                    found++;
                    batch.Add(new SubtreeMediaFile(file, Path.Combine(folder.Relative, file.FileName)));
                }
            }
            if (folder.Depth < MaxDepth)
            {
                foreach (var sub in snapshot.Subdirectories)
                {
                    // More than this can never be listed.
                    if (folders + queue.Count >= MaxFolders) break;
                    var name = Path.GetFileName(sub);
                    var real = _linkTarget(sub) is { } target ? ResolveRealPath(target) : Path.Combine(folder.RealPath, name);
                    queue.Enqueue((sub, real, Path.Combine(folder.Relative, name), folder.Depth + 1));
                }
            }

            if (batch.Count > 0 && sinceDelivery.Elapsed >= _batchInterval)
            {
                await deliver(batch).ConfigureAwait(false);
                batch = [];
                sinceDelivery.Restart();
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (batch.Count > 0) await deliver(batch).ConfigureAwait(false);
    }

    /// <summary>The path with every link in it replaced by its target (links to links are bounded, so this always ends).</summary>
    private string ResolveRealPath(string path)
    {
        for (var hop = 0; hop < 16; hop++)
        {
            var resolved = ResolveFirstLink(path);
            if (resolved is null) break;
            path = resolved;
        }
        return Path.TrimEndingDirectorySeparator(path);
    }

    private string? ResolveFirstLink(string path)
    {
        var root = Path.GetPathRoot(path) ?? "";
        var parts = path[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var prefix = root;
        for (var i = 0; i < parts.Length; i++)
        {
            prefix = Path.Combine(prefix, parts[i]);
            if (_linkTarget(prefix) is { } target) return Path.Combine([target, .. parts[(i + 1)..]]);
        }
        return null;
    }

    /// <summary>
    /// The target of a symbolic link or junction, or null. Other reparse points (cloud files such as OneDrive folders)
    /// are ordinary folders here.
    /// </summary>
    private static string? ReadLinkTarget(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0) return null;
            return Directory.ResolveLinkTarget(path, returnFinalTarget: false)?.FullName;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
