using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;

namespace ToolsMcp;

/// <summary>The tool in an ENCY tool file (.sc12tool), read for the window: the person sees what the file holds, not what was said about it.</summary>
internal sealed record ToolFile(string Name, string Type, double Diameter, double? Length, double? ShankDiameter, int? Teeth,
    int Number, string? Holder, string Hash)
{
    internal static ToolFile Read(string path)
    {
        var bytes = File.ReadAllBytes(path);
        XElement tool;
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(bytes), ImportedFiles.Xml());
            tool = XElement.Load(reader);
        }
        catch (XmlException) { throw new InvalidOperationException("The tool file could not be read."); }
        var sizes = tool.Element("Properties");
        string? Text(string name) => sizes?.Element(name)?.Value.Trim();
        double? Size(string name) => double.TryParse(Text(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            && double.IsFinite(value) && value > 0 ? value : null;
        string type = Text("ToolType") ?? "";
        var diameter = Size("Diameter") ?? throw new InvalidOperationException("The tool file names no diameter.");
        // ENCY captions a tool by its comment. Square brackets make it a formula, which only ENCY can work out.
        string name = tool.Element("Comment")?.Value.Trim() ?? "";
        if (name.Length == 0 || name.Contains('[')) name = type;
        _ = int.TryParse(tool.Element("Number")?.Value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number);
        return new(name, type, diameter, Size("Length"), Size("ShankDiameter"), (int?)Size("TeethCount"), number, Text("HolderName"),
            Convert.ToHexString(SHA256.HashData(bytes)));
    }
}

internal static class ImportedFiles
{
    // A maker's whole assortment runs to tens of megabytes; past this it is not a tool list.
    private const long ListLimit = 256L << 20;

    internal static XmlReaderSettings Xml() => new() { DtdProcessing = DtdProcessing.Ignore, MaxCharactersInDocument = ListLimit };

    /// <summary>The part numbers in a GTC package, or null when it does not list them. The package can be a zip inside the zip.</summary>
    internal static IReadOnlyList<string>? Products(string path)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            if (Products(zip) is { } products) return products;
            var inner = zip.Entries.Where(e => e.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (inner.Length != 1 || inner[0].Length > ListLimit) return null;
            using var stream = inner[0].Open();
            using var package = new ZipArchive(stream, ZipArchiveMode.Read);
            return Products(package);
        }
        catch (Exception e) when (e is InvalidDataException or XmlException) { return null; }
    }

    private static List<string>? Products(ZipArchive zip)
    {
        var list = zip.Entries.FirstOrDefault(e => e.Name.Equals("package_assortment.xml", StringComparison.OrdinalIgnoreCase));
        if (list == null) return null;
        using var stream = list.Open();
        using var reader = XmlReader.Create(stream, Xml());
        var products = new List<string>();
        reader.MoveToContent();
        while (!reader.EOF)
        {
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "item") { reader.Read(); continue; }
            var item = (XElement)XNode.ReadFrom(reader);
            string? Text(string name) => item.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim() is { Length: > 0 } value ? value : null;
            products.Add(Text("product_id") ?? Text("p21_file_name") ?? "?");
        }
        return products;
    }
}
