using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using PlaxisProMax.Tools;

namespace PlaxisProMax.Modeller;

/// <summary>
/// A calculation report in Word or PDF from a results file: the model, its soils and structures, the phases and how each
/// ended, displacements, the largest and smallest forces over all phases, safety factors, and the pictures sent from the
/// Viewer. Every figure is Plaxis's, copied from the results file.
/// </summary>
public static class ResultsReport
{
    /// <summary>
    /// The largest and smallest value of each force in each structure over the phases of the work, and the phase it is
    /// from. Safety phases are left out: their forces belong to soil of reduced strength. So are phases that did not end OK.
    /// </summary>
    public static JsonArray Envelope(JsonObject results)
    {
        var o = new List<(string Name, string Force, double Max, string MaxIn, double Min, string MinIn)>();
        void Take(string name, string force, double v, string phase)
        {
            var i = o.FindIndex(x => x.Name == name && x.Force == force);
            if (i < 0) { o.Add((name, force, v, phase, v, phase)); return; }
            var was = o[i];
            if (v > was.Max) was = was with { Max = v, MaxIn = phase };
            if (v < was.Min) was = was with { Min = v, MinIn = phase };
            o[i] = was;
        }
        foreach (var p in Phases(results).Where(Counts))
        {
            var phase = p["name"]?.ToString() ?? "";
            foreach (var group in new[] { "plates", "embedded" })
                foreach (var pl in (p[group] as JsonArray)?.OfType<JsonObject>() ?? [])
                    foreach (var f in new[] { "N", "Q", "M", "N1", "N2", "M11", "M22" })
                        foreach (var v in (pl[f] as JsonArray)?.Select(ModelChecks.D) ?? [])
                            if (v is { } d) Take(NameOf(results, pl), f, d, phase);
            foreach (var a in (p["anchors"] as JsonArray)?.OfType<JsonObject>() ?? [])
                if (ModelChecks.Num(a, "F") is { } force) Take(NameOf(results, a), "F", force, phase);
        }
        return new JsonArray(o.Select(x => (JsonNode)new JsonObject { ["name"] = x.Name, ["force"] = x.Force, ["max"] = x.Max, ["max_in"] = x.MaxIn, ["min"] = x.Min, ["min_in"] = x.MinIn }).ToArray());
    }

    internal static bool Counts(JsonObject p) => p["nodes"] is JsonObject && p["calc"]?.ToString() != "Safety" && (p["ended"] is null || p["ended"]!.ToString() == "OK");

    private static IEnumerable<JsonObject> Phases(JsonObject r) => (r["phases"] as JsonArray)?.OfType<JsonObject>() ?? [];

    /// <summary>The object's own name in the model (a plate Plaxis cut in parts is one object), else Plaxis's name.</summary>
    private static string NameOf(JsonObject r, JsonObject row) =>
        row["struct"]?.ToString() is { } id ? ModelChecks.Items((JsonObject)(r["model"] ?? new JsonObject()), "structures").FirstOrDefault(s => s["id"]?.ToString() == id)?["name"]?.ToString() ?? id : row["name"]?.ToString() ?? "?";

    public sealed record Picture(string Title, byte[] Png);

    /// <summary>Writes the report; returns its path. Never replaces a file.</summary>
    public static string Write(JsonObject results, string format, string? folder, string? title, string? by, IReadOnlyList<Picture> pictures)
    {
        format = format.Trim().ToLowerInvariant();
        if (format is not ("docx" or "pdf")) throw new ArgumentException("The report is a docx or a pdf.");
        folder = string.IsNullOrWhiteSpace(folder) ? ModelFile.Folder : folder.Trim();
        Directory.CreateDirectory(folder);
        title = string.IsNullOrWhiteSpace(title) ? (results["title"]?.ToString() ?? "Plaxis results") : title.Trim();
        var temp = Path.Combine(Path.GetTempPath(), "ppm-report-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var files = new List<(string Title, string Path)>();
            foreach (var p in pictures)
            {
                var file = Path.Combine(temp, $"{files.Count + 1}.png");
                File.WriteAllBytes(file, p.Png);
                if (OfficeDocs.LoadPicture(file) is null) throw new InvalidDataException($"The picture '{p.Title}' can't be read.");
                files.Add((p.Title, file));
            }
            var text = Text(results, files);
            var path = OfficeDocs.FreePath(folder, OfficeDocs.SafeName(title + " - report"), "." + format);
            var subtitle = "PLAXIS " + results["product"] + " calculation report" + (string.IsNullOrWhiteSpace(by) ? "" : "  ·  " + by.Trim());
            if (format == "pdf") OfficePdf.Write(path, title, subtitle, text, false); else OfficeDocx.Write(path, title, subtitle, text, false);
            return path;
        }
        finally { try { Directory.Delete(temp, true); } catch (IOException) { } }
    }

    internal static string Text(JsonObject r, IReadOnlyList<(string Title, string Path)> pictures)
    {
        var sb = new StringBuilder();
        var m = r["model"] as JsonObject ?? new JsonObject();
        var d3 = r["product"]?.ToString() == "3D";
        void Line(string s = "") => sb.Append(s).Append('\n');
        void Table(IReadOnlyList<string> head, IEnumerable<IReadOnlyList<string>> rows)
        {
            var list = rows.ToList();
            if (list.Count == 0) return;
            Line(); Line("| " + string.Join(" | ", head) + " |"); Line("|" + string.Concat(head.Select(_ => "---|")));
            foreach (var row in list) Line("| " + string.Join(" | ", row.Select(c => c.Replace("|", "/").Replace("\n", " "))) + " |");
            Line();
        }
        string V(JsonObject? o, string k) => ModelChecks.Num(o, k) is { } v ? G(v) : "";
        if (r["sample"] is JsonValue sample && sample.ToString() is "true" or "True") Line("**These are sample results made for the demonstration. They are not from Plaxis.**\n");

        Line("## Model\n");
        Line($"PLAXIS {r["product"]}{(d3 ? "" : m["model"]?.ToString() == "axisymmetric" ? ", axisymmetry" : ", plane strain")}{(d3 ? "" : ", " + (m["elements"]?.ToString() ?? "15") + "-noded elements")}. Calculated with Plaxis {r["plaxis"]?.ToString() ?? "(version not recorded)"}{(r["created"] is { } made ? " on " + made.ToString().Split('T')[0] : "")}. Lengths in m, forces in kN.\n");
        var soils = ModelChecks.Items(m, "materials").Where(x => (x["kind"]?.ToString() ?? "soil") == "soil").ToList();
        if (soils.Count > 0)
        {
            Line("### Soils");
            Table(["Soil", "Model", "Drainage", "γ unsat / γ sat [kN/m³]", "Stiffness [kN/m²]", "Strength"], soils.Select(s => (IReadOnlyList<string>)
            [
                s["name"]?.ToString() ?? "", s["model"]?.ToString() ?? "Mohr-Coulomb", s["drainage"]?.ToString() ?? "Drained", V(s, "gammaUnsat") + " / " + V(s, "gammaSat"),
                string.Join(", ", new[] { ("E", "E'"), ("E50", "E50"), ("Eoed", "Eoed"), ("Eur", "Eur"), ("lambda", "λ*"), ("kappa", "κ*"), ("mu", "μ*"), ("E1", "E1") }.Where(x => V(s, x.Item1) != "").Select(x => x.Item2 + " " + V(s, x.Item1))),
                string.Join(", ", new[] { ("c", "c'", " kN/m²"), ("phi", "φ'", "°"), ("psi", "ψ", "°"), ("Su", "su", " kN/m²"), ("sigmaci", "σci", " kN/m²"), ("GSI", "GSI", ""), ("mi", "mi", "") }.Where(x => V(s, x.Item1) != "").Select(x => x.Item2 + " " + V(s, x.Item1) + x.Item3)),
            ]));
        }
        var holes = ModelChecks.Items(m, "boreholes");
        if (holes.Count > 0)
        {
            Line("### Boreholes");
            Table(["Borehole", "x", "Ground level", "Water head", "Layers, top down (bottom level)"], holes.Take(40).Select(h => (IReadOnlyList<string>)
            [
                h["name"]?.ToString() ?? "", V(h, "x") + (d3 ? ", " + V(h, "y") : ""), V(h, "top"), V(h, "head"),
                string.Join("; ", ((h["layers"] as JsonArray)?.OfType<JsonObject>() ?? []).Select(l => (soils.FirstOrDefault(s => s["id"]?.ToString() == l["material"]?.ToString())?["name"]?.ToString() ?? "?") + " (" + V(l, "bottom") + ")")),
            ]));
        }
        var other = ModelChecks.Items(m, "materials").Where(x => (x["kind"]?.ToString() ?? "soil") != "soil").ToList();
        if (other.Count > 0)
        {
            Line("### Structure properties");
            Table(["Material", "Kind", "Values"], other.Select(s => (IReadOnlyList<string>)[s["name"]?.ToString() ?? "", s["kind"]?.ToString() ?? "",
                string.Join(", ", s.Where(x => x.Key is not ("id" or "kind" or "name" or "colour") && ModelChecks.D(x.Value) is not null).Select(x => x.Key + " " + G(ModelChecks.D(x.Value)!.Value)))]));
        }

        Line("## Phases");
        Table(["Phase", "Calculation", "Ended", "ΣMstage", "ΣMsf", "Largest displacement [mm]"], Phases(r).Select(p => (IReadOnlyList<string>)
        [
            p["name"]?.ToString() ?? "", p["calc"]?.ToString() ?? "", p["ended"]?.ToString() ?? (p["skipped"] is null ? "" : "not in the file"), V(p, "SumMstage"), V(p, "SumMsf"),
            p["calc"]?.ToString() == "Safety" ? "–" : Largest(p) is { } u ? G(u * 1000) : "",
        ]));
        if (Phases(r).Any(p => p["calc"]?.ToString() == "Safety")) Line("A safety phase's displacements have no physical meaning, so they are not listed.\n");
        var notOk = Phases(r).Where(p => p["ended"] is { } e && e.ToString() != "OK").Select(p => p["name"]?.ToString()).ToList();
        if (notOk.Count > 0) Line("**These phases did not end OK in Plaxis, so nothing here is taken from them: " + string.Join(", ", notOk) + ".**\n");

        var env = Envelope(r).OfType<JsonObject>().ToList();
        if (env.Count > 0)
        {
            Line("## Forces in the structures\n");
            Line("The largest and smallest values over all phases that ended OK, safety phases left out." + (d3 ? "" : " Per metre out of plane, except anchors (kN each)."));
            Table(["Structure", "Force", "Largest", "In phase", "Smallest", "In phase"], env.Select(e => (IReadOnlyList<string>)
                [e["name"]!.ToString(), e["force"] + (e["force"]!.ToString().StartsWith('M') ? d3 ? " [kNm/m]" : " [kNm/m]" : e["force"]!.ToString() == "F" ? " [kN]" : " [kN/m]"), V(e, "max"), e["max_in"]!.ToString(), V(e, "min"), e["min_in"]!.ToString()]));
        }
        if (pictures.Count > 0)
        {
            Line("## Pictures\n");
            foreach (var (t, path) in pictures) { Line($"![{t.Replace("]", ")").Replace("[", "(")}]({path})"); Line(); }
        }
        if (r["missing"] is JsonArray { Count: > 0 } missing) { Line("## Not in the results file\n"); foreach (var x in missing.Take(20)) Line("- " + x); }
        return sb.ToString();
    }

    private static double? Largest(JsonObject p)
    {
        double? best = null;
        foreach (var v in p["node"]?["Utot"] as JsonArray ?? []) if (ModelChecks.D(v) is { } d && (best is null || Math.Abs(d) > best)) best = Math.Abs(d);
        return best;
    }

    private static string G(double v) => v == 0 ? "0" : Math.Abs(v) is >= 1e6 or (< 1e-3 and > 0) ? v.ToString("0.###E+0", CultureInfo.InvariantCulture) : Math.Abs(v) >= 100 ? v.ToString("0.#", CultureInfo.InvariantCulture) : v.ToString("0.###", CultureInfo.InvariantCulture);
}
