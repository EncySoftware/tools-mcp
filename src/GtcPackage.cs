using System.IO.Compression;

namespace ToolsMcp;

/// <summary>A streamed selection. Only a complete package can be published or passed to ENCY.</summary>
public sealed class GtcPackage(HttpResponseMessage response, string name, int requested, int leftOut) : IDisposable
{
    public string FileName => name;
    public long? Length => response.Content.Headers.ContentLength;
    public int LeftOut => leftOut;
    /** The first of those left out by name and reason, as the site says it; null where it does not. */
    public string? LeftOutWhy { get; init; }
    /** How long the body may stand still before the package is given up. */
    internal TimeSpan Patience { get; init; } = FileBody.Patience;
    internal CancellationToken Caller { get; init; }
    public string ModelNotice => response.Headers.TryGetValues("X-Without-Model", out var values)
        && int.TryParse(values.FirstOrDefault(), out int count) && count > 0
        ? $" Components without a supplier STEP model: {count}." : "";

    public async Task WriteAsync(string path, long limit)
    {
        if (Length > limit) throw DownloadStore.TooLarge(limit);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        using var transfer = CancellationTokenSource.CreateLinkedTokenSource(Caller, timeout.Token);
        var cancel = transfer.Token;
        cancel.ThrowIfCancellationRequested();
        await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            81920, FileOptions.Asynchronous);
        var source = await response.Content.ReadAsStreamAsync(cancel);
        var buffer = new byte[81920];
        int n;
        while ((n = await FileBody.Read(source, buffer, Patience, Caller, timeout.Token)) > 0)
        {
            if (target.Position > limit - n) throw DownloadStore.TooLarge(limit);
            await target.WriteAsync(buffer.AsMemory(0, n), cancel);
        }
        if (Length is long expected && target.Length != expected)
            throw new InvalidDataException("Incomplete GTC download: response length differs from Content-Length.");
        target.Position = 0;
        using var zip = new ZipArchive(target, ZipArchiveMode.Read);
        int products = zip.Entries.Count(e => e.FullName.StartsWith("product_data_files/", StringComparison.Ordinal)
            && e.FullName.EndsWith(".p21", StringComparison.OrdinalIgnoreCase));
        if (leftOut < 0 || products == 0 || products != requested - leftOut || zip.GetEntry("package_assortment.xml") == null)
            throw new InvalidDataException($"Incomplete GTC package: expected {requested - leftOut} product files, received {products}.");
        cancel.ThrowIfCancellationRequested();
    }

    public void Dispose() => response.Dispose();
}
