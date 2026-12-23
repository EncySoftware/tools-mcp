using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace ToolsMcp;

/// <summary>The tool in an ENCY tool file (.sc12tool), read for the window: the person sees what the file holds, not what was said about it.</summary>
internal sealed record ToolFile(string Name, string Type, double Diameter, double? Length, double? ShankDiameter, int? Teeth, string? Holder, string Hash,
    bool Inches = false)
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
        // ToolUnits 1: the sizes are in inches
        return new(name, type, diameter, Size("Length"), Size("ShankDiameter"), (int?)Size("TeethCount"), Text("HolderName"),
            Convert.ToHexString(SHA256.HashData(bytes)), tool.Element("ToolUnits")?.Value.Trim() == "1");
    }
}

internal static class ImportedFiles
{
    // A maker's whole assortment runs to tens of megabytes; past this it is not a tool list.
    private const long ListLimit = 256L << 20;
    // the data of one product are a few kilobytes
    private const long ProductLimit = 4L << 20;

    internal static XmlReaderSettings Xml() => new() { DtdProcessing = DtdProcessing.Ignore, MaxCharactersInDocument = ListLimit };

    /// <summary>The part numbers in a GTC package, or null when it does not list them. The package can be a zip inside the zip.</summary>
    /// <param name="named">Each number after the name its product's data give it, as a shelf shows the part.</param>
    internal static IReadOnlyList<string>? Products(string path, bool named = false)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            if (Products(zip, named) is { } products) return products;
            var inner = zip.Entries.Where(e => e.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (inner.Length != 1 || inner[0].Length > ListLimit) return null;
            using var stream = inner[0].Open();
            using var package = new ZipArchive(stream, ZipArchiveMode.Read);
            return Products(package, named);
        }
        catch (Exception e) when (e is InvalidDataException or XmlException) { return null; }
    }

    private static List<string>? Products(ZipArchive zip, bool named)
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
            string id = Text("product_id") ?? Text("p21_file_name") ?? "?";
            products.Add(named && PartName(zip, list, Text("p21_file_name")) is { Length: > 0 } name && name != id ? $"{name} · {id}" : id);
        }
        return products;
    }

    // ITEM (#description, 'number', #name) of the product's data, a STEP file beside the list of the package
    private static string? PartName(ZipArchive zip, ZipArchiveEntry list, string? file)
    {
        var entry = file == null ? null : zip.GetEntry(list.FullName[..^list.Name.Length] + "product_data_files/" + file);
        if (entry == null || entry.Length > ProductLimit) return null;
        using var reader = new StreamReader(entry.Open());
        var data = reader.ReadToEnd();
        if (Regex.Match(data, @"= ITEM \(#\d+, '(?:[^']|'')*', #(\d+)\)") is not { Success: true } item
            || Regex.Match(data, $@"#{item.Groups[1].Value} = MULTI_LANGUAGE_STRING \(\(\), #(\d+)\)") is not { Success: true } text
            || Regex.Match(data, $@"#{text.Groups[1].Value} = STRING_WITH_LANGUAGE \('((?:[^']|'')*)', #\d+\)") is not { Success: true } name)
            return null;
        // ISO 10303-21 writes an apostrophe twice and a character beyond ASCII by its four hex digits
        return Regex.Replace(name.Groups[1].Value.Replace("''", "'"), @"\\X2\\((?:[0-9A-F]{4})+)\\X0\\|\\\\", m => !m.Groups[1].Success ? "\\"
            : string.Concat(m.Groups[1].Value.Chunk(4).Select(c => (char)Convert.ToUInt16(new string(c), 16))));
    }
}
