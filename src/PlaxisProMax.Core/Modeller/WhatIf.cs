using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using PlaxisProMax.Tools;

namespace PlaxisProMax.Modeller;

/// <summary>
/// What-if runs: one or two values of a model take several values each, every case is calculated in Plaxis one after
/// another, and the main results stand side by side in one table. Each case is a model of its own in a folder beside the
/// original, so any of them can be opened in the Modeller and the Viewer. Uses Plaxis's licence while it runs, one at a
/// time; stop gives it back.
/// </summary>
public sealed class WhatIf
{
    public const int MostCases = 60;

    /// <param name="What">material (a soil or structure value), length (a wall's or pile's length), water (moves every water
    /// table up or down), load (a load, times a factor) or prestress (an anchor's force).</param>
    public sealed record Vary(string What, string? Object, string? Field, IReadOnlyList<double> Values);

    public sealed class Case
    {
        public string Name { get; init; } = "";
        public IReadOnlyList<double> Values { get; init; } = [];
        public string Path { get; init; } = "";
        public string State { get; set; } = "waiting"; // waiting, running, done, failed, stopped
        public string Note { get; set; } = "";
        public JsonObject? Results { get; set; }
    }

    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private PlaxisRun? _now;

    public IReadOnlyList<Vary> Varied { get; }
    public IReadOnlyList<string> Labels { get; }
    public IReadOnlyList<Case> Cases { get; }
    public string Folder { get; }
    public string State { get; private set; } = "running";
    public Task Done { get; private set; } = Task.CompletedTask;
    public string? Table { get; private set; }

    private WhatIf(IReadOnlyList<Vary> varied, IReadOnlyList<string> labels, IReadOnlyList<Case> cases, string folder) { Varied = varied; Labels = labels; Cases = cases; Folder = folder; }

    /// <summary>Reads the values to vary from JSON: [{what, object, field, values: [..]} or {.., from, to, steps}].</summary>
    public static List<Vary> Read(JsonArray? list)
    {
        var o = new List<Vary>();
        foreach (var v in list?.OfType<JsonObject>() ?? [])
        {
            var values = (v["values"] as JsonArray)?.Select(x => ModelChecks.D(x) ?? throw new ArgumentException("A value to try is not a number.")).ToList() ?? [];
            if (values.Count == 0 && ModelChecks.Num(v, "from") is { } a && ModelChecks.Num(v, "to") is { } b)
            {
                var n = (int)Math.Clamp(ModelChecks.Num(v, "steps") ?? 3, 2, MostCases);
                values = Enumerable.Range(0, n).Select(i => Math.Round(a + (b - a) * i / (n - 1), 6)).ToList();
            }
            if (values.Count == 0) throw new ArgumentException("Give the values to try.");
            o.Add(new Vary(v["what"]?.ToString() ?? "material", v["object"]?.ToString(), v["field"]?.ToString(), values.Distinct().ToList()));
        }
        if (o.Count is 0 or > 2) throw new ArgumentException("Vary one or two things at a time.");
        return o;
    }

    /// <summary>A copy of the model with one thing set to a value.</summary>
    public static JsonObject With(JsonObject model, Vary v, double value)
    {
        var m = (JsonObject)model.DeepClone();
        JsonObject Object(string list, string what) => ((JsonArray)m[list]!).OfType<JsonObject>().FirstOrDefault(x => x["id"]?.ToString() == v.Object)
            ?? throw new ArgumentException($"There is no {what} '{v.Object}' in the model.");
        switch (v.What)
        {
            case "material":
                var mat = Object("materials", "material");
                if (string.IsNullOrEmpty(v.Field)) throw new ArgumentException("Say which value of the material to vary.");
                if (ModelChecks.Num(mat, v.Field) is null) throw new ArgumentException($"'{mat["name"]}' has no value for {v.Field} now, so there is nothing to vary.");
                mat[v.Field] = value;
                // A wall's stiffness against stretching and bending belong together only through its thickness: vary what was asked, no more.
                break;
            case "length":
                var s = Object("structures", "object");
                if (value <= 0) throw new ArgumentException("A length must be more than 0.");
                if (m["product"]?.ToString() == "3D" && s["type"]?.ToString() == "plate") { s["depth"] = value; break; }
                var pts = ((JsonArray)s["points"]!).OfType<JsonArray>().Select(p => p.Select(x => ModelChecks.D(x) ?? 0).ToArray()).ToList();
                if (pts.Count != 2) throw new ArgumentException($"'{s["name"]}' is not a straight object, so its length can't be varied.");
                // The higher end stays; the lower one moves along the object.
                var up = pts[0][^1] >= pts[1][^1] ? 0 : 1;
                double[] a = pts[up], b = pts[1 - up];
                var L = Math.Sqrt(a.Zip(b, (p, q) => (q - p) * (q - p)).Sum());
                if (L < 1e-9) throw new ArgumentException($"'{s["name"]}' has no length.");
                pts[1 - up] = a.Zip(b, (p, q) => Math.Round(p + (q - p) * value / L, 4)).ToArray();
                s["points"] = new JsonArray(pts.Select(p => (JsonNode)new JsonArray(p.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray())).ToArray());
                break;
            case "water":
                foreach (var h in ((JsonArray)m["boreholes"]!).OfType<JsonObject>()) if (ModelChecks.Num(h, "head") is { } head) h["head"] = Math.Round(head + value, 4);
                foreach (var w in ((JsonArray)m["waterlevels"]!).OfType<JsonObject>())
                    if (v.Object is null or "" || w["id"]?.ToString() == v.Object)
                        foreach (var p in ((JsonArray)w["points"]!).OfType<JsonArray>()) p[p.Count - 1] = Math.Round((ModelChecks.D(p[p.Count - 1]) ?? 0) + value, 4);
                break;
            case "load":
                var load = Object("structures", "load");
                string[] keys = ["qx", "qy", "qz", "fx", "fy", "fz"];
                foreach (var k in keys) if (ModelChecks.Num(load, k) is { } q) load[k] = Math.Round(q * value, 6);
                foreach (var ph in ((JsonArray)m["phases"]!).OfType<JsonObject>())
                    if (ph["loads"]?[v.Object!] is JsonObject now) foreach (var k in keys) if (ModelChecks.Num(now, k) is { } q) now[k] = Math.Round(q * value, 6);
                break;
            case "prestress":
                Object("structures", "anchor");
                var any = false;
                foreach (var ph in ((JsonArray)m["phases"]!).OfType<JsonObject>()) if (ph["prestress"] is JsonObject pre && pre.ContainsKey(v.Object!)) { pre[v.Object!] = value; any = true; }
                if (!any) throw new ArgumentException("That anchor is not prestressed in any phase, so there is no force to vary.");
                break;
            default: throw new ArgumentException("What to vary is one of: material, length, water, load, prestress.");
        }
        return m;
    }

    public static string Label(JsonObject model, Vary v)
    {
        string Name(string list) => ((JsonArray)model[list]!).OfType<JsonObject>().FirstOrDefault(x => x["id"]?.ToString() == v.Object)?["name"]?.ToString() ?? v.Object ?? "";
        return v.What switch
        {
            "material" => Name("materials") + ": " + v.Field, "length" => Name("structures") + ": length [m]", "water" => "Water moved by [m]",
            "load" => Name("structures") + ": load times", _ => Name("structures") + ": prestress [kN]",
        };
    }

    /// <summary>Every case as a checked model, before anything uses a licence. Throws when a case has errors.</summary>
    public static (List<Case> Cases, List<string> Labels, List<JsonObject> Models) Plan(JsonObject model, IReadOnlyList<Vary> varied, string folder)
    {
        var total = varied.Aggregate(1, (n, v) => n * v.Values.Count);
        if (total < 2) throw new ArgumentException("Give at least two values to compare.");
        if (total > MostCases) throw new ArgumentException($"That is {total} runs. At most {MostCases} at a time: try fewer values.");
        var labels = varied.Select(v => Label(model, v)).ToList();
        var combos = new List<double[]>();
        foreach (var a in varied[0].Values) if (varied.Count == 1) combos.Add([a]); else foreach (var b in varied[1].Values) combos.Add([a, b]);
        var cases = new List<Case>();
        var models = new List<JsonObject>();
        foreach (var combo in combos)
        {
            var m = model;
            for (var i = 0; i < varied.Count; i++) m = With(m, varied[i], combo[i]);
            var name = string.Join(", ", combo.Select((x, i) => labels[i] + " = " + F(x)));
            var bad = ModelChecks.Check(m).Where(f => f.Level == "error").Select(f => f.Text).Take(3).ToList();
            if (bad.Count > 0) throw new ArgumentException($"The case {name} can't be calculated: {string.Join(" ", bad)}");
            m["title"] = (model["title"]?.ToString() ?? "Model") + " — " + name;
            cases.Add(new Case { Name = name, Values = combo, Path = System.IO.Path.Combine(folder, $"Case {cases.Count + 1:00}.ppm") });
            models.Add(m);
        }
        return (cases, labels, models);
    }

    /// <summary>Starts the runs in the background. <paramref name="run"/> is the real run, or the tests' own.</summary>
    internal static WhatIf Start(JsonObject model, string modelPath, IReadOnlyList<Vary> varied, Func<JsonObject, string, PlaxisRun> run)
    {
        var folder = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(modelPath)) ?? ".", System.IO.Path.GetFileNameWithoutExtension(modelPath) + " (what-if)", DateTime.Now.ToString("yyyy-MM-dd HH.mm.ss", CultureInfo.InvariantCulture));
        var (cases, labels, models) = Plan(model, varied, folder);
        for (var i = 0; i < cases.Count; i++) ModelFile.Save(models[i], cases[i].Path);
        var w = new WhatIf(varied, labels, cases, folder);
        w.Done = Task.Run(() => w.RunAll(models, run));
        return w;
    }

    private async Task RunAll(List<JsonObject> models, Func<JsonObject, string, PlaxisRun> run)
    {
        for (var i = 0; i < Cases.Count; i++)
        {
            var c = Cases[i];
            if (_stop.IsCancellationRequested) { c.State = "stopped"; continue; }
            c.State = "running";
            try
            {
                PlaxisRun r;
                lock (_gate) { _stop.Token.ThrowIfCancellationRequested(); r = _now = run(models[i], c.Path); }
                await r.Done.ConfigureAwait(false);
                if (r.State == "done" && r.ResultsPath is { } path && File.Exists(path))
                {
                    c.Results = Figures(ResultsSummary.Of(StudioFiles.ReadResults(path)));
                    c.State = "done";
                    c.Note = r.Warning ?? "";
                }
                else { c.State = _stop.IsCancellationRequested ? "stopped" : "failed"; c.Note = r.Error ?? "No results."; }
            }
            catch (OperationCanceledException) { c.State = "stopped"; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { c.State = "failed"; c.Note = ex.Message; }
            // The table is written after every case: a run stopped halfway keeps what it has.
            try { WriteTable(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { c.Note = (c.Note + " The table could not be written: " + ex.Message).Trim(); }
        }
        lock (_gate) _now = null;
        State = _stop.IsCancellationRequested ? "stopped" : Cases.Any(c => c.State == "done") ? "done" : "failed";
    }

    /// <summary>Stops the case that is running (Plaxis closes) and the ones still to come.</summary>
    public void Stop() { _stop.Cancel(); lock (_gate) _now?.Stop(); }

    /// <summary>One case's main figures: the largest over the phases of the work, and the safety factor.</summary>
    internal static JsonObject Figures(JsonObject summary)
    {
        var o = new JsonObject();
        void Largest(string key, JsonNode? v) { if (ModelChecks.D(v) is { } d && (ModelChecks.Num(o, key) is not { } was || Math.Abs(d) > Math.Abs(was))) o[key] = Math.Round(d, 6); }
        foreach (var p in (summary["phases"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            if (p["calc"]?.ToString() == "Safety")
            {
                // A safety phase's displacements mean nothing; its factor does. The lowest of several counts.
                if (p["ended"]?.ToString() == "OK" && ModelChecks.Num(p, "SumMsf") is { } msf && (ModelChecks.Num(o, "Safety factor") is not { } was || msf < was)) o["Safety factor"] = Math.Round(msf, 4);
                continue;
            }
            if (p["ended"] is { } e && e.ToString() != "OK") continue;
            if (ModelChecks.Num(p, "max_Utot") is { } u) Largest("Displacement [mm]", u * 1000);
            foreach (var pl in (p["plates"] as JsonArray)?.OfType<JsonObject>() ?? [])
            {
                Largest("Plate M [kNm/m]", pl["max_M"] ?? pl["max_M11"]); Largest("Plate Q [kN/m]", pl["max_Q"]); Largest("Plate N [kN/m]", pl["max_N"] ?? pl["max_N1"]);
                if (ModelChecks.Num(pl, "max_Ux") is { } ux) Largest("Plate ux [mm]", ux * 1000);
            }
            foreach (var a in (p["anchors"] as JsonArray)?.OfType<JsonObject>() ?? []) Largest("Anchor force [kN]", a["F"]);
        }
        return o;
    }

    private List<string> Columns() => Cases.SelectMany(c => c.Results?.Select(r => r.Key) ?? []).Distinct().ToList();

    private void WriteTable()
    {
        var cols = Columns();
        var rows = Cases.Select((c, i) => new OfficeXlsx.Row([i + 1, .. c.Values.Select(v => (object?)v), .. cols.Select(k => (object?)ModelChecks.Num(c.Results, k)), c.State + (c.Note.Length > 0 ? ": " + c.Note : "")])).ToList();
        var path = System.IO.Path.Combine(Folder, "What-if results.xlsx");
        OfficeXlsx.Write(path, "What-if results", [new OfficeXlsx.Sheet("What-if", "", ["Case", .. Labels, .. cols, "State"], rows, [], [], true)]);
        Table = path;
    }

    public JsonObject Status() => new()
    {
        ["state"] = State, ["folder"] = Folder, ["table"] = Table,
        ["labels"] = new JsonArray(Labels.Select(l => (JsonNode)JsonValue.Create(l)!).ToArray()),
        ["columns"] = new JsonArray(Columns().Select(l => (JsonNode)JsonValue.Create(l)!).ToArray()),
        ["cases"] = new JsonArray(Cases.Select(c => (JsonNode)new JsonObject
        {
            ["name"] = c.Name, ["values"] = new JsonArray(c.Values.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray()), ["state"] = c.State, ["note"] = c.Note,
            ["model"] = c.Path, ["results_file"] = c.State == "done" ? ModelFile.ResultsPath(c.Path) : null, ["results"] = c.Results?.DeepClone(),
        }).ToArray()),
        ["run"] = _now?.Status(),
    };

    private static string F(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);
}
