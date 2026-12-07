using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Dalamud.Game;
using Dalamud.Game.Text.Evaluator;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Plugin.Services;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Lumina.Text.ReadOnly;

namespace GateAnnouncer;

internal sealed record Gate(uint DictionaryRow, uint Key, uint DialogueChoice, uint NameRow)
{
    internal static readonly Gate[] All =
    [
        new(3056, 3, 1, 91),
        new(3055, 2, 5, 71),
        new(3062, 7, 6, 161),
        new(3063, 8, 7, 171),
        new(3065, 9, 8, 181),
    ];
}

internal sealed record DictionaryEntry(uint Group, uint Key, uint Row, string? Text)
{
    // Completion entries with no lookup table encode the row ID as the Fixed macro's second expression.
    internal AutoTranslatePayload Payload() => new(Group, Row);
}

internal sealed record Announcement(Gate Gate, string DetectedName, DateTimeOffset StartsAt, string DisplayTime, ulong Character,
    uint World, DictionaryEntry Label, DictionaryEntry Title)
{
    internal const string Prefix = "Next ";
    internal bool IsResolved => Label.Text != null && Title.Text != null;
    internal int Slot => StartsAt.UtcDateTime.Minute;
    internal string Separator => $" at :{Slot:00} — ";

    internal SeString Build() => new SeStringBuilder()
        .AddText(Prefix)
        .Add(Label.Payload())
        .AddText(Separator)
        .Add(Title.Payload())
        .Build();
}

internal sealed partial class GateDialogue
{
    internal const string Sheet = "custom/002/CmnGscGATENotice_00242";
    internal const ushort GoldSaucer = 144;
    private const string ClockMarker = "GateAnnouncerClock";
    private const uint Group = 25;
    private readonly Dictionary<string, (Gate Gate, uint Venue)> actors = new(StringComparer.Ordinal);
    private readonly List<(Regex Pattern, uint Venue)> times = [];
    private readonly Dictionary<uint, DictionaryEntry> entries = [];
    private readonly Dictionary<uint, string> gateNames = [];

    internal GateDialogue(IDataManager data, ISeStringEvaluator evaluator, ClientLanguage language)
    {
        var dialogues = data.GetExcelSheet<RawRow>(language, Sheet);
        var completion = data.GetExcelSheet<Completion>(language);
        var actor = dialogues.GetRow(0).ReadStringColumn(1);
        var actorTemplates = new[] { actor };
        if (language == ClientLanguage.English)
        {
            const string address = "<if(gnum4,madam,sir)>";
            var actorMacro = actor.ToMacroString();
            if (actorMacro.Contains(address, StringComparison.Ordinal))
            {
                actorTemplates =
                [
                    ReadOnlySeString.FromMacroString(actorMacro.Replace(address, "madam", StringComparison.Ordinal)),
                    ReadOnlySeString.FromMacroString(actorMacro.Replace(address, "sir", StringComparison.Ordinal)),
                ];
            }
        }
        var system = dialogues.GetRow(1).ReadStringColumn(1).ToMacroString();

        // Replace the clock expressions as a unit, preserving the game's surrounding text and venue switch.
        // Evaluating SetTime directly would modify the game's shared macro clock.
        var clockStart = system.IndexOf("<settime(lnum1)>", StringComparison.Ordinal);
        var minuteEnd = system.IndexOf("<sec(t_min)>", StringComparison.Ordinal);
        if (clockStart < 0 || minuteEnd < clockStart)
            throw new InvalidOperationException("The GATE notice sheet has an unrecognized clock expression.");
        var clockEnd = minuteEnd + "<sec(t_min)>".Length;
        if (language == ClientLanguage.English)
        {
            const string meridiem = " <if([t_hour>=12],p.m.,a.m.)>";
            if (!system.AsSpan(clockEnd).StartsWith(meridiem, StringComparison.Ordinal))
                throw new InvalidOperationException("The GATE notice sheet has an unrecognized meridiem expression.");
            clockEnd += meridiem.Length;
        }

        var clockTemplate = system[..clockStart] + ClockMarker + system[clockEnd..];
        var clockPattern = language switch
        {
            ClientLanguage.English => @"(?<hour>1[0-2]|[1-9]):(?<minute>[0-5][0-9]) (?<part>[ap])\.m\.",
            ClientLanguage.French => @"(?<hour>2[0-3]|[01]?[0-9])h(?<minute>[0-5][0-9])",
            ClientLanguage.German => @"(?<hour>2[0-3]|[01]?[0-9]):(?<minute>[0-5][0-9])",
            ClientLanguage.Japanese => @"(?<part>午前|午後)(?<hour>1[01]|[0-9])時(?<minute>[0-5][0-9])",
            _ => throw new NotSupportedException($"GATE Keeper dialogue is unavailable for {language}."),
        };
        for (uint venue = 1; venue <= 4; venue++)
        {
            var parameters = new SeStringParameter[] { new(0u), new(0u), new(venue) };
            var rendered = Normalize(evaluator.EvaluateMacroString(clockTemplate, parameters, language).ExtractText());
            if (!rendered.Contains(ClockMarker, StringComparison.Ordinal))
                throw new InvalidOperationException("The GATE notice clock template could not be evaluated.");
            times.Add((new Regex(@"\A" + Regex.Escape(rendered).Replace(ClockMarker,
                $"(?<clock>{clockPattern})", StringComparison.Ordinal) + @"\z", RegexOptions.CultureInvariant), venue));

            foreach (var gate in Gate.All)
            {
                parameters[1] = new SeStringParameter(gate.DialogueChoice);
                foreach (var template in actorTemplates)
                {
                    var text = Normalize(evaluator.Evaluate(template, parameters, language).ExtractText());
                    if (text.Length > 0)
                        actors.TryAdd(text, (gate, venue));
                }
            }
        }

        entries.Add(3039, Resolve(3039, 1));
        var names = data.GetExcelSheet<GoldSaucerTextData>(language);
        foreach (var gate in Gate.All)
        {
            entries.Add(gate.DictionaryRow, Resolve(gate.DictionaryRow, gate.Key));
            gateNames.Add(gate.Key, names.TryGetRow(gate.NameRow, out var item) ? item.Text.ExtractText() : $"GATE {gate.Key}");
        }

        DictionaryEntry Resolve(uint row, uint key)
        {
            var text = completion.TryGetRow(row, out var item) && item.Group == Group && item.Key == key
                ? item.Text.ExtractText() : null;
            return new(Group, key, row, string.IsNullOrWhiteSpace(text) ? null : text);
        }
    }

    internal int ActorPatternCount => actors.Count;

    internal bool TryActor(string text, out (Gate Gate, uint Venue) result) =>
        actors.TryGetValue(Normalize(text), out result);

    internal (uint Venue, int Hour, int Minute, string Display)? ParseTime(string text)
    {
        var normalized = Normalize(text);
        foreach (var (pattern, venue) in times)
        {
            var match = pattern.Match(normalized);
            if (!match.Success)
                continue;
            var hour = int.Parse(match.Groups["hour"].Value, CultureInfo.InvariantCulture);
            var part = match.Groups["part"].Value;
            if (part.Length > 0)
                hour = hour % 12 + (part is "p" or "午後" ? 12 : 0);
            var minute = int.Parse(match.Groups["minute"].Value, CultureInfo.InvariantCulture);
            return (venue, hour, minute, $"{hour:00}:{minute:00}");
        }
        return null;
    }

    internal static DateTimeOffset? ResolveStart(int hour, int minute, DateTimeOffset observed, TimeZoneInfo zone)
    {
        // Resolve the clock time reported by the NPC, including midnight and ambiguous local DST hours.
        // During the gap before the next GATE the reported start must be less than one cycle ahead.
        var firstMinute = DateTimeOffset.FromUnixTimeSeconds(observed.ToUnixTimeSeconds() / 60 * 60);
        for (var offset = 1; offset <= 20; offset++)
        {
            var candidate = firstMinute.AddMinutes(offset);
            var local = TimeZoneInfo.ConvertTime(candidate, zone);
            if (local.Hour == hour && local.Minute == minute)
                return candidate;
        }
        return null;
    }

    internal Announcement Build(Gate gate, DateTimeOffset start, string display, ulong character, uint world) =>
        new(gate, gateNames[gate.Key], start, display, character, world, entries[3039], entries[gate.DictionaryRow]);

    internal HourlyForecast BuildHourlyForecast(Announcement anchor)
    {
        var start = anchor.StartsAt.ToUnixTimeSeconds();
        var first = Gate.All.First(gate => gate.Key == GatePrediction.Predict(start + GatePrediction.SlotSeconds));
        var second = Gate.All.First(gate => gate.Key == GatePrediction.Predict(start + GatePrediction.SlotSeconds * 2));
        return new(anchor, entries[first.DictionaryRow], entries[second.DictionaryRow]);
    }

    internal static string Normalize(string value) =>
        Whitespace().Replace(value.Normalize(NormalizationForm.FormKC).Replace("\u00AD", ""), " ").Trim();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();
}
