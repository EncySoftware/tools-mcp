using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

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

/// <summary>
/// The speed, the feed and the open coolant tubes of an operation, as far as it has them. The numbers are the operation's own:
/// they are in the project's units, metric or imperial, or null where ENCY does not tell which.
/// </summary>
internal sealed record OperationSpeeds(CuttingSetting? Speed, CuttingSetting? Feed, int[]? Coolant, string? Units)
{
    internal const string HowToSet = "apply_operation_cutting sets a speed and feed from the cutting data of a cutter; the old ones, and the coolant, can be entered in ENCY.";

    internal static bool Same(OperationSpeeds a, OperationSpeeds b) =>
        a.Speed == b.Speed && a.Feed == b.Feed && (a.Coolant ?? []).SequenceEqual(b.Coolant ?? []);

    /// <summary>What the operation had, for the reply: once ENCY has overwritten it, nobody can read it there any more.</summary>
    internal string Were() => $"The operation's speed{(Coolant == null ? " and feed" : ", feed and coolant")} were {new ApprovalWords(false).Speeds(this)}.";

    /// <param name="from">Where the present ones come from.</param>
    internal string Overwritten(OperationSpeeds? now, string? from = null) => Were() + " " + (now == null ? "What they are now could not be read."
        : $"They are now {new ApprovalWords(false).Speeds(now with { Units = Units })}{(from == null ? "." : $", {from}.")}");
}

internal sealed record OperationName(string Id, string Name);

/// <summary>A tool of the project's list: the operations that use it, and a digest of what an import can change in it.</summary>
internal sealed record ToolInList(ToolBinding Tool, string Digest, IReadOnlyList<OperationName> Operations);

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
        return line.Length <= 200 ? line : line[..100] + "…" + line[^99..]; // a path ends with the name that counts
    }

    private static string Join(params string?[] parts) => string.Join(" · ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));

    /// <param name="claimed">The units of the project where only the agent has named them.</param>
    internal ApprovalText Window(string projectPath, IReadOnlyList<PlannedWrite> rows, string? effects = null, string? claimed = null)
    {
        string minutes = LiveBatchWorker.OperatorLimit.TotalMinutes.ToString("0", CultureInfo.InvariantCulture);
        bool library = rows.Count == 1 && rows[0].LibraryChange;
        var body = new StringBuilder()
            .AppendLine(library
                ? Say("An AI agent requests an ENCY library action.", "ИИ-агент запрашивает действие с библиотекой ENCY.")
                : Say("An AI agent asks to change the project open in ENCY.", "ИИ-агент просит изменить проект, открытый в ENCY."))
            .AppendLine().AppendLine(Say("Project: ", "Проект: ") + Name(projectPath));
        if (claimed != null)
            body.AppendLine(Say($"Units: the agent says that the project is in {(claimed == "imperial" ? "inches" : "millimetres")}. ENCY did not confirm it. "
                    + "Check it: the numbers below depend on it.",
                $"Единицы: по словам агента, проект в {(claimed == "imperial" ? "дюймах" : "миллиметрах")}. ENCY это не подтвердил. "
                    + "Проверьте: от этого зависят числа ниже."));
        body.AppendLine();
        foreach (var row in rows) body.AppendLine(row.Text).AppendLine();
        if (effects != null) body.AppendLine(effects).AppendLine();
        body.AppendLine(library ? Say("The open project stays unchanged.", "Открытый проект не изменится.")
            : Say("If something fails, the changes already made stay in the open project. The project is not saved to disk.",
                "При ошибке уже сделанные изменения останутся в открытом проекте. На диск проект не сохраняется."))
            .Append(Say($"Without an answer this window closes in {minutes} minutes and nothing is changed.",
                $"Без ответа окно закроется через {minutes} минут, и ничего не изменится."));
        return new(Say("ENCY · Confirm changes", "ENCY · Подтверждение изменений") + $" ({rows.Count})", body.ToString().ReplaceLineEndings(),
            Say("Apply", "Применить"), Say("Cancel", "Отмена"));
    }

    internal string RegisterKit(string file) => Say(
        $"Register this file as a personal library in ENCY?\n{file}\nKeep the file at this location after registration.",
        $"Подключить файл как личную библиотеку ENCY?\n{file}\nПосле подключения файл должен оставаться по этому пути.");

    internal string CopyKit(string source, string destination, string name, KitEdit edit, KitPlacement before)
    {
        static string Values(double[] v) => "(" + string.Join(", ", v.Select(n => n.ToString("R", CultureInfo.InvariantCulture))) + ")";
        string Matrix(KitMatrix m) => $"X {Values(m.XAxis)}  Y {Values(m.YAxis)}  Z {Values(m.ZAxis)}\n" +
            Say("Translation (mm) ", "Смещение (мм) ") + Values(m.TranslationMm);
        return string.Join('\n', Say("Save a new kit with one connector changed?", "Сохранить новый комплект с изменённым соединением?"),
            Say("Source file ", "Исходный файл ") + source, Say("New file ", "Новый файл ") + destination,
            $"{Name(name)} ({Name(edit.ComponentId)})",
            edit.SocketId == null ? Say("Plug", "Штекер") : Say("Socket ", "Гнездо ") + Name(edit.SocketId),
            edit.Matrix == null ? Say("Origin fractions", "Положение начала в долях") : Say("Placement", "Расположение"),
            Now(edit.Matrix == null ? Values(before.Origin) : Matrix(before.Matrix)),
            New(edit.Matrix == null ? Values(edit.Origin!) : Matrix(edit.Matrix)));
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

    /// <param name="speeds">What the operation has now, where ENCY overwrites it.</param>
    internal string ToolChange(string operation, string id, ToolBinding? before, ToolBinding? after, OperationSpeeds? speeds = null) =>
        string.Join('\n', Operation(operation, id), Now(Tool(before)), New(Tool(after))) + (speeds == null ? "" : "\n" + SpeedsNow(speeds));

    /// <param name="kitMill">Whether a mill of the machine kit goes into a milling operation.</param>
    internal string? SideEffects(IEnumerable<string?> sources, bool kitMill = false)
    {
        string? effects = russian ? ProjectToolChangePlan.SideEffectsRu(sources) : ProjectToolChangePlan.SideEffects(sources);
        if (!kitMill) return effects;
        string look = Say(InstalledToolType.CheckSquare,
            "ENCY называет концевой фрезой и фрезу с распознанным или начерченным профилем: проверьте, что у фрезы из кита станка плоский торец без радиуса.");
        return string.Join('\n', new[] { effects, look }.OfType<string>());
    }

    /// <param name="sameName">The tools of the project's list that have the name of the new one.</param>
    internal string ToolFromFile(string operation, string id, ToolBinding? before, ToolFile file, OperationSpeeds speeds, IReadOnlyList<ToolInList> sameName)
    {
        // the sizes of the file in its own units, which are those of the project
        string unit = file.Inches ? Say("in", "дюйм") : Say("mm", "мм");
        string size = Join(Name(file.Name), $"Ø{Number(file.Diameter)} {unit}",
            // what stands out of the holder, not the length of the article
            file.Length is { } length ? Say($"stands out {Number(length)} {unit}", $"вылет {Number(length)} {unit}") : null,
            file.ShankDiameter is { } shank ? Say($"shank Ø{Number(shank)} {unit}", $"хвостовик Ø{Number(shank)} {unit}") : null,
            file.Teeth is { } teeth ? Say($"teeth: {teeth}", $"зубьев: {teeth}") : null);
        string defaults = Defaults(speeds.Units);
        // ENCY knows a tool again by where it came from and tells nobody. The name is all there is to go by.
        var known = sameName.Count > 0 ? sameName.Select(AlreadyThere) : [
            Say("If the project has this tool from an earlier import under another name, ENCY replaces that one, in every operation that uses it.",
                "Если этот инструмент уже попал в проект раньше под другим именем, ENCY заменит его во всех операциях, где он стоит.") + Kept()];
        return string.Join('\n', new[] {
            Operation(operation, id), Now(Tool(before)), New(size),
            string.IsNullOrWhiteSpace(file.Holder) ? null : Say("Holder: ", "Держатель: ") + Name(file.Holder),
            Say("From: tools.encycam.com", "Откуда: tools.encycam.com"),
            Say("T number: ENCY gives the next one after the largest in the list, on a turret that of the position",
                "Номер T: ENCY даст следующий после наибольшего в списке, на револьвере — номер позиции"),
            SpeedsNow(speeds),
            Say($"After the change: {defaults}. These are ENCY's defaults: the tool's file has no cutting data.",
                $"После замены: {defaults}. Это значения ENCY по умолчанию: в файле инструмента режимов нет.")
        }.OfType<string>().Concat(known));
    }

    private string Kept() => Say(" It then keeps its T number, and this operation gets the speed, feed and coolant that ENCY keeps with it, not the defaults.",
        " Номер T тогда останется прежним, а эта операция получит обороты, подачу и СОЖ, которые ENCY хранит с ним, а не значения по умолчанию.");

    private string AlreadyThere(ToolInList same)
    {
        string there = Say("The project already has a tool of this name: ", "В проекте уже есть инструмент с таким именем: ") + Tool(same.Tool);
        return same.Operations.Count == 0
            ? there + Say(". No operation uses it.\nENCY may replace it by the new one, with its overhang and holder.",
                ". Ни в одной операции он не стоит.\nENCY может заменить его новым, вместе с вылетом и держателем.") + Kept()
            : there + Say(". Operations with it:\n", ". Операции с ним:\n") + string.Join('\n', same.Operations.Select(o => "  " + Operation(o.Name, o.Id)))
                + Say("\nENCY may replace it in these operations by the new one, with its overhang and holder.",
                    "\nENCY может заменить его в этих операциях новым, вместе с вылетом и держателем.") + Kept();
    }

    private string SpeedsNow(OperationSpeeds speeds) => Say("Speed, feed and coolant now: ", "Обороты, подача и СОЖ сейчас: ") + Speeds(speeds);

    internal string Speeds(OperationSpeeds speeds)
    {
        string? Of(CuttingSetting? own) => own == null ? null : speeds.Units == "imperial" ? Value(own.OfInches(), true)
            : speeds.Units == "metric" || own.Unit == "rpm" ? Value(own, false) : Value(own, false) + Say(" or ", " или ") + Inches(own.Unit);
        return Join(Of(speeds.Speed), Of(speeds.Feed), Coolant(speeds.Coolant)) is { Length: > 0 } text ? text : Say("not known", "неизвестно");
    }

    /// <summary>What ENCY gives a new tool. An imported one is no exception: it brings no cutting data along.</summary>
    private string Defaults(string? units) => units == null
        ? Say("200 rpm · 200 mm/min or 5 in/min", "200 об/мин · 200 мм/мин или 5 дюйм/мин") + " · " + Coolant([1])
        : Speeds(new(new("rpm", 200), new("mm/min", units == "imperial" ? 5 : 200), [1], units));

    // ENCY numbers the tubes. What the machine calls them is its own affair, only the first three have a name in every project.
    private string? Coolant(int[]? tubes) => tubes == null ? null : tubes.Length == 0 ? Say("coolant off", "без СОЖ")
        : Say("coolant ", "СОЖ ") + string.Join(", ", tubes.Select(t => t switch { 1 => "1 (Flood)", 2 => "2 (Mist)", 3 => "3 (Tool)", _ => t.ToString(CultureInfo.InvariantCulture) }));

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
            var open = source.Unchecked.Select(Check).ToList();
            if (source.Article is { Length: > 0 } data && !NamedAs(tool, data))
                open.Insert(0, Say($"whether its tool is {Name(data)} (it is not named so)", $"стоит ли в ней {Name(data)} (инструмент называется иначе)"));
            if (open.Count > 0) lines.Add(Say("Not checked for this operation: ", "Не проверено для этой операции: ") + string.Join(", ", open));
        }
        return string.Join('\n', lines);
    }

    /// <summary>
    /// Whether the operation's tool is named as the article is, as ENCY names one from a file or a kit. Nothing else it
    /// keeps tells what a tool is, so of another name only this can be said.
    /// </summary>
    private static bool NamedAs(ToolBinding? tool, string article)
    {
        // the article begins and ends where the caption does, or at a space or a bracket: DR-8 is not DR-8.5, nor X12 an X12-KH
        // a tool file of the site writes square brackets as round ones
        static string Plain(string name) => Regex.Replace(name.Replace('[', '(').Replace(']', ')'), @"\s+", " ").Trim();
        return tool != null && Regex.IsMatch(Plain(tool.Caption), $@"(?<![^\s()]){Regex.Escape(Plain(article))}(?![^\s()])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private string Value(CuttingSetting setting, bool inches)
    {
        string unit = Say(setting.Unit, setting.Unit switch {
            "rpm" => "об/мин", "m/min" => "м/мин", "mm/min" => "мм/мин", "mm/rev" => "мм/об", "mm/tooth" => "мм/зуб", _ => setting.Unit });
        string text = $"{Number(setting.Value)} {unit}";
        if (!inches || setting.Unit == "rpm") return text;
        return $"{text} ({Number(setting.OperationValue(true))} {Inches(setting.Unit)})";
    }

    // the way ENCY shows it in an inch project
    private string Inches(string unit) => unit switch {
        "m/min" => Say("ft/min", "фут/мин"), "mm/min" => Say("in/min", "дюйм/мин"), "mm/rev" => Say("in/rev", "дюйм/об"),
        "mm/tooth" => Say("in/tooth", "дюйм/зуб"), _ => unit };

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
