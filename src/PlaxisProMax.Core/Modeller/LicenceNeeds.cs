using System.Text.Json.Nodes;
using PlaxisProMax.Settings;

namespace PlaxisProMax.Modeller;

/// <summary>
/// Which Plaxis licence a model needs, said before a run and not after it failed. The levels are Bentley's own: the tags
/// [ADV] and [ULT] in the PLAXIS 2D General Information Manual and the PLAXIS product sheets. Nothing here asks Plaxis;
/// a run is warned about, never blocked.
/// </summary>
public static class LicenceNeeds
{
    public const string Standard = "Standard", Advanced = "Advanced", Ultimate = "Ultimate";

    /// <summary>The levels, lowest first. "" (not set) comes before them in the settings.</summary>
    public static readonly string[] Levels = [Standard, Advanced, Ultimate];

    /// <param name="Level">The lowest licence that has it.</param>
    /// <param name="What">What the model uses, as the middle of a sentence.</param>
    /// <param name="Instead">What to do without it.</param>
    /// <param name="Object">The phase or object to go to.</param>
    public sealed record Need(string Level, string What, string Instead, string? Object = null);

    /// <summary>The user's licence as set in Settings or in the Calculate window; "" when it was never said.</summary>
    public static string Mine => Normal(AgentSettings.Load().PlaxisLicence);

    public static string Normal(string? level) => Levels.FirstOrDefault(l => string.Equals(l, level?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? "";

    public static void Remember(string? level)
    {
        var s = AgentSettings.Load();
        s.PlaxisLicence = Normal(level);
        s.Save();
    }

    /// <summary>Everything in the model that the Standard licence does not have.</summary>
    public static IReadOnlyList<Need> Of(JsonObject m)
    {
        var needs = new List<Need>();
        var phases = ModelChecks.Items(m, "phases");
        void Phases(string level, Func<JsonObject, bool> uses, string what, string instead)
        {
            var hit = phases.Where(uses).ToList();
            if (hit.Count == 0) return;
            var names = string.Join(", ", hit.Take(3).Select(p => "'" + (ModelChecks.Str(p, "name") ?? ModelChecks.Str(p, "id")) + "'")) + (hit.Count > 3 ? $" and {hit.Count - 3} more" : "");
            needs.Add(new(level, $"{what} ({names})", instead, ModelChecks.Str(hit[0], "id")));
        }
        bool Calc(JsonObject p, string calc) => ModelChecks.Str(p, "calc") == calc;
        string Water(JsonObject p) => ModelChecks.Str(p["settings"] as JsonObject, "pore_pressures") ?? "";
        bool Has(string text, string word) => text.Contains(word, StringComparison.OrdinalIgnoreCase);

        Phases(Ultimate, p => Calc(p, "Dynamic"), "earthquake or vibration phases", "Make them Plastic phases with an equivalent static load.");
        Phases(Ultimate, p => Calc(p, "Fully coupled"), "fully coupled flow phases", "Make them Plastic phases with a water level of their own.");
        Phases(Ultimate, p => Has(Water(p), "transient"), "groundwater flow that changes with time", "Give each phase a water level of its own.");
        Phases(Advanced, p => Calc(p, "Consolidation"), "consolidation phases", "Make them Plastic phases, and find the long-term state with a phase that ignores undrained behaviour.");
        Phases(Advanced, p => Has(Water(p), "flow") && !Has(Water(p), "transient"), "groundwater flow", "Use the phreatic level.");
        Phases(Advanced, p => ModelChecks.Str(p, "design") is { Length: > 0 } d && d != "-", "design approaches", "Put the factored values in the materials and loads yourself.");

        var creep = ModelChecks.Items(m, "materials").Where(x => ModelChecks.Str(x, "model") == "Soft soil creep" && IsUsed(m, ModelChecks.Str(x, "id"))).ToList();
        if (creep.Count > 0) needs.Add(new(Advanced, "soft soil creep (" + string.Join(", ", creep.Select(x => "'" + ModelChecks.Str(x, "name") + "'")) + ")", "Use Soft soil, which leaves out the settlement that goes on by itself with time."));
        // Bentley's lists don't name wells and drains; they act through groundwater flow, which is Advanced.
        var flow = ModelChecks.Items(m, "structures").Where(s => ModelChecks.Str(s, "type") is "well" or "drain").ToList();
        if (flow.Count > 0) needs.Add(new(Advanced, "wells or drains, which work through groundwater flow (" + string.Join(", ", flow.Take(3).Select(s => "'" + ModelChecks.Str(s, "name") + "'")) + (flow.Count > 3 ? $" and {flow.Count - 3} more" : "") + ")", "Give the phase the lowered water level instead.", ModelChecks.Str(flow[0], "id")));
        return needs;
    }

    /// <summary>What the model needs and this licence does not have. With no licence set: everything above Standard.</summary>
    public static IReadOnlyList<Need> Missing(JsonObject m, string? licence) =>
        Of(m).Where(n => Array.IndexOf(Levels, n.Level) > Math.Max(0, Array.IndexOf(Levels, Normal(licence)))).ToList();

    /// <summary>One need in plain words, for the messages list, the windows and the chat.</summary>
    public static string Say(Need n, string? licence) => Normal(licence) is { Length: > 0 } mine
        ? $"This model uses {n.What}. Bentley lists that for the {n.Level} licence and yours is {mine}, so Plaxis will probably refuse it. {n.Instead}"
        : $"This model uses {n.What}. Bentley lists that for the {n.Level} licence. If yours is lower: {char.ToLowerInvariant(n.Instead[0])}{n.Instead[1..]}";

    /// <summary>For the page: the licence that is set, and what the model needs beyond it.</summary>
    public static JsonObject Describe(JsonObject? m, string? licence) => new()
    {
        ["licence"] = Normal(licence), ["levels"] = new JsonArray(Levels.Select(l => (JsonNode)JsonValue.Create(l)!).ToArray()),
        ["missing"] = new JsonArray((m is null ? [] : Missing(m, licence)).Select(n => (JsonNode)JsonValue.Create(Say(n, licence))!).ToArray()),
    };

    /// <summary>The chat's stop before a run: null when the licence has everything, or the user said to go on.</summary>
    internal static string? Stop(JsonObject m, string? licence, bool anyway)
    {
        var missing = anyway ? [] : Missing(m, licence);
        if (missing.Count == 0) return null;
        return "Not started, and no licence was used. " + string.Join(" ", missing.Select(n => Say(n, licence))) +
            " Tell the user this in plain words and let them choose: change the model, or run it as it is. Start again with run_anyway true only when they say to run it anyway." +
            (Normal(licence).Length == 0 ? " Their licence is not set: when they name it, pass it as my_licence and it is remembered." : "");
    }

    private static bool IsUsed(JsonObject m, string? id) => id is { Length: > 0 } &&
        (ModelChecks.Items(m, "boreholes").Any(b => ModelChecks.Items(b, "layers").Any(l => ModelChecks.Str(l, "material") == id)) ||
         ModelChecks.Items(m, "structures").Any(s => ModelChecks.Str(s, "material") == id) ||
         ModelChecks.Items(m, "phases").Any(p => (p["materials"] as JsonObject)?.Any(k => k.Value?.ToString() == id) == true));
}
