namespace ToolsMcp;

/// <summary>A file that stopped coming halfway. The person's disk has no part in it, and nothing of the file is kept.</summary>
public sealed class BrokenDownloadException(string reason)
    : Exception($"the download from tools.encycam.com broke off: {reason}. Nothing was saved - try again");

/// <summary>A file's body as the site sends it, read so that a connection that fails is told from a disk that does.</summary>
internal static class FileBody
{
    /** How long a body may stand still: as long as the site has to begin an answer (ToolsApi.Send). */
    public static readonly TimeSpan Patience = TimeSpan.FromMinutes(1);

    /** The next bytes of the body, 0 at its end. whole: cancelled when all of it has taken too long, where that is limited. */
    public static async ValueTask<int> Read(Stream body, Memory<byte> buffer, TimeSpan patience,
        CancellationToken caller = default, CancellationToken whole = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(caller, whole);
        limit.CancelAfter(patience);
        try { return await body.ReadAsync(buffer, limit.Token); }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            throw new BrokenDownloadException(whole.IsCancellationRequested
                ? "it took too long"
                : $"no data came for {patience.TotalSeconds:0} seconds");
        }
        catch (IOException e) { throw new BrokenDownloadException(e.Message.TrimEnd('.')); }
    }
}
