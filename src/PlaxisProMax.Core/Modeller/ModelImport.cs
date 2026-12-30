using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PlaxisProMax.Tools;

namespace PlaxisProMax.Modeller;

/// <summary>
/// Brings a section drawn in CAD (DXF or DWG) and boreholes and soil values kept in Excel into the Modeller's model. Both
/// read the file first and show what was found; the model changes only when the user says what each layer is. Whatever
/// could not be used is listed, never dropped in silence.
/// </summary>
public static class ModelImport
{
    /// <summary>What a drawing layer can become.</summary>
    public static readonly string[] Roles = ["ignore", "soil layers", "soil polygon", "excavation", "plate", "anchor", "geogrid", "embedded", "interface", "load", "water level"];

    private static readonly (string Role, string Words)[] Guesses =
    [
        ("excavation", "excav|pit|dig|cut"), ("water level", "water|gwl|gwt|phreat|piezo"), ("anchor", "anchor|strut|prop|tie"), ("geogrid", "geogrid|grid|geotext|grout"),
        ("embedded", "pile|embedded|micropile"), ("plate", "wall|plate|sheet|diaphragm|slab|raft|lining"), ("load", "load|surcharge|traffic"), ("interface", "interface"),
        ("soil layers", "strat|layer|soil|ground|geolog|bound"), ("soil polygon", "fill|embank|backfill|concrete|block"),
    ];

    // ---- Drawings ----------------------------------------------------------------------------------------------------

    internal static List<Dxf.Entity> ReadDrawing(string name, byte[] bytes)
    {
        if (!Path.GetExtension(name).Equals(".dwg", StringComparison.OrdinalIgnoreCase)) return Dxf.Read(Encoding.UTF8.GetString(bytes));
        return ViaFile(bytes, ".dwg", Dwg.Read);
    }

    private static T ViaFile<T>(byte[] bytes, string ext, Func<string, T> read)
    {
        var temp = Path.Combine(Path.GetTempPath(), "ppm-import-" + Guid.NewGuid().ToString("N") + ext);
        File.WriteAllBytes(temp, bytes);
        try { return read(temp); }
        finally { try { File.Delete(temp); } catch (IOException) { } }
    }

    /// <summary>A drawing's layers with a guess of what each is, its size, and a guess of its units.</summary>
    public static JsonObject LookAtDrawing(string name, byte[] bytes)
    {
        var all = ReadDrawing(name, bytes).Where(e => e.Points.Count > 0).ToList();
        if (all.Count == 0) throw new InvalidDataException("The drawing has no lines or polylines in its model space. Blocks in a DXF are not read: explode them and save again, or use the DWG.");
        var pts = all.SelectMany(e => e.Points).ToList();
        double w = pts.Max(p => p[0]) - pts.Min(p => p[0]), h = pts.Max(p => p[1]) - pts.Min(p => p[1]);
        return new JsonObject
        {
            ["file"] = name, ["width"] = Math.Round(w, 3), ["height"] = Math.Round(h, 3),
            // A section is tens of metres wide: thousands of units means millimetres.
            ["scale"] = w > 2000 ? 0.001 : 1.0, ["roles"] = new JsonArray(Roles.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray()),
            ["layers"] = new JsonArray(all.GroupBy(e => e.Layer, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).Select(g =>
            {
                var kinds = g.GroupBy(e => e.Kind).ToDictionary(k => k.Key, k => k.Count());
                var usable = g.Count(e => e.Kind is "line" or "polyline");
                return (JsonNode)new JsonObject
                {
                    ["layer"] = g.Key, ["what"] = string.Join(", ", kinds.Select(k => k.Value + " " + k.Key + (k.Value == 1 ? "" : "s"))),
                    ["usable"] = usable, ["role"] = usable == 0 ? "ignore" : Guess(g.Key),
                };
            }).ToArray()),
        };
    }

    private static string Guess(string layer) => Guesses.FirstOrDefault(g => Regex.IsMatch(layer, g.Words, RegexOptions.IgnoreCase)).Role ?? "ignore";

    /// <summary>
    /// Adds the drawing to a copy of the model. <paramref name="roles"/> says what each layer is; <paramref name="scale"/>
    /// turns drawing units into metres; the drawing is moved by (<paramref name="dx"/>, <paramref name="dy"/>) metres after that.
    /// </summary>
    public static (JsonObject Model, JsonObject Report) AddDrawing(JsonObject model, string name, byte[] bytes, JsonObject roles, double scale, double dx = 0, double dy = 0, bool fit = true)
    {
        if (model["product"]?.ToString() == "3D") throw new InvalidOperationException("A drawn section goes into a 2D model. This model is 3D.");
        if (!(scale > 0) || !double.IsFinite(scale)) throw new ArgumentException("The scale must be more than 0.");
        foreach (var r in roles) if (!Roles.Contains(r.Value?.ToString())) throw new ArgumentException($"'{r.Value}' is not something a layer can become. It can be: {string.Join(", ", Roles)}.");
        var m = (JsonObject)model.DeepClone();
        var made = new Dictionary<string, int>();
        var left = new List<string>();
        var ids = new Ids(m);
        double[] At(double[] p) => [Math.Round(p[0] * scale + dx, 4), Math.Round(p[1] * scale + dy, 4)];
        var all = ReadDrawing(name, bytes);
        var boundaries = new List<List<double[]>>();
        var used = new List<double[]>();
        foreach (var (layer, roleNode) in roles)
        {
            var role = roleNode!.ToString();
            if (role == "ignore") continue;
            var here = all.Where(e => e.Layer.Equals(layer, StringComparison.OrdinalIgnoreCase)).ToList();
            var other = here.Count(e => e.Kind is not ("line" or "polyline"));
            if (other > 0) left.Add($"{layer}: {other} circle(s), arc(s), point(s) or text(s) are not used.");
            var lines = Join(here.Where(e => e.Kind is "line" or "polyline" && e.Points.Count > 1).Select(e => (Points: Clean(e.Points.Select(At)), e.Closed)).ToList());
            used.AddRange(lines.SelectMany(l => l.Points));
            foreach (var (points, closed) in lines)
            {
                if (points.Count < 2) continue;
                if (role == "soil layers") { if (closed) left.Add($"{layer}: a closed outline is not a boundary between soils; draw boundaries as open lines."); else boundaries.Add(points.OrderBy(p => p[0]).ToList()); continue; }
                if (role is "soil polygon" or "excavation")
                {
                    if (!closed || points.Count < 3) { left.Add($"{layer}: an open line can't be a region. Close it in the drawing."); continue; }
                    Add(role == "excavation" ? "Excavation" : "Soil polygon", "polygon", points, null);
                    continue;
                }
                if (role == "water level")
                {
                    var wl = (JsonArray)m["waterlevels"]!;
                    wl.Add(new JsonObject { ["id"] = ids.New("wl"), ["name"] = "Water level " + (wl.Count + 1), ["points"] = Points(points.OrderBy(p => p[0])) });
                    made["water level"] = made.GetValueOrDefault("water level") + 1;
                    continue;
                }
                // Plaxis's plates, anchors and loads are straight: a bent line becomes one object per straight part.
                var ends = closed ? points.Append(points[0]).ToList() : points;
                for (var i = 0; i + 1 < ends.Count; i++)
                {
                    var type = role == "load" ? "lineload" : role;
                    var part = new List<double[]> { ends[i], ends[i + 1] };
                    Add(type switch { "plate" => "Plate", "anchor" => "Anchor", "geogrid" => "Geogrid", "embedded" => "Embedded beam", "interface" => "Interface", _ => "Line load" }, type, part, Material(m, type, ids));
                }
            }
        }
        if (boundaries.Count > 0) SoilFrom(m, boundaries, ids, left, made);
        if (made.Count == 0) throw new InvalidOperationException("Nothing in the drawing could be used" + (left.Count > 0 ? ": " + string.Join(" ", left.Distinct().Take(5)) : ". Say what at least one layer is."));
        if (fit && used.Count > 0) Fit(m, used, boundaries.Count > 0);
        return (ModelFile.Validate(m), new JsonObject
        {
            ["made"] = new JsonObject(made.Select(x => new KeyValuePair<string, JsonNode?>(x.Key, x.Value))),
            ["not_used"] = new JsonArray(left.Distinct().Take(40).Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()),
        });

        void Add(string label, string type, List<double[]> points, string? material)
        {
            var list = (JsonArray)m["structures"]!;
            var n = list.OfType<JsonObject>().Count(s => s["type"]?.ToString() == type) + 1;
            var id = ids.New(type == "polygon" ? "poly" : type);
            var s = new JsonObject { ["id"] = id, ["type"] = type, ["name"] = label + " " + n, ["points"] = Points(points), ["material"] = material };
            if (type == "plate") s["interfaces"] = true;
            if (type == "lineload") { s["qx"] = 0; s["qy"] = -10; if (made.GetValueOrDefault("line load") == 0) left.Add("Loads come in at 10 kN/m/m downwards: set their values."); }
            list.Add(s);
            if (type != "polygon" && m["phases"] is JsonArray { Count: > 0 } ph && ph[0] is JsonObject p0) (p0["active"] as JsonObject ?? (JsonObject)(p0["active"] = new JsonObject()))[id] = false;
            var key = type == "polygon" ? label.ToLowerInvariant() : type == "lineload" ? "line load" : type;
            made[key] = made.GetValueOrDefault(key) + 1;
        }
    }

    /// <summary>Lines that meet end to end are one line; one that comes back to its start is closed.</summary>
    internal static List<(List<double[]> Points, bool Closed)> Join(List<(List<double[]> Points, bool Closed)> lines)
    {
        const double near = 0.002;
        static bool Same(double[] a, double[] b) => Math.Abs(a[0] - b[0]) <= near && Math.Abs(a[1] - b[1]) <= near;
        var done = lines.Where(l => l.Closed).ToList();
        var open = lines.Where(l => !l.Closed && l.Points.Count > 1).Select(l => l.Points.ToList()).ToList();
        // Ends in a grid of the tolerance, so a drawing of thousands of lines joins at once. A point where three or more meet stays an end.
        static (long, long) Key(double[] p) => ((long)Math.Round(p[0] / near / 2), (long)Math.Round(p[1] / near / 2));
        var ends = new Dictionary<(long, long), List<int>>();
        IEnumerable<int> At(double[] p)
        {
            var (kx, ky) = Key(p);
            for (var i = -1; i <= 1; i++) for (var j = -1; j <= 1; j++)
                if (ends.TryGetValue((kx + i, ky + j), out var list)) foreach (var k in list) if (Same(open[k][0], p) || Same(open[k][^1], p)) yield return k;
        }
        for (var i = 0; i < open.Count; i++) foreach (var p in new[] { open[i][0], open[i][^1] }) { var k = Key(p); if (!ends.TryGetValue(k, out var l)) ends[k] = l = []; l.Add(i); }
        var taken = new bool[open.Count];
        for (var i = 0; i < open.Count; i++)
        {
            if (taken[i]) continue;
            taken[i] = true;
            var chain = open[i].ToList();
            for (var side = 0; side < 2; side++)
            {
                while (!(chain.Count > 2 && Same(chain[0], chain[^1])))
                {
                    var tip = chain[^1];
                    var meet = At(tip).Distinct().ToList();
                    var next = meet.Where(k => !taken[k]).ToList();
                    if (next.Count != 1 || meet.Count > 2) break;
                    taken[next[0]] = true;
                    var add = open[next[0]];
                    chain.AddRange(Same(add[0], tip) ? add.Skip(1) : Enumerable.Reverse(add).Skip(1));
                }
                chain.Reverse();
            }
            var closed = chain.Count > 3 && Same(chain[0], chain[^1]);
            if (closed) chain.RemoveAt(chain.Count - 1);
            done.Add((chain, closed));
        }
        return done;
    }

    private static List<double[]> Clean(IEnumerable<double[]> points)
    {
        var o = new List<double[]>();
        foreach (var p in points) if (o.Count == 0 || Math.Abs(p[0] - o[^1][0]) > 1e-4 || Math.Abs(p[1] - o[^1][1]) > 1e-4) o.Add(p);
        if (o.Count > 2 && Math.Abs(o[0][0] - o[^1][0]) < 1e-4 && Math.Abs(o[0][1] - o[^1][1]) < 1e-4) o.RemoveAt(o.Count - 1);
        return o;
    }

    /// <summary>
    /// Boundaries between soils become boreholes: one at each corner of any boundary, with every boundary's level there.
    /// The highest is the ground, the lowest the bottom of the model.
    /// </summary>
    private static void SoilFrom(JsonObject m, List<List<double[]>> lines, Ids ids, List<string> left, Dictionary<string, int> made)
    {
        if (lines.Count < 2) { left.Add("Soil layers need at least two boundaries: the ground and the bottom of the model. They were left out."); return; }
        double x0 = lines.Min(l => l[0][0]), x1 = lines.Max(l => l[^1][0]);
        static double Level(List<double[]> l, double x)
        {
            if (x <= l[0][0]) return l[0][1];
            for (var i = 0; i + 1 < l.Count; i++) if (x <= l[i + 1][0]) { var w = l[i + 1][0] - l[i][0]; return w < 1e-9 ? l[i + 1][1] : l[i][1] + (l[i + 1][1] - l[i][1]) * (x - l[i][0]) / w; }
            return l[^1][1];
        }
        var sorted = lines.OrderByDescending(l => Enumerable.Range(0, 21).Average(i => Level(l, x0 + (x1 - x0) * i / 20.0))).ToList();
        var xs = lines.SelectMany(l => l.Select(p => p[0])).Append(x0).Append(x1).OrderBy(x => x).ToList();
        var at = new List<double>();
        foreach (var x in xs) if (at.Count == 0 || x - at[^1] > 0.05) at.Add(x);
        // Corners in a line with their neighbours on every boundary add nothing.
        for (var i = at.Count - 2; i > 0; i--)
        {
            var t = (at[i] - at[i - 1]) / (at[i + 1] - at[i - 1]);
            if (sorted.All(l => Math.Abs(Level(l, at[i]) - (Level(l, at[i - 1]) * (1 - t) + Level(l, at[i + 1]) * t)) < 0.005)) at.RemoveAt(i);
        }
        const int most = 60;
        if (at.Count > most)
        {
            left.Add($"The boundaries have {at.Count} corners; {most} boreholes, evenly spread, follow them.");
            at = Enumerable.Range(0, most).Select(i => x0 + (x1 - x0) * i / (most - 1.0)).ToList();
        }
        var mats = new List<string>();
        var list = (JsonArray)m["materials"]!;
        var soils = list.OfType<JsonObject>().Where(q => (q["kind"]?.ToString() ?? "soil") == "soil").Select(q => q["id"]!.ToString()).ToList();
        for (var i = 0; i < sorted.Count - 1; i++)
        {
            if (i < soils.Count) { mats.Add(soils[i]); continue; }
            var id = ids.New("m_");
            list.Add(new JsonObject { ["id"] = id, ["kind"] = "soil", ["name"] = "Soil " + (i + 1), ["model"] = "Mohr-Coulomb", ["drainage"] = "Drained", ["gammaUnsat"] = 17, ["gammaSat"] = 20, ["E"] = 20000, ["nu"] = 0.3, ["c"] = 2, ["phi"] = 30, ["psi"] = 0, ["kx"] = 1, ["ky"] = 1, ["Rinter"] = 0.67 });
            mats.Add(id);
            left.Add("Layers without a soil of their own have example values: set the real ones in Materials.");
        }
        double? head = (m["boreholes"] as JsonArray)?.OfType<JsonObject>().Select(b => ModelChecks.Num(b, "head")).FirstOrDefault(h => h is not null);
        var holes = new JsonArray();
        var crossed = false;
        foreach (var x in at)
        {
            var levels = sorted.Select(l => Level(l, x)).ToList();
            for (var i = 1; i < levels.Count; i++) if (levels[i] > levels[i - 1]) { crossed |= levels[i] > levels[i - 1] + 0.01; levels[i] = levels[i - 1]; }
            holes.Add(new JsonObject
            {
                ["id"] = "bh" + (holes.Count + 1), ["name"] = "BH-" + (holes.Count + 1), ["x"] = Math.Round(x, 3), ["y"] = 0, ["top"] = Math.Round(levels[0], 3), ["head"] = head,
                ["layers"] = new JsonArray(Enumerable.Range(1, levels.Count - 1).Select(i => (JsonNode)new JsonObject { ["bottom"] = Math.Round(levels[i], 3), ["material"] = mats[i - 1] }).ToArray()),
            });
        }
        if (crossed) left.Add("Some boundaries cross: the lower one was held at the upper one there.");
        if ((m["boreholes"] as JsonArray)?.Count > 0) left.Add("The boreholes that were in the model were replaced by the drawing's.");
        m["boreholes"] = holes;
        made["soil layer"] = sorted.Count - 1;
        made["borehole"] = holes.Count;
        var c = (JsonObject)m["contour"]!;
        c["xmin"] = Math.Round(x0, 3); c["xmax"] = Math.Round(x1, 3);
        c["ymin"] = Math.Round(sorted[^1].Min(p => p[1]), 3); c["ymax"] = Math.Round(sorted[0].Max(p => p[1]), 3);
    }

    private static void Fit(JsonObject m, List<double[]> used, bool soil)
    {
        var c = m["contour"] as JsonObject ?? new JsonObject();
        double Get(string k, double d) => ModelChecks.Num(c, k) ?? d;
        if (!soil)
        {
            c["xmin"] = Math.Min(Get("xmin", 0), used.Min(p => p[0])); c["xmax"] = Math.Max(Get("xmax", 0), used.Max(p => p[0]));
            c["ymin"] = Math.Min(Get("ymin", 0), used.Min(p => p[1]));
        }
        c["ymax"] = Math.Max(Get("ymax", 0), used.Max(p => p[1]));
        if (c.Parent is null) m["contour"] = c;
    }

    private static JsonArray Points(IEnumerable<double[]> points) => new(points.Select(p => (JsonNode)new JsonArray(p[0], p[1])).ToArray());

    private static string? Material(JsonObject m, string type, Ids ids)
    {
        var kind = type is "plate" or "anchor" or "geogrid" or "embedded" ? type : null;
        if (kind is null) return null;
        var list = (JsonArray)m["materials"]!;
        if (list.OfType<JsonObject>().FirstOrDefault(q => q["kind"]?.ToString() == kind) is { } have) return have["id"]!.ToString();
        var id = ids.New("m_");
        list.Add(kind switch
        {
            "plate" => new JsonObject { ["id"] = id, ["kind"] = kind, ["name"] = "Plate 1", ["EA"] = 1.2e7, ["EI"] = 1.6e5, ["w"] = 8.3, ["nu"] = 0.15 },
            "anchor" => new JsonObject { ["id"] = id, ["kind"] = kind, ["name"] = "Anchor 1", ["EA"] = 2e5, ["Lspacing"] = 2.5 },
            "geogrid" => new JsonObject { ["id"] = id, ["kind"] = kind, ["name"] = "Geogrid 1", ["EA"] = 1e5 },
            _ => new JsonObject { ["id"] = id, ["kind"] = kind, ["name"] = "Embedded beam 1", ["E"] = 3e7, ["gamma"] = 24, ["diameter"] = 0.6, ["Lspacing"] = 2.5, ["Tskin_start"] = 100, ["Tskin_end"] = 100, ["Fmax"] = 1000 },
        });
        return id;
    }

    /// <summary>New ids that no object of the model has.</summary>
    internal sealed class Ids(JsonObject m)
    {
        private readonly HashSet<string> _taken = new[] { "materials", "boreholes", "structures", "waterlevels", "phases", "multipliers" }
            .SelectMany(k => (m[k] as JsonArray)?.OfType<JsonObject>() ?? []).Select(o => o["id"]?.ToString() ?? "").ToHashSet(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _next = [];

        public string New(string prefix)
        {
            var n = _next.GetValueOrDefault(prefix, 1);
            while (!_taken.Add(prefix + n)) n++;
            _next[prefix] = n + 1;
            return prefix + n;
        }
    }

    // ---- Excel -------------------------------------------------------------------------------------------------------

    // Heading words (letters and digits only, lower case) and the value each gives.
    private static readonly (string Key, string[] Words)[] HoleHeads =
    [
        ("name", ["borehole", "boreholeid", "bh", "hole", "holeid", "locaid", "borelog", "boreholeno"]), ("x", ["x", "easting", "chainage", "station", "distance", "locanate"]), ("y", ["y", "northing", "locanatn"]),
        ("top", ["groundlevel", "top", "topmm", "toplevel", "surfacelevel", "elevation", "gl", "locagl", "groundelevation"]), ("head", ["head", "waterlevel", "gwl", "groundwaterlevel", "groundwater", "watertable"]),
        ("waterdepth", ["waterdepth", "depthtowater", "depthofwater", "gwdepth", "groundwaterdepth"]),
        ("bottom", ["bottom", "bottomlevel", "baselevel", "layerbottom", "bottomelevation"]), ("depth", ["depth", "depthto", "bottomdepth", "depthbase", "basedepth", "to", "geolbase", "depthofbottom"]),
        ("thickness", ["thickness", "layerthickness"]), ("soil", ["soil", "material", "soiltype", "layer", "stratum", "soilname", "unit", "description", "geology", "geoldesc", "geolleg"]),
    ];

    private static readonly (string Key, string[] Words)[] SoilHeads =
    [
        ("name", ["name", "soil", "material", "soilname", "materialname", "stratum", "soiltype", "layer", "unit"]), ("model", ["model", "materialmodel", "soilmodel", "constitutivemodel"]), ("drainage", ["drainage", "drainagetype"]),
        ("gammaUnsat", ["gammaunsat", "γunsat", "unitweight", "gammadry", "bulkunitweight", "gamma", "γ", "gammaunsaturated"]), ("gammaSat", ["gammasat", "γsat", "saturatedunitweight", "gammasaturated"]),
        ("E", ["e", "eref", "youngsmodulus", "stiffness", "emodulus", "modulus"]), ("nu", ["nu", "ν", "poissonsratio", "poisson", "poissonratio", "v"]),
        ("c", ["c", "cref", "cohesion"]), ("phi", ["phi", "φ", "frictionangle", "friction", "angleoffriction"]), ("psi", ["psi", "ψ", "dilatancy", "dilatancyangle", "dilation"]), ("Su", ["su", "suref", "cu", "undrainedshearstrength", "undrainedstrength"]),
        ("E50", ["e50", "e50ref"]), ("Eoed", ["eoed", "eoedref"]), ("Eur", ["eur", "eurref"]), ("m", ["m", "power", "powerm"]), ("nuUR", ["nuur", "νur"]), ("G0", ["g0", "g0ref"]), ("gamma07", ["gamma07", "γ07"]),
        ("lambda", ["lambda", "λ", "lambdamodified"]), ("kappa", ["kappa", "κ", "kappamodified"]), ("mu", ["mu", "μ", "mumodified"]), ("kx", ["kx", "k", "permeability", "kh", "khorizontal"]), ("ky", ["ky", "kv", "kvertical"]),
        ("Rinter", ["rinter", "interface", "interfacefactor", "interfacestrength"]), ("K0", ["k0", "ko", "k0x"]),
        ("Einc", ["einc", "eincrement"]), ("cinc", ["cinc", "cincrement"]), ("Suinc", ["suinc", "cuinc", "suincrement"]), ("yref", ["yref", "referencelevel"]),
        ("sigmaci", ["sigmaci", "σci", "ucs"]), ("mi", ["mi"]), ("GSI", ["gsi"]), ("D", ["d", "disturbance", "disturbancefactor"]),
    ];

    private static readonly string[] Models = ["Linear elastic", "Mohr-Coulomb", "Hardening soil", "HS small", "Soft soil", "Soft soil creep", "Jointed rock", "Hoek-Brown"];
    private static readonly string[] Drainages = ["Drained", "Undrained A", "Undrained B", "Undrained C", "Non-porous"];

    private static string Bare(string s) => new(s.Split('[', '(')[0].Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static double? Number(string s)
    {
        s = s.Trim().Replace(" ", "");
        if (s.Contains(',') && !s.Contains('.')) s = Regex.IsMatch(s, @"^-?\d{1,3}(,\d{3})+$") ? s.Replace(",", "") : s.Replace(',', '.');
        else s = s.Replace(",", "");
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) ? d : null;
    }

    private static List<List<string>> CsvRows(string text)
    {
        var first = text.Split('\n')[0];
        var sep = first.Count(c => c == ';') > first.Count(c => c == ',') ? ';' : first.Contains('\t') && !first.Contains(',') ? '\t' : ',';
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (quoted) { if (ch == '"') { if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; } else quoted = false; } else cell.Append(ch); }
            else if (ch == '"') quoted = true;
            else if (ch == sep) { row.Add(cell.ToString()); cell.Clear(); }
            else if (ch == '\n') { row.Add(cell.ToString()); cell.Clear(); rows.Add(row); row = []; }
            else if (ch != '\r') cell.Append(ch);
        }
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row); }
        return rows;
    }

    /// <summary>
    /// Adds the boreholes and soils of a workbook (or CSV) to a copy of the model. Each sheet's headings say which it holds;
    /// the example workbook (<see cref="ExampleTable"/>) shows them. A soil of the same name is updated, not doubled.
    /// </summary>
    public static (JsonObject Model, JsonObject Report) AddTable(JsonObject model, string name, byte[] bytes)
    {
        var sheets = new List<List<List<string>>>();
        if (Path.GetExtension(name).ToLowerInvariant() is ".csv" or ".txt") sheets.Add(CsvRows(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF')));
        else
            ViaFile(bytes, ".xlsx", path =>
            {
                for (var i = 1; i <= 20; i++)
                {
                    try { sheets.Add(Xlsx.Read(path, i)); }
                    catch (InvalidDataException) when (i > 1) { break; }
                }
                return true;
            });
        var m = (JsonObject)model.DeepClone();
        var ids = new Ids(m);
        var left = new List<string>();
        int soils = 0, updated = 0, holes = 0, layers = 0;
        var found = sheets.Select(rows => (Rows: rows, Holes: Heads(rows, HoleHeads), Soils: Heads(rows, SoilHeads))).ToList();
        bool IsHoles((List<List<string>> Rows, (int Row, Dictionary<string, int> Col) Holes, (int Row, Dictionary<string, int> Col) Soils) s) =>
            s.Holes.Col.ContainsKey("soil") && s.Holes.Col.ContainsKey("name") && new[] { "bottom", "depth", "thickness" }.Any(s.Holes.Col.ContainsKey);
        bool IsSoils((List<List<string>> Rows, (int Row, Dictionary<string, int> Col) Holes, (int Row, Dictionary<string, int> Col) Soils) s) =>
            s.Soils.Col.ContainsKey("name") && s.Soils.Col.Keys.Count(k => k is not ("name" or "model" or "drainage")) >= 2;
        // Soils first, so the boreholes find them.
        foreach (var s in found.Where(s => !IsHoles(s) && IsSoils(s))) Soils(s.Rows, s.Soils);
        var table = found.Where(IsHoles).ToList();
        if (table.Count > 0) Holes(table[0].Rows, table[0].Holes);
        if (table.Count > 1) left.Add("More than one sheet has boreholes: only the first was used.");
        if (soils + updated + holes == 0)
            throw new InvalidDataException("No boreholes or soils were found. The headings must be in one row, such as Borehole, X, Ground level, Head, Bottom level, Soil for boreholes, and Name, Model, gammaUnsat, gammaSat, E, nu, c, phi for soils. Use the example workbook to see them.");
        return (ModelFile.Validate(m), new JsonObject
        {
            ["made"] = new JsonObject { ["borehole"] = holes, ["soil layer"] = layers, ["new soil"] = soils, ["updated soil"] = updated },
            ["not_used"] = new JsonArray(left.Distinct().Take(40).Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()),
        });

        static string Cell(List<string> row, Dictionary<string, int> col, string key) => col.TryGetValue(key, out var i) && i < row.Count ? row[i].Trim() : "";

        void Soils(List<List<string>> rows, (int Row, Dictionary<string, int> Col) h)
        {
            var list = (JsonArray)m["materials"]!;
            foreach (var row in rows.Skip(h.Row + 1))
            {
                var soil = Cell(row, h.Col, "name");
                if (soil.Length == 0) continue;
                var values = h.Col.Keys.Where(k => k is not ("name" or "model" or "drainage")).Select(k => (Key: k, Text: Cell(row, h.Col, k))).Where(x => x.Text.Length > 0).ToList();
                if (values.All(x => Number(x.Text) is null)) continue; // a row of units under the headings
                var mat = list.OfType<JsonObject>().FirstOrDefault(q => (q["kind"]?.ToString() ?? "soil") == "soil" && string.Equals(q["name"]?.ToString(), soil, StringComparison.OrdinalIgnoreCase));
                if (mat is null) { mat = new JsonObject { ["id"] = ids.New("m_"), ["kind"] = "soil", ["name"] = soil, ["model"] = "Mohr-Coulomb", ["drainage"] = "Drained", ["psi"] = 0, ["Rinter"] = 0.67 }; list.Add(mat); soils++; }
                else updated++;
                Word("model", Models); Word("drainage", Drainages);
                foreach (var (key, text) in values)
                    if (Number(text) is { } d) mat[key] = d; else left.Add($"{soil}: '{text}' is not a number for {key}.");
                if (mat["gammaSat"] is null && mat["gammaUnsat"] is { } g) { mat["gammaSat"] = g.DeepClone(); left.Add($"{soil}: no saturated unit weight given, so the other one is used for both."); }

                void Word(string key, string[] known)
                {
                    var text = Cell(row, h.Col, key);
                    if (text.Length == 0) return;
                    var hit = known.FirstOrDefault(k => Bare(k) == Bare(text)) ?? (key == "model" ? Bare(text) switch { "mc" => "Mohr-Coulomb", "hs" => "Hardening soil", "hss" or "hssmall" or "hardeningsoilsmall" => "HS small", "le" => "Linear elastic", "ss" => "Soft soil", "ssc" => "Soft soil creep", "hb" => "Hoek-Brown", "jr" => "Jointed rock", _ => null } : null);
                    if (hit is null) left.Add($"{soil}: {key} '{text}' is not one the Modeller has; '{mat[key]}' is kept."); else mat[key] = hit;
                }
            }
        }

        void Holes(List<List<string>> rows, (int Row, Dictionary<string, int> Col) h)
        {
            var read = new List<(string Name, double X, double Y, double Top, double? Head, List<(double Bottom, string Soil)> Layers)>();
            string last = "";
            foreach (var row in rows.Skip(h.Row + 1))
            {
                var hole = Cell(row, h.Col, "name");
                if (hole.Length == 0) hole = last; // the name is often written once, on the first layer
                var soil = Cell(row, h.Col, "soil");
                double? bottom = Number(Cell(row, h.Col, "bottom")), depth = Number(Cell(row, h.Col, "depth")), thick = Number(Cell(row, h.Col, "thickness"));
                if (hole.Length == 0 || (bottom ?? depth ?? thick) is null) continue;
                last = hole;
                var at = read.FindIndex(r => string.Equals(r.Name, hole, StringComparison.OrdinalIgnoreCase));
                if (at < 0)
                {
                    var top = Number(Cell(row, h.Col, "top")) ?? 0;
                    if (Number(Cell(row, h.Col, "x")) is null) left.Add($"{hole}: no X, so it was put at {F(read.Count * 20.0)}. Set the right place.");
                    var head = Number(Cell(row, h.Col, "head")) ?? (Number(Cell(row, h.Col, "waterdepth")) is { } wd ? top - Math.Abs(wd) : null);
                    read.Add((hole, Number(Cell(row, h.Col, "x")) ?? read.Count * 20.0, Number(Cell(row, h.Col, "y")) ?? 0, top, head, []));
                    at = read.Count - 1;
                }
                var r = read[at];
                var above = r.Layers.Count > 0 ? r.Layers[^1].Bottom : r.Top;
                var level = bottom ?? (depth is { } dd ? r.Top - Math.Abs(dd) : above - Math.Abs(thick!.Value));
                if (level > above + 1e-6) { left.Add($"{hole}: the layer '{soil}' ends above its top ({F(level)} over {F(above)}), so it was left out."); continue; }
                r.Layers.Add((level, soil.Length > 0 ? soil : "Soil"));
            }
            read.RemoveAll(r => r.Layers.Count == 0);
            if (read.Count == 0) return;
            // Every borehole of a Plaxis model has every layer, in one order; where a soil is missing its layer is 0 thick.
            var order = Order(read.Select(r => r.Layers.Select(l => l.Soil).ToList()).ToList(), out var clash);
            if (clash) left.Add("The boreholes do not have their soils in one order. Soils that change places are in the model more than once; check the layers.");
            var list = (JsonArray)m["materials"]!;
            string Mat(string soil)
            {
                var have = list.OfType<JsonObject>().FirstOrDefault(q => (q["kind"]?.ToString() ?? "soil") == "soil" && string.Equals(q["name"]?.ToString(), soil, StringComparison.OrdinalIgnoreCase));
                if (have is not null) return have["id"]!.ToString();
                var id = ids.New("m_");
                list.Add(new JsonObject { ["id"] = id, ["kind"] = "soil", ["name"] = soil, ["model"] = "Mohr-Coulomb", ["drainage"] = "Drained" });
                soils++;
                left.Add($"{soil}: the workbook has no values for it. Set them in Materials.");
                return id;
            }
            var mats = order.Select(Mat).ToList();
            if ((m["boreholes"] as JsonArray)?.Count > 0) left.Add("The boreholes that were in the model were replaced by the workbook's.");
            var outHoles = new JsonArray();
            foreach (var r in read)
            {
                var row = new JsonArray();
                double level = r.Top;
                var next = 0;
                for (var i = 0; i < order.Count; i++)
                {
                    if (next < r.Layers.Count && string.Equals(r.Layers[next].Soil, order[i], StringComparison.OrdinalIgnoreCase)) level = r.Layers[next++].Bottom;
                    row.Add(new JsonObject { ["bottom"] = Math.Round(level, 3), ["material"] = mats[i] });
                }
                outHoles.Add(new JsonObject { ["id"] = "bh" + (outHoles.Count + 1), ["name"] = r.Name, ["x"] = r.X, ["y"] = r.Y, ["top"] = r.Top, ["head"] = r.Head, ["layers"] = row });
            }
            // One bottom for the whole model, at the deepest borehole.
            var deepest = outHoles.OfType<JsonObject>().Min(b => ModelChecks.Num((JsonObject)((JsonArray)b["layers"]!)[^1]!, "bottom")!.Value);
            var shallow = 0;
            foreach (var b in outHoles.OfType<JsonObject>())
            {
                var ls = ((JsonArray)b["layers"]!).OfType<JsonObject>().ToList();
                if (ModelChecks.Num(ls[^1], "bottom") > deepest + 1e-6)
                {
                    shallow++;
                    // The soil the hole ended in goes on down; soils under it stay 0 thick at the bottom.
                    var end = ModelChecks.Num(ls[^1], "bottom")!.Value;
                    var i = ls.Count - 1;
                    while (i > 0 && Math.Abs(ModelChecks.Num(ls[i - 1], "bottom")!.Value - end) < 1e-9) i--;
                    for (; i < ls.Count; i++) ls[i]["bottom"] = deepest;
                }
            }
            if (shallow > 0) left.Add($"{shallow} borehole(s) end above the deepest one ({F(deepest)} m): their last soil was carried down to it.");
            m["boreholes"] = outHoles;
            holes = outHoles.Count; layers = order.Count;
            var c = m["contour"] as JsonObject ?? new JsonObject();
            double lo = read.Min(r => r.X), hi = read.Max(r => r.X);
            c["xmin"] = Math.Min(ModelChecks.Num(c, "xmin") ?? lo, lo); c["xmax"] = Math.Max(ModelChecks.Num(c, "xmax") ?? hi, hi);
            if (m["product"]?.ToString() == "3D") { c["ymin"] = Math.Min(ModelChecks.Num(c, "ymin") ?? 0, read.Min(r => r.Y)); c["ymax"] = Math.Max(ModelChecks.Num(c, "ymax") ?? 0, read.Max(r => r.Y)); c["zmin"] = deepest; }
            else { c["ymin"] = deepest; c["ymax"] = Math.Max(read.Max(r => r.Top), Structures(m)); }
        }
    }

    private static double Structures(JsonObject m) => ((m["structures"] as JsonArray)?.OfType<JsonObject>() ?? [])
        .SelectMany(s => (s["points"] as JsonArray)?.OfType<JsonArray>() ?? []).Select(p => p.Count > 1 ? ModelChecks.D(p[1]) ?? double.NegativeInfinity : double.NegativeInfinity).DefaultIfEmpty(double.NegativeInfinity).Max();

    /// <summary>The first of the top rows with the most known headings, and the column of each.</summary>
    private static (int Row, Dictionary<string, int> Col) Heads(List<List<string>> rows, (string Key, string[] Words)[] heads)
    {
        (int, Dictionary<string, int>) best = (0, []);
        for (var r = 0; r < Math.Min(rows.Count, 15); r++)
        {
            var col = new Dictionary<string, int>();
            for (var c = 0; c < rows[r].Count; c++)
            {
                var bare = Bare(rows[r][c]);
                if (bare.Length == 0) continue;
                foreach (var (key, words) in heads) if (words.Contains(bare)) { col.TryAdd(key, c); break; }
            }
            if (col.Count > best.Item2.Count) best = (r, col);
        }
        return best;
    }

    /// <summary>One order of layers that holds every borehole's own order, merged one borehole at a time.</summary>
    internal static List<string> Order(List<List<string>> holes, out bool repeats)
    {
        var all = new List<string>();
        foreach (var hole in holes.OrderByDescending(h => h.Count))
        {
            // The longest run of soils the two have in common stays put; the others slot in between.
            int n = all.Count, k = hole.Count;
            var len = new int[n + 1, k + 1];
            bool Eq(int i, int j) => string.Equals(all[i], hole[j], StringComparison.OrdinalIgnoreCase);
            for (var i = n - 1; i >= 0; i--) for (var j = k - 1; j >= 0; j--) len[i, j] = Eq(i, j) ? len[i + 1, j + 1] + 1 : Math.Max(len[i + 1, j], len[i, j + 1]);
            var merged = new List<string>();
            int a = 0, b = 0;
            while (a < n || b < k)
            {
                if (a < n && b < k && Eq(a, b)) { merged.Add(all[a]); a++; b++; }
                else if (b >= k || (a < n && len[a + 1, b] >= len[a, b + 1])) merged.Add(all[a++]);
                else merged.Add(hole[b++]);
            }
            all = merged;
        }
        // The same soil twice in one hole is a real repeat; more often than that in the model means holes disagree.
        repeats = all.GroupBy(s => s, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > holes.Max(h => h.Count(s => string.Equals(s, g.Key, StringComparison.OrdinalIgnoreCase))));
        return all;
    }

    /// <summary>The example workbook: the headings the import knows, with made-up values.</summary>
    public static byte[] ExampleTable()
    {
        using var ms = new MemoryStream();
        OfficeXlsx.Row Row(params object?[] cells) => new(cells);
        OfficeXlsx.Write(ms, "Boreholes and soils",
        [
            new("Boreholes", "", ["Borehole", "X [m]", "Y [m]", "Ground level [m]", "Head [m]", "Bottom level [m]", "Soil"],
                [Row("BH-1", 0, 0, 0, -2, -3, "Fill"), Row("BH-1", 0, 0, 0, -2, -12, "Sand"), Row("BH-1", 0, 0, 0, -2, -25, "Clay"), Row("BH-2", 50, 0, 0.5, -1.5, -2, "Fill"), Row("BH-2", 50, 0, 0.5, -1.5, -25, "Clay")], [], [], false),
            new("Soils", "", ["Name", "Model", "Drainage", "gammaUnsat [kN/m3]", "gammaSat [kN/m3]", "E [kN/m2]", "nu", "c [kN/m2]", "phi [deg]", "psi [deg]", "E50 [kN/m2]", "Eoed [kN/m2]", "Eur [kN/m2]", "m", "kx [m/day]", "ky [m/day]", "Rinter"],
                [Row("Fill", "Mohr-Coulomb", "Drained", 17, 19, 10000, 0.3, 1, 28, 0, null, null, null, null, 1, 1, 0.67), Row("Sand", "Hardening soil", "Drained", 18, 20, null, null, 1, 33, 3, 30000, 30000, 90000, 0.5, 1, 1, 0.7),
                 Row("Clay", "Mohr-Coulomb", "Undrained A", 18, 19, 12000, 0.3, 8, 24, 0, null, null, null, null, 0.0001, 0.0001, 0.6)], [], [], true),
        ], new DateTime(2026, 1, 1));
        return ms.ToArray();
    }

    private static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
}
