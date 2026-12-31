using System.Runtime.CompilerServices;

namespace SunoExporter;

internal static class WorkspaceFeed
{
    public static async IAsyncEnumerable<IReadOnlyList<SunoApi.Clip>> ReadAsync(
        Func<string?, CancellationToken, Task<(List<SunoApi.Clip> Clips, string? NextCursor)>> fetchPage,
        [EnumeratorCancellation] CancellationToken cancellationToken = default,
        TimeSpan? pageDelay = null)
    {
        var cursorHistory = new HashSet<string>(StringComparer.Ordinal);
        var clipIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var delay = pageDelay ?? TimeSpan.FromMilliseconds(220);
        string? cursor = null;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (cursor != null && delay > TimeSpan.Zero)
                await Task.Delay(delay, cancellationToken);
            var (clips, next) = await fetchPage(cursor, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var unique = clips.Where(clip => clipIds.Add(clip.Id)).ToList();
            if (unique.Count > 0) yield return unique;
            if (next != null && !cursorHistory.Add(next))
                throw new SunoException("Suno a renvoyé un curseur de page déjà lu.");
            cursor = next;
        } while (cursor != null);
    }
}
