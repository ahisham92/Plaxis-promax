using System.Globalization;
using System.Text.Json.Nodes;

namespace PlaxisProMax.Modeller;

/// <summary>
/// Ready-made models: a short form (width, depth, soil values...) becomes a whole Modeller model with its phases, for
/// the jobs done most often. Each form comes filled in with example values so it can be tried at once; the soil values
/// are examples, never advice, and the form says so. Nothing here uses Plaxis.
/// </summary>
public static class ReadyModels
{
    /// <param name="Choices">For a pick list: the values to choose from (Default is then one of them).</param>
    public sealed record Field(string Key, string Label, string Unit, object Default, string Group, double Min = double.NegativeInfinity, double Max = double.PositiveInfinity, string[]? Choices = null);

    public sealed record Kind(string Id, string Name, string Product, string About, IReadOnlyList<Field> Fields);

    private const double Free = double.PositiveInfinity;

    private const string TwoLimits = "Short and long term (any licence)", DayByDay = "Day by day (Advanced licence)";

    private static Field[] Soil(double thickness, string upper, double e1, double c1, double phi1, string lower, double e2, double c2, double phi2, double bottom) =>
    [
        new("upperName", "Upper soil", "", upper, "Soil"),
        new("upperThickness", "Upper soil thickness", "m", thickness, "Soil", 0.1, Free),
        new("upperGamma", "Upper unit weight, dry / wet the same", "kN/m³", 18.0, "Soil", 5, 30),
        new("upperE", "Upper stiffness E'", "kN/m²", e1, "Soil", 1, Free),
        new("upperC", "Upper cohesion c'", "kN/m²", c1, "Soil", 0, Free),
        new("upperPhi", "Upper friction angle φ'", "°", phi1, "Soil", 0, 60),
        new("lowerName", "Lower soil", "", lower, "Soil"),
        new("lowerGamma", "Lower unit weight, dry / wet the same", "kN/m³", 20.0, "Soil", 5, 30),
        new("lowerE", "Lower stiffness E'", "kN/m²", e2, "Soil", 1, Free),
        new("lowerC", "Lower cohesion c'", "kN/m²", c2, "Soil", 0, Free),
        new("lowerPhi", "Lower friction angle φ'", "°", phi2, "Soil", 0, 60),
        new("bottom", "Depth of the model below ground", "m", bottom, "Soil", 1, Free),
    ];

    public static IReadOnlyList<Kind> Kinds { get; } =
    [
        new("excavation", "Supported excavation", "2D",
            "Half of a symmetric pit: a wall with interfaces, struts placed level by level, the water lowered inside, and a safety phase.",
            [
                new("width", "Full width of the pit", "m", 20.0, "Excavation", 1, Free), new("depth", "Depth of the pit", "m", 9.0, "Excavation", 0.5, Free),
                new("wallLength", "Wall length", "m", 16.0, "Excavation", 1, Free), new("wallThickness", "Wall thickness (concrete)", "m", 0.8, "Excavation", 0.1, 5),
                new("struts", "Levels of struts", "", 2, "Excavation", 0, 8), new("strutSpacing", "Strut spacing along the wall", "m", 4.0, "Excavation", 0.5, Free),
                new("strutEA", "Strut stiffness EA", "kN", 2.0e6, "Excavation", 1, Free),
                new("surcharge", "Load beside the pit", "kN/m²", 10.0, "Excavation", 0, Free), new("head", "Depth of the water table", "m", 3.0, "Excavation", 0, Free),
                .. Soil(8, "Medium dense sand", 30000, 1, 32, "Stiff clay", 45000, 15, 25, 35),
            ]),
        new("embankment", "Embankment on soft ground", "2D",
            "Half of a symmetric embankment built in lifts on soft ground, with its settlement and safety factor just after construction and in the long term. Or day by day, with waiting time after each lift, if the Plaxis licence has consolidation.",
            [
                new("height", "Height", "m", 4.0, "Embankment", 0.2, Free), new("crest", "Full width of the crest", "m", 16.0, "Embankment", 1, Free),
                new("slope", "Side slope, 1 vertical to", "horizontal", 2.0, "Embankment", 0.2, 20), new("lifts", "Lifts", "", 2, "Embankment", 1, 10),
                new("settlement", "Settlement of the soft soil", "", TwoLimits, "Embankment", Choices: [TwoLimits, DayByDay]),
                new("liftTime", "Day by day: time to place each lift", "day", 5.0, "Embankment", 0.01, Free), new("waitTime", "Day by day: waiting time after each lift", "day", 30.0, "Embankment", 0, Free),
                new("finalTime", "Day by day: time after the last lift", "day", 365.0, "Embankment", 0, Free),
                new("fillGamma", "Fill unit weight", "kN/m³", 19.0, "Embankment", 5, 30), new("fillE", "Fill stiffness E'", "kN/m²", 20000.0, "Embankment", 1, Free),
                new("fillC", "Fill cohesion c'", "kN/m²", 1.0, "Embankment", 0, Free), new("fillPhi", "Fill friction angle φ'", "°", 32.0, "Embankment", 0, 60),
                new("head", "Depth of the water table", "m", 1.0, "Embankment", 0, Free), new("k", "Upper soil permeability", "m/day", 0.001, "Embankment", 1e-9, Free),
                .. Soil(6, "Soft clay", 2500, 3, 23, "Dense sand", 60000, 1, 36, 15),
            ]),
        new("slope", "Slope stability", "2D",
            "A slope with its water table, started by gravity loading (K0 is for level ground), then its factor of safety.",
            [
                new("height", "Height", "m", 8.0, "Slope", 0.5, Free), new("slope", "Slope, 1 vertical to", "horizontal", 2.0, "Slope", 0.1, 20),
                new("surcharge", "Load behind the crest", "kN/m²", 0.0, "Slope", 0, Free),
                new("headCrest", "Depth of the water table at the crest side", "m", 5.0, "Slope", 0, Free), new("headToe", "Depth of the water table at the toe side", "m", 0.5, "Slope", 0, Free),
                .. Soil(10, "Silty clay", 15000, 8, 24, "Weathered rock", 150000, 40, 35, 20),
            ]),
        new("wall", "Retaining wall", "2D",
            "A concrete L wall: the base is dug out, the wall is cast, the fill is placed in lifts, the load comes on, then the factor of safety.",
            [
                new("height", "Height above the ground in front", "m", 5.0, "Wall", 0.5, Free), new("embed", "Depth of the base's underside below the ground", "m", 1.2, "Wall", 0.2, Free),
                new("stem", "Stem thickness", "m", 0.5, "Wall", 0.1, 5), new("baseThickness", "Base thickness", "m", 0.6, "Wall", 0.1, 5),
                new("toe", "Toe length", "m", 0.9, "Wall", 0, Free), new("heel", "Heel length", "m", 2.6, "Wall", 0, Free),
                new("lifts", "Lifts of fill", "", 3, "Wall", 1, 10), new("surcharge", "Load on the fill", "kN/m²", 10.0, "Wall", 0, Free),
                new("fillGamma", "Fill unit weight", "kN/m³", 19.0, "Wall", 5, 30), new("fillE", "Fill stiffness E'", "kN/m²", 30000.0, "Wall", 1, Free),
                new("fillPhi", "Fill friction angle φ'", "°", 34.0, "Wall", 0, 60), new("head", "Depth of the water table", "m", 5.0, "Wall", 0, Free),
                .. Soil(5, "Stiff clay", 30000, 10, 26, "Dense sand", 60000, 1, 36, 15),
            ]),
        new("footing", "Footing", "2D",
            "A strip or round footing in a shallow pit, half of it by symmetry: the working load, then a higher load for a check on its reserve.",
            [
                new("shape", "Shape", "", "Strip", "Footing", Choices: ["Strip", "Round"]), new("width", "Width or diameter", "m", 2.5, "Footing", 0.1, Free),
                new("depth", "Depth of the underside", "m", 1.0, "Footing", 0, Free), new("thickness", "Thickness (concrete)", "m", 0.6, "Footing", 0.05, 10),
                new("load", "Working pressure", "kN/m²", 150.0, "Footing", 0.1, Free), new("factor", "Higher load, times the working load", "", 1.5, "Footing", 1, 20),
                new("head", "Depth of the water table", "m", 3.0, "Footing", 0, Free),
                .. Soil(4, "Medium dense sand", 30000, 1, 32, "Stiff clay", 40000, 15, 25, 15),
            ]),
        new("pit3d", "Supported pit in 3D", "3D",
            "A rectangular pit with a wall on each side, dug in stages, with a load beside it.",
            [
                new("length", "Length (x)", "m", 20.0, "Pit", 1, Free), new("width", "Width (y)", "m", 14.0, "Pit", 1, Free), new("depth", "Depth", "m", 8.0, "Pit", 0.5, Free),
                new("stages", "Stages of excavation", "", 2, "Pit", 1, 8), new("wallLength", "Wall depth", "m", 14.0, "Pit", 1, Free), new("wallThickness", "Wall thickness (concrete)", "m", 0.8, "Pit", 0.1, 5),
                new("surcharge", "Load beside the pit", "kN/m²", 20.0, "Pit", 0, Free), new("head", "Depth of the water table", "m", 4.0, "Pit", 0, Free),
                .. Soil(10, "Medium dense sand", 30000, 1, 32, "Stiff clay", 45000, 15, 25, 30),
            ]),
    ];

    /// <summary>The kinds and their forms, for the page and the chat.</summary>
    public static JsonArray Describe() => new(Kinds.Select(k => (JsonNode)new JsonObject
    {
        ["id"] = k.Id, ["name"] = k.Name, ["product"] = k.Product, ["about"] = k.About,
        ["fields"] = new JsonArray(k.Fields.Select(f => (JsonNode)new JsonObject
        {
            ["key"] = f.Key, ["label"] = f.Label, ["unit"] = f.Unit, ["group"] = f.Group,
            ["value"] = f.Default switch { string s => JsonValue.Create(s), int i => JsonValue.Create(i), _ => JsonValue.Create((double)f.Default) },
            ["whole"] = f.Default is int, ["choices"] = f.Choices is null ? null : new JsonArray(f.Choices.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray()),
        }).ToArray()),
    }).ToArray());

    /// <summary>Makes the model. Values left out keep the form's example; a value out of its range is refused by its name.</summary>
    public static JsonObject Make(string id, JsonObject? values, string? title = null)
    {
        var kind = Kinds.FirstOrDefault(k => string.Equals(k.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("There is no ready-made model called '" + id + "'. There are: " + string.Join(", ", Kinds.Select(k => k.Id)) + ".");
        foreach (var key in values?.Select(v => v.Key) ?? [])
            if (kind.Fields.All(f => f.Key != key)) throw new ArgumentException($"'{kind.Name}' has no value called '{key}'. It has: {string.Join(", ", kind.Fields.Select(f => f.Key))}.");
        var v = new Values(kind, values);
        var model = kind.Id switch
        {
            "excavation" => Excavation(v), "embankment" => Embankment(v), "slope" => Slope(v), "wall" => Wall(v), "footing" => Footing(v), _ => Pit3D(v),
        };
        model["title"] = string.IsNullOrWhiteSpace(title) ? kind.Name : title.Trim();
        return ModelFile.Validate(model);
    }

    private sealed class Values(Kind kind, JsonObject? given)
    {
        public double this[string key]
        {
            get
            {
                var f = kind.Fields.First(x => x.Key == key);
                var value = given?[key] is { } n ? ModelChecks.D(n) ?? throw new ArgumentException($"'{f.Label}' is not a number.") : Convert.ToDouble(f.Default, CultureInfo.InvariantCulture);
                if (value < f.Min || value > f.Max) throw new ArgumentException($"'{f.Label}' must be " + (double.IsPositiveInfinity(f.Max) ? $"{f.Min:0.###} or more" : $"from {f.Min:0.###} to {f.Max:0.###}") + $"; it is {value.ToString("0.###", CultureInfo.InvariantCulture)}.");
                return f.Default is int ? Math.Round(value) : value;
            }
        }

        public int Whole(string key) => (int)this[key];

        public string Text(string key)
        {
            var f = kind.Fields.First(x => x.Key == key);
            var text = given?[key]?.ToString() is { Length: > 0 } s ? s.Trim() : (string)f.Default;
            if (f.Choices is null) return text;
            return f.Choices.FirstOrDefault(c => string.Equals(c, text, StringComparison.OrdinalIgnoreCase)) ?? throw new ArgumentException($"'{f.Label}' must be one of: {string.Join(", ", f.Choices)}.");
        }
    }

    // ---- The models --------------------------------------------------------------------------------------------------

    private static JsonObject Excavation(Values v)
    {
        double x = v["width"] / 2, d = v["depth"], L = v["wallLength"], t = v["wallThickness"], head = -v["head"];
        var n = v.Whole("struts");
        Need(L > d, "The wall must be longer than the pit is deep.");
        Need(v["bottom"] > L, "The model must go deeper than the wall.");
        var b = new Draft("2D", 0, Math.Ceiling(x + Math.Max(4 * d, 2 * L)), -v["bottom"], 0);
        b.Soils(v, head);
        b.Concrete("m_wall", "Wall " + F(t) + " m", t);
        b.Add("wall", "plate", "Wall", [[x, 0], [x, -L]], "m_wall")["interfaces"] = true;
        if (v["surcharge"] > 0) b.Load("q", "Load beside the pit", [[x + 1, 0], [x + 11, 0]], v["surcharge"]);
        // Strut levels: the first a metre down (or less in a shallow pit), the last above the bottom. Each is placed from half a metre below it.
        var first = Math.Min(1.0, d / (n + 1));
        var below = Math.Min(0.5, first / 2);
        var levels = Enumerable.Range(0, n).Select(i => R(first + (d - first) * i / Math.Max(n, 1))).ToList();
        var digs = levels.Select(z => R(z + below)).Append(d).ToList();
        if (n > 0) b.Material(new() { ["id"] = "m_strut", ["kind"] = "anchor", ["name"] = "Strut", ["colour"] = "#7C3AED", ["EA"] = v["strutEA"], ["Lspacing"] = v["strutSpacing"] });
        for (var i = 0; i < n; i++)
        {
            var s = b.Add("strut" + (i + 1), "fixedanchor", "Strut " + (i + 1), [[x, -levels[i]]], "m_strut");
            s["angle"] = 180; s["length"] = R(x);
        }
        double top = 0;
        for (var i = 0; i < digs.Count; i++) { b.Box("exc" + (i + 1), "Excavation " + (i + 1), 0, -digs[i], x, -top); top = digs[i]; }

        b.Phase("Wall" + (v["surcharge"] > 0 ? " and load" : ""), on: v["surcharge"] > 0 ? ["wall", "q"] : ["wall"]);
        for (var i = 0; i < digs.Count; i++)
        {
            var dry = -digs[i] < head;
            if (dry) b.Water("wl" + (i + 1), "Water lowered to " + F(-digs[i]) + " m", [[0, -digs[i]], [x, -digs[i]], [R(x + 0.1), head], [b.XMax, head]]);
            b.Phase("Excavate to " + F(-digs[i]) + " m" + (dry ? ", lower water" : ""), off: ["exc" + (i + 1)], water: dry ? "wl" + (i + 1) : null);
            if (i < n) b.Phase("Strut " + (i + 1), on: ["strut" + (i + 1)]);
        }
        b.Phase("Factor of safety", "Safety");
        b.Refine("wall", 0.5);
        return b.Model;
    }

    private static JsonObject Embankment(Values v)
    {
        double h = v["height"], crest = v["crest"] / 2, s = v["slope"], head = -v["head"];
        var lifts = v.Whole("lifts");
        var toe = crest + s * h;
        var b = new Draft("2D", 0, Math.Ceiling(toe + Math.Max(3 * v["bottom"], 2 * toe)), -v["bottom"], h);
        b.Soils(v, head, upperDrainage: "Undrained A", upperK: v["k"]);
        b.Material(SoilSet("m_fill", "Fill", "#B98E6E", v["fillGamma"], v["fillE"], v["fillC"], v["fillPhi"]));
        double z = 0;
        for (var i = 1; i <= lifts; i++)
        {
            var top = R(h * i / lifts);
            b.Add("lift" + i, "polygon", "Lift " + i, [[0, z], [R(toe - s * z), z], [R(toe - s * top), top], [0, top]], "m_fill");
            b.OffAtStart("lift" + i);
            z = top;
        }
        if (v.Text("settlement") == TwoLimits)
        {
            // No consolidation: the two ends of it. First the fill goes up with no time for the water to leave the soft soil;
            // then, from the start again, the same fill with the water free to leave.
            for (var i = 1; i <= lifts; i++) b.Phase("Lift " + i, on: ["lift" + i]);
            b.Phase("Factor of safety, end of construction", "Safety");
            void LongTerm() => ((JsonObject)((JsonArray)b.Model["phases"]!)[^1]!)["settings"] = new JsonObject { ["ignore_undrained"] = true };
            b.Phase("Whole embankment, long term", on: Enumerable.Range(1, lifts).Select(i => "lift" + i), from: "p0"); LongTerm();
            b.Phase("Factor of safety, long term", "Safety"); LongTerm();
            return b.Model;
        }
        for (var i = 1; i <= lifts; i++)
        {
            b.Phase("Lift " + i, "Consolidation", on: ["lift" + i], time: v["liftTime"]);
            if (v["waitTime"] > 0) b.Phase("Wait after lift " + i, "Consolidation", time: v["waitTime"]);
        }
        var end = b.Last;
        if (v["finalTime"] > 0) b.Phase("Settlement after the last lift", "Consolidation", time: v["finalTime"]);
        // The least safe moment is when the fill is up and the water pressure has not yet gone.
        b.Phase("Factor of safety, end of construction", "Safety", from: v["waitTime"] > 0 ? "p" + (2 * lifts - 1) : end);
        if (v["finalTime"] > 0) b.Phase("Factor of safety, long term", "Safety", from: "p" + (v["waitTime"] > 0 ? 2 * lifts + 1 : lifts + 1));
        return b.Model;
    }

    private static JsonObject Slope(Values v)
    {
        double h = v["height"], run = v["slope"] * h, back = Math.Ceiling(Math.Max(1.5 * h, 10)), xc = back, xt = R(back + run);
        var b = new Draft("2D", 0, Math.Ceiling(xt + Math.Max(2 * h, 10)), -v["bottom"], h);
        var upper = h - v["upperThickness"]; // the soils' boundary is level, measured from the crest
        Need(upper > -v["bottom"], "The model must go deeper than the upper soil.");
        b.SoilSets(v);
        void Hole(int i, double x, double top, double head) => b.Hole("bh" + i, x, top, head, [(Math.Min(upper, top), "m_upper"), (-v["bottom"], "m_lower")]);
        Hole(1, 0, h, h - v["headCrest"]); Hole(2, xc, h, h - v["headCrest"]); Hole(3, xt, 0, -v["headToe"]); Hole(4, b.XMax, 0, -v["headToe"]);
        // The boundary meets the slope between two boreholes: one more there keeps it level.
        if (upper > 0.01 && upper < h - 0.01) b.Hole("bh5", R(xc + run * (h - upper) / h), upper, h - v["headCrest"] + (-v["headToe"] - h + v["headCrest"]) * (h - upper) / h, [(upper, "m_upper"), (-v["bottom"], "m_lower")]);
        b.Initial("Gravity loading");
        if (v["surcharge"] > 0)
        {
            b.Load("q", "Load behind the crest", [[R(xc - Math.Min(10, back - 1)), h], [R(xc - 1), h]], v["surcharge"]);
            b.Phase("Load behind the crest", on: ["q"], reset: true);
        }
        b.Phase("Factor of safety", "Safety");
        return b.Model;
    }

    private static JsonObject Wall(Values v)
    {
        double h = v["height"], D = v["embed"], tb = v["baseThickness"], ts = v["stem"], toe = v["toe"], heel = v["heel"], back = Math.Ceiling(Math.Max(3 * h, 12));
        Need(D >= tb, "The base's underside must be at least the base's thickness below the ground.");
        double x0 = back, xs = R(x0 + toe), xe = R(xs + ts), xh = R(xe + heel), zb = -D, zt = R(tb - D);
        var b = new Draft("2D", 0, Math.Ceiling(xh + Math.Max(4 * h, 15)), -v["bottom"], h);
        b.Soils(v, -v["head"]);
        b.Material(SoilSet("m_fill", "Fill", "#B98E6E", v["fillGamma"], v["fillE"], 1, v["fillPhi"]));
        b.Material(new() { ["id"] = "m_concrete", ["kind"] = "soil", ["name"] = "Concrete", ["model"] = "Linear elastic", ["drainage"] = "Non-porous", ["colour"] = "#94A3B8", ["gammaUnsat"] = 25, ["gammaSat"] = 25, ["E"] = 3.0e7, ["nu"] = 0.2 });
        var dug = new List<string> { "base" };
        b.Box("base", "Base", x0, zb, xh, zt);
        var concrete = new List<string> { "base" };
        if (zt < 0)
        {
            b.Box("stemLow", "Stem below ground", xs, zt, xe, 0); dug.Add("stemLow"); concrete.Add("stemLow");
            if (toe > 0) { b.Box("toeFill", "Fill over the toe", x0, zt, xs, 0); dug.Add("toeFill"); }
            if (heel > 0) { b.Box("heelFill", "Fill over the heel", xe, zt, xh, 0); dug.Add("heelFill"); }
        }
        b.Box("stem", "Stem", xs, 0, xe, h, "m_concrete"); b.OffAtStart("stem");
        var lifts = v.Whole("lifts");
        for (var i = 1; i <= lifts; i++) { b.Box("fill" + i, "Fill " + i, xe, R(h * (i - 1) / lifts), b.XMax, R(h * i / lifts), "m_fill"); b.OffAtStart("fill" + i); }
        b.Add("faceFront", "interface", "Interface, front", [[xs, zt], [xs, 0]], null)["side"] = "positive";
        b.Add("faceBack", "interface", "Interface, back", [[xe, zt], [xe, h]], null)["side"] = "negative";
        b.Add("faceBase", "interface", "Interface, underside", [[x0, zb], [xh, zb]], null)["side"] = "negative";
        if (!(zt < 0)) b.Remove("faceFront");
        if (v["surcharge"] > 0) b.Load("q", "Load on the fill", [[R(xe + 0.5), h], [R(Math.Min(xe + 10.5, b.XMax)), h]], v["surcharge"]);
        b.Phase("Dig for the base", off: dug);
        var faces = zt < 0 ? new[] { "faceFront", "faceBack", "faceBase" } : ["faceBack", "faceBase"];
        b.Phase("Cast the wall", on: [.. concrete, "stem", .. faces], materials: concrete.ToDictionary(c => c, _ => "m_concrete"));
        var over = dug.Except(concrete).ToList();
        if (over.Count > 0) b.Phase("Fill over the base", on: over, materials: over.ToDictionary(c => c, _ => "m_fill"));
        for (var i = 1; i <= lifts; i++) b.Phase("Fill, lift " + i, on: ["fill" + i]);
        if (v["surcharge"] > 0) b.Phase("Load on the fill", on: ["q"]);
        b.Phase("Factor of safety", "Safety");
        return b.Model;
    }

    private static JsonObject Footing(Values v)
    {
        double r = v["width"] / 2, D = v["depth"], q = v["load"], t = v["thickness"];
        var b = new Draft("2D", 0, Math.Ceiling(Math.Max(10 * r, 2 * v["bottom"])), -v["bottom"], 0);
        Need(v["bottom"] > D + 2 * r, "The model must go deeper: at least the footing's width below its underside.");
        if (v.Text("shape") == "Round") b.Model["model"] = "axisymmetric";
        b.Soils(v, -v["head"]);
        b.Concrete("m_foot", "Footing " + F(t) + " m", t);
        b.Add("footing", "plate", "Footing", [[0, -D], [r, -D]], "m_foot");
        b.Load("q", "Pressure on the footing", [[0, -D], [r, -D]], q);
        if (D > 0) { b.Box("pit", "Pit", 0, -D, r, 0); b.Phase("Dig to " + F(-D) + " m", off: ["pit"]); }
        b.Phase("Footing", on: ["footing"]);
        b.Phase("Working load", on: ["q"], reset: true, loads: new() { ["q"] = new JsonObject { ["qy"] = -q } });
        if (v["factor"] > 1) b.Phase(F(v["factor"]) + " times the working load", loads: new() { ["q"] = new JsonObject { ["qy"] = R(-q * v["factor"]) } });
        b.Refine("footing", 0.35);
        return b.Model;
    }

    private static JsonObject Pit3D(Values v)
    {
        double lx = v["length"], ly = v["width"], d = v["depth"], L = v["wallLength"], away = Math.Ceiling(Math.Max(2.5 * d, 15));
        Need(L > d, "The wall must be deeper than the pit."); Need(v["bottom"] > L, "The model must go deeper than the wall.");
        double x0 = away, x1 = R(away + lx), y0 = away, y1 = R(away + ly);
        var b = new Draft("3D", 0, R(x1 + away), 0, R(y1 + away), -v["bottom"]);
        b.Soils(v, -v["head"]);
        b.Material(new() { ["id"] = "m_wall", ["kind"] = "plate", ["name"] = "Wall " + F(v["wallThickness"]) + " m", ["colour"] = "#5B6B7F", ["d"] = v["wallThickness"], ["E"] = 3.0e7, ["gamma"] = 7, ["nu"] = 0.15 });
        double[][] c = [[x0, y0, 0], [x1, y0, 0], [x1, y1, 0], [x0, y1, 0]];
        var walls = new List<string>();
        for (var i = 0; i < 4; i++) { b.Add("w" + (i + 1), "plate", "Wall " + (i + 1), [c[i], c[(i + 1) % 4]], "m_wall")["depth"] = L; walls.Add("w" + (i + 1)); }
        var stages = v.Whole("stages");
        for (var i = 0; i < stages; i++) b.Add("pit" + (i + 1), "polygon", "Pit, stage " + (i + 1), c.Select(p => new[] { p[0], p[1], R(-d * i / stages) }).ToArray(), null)["depth"] = R(d / stages);
        if (v["surcharge"] > 0) b.Add("q", "surfaceload", "Load beside the pit", [[R(x1 + 2), y0, 0], [R(x1 + 10), y0, 0], [R(x1 + 10), y1, 0], [R(x1 + 2), y1, 0]], null)["qz"] = -v["surcharge"];
        if (v["surcharge"] > 0) walls.Add("q");
        b.Phase("Walls" + (v["surcharge"] > 0 ? " and load" : ""), on: walls);
        for (var i = 1; i <= stages; i++) b.Phase("Excavate to " + F(R(-d * i / stages)) + " m", off: ["pit" + i]);
        b.Phase("Factor of safety", "Safety");
        return b.Model;
    }

    // ---- Putting a model together ------------------------------------------------------------------------------------

    private static void Need(bool ok, string why) { if (!ok) throw new ArgumentException(why); }

    private static double R(double v) => Math.Round(v, 3);

    private static string F(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    private static JsonObject SoilSet(string id, string name, string colour, double gamma, double e, double c, double phi, string drainage = "Drained", double k = 1) => new()
    {
        ["id"] = id, ["kind"] = "soil", ["name"] = name, ["model"] = "Mohr-Coulomb", ["drainage"] = drainage, ["colour"] = colour, ["gammaUnsat"] = gamma, ["gammaSat"] = gamma,
        ["E"] = e, ["nu"] = 0.3, ["c"] = c, ["phi"] = phi, ["psi"] = Math.Max(0, R(phi - 30)), ["kx"] = k, ["ky"] = k, ["Rinter"] = 0.67,
    };

    private sealed class Draft
    {
        public JsonObject Model { get; }
        public double XMax { get; }
        private readonly double _bottom;
        private int _phases = 1;
        public string Last { get; private set; } = "p0";

        public Draft(string product, double xmin, double xmax, double ymin, double ymax, double zmin = 0)
        {
            Model = ModelFile.Blank(product);
            var c = (JsonObject)Model["contour"]!;
            c["xmin"] = xmin; c["xmax"] = xmax; c["ymin"] = ymin; c["ymax"] = ymax;
            if (product == "3D") c["zmin"] = zmin;
            XMax = xmax;
            _bottom = product == "3D" ? zmin : ymin;
        }

        private JsonArray List(string key) => (JsonArray)Model[key]!;
        private JsonObject First => (JsonObject)List("phases")[0]!;

        public void Material(JsonObject m) => List("materials").Add(m);

        public void Concrete(string id, string name, double t) => Material(new()
        {
            ["id"] = id, ["kind"] = "plate", ["name"] = name, ["colour"] = "#5B6B7F", ["EA"] = Math.Round(3.0e7 * t), ["EI"] = Math.Round(3.0e7 * t * t * t / 12), ["w"] = R(7 * t), ["nu"] = 0.15,
        });

        public void SoilSets(Values v, string upperDrainage = "Drained", double upperK = 1)
        {
            Material(SoilSet("m_upper", v.Text("upperName"), "#E8C872", v["upperGamma"], v["upperE"], v["upperC"], v["upperPhi"], upperDrainage, upperK));
            Material(SoilSet("m_lower", v.Text("lowerName"), "#8FA9B8", v["lowerGamma"], v["lowerE"], v["lowerC"], v["lowerPhi"]));
        }

        /// <summary>Two level layers and the water table, from one borehole.</summary>
        public void Soils(Values v, double head, string upperDrainage = "Drained", double upperK = 1)
        {
            Need(v["upperThickness"] < -_bottom, "The model must go deeper than the upper soil.");
            SoilSets(v, upperDrainage, upperK);
            Hole("bh1", 0, 0, head, [(-v["upperThickness"], "m_upper"), (_bottom, "m_lower")]);
        }

        public void Hole(string id, double x, double top, double head, (double Bottom, string Material)[] layers) => List("boreholes").Add(new JsonObject
        {
            ["id"] = id, ["name"] = "BH-" + id[2..], ["x"] = x, ["y"] = 0, ["top"] = top, ["head"] = R(head),
            ["layers"] = new JsonArray(layers.Select(l => (JsonNode)new JsonObject { ["bottom"] = R(l.Bottom), ["material"] = l.Material }).ToArray()),
        });

        public JsonObject Add(string id, string type, string name, double[][] points, string? material)
        {
            var s = new JsonObject
            {
                ["id"] = id, ["type"] = type, ["name"] = name, ["material"] = material,
                ["points"] = new JsonArray(points.Select(p => (JsonNode)new JsonArray(p.Select(c => (JsonNode)JsonValue.Create(R(c))!).ToArray())).ToArray()),
            };
            List("structures").Add(s);
            if (type != "polygon") OffAtStart(id);
            return s;
        }

        public void Remove(string id)
        {
            List("structures").Remove(List("structures").First(s => s!["id"]!.ToString() == id));
            ((JsonObject)First["active"]!).Remove(id);
        }

        public void OffAtStart(string id) => First["active"]![id] = false;

        public void Box(string id, string name, double x0, double y0, double x1, double y1, string? material = null) => Add(id, "polygon", name, [[x0, y0], [x1, y0], [x1, y1], [x0, y1]], material);

        public void Load(string id, string name, double[][] points, double q) { var s = Add(id, "lineload", name, points, null); s["qx"] = 0; s["qy"] = -q; }

        public void Water(string id, string name, double[][] points) => List("waterlevels").Add(new JsonObject
        {
            ["id"] = id, ["name"] = name, ["points"] = new JsonArray(points.Select(p => (JsonNode)new JsonArray(p[0], p[1])).ToArray()),
        });

        public void Initial(string calc) => First["calc"] = calc;

        public void Refine(string id, double factor) => ((JsonArray)Model["mesh"]!["refine"]!).Add(new JsonObject { ["object"] = id, ["factor"] = factor });

        public void Phase(string name, string calc = "Plastic", IEnumerable<string>? on = null, IEnumerable<string>? off = null, double time = 0, string? water = null,
            bool reset = false, string? from = null, Dictionary<string, JsonObject>? loads = null, Dictionary<string, string>? materials = null)
        {
            var active = new JsonObject();
            foreach (var id in on ?? []) active[id] = true;
            foreach (var id in off ?? []) active[id] = false;
            var p = new JsonObject { ["id"] = "p" + _phases++, ["name"] = name, ["calc"] = calc, ["parent"] = from ?? Last, ["active"] = active };
            if (time > 0) p["time"] = time;
            if (water is not null) p["water"] = water;
            if (reset) p["reset_displacements"] = true;
            if (loads is not null) p["loads"] = new JsonObject(loads.Select(l => new KeyValuePair<string, JsonNode?>(l.Key, l.Value)));
            if (materials is not null) p["materials"] = new JsonObject(materials.Select(l => new KeyValuePair<string, JsonNode?>(l.Key, l.Value)));
            List("phases").Add(p);
            Last = p["id"]!.ToString();
        }
    }
}
