using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace ToolsMcp;

/// <summary>The window in which the person confirms changes: its title, what is asked, and the two buttons.</summary>
internal sealed record ApprovalText(string Title, string Body, string Apply, string Cancel);

/// <summary>
/// Where the speeds and feeds of a request come from, by the site's own answer. Entered is what the agent said about the
/// pass and the site compared; Unchecked names what nobody compared. The person sees both, whatever the agent has accepted.
/// </summary>
internal sealed record CuttingSource(string? Maker, string? Article, int Condition, string? Material, string? Operation,
    string? Table, string Boundary, string? Correction, CuttingPass? Entered, string[] Unchecked)
{
    /// <summary>A plain article condition: the site compared it with nothing.</summary>
    internal static CuttingSource Of(ArticleCondition row, int condition, string boundary) =>
        new(null, null, condition, row.Material, row.Operation, row.Label, boundary, null, null, ["material", "operation", "apMm", "aeMm", "coolant", "limits"]);

    /// <summary>A reviewed condition. The site is silent about a field that nobody gave it.</summary>
    internal static CuttingSource Of(JsonObject review, JsonNode row, CuttingPass entered, int condition, string boundary, JsonNode? correction)
    {
        var states = (row["checks"]?.AsArray() ?? []).OfType<JsonObject>().ToLookup(c => (string?)c["field"], c => (string?)c["status"]);
        bool Open(string field) => !states.Contains(field) || states[field].Contains("unknown");
        var open = new[] { "material", "operation", "apMm", "aeMm", "coolant" }.Where(Open)
            .Concat(new[] { "speed", "feed" }.Where(f => states[f].Contains("unknown"))).ToList();
        if (Open("rpm") || Open("feedMmMin")) open.Add("limits");
        return new((string?)review["maker"], (string?)review["article"], condition, (string?)row["material"], (string?)row["operation"],
            (string?)row["kind"] == "series" ? (string?)row["source"] : null, boundary,
            correction == null ? null : $"{(string?)correction["source"]}, {(string?)correction["verifiedOn"]}", entered, open.ToArray());
    }
}

/// <summary>What the window says, in Russian where Windows speaks Russian to the person and in English everywhere else.</summary>
internal sealed class ApprovalWords(bool russian)
{
    private const int Shown = 1000; // of a package's tools: a maker's whole assortment has tens of thousands
    private static readonly NumberFormatInfo Comma = new() { NumberDecimalSeparator = "," };

    internal static ApprovalWords OfThisWindows => new(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru");

    private string Say(string english, string inRussian) => russian ? inRussian : english;

    private string Number(double value) => value.ToString("0.####", russian ? Comma : NumberFormatInfo.InvariantInfo);

    /// <summary>A name from ENCY, the site or a file on one line: it cannot add lines of its own to the window.</summary>
    private static string Name(string? text)
    {
        string line = new((text ?? "").Select(c => char.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ? ' ' : c).ToArray());
        line = line.Trim();
        return line.Length <= 200 ? line : line[..200] + "…";
    }

    private static string Join(params string?[] parts) => string.Join(" · ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));

    internal ApprovalText Window(string projectPath, IReadOnlyList<PlannedWrite> rows, string? effects = null)
    {
        string project = string.IsNullOrWhiteSpace(projectPath) ? Say("not saved yet", "ещё не сохранён") : Name(projectPath);
        string minutes = LiveBatchWorker.OperatorLimit.TotalMinutes.ToString("0", CultureInfo.InvariantCulture);
        var body = new StringBuilder()
            .AppendLine(Say("An AI agent asks to change the project open in ENCY.", "ИИ-агент просит изменить проект, открытый в ENCY."))
            .AppendLine().AppendLine(Say("Project: ", "Проект: ") + project).AppendLine();
        foreach (var row in rows) body.AppendLine(row.Text).AppendLine();
        if (effects != null) body.AppendLine(effects).AppendLine();
        body.AppendLine(Say("If something fails, the changes already made stay in the open project. The project is not saved to disk.",
                "При ошибке уже сделанные изменения останутся в открытом проекте. На диск проект не сохраняется."))
            .Append(Say($"Without an answer this window closes in {minutes} minutes and nothing is changed.",
                $"Без ответа окно закроется через {minutes} минут, и ничего не изменится."));
        return new(Say("ENCY · Confirm changes", "ENCY · Подтверждение изменений") + $" ({rows.Count})", body.ToString().ReplaceLineEndings(),
            Say("Apply", "Применить"), Say("Cancel", "Отмена"));
    }

    private string Operation(string name, string id) => $"{Name(name)} ({id})";
    private string Now(string value) => Say("Now: ", "Сейчас: ") + value;
    private string New(string value) => Say("New: ", "Станет: ") + value;

    internal string Tool(ToolBinding? tool)
    {
        if (tool == null) return "—";
        if (tool.Caption.Length == 0) return "ID " + tool.Id;
        // the project's own tool list has no magazine: its tools have a number only
        string place = tool.Source == "machineMagazine" ? $"{Name(tool.Magazine)} T#{tool.Position}" : $"T#{tool.Position}";
        return Join(Name(tool.Caption), tool.DiameterMm is { } d ? $"Ø{Number(d)} {Say("mm", "мм")}" : null,
            tool.ReachMm is { } reach ? Say($"working length {Number(reach)} mm", $"рабочая длина {Number(reach)} мм") : null, place, "ID " + tool.Id);
    }

    internal string ToolChange(string operation, string id, ToolBinding? before, ToolBinding? after) =>
        string.Join('\n', Operation(operation, id), Now(Tool(before)), New(Tool(after)));

    internal string? SideEffects(IEnumerable<string?> sources) =>
        russian ? ProjectToolChangePlan.SideEffectsRu(sources) : ProjectToolChangePlan.SideEffects(sources);

    internal string ToolFromFile(string operation, string id, ToolBinding? before, ToolFile file)
    {
        string mm = Say("mm", "мм");
        string size = Join(Name(file.Name), $"Ø{Number(file.Diameter)} {mm}",
            file.Length is { } length ? Say($"length {Number(length)} mm", $"длина {Number(length)} мм") : null,
            file.ShankDiameter is { } shank ? Say($"shank Ø{Number(shank)} mm", $"хвостовик Ø{Number(shank)} мм") : null,
            file.Teeth is { } teeth ? Say($"teeth: {teeth}", $"зубьев: {teeth}") : null);
        return string.Join('\n', new[] {
            Operation(operation, id), Now(Tool(before)), New(size),
            string.IsNullOrWhiteSpace(file.Holder) ? null : Say("Holder: ", "Держатель: ") + Name(file.Holder),
            Say("T number: ", "Номер T: ") + (file.Number > 0
                ? Say($"{file.Number} in the file, ENCY gives another one if it is taken", $"в файле {file.Number}, если он занят, ENCY даст другой")
                : Say("ENCY gives it when it adds the tool", "ENCY даст сам, когда добавит инструмент")),
            Say("From: tools.encycam.com. The tool is added to the project's tool list.",
                "Откуда: tools.encycam.com. Инструмент будет добавлен в список инструментов проекта.")
        }.OfType<string>());
    }

    internal string Cutting(string operation, string id, ToolBinding? tool, CuttingSetting? speed, CuttingSetting? feed,
        IReadOnlyList<CuttingSetting> wanted, bool inches, CuttingSource? source)
    {
        string Values(IEnumerable<CuttingSetting?> pair) => Join(pair.Select(s => s == null ? null : Value(s, inches)).ToArray()) is { Length: > 0 } text ? text : "—";
        var lines = new List<string> { Operation(operation, id), Say("Tool in the operation: ", "Инструмент операции: ") + Tool(tool),
            Now(Values([speed, feed])), New(Values(wanted)) };
        if (source == null) lines.Add(Say("From: not known", "Откуда: неизвестно"));
        else {
            string end = source.Correction != null ? Say("your own tested values: ", "ваши проверенные значения: ") + Name(source.Correction)
                : source.Boundary == "maximum" ? Say("the maker's maximum", "максимум производителя") : Say("the maker's minimum", "минимум производителя");
            lines.Add(Say("From: ", "Откуда: ") + Join(Name($"{source.Maker} {source.Article}") is { Length: > 0 } article ? article : "tools.encycam.com",
                Say($"condition {source.Condition}", $"условие {source.Condition}"), Name(source.Material), Name(source.Operation), Name(source.Table), end));
            if (source.Entered is { } pass && Entered(pass) is { Length: > 0 } entered)
                lines.Add(Say("Compared with what the agent entered: ", "Сверено с тем, что ввёл агент: ") + entered);
            if (source.Unchecked.Length > 0)
                lines.Add(Say("Not checked for this operation: ", "Не проверено для этой операции: ") + string.Join(", ", source.Unchecked.Select(Check)));
        }
        return string.Join('\n', lines);
    }

    private string Value(CuttingSetting setting, bool inches)
    {
        string unit = Say(setting.Unit, setting.Unit switch {
            "rpm" => "об/мин", "m/min" => "м/мин", "mm/min" => "мм/мин", "mm/rev" => "мм/об", "mm/tooth" => "мм/зуб", _ => setting.Unit });
        string text = $"{Number(setting.Value)} {unit}";
        if (!inches || setting.Unit == "rpm") return text;
        // the way ENCY shows it in an inch project
        string imperial = setting.Unit == "m/min" ? Say("ft/min", "фут/мин") : setting.Unit.Replace("mm/", "in/");
        return $"{text} ({Number(setting.OperationValue(true))} {imperial})";
    }

    private string Entered(CuttingPass pass)
    {
        string? Size(string field, double? value) => value is { } v ? $"{Check(field)} {Number(v)} {Say("mm", "мм")}" : null;
        return Join(Name(pass.Material), Name(pass.Operation), Size("apMm", pass.ApMm), Size("aeMm", pass.AeMm), Name(pass.Coolant),
            pass.MachineMaxRpm is { } rpm ? Say($"machine up to {Number(rpm)} rpm", $"станок до {Number(rpm)} об/мин") : null,
            pass.MachineMaxFeedMmMin is { } feed ? Say($"machine up to {Number(feed)} mm/min", $"станок до {Number(feed)} мм/мин") : null);
    }

    private string Check(string field) => field switch {
        "material" => Say("material", "материал"),
        "operation" => Say("kind of machining", "вид обработки"),
        "coolant" => Say("coolant", "СОЖ"),
        "apMm" => Say("depth of cut", "глубина резания"),
        "aeMm" => Say("width of cut", "ширина резания"),
        "speed" => Say("cutting speed", "скорость резания"),
        "feed" => Say("feed", "подача"),
        "limits" => Say("limits of the machine and the holder", "пределы станка и оснастки"),
        _ => Name(field)
    };

    internal string Package(string path, string magazine, IReadOnlyList<string>? tools)
    {
        var lines = new List<string> {
            Say("Package: ", "Пакет: ") + Name(path),
            Say("Magazine: ", "Магазин: ") + (string.IsNullOrWhiteSpace(magazine) ? Say("ENCY chooses", "выберет ENCY") : Name(magazine)),
            tools == null ? Say("What is inside could not be read.", "Содержимое прочитать не удалось.")
                : Say("Inside: ", "Внутри: ") + tools.Count
        };
        lines.AddRange((tools ?? []).Take(Shown).Select(t => "  " + Name(t)));
        if (tools?.Count > Shown) lines.Add(Say($"  and {tools.Count - Shown} more", $"  и ещё {tools.Count - Shown}"));
        lines.Add(Say("ENCY installs the tools that fit, gives them their T numbers and makes a tool library next to the package.",
            "ENCY установит подходящие инструменты, сам даст им номера T и создаст библиотеку инструментов рядом с пакетом."));
        return string.Join('\n', lines);
    }
}
