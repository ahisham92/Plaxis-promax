using System.Globalization;
using System.Text.Json.Nodes;

namespace PlaxisProMax.Modeller;

/// <summary>
/// Checks a Modeller model before it goes to Plaxis, so a calculation (and the licence time it takes) isn't spent on a
/// model Plaxis would refuse: missing materials, boreholes that disagree, objects outside the soil, phases that point
/// nowhere. Nothing here analyses the model; it only reads it.
/// </summary>
public static class ModelChecks
{
    public sealed record Finding(string Level, string Text, string? Object = null);

    private static readonly string[] Need = ["E"];
    private static readonly Dictionary<string, string[]> SoilNeeds = new(StringComparer.Ordinal)
    {
        ["Linear elastic"] = ["E", "nu"],
        ["Mohr-Coulomb"] = ["E", "nu", "c", "phi"],
        ["Hardening soil"] = ["E50", "Eoed", "Eur", "c", "phi"],
        ["HS small"] = ["E50", "Eoed", "Eur", "c", "phi", "G0", "gamma07"],
        ["Soft soil"] = ["lambda", "kappa", "phi"],
        ["Soft soil creep"] = ["lambda", "kappa", "mu", "phi"],
        ["Jointed rock"] = ["E1", "nu1", "E2", "nu2", "G2", "c_1", "phi_1", "dip_1"],
        ["Hoek-Brown"] = ["E", "nu", "sigmaci", "mi", "GSI", "D"],
    };
    private static readonly Dictionary<string, string[]> StructNeeds = new(StringComparer.Ordinal)
    {
        ["plate"] = ["EA", "EI"], ["anchor"] = ["EA"], ["geogrid"] = ["EA"], ["embedded"] = ["E", "diameter"],
    };
    private static readonly Dictionary<string, string> MatKind = new(StringComparer.Ordinal)
    {
        ["plate"] = "plate", ["anchor"] = "anchor", ["fixedanchor"] = "anchor", ["geogrid"] = "geogrid", ["embedded"] = "embedded", ["polygon"] = "soil", ["tunnel"] = "plate",
    };

    public static IReadOnlyList<Finding> Check(JsonObject m)
    {
        var f = new List<Finding>();
        void Error(string t, string? o = null) => f.Add(new("error", t, o));
        void Warn(string t, string? o = null) => f.Add(new("warning", t, o));
        void Info(string t, string? o = null) => f.Add(new("info", t, o));
        var d3 = Str(m, "product") == "3D";
        var mats = Items(m, "materials");
        var byId = mats.Where(x => Str(x, "id") is not null).GroupBy(x => Str(x, "id")!).ToDictionary(g => g.Key, g => g.First());

        // Contour
        var c = m["contour"] as JsonObject;
        double? xmin = Num(c, "xmin"), xmax = Num(c, "xmax");
        if (c is null || xmin is null || xmax is null || xmax <= xmin) Error("The soil contour has no width: set x min below x max (Project).");
        if (d3 && (Num(c, "ymin") is not { } y0 || Num(c, "ymax") is not { } y1 || y1 <= y0)) Error("The soil contour has no depth in y: set y min below y max (Project).");

        // Materials
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mat in mats)
        {
            var name = Str(mat, "name") ?? Str(mat, "id") ?? "?";
            var kind = Str(mat, "kind") ?? "soil";
            var needs = kind == "soil" ? (SoilNeeds.TryGetValue(Str(mat, "model") ?? "Mohr-Coulomb", out var n) ? n : Need) : StructNeeds.GetValueOrDefault(kind, []);
            if (kind == "plate" && d3) needs = ["E", "d"];
            var missing = needs.Where(k => Num(mat, k) is null).ToList();
            if (missing.Count > 0) Error($"Material '{name}' has no {string.Join(", ", missing)}.", Str(mat, "id"));
            if (kind == "soil")
            {
                if (Num(mat, "gammaUnsat") is null || Num(mat, "gammaSat") is null) Error($"Material '{name}' has no unit weight (γ unsat and γ sat).", Str(mat, "id"));
                else if (Num(mat, "gammaSat") < Num(mat, "gammaUnsat")) Warn($"Material '{name}': γ sat is below γ unsat.", Str(mat, "id"));
                if (Num(mat, "nu") is { } nu && (nu < 0 || nu >= 0.5)) Error($"Material '{name}': ν' must be from 0 to below 0.5.", Str(mat, "id"));
                if (Num(mat, "phi") is { } phi && (phi < 0 || phi > 60)) Warn($"Material '{name}': φ' = {F(phi)}° is unusual.", Str(mat, "id"));
                if (Str(mat, "model") == "Hoek-Brown" && (Num(mat, "GSI") is < 0 or > 100 || Num(mat, "D") is < 0 or > 1)) Error($"Material '{name}': GSI is from 0 to 100 and D from 0 to 1.", Str(mat, "id"));
                if (Str(mat, "model") == "Soft soil creep" && Num(mat, "mu") is { } mu && Num(mat, "kappa") is { } ka && Num(mat, "lambda") is { } la && !(mu < ka && ka < la)) Warn($"Material '{name}': μ* is normally below κ*, and κ* below λ*.", Str(mat, "id"));
                if (new[] { "Einc", "cinc", "Suinc" }.Any(k => Num(mat, k) is not null and not 0) && Num(mat, "yref") is null) Error($"Material '{name}' grows with depth but has no reference level (y ref).", Str(mat, "id"));
                if (Num(mat, "psi") is { } psi && Num(mat, "phi") is { } phi2 && psi > phi2) Error($"Material '{name}': ψ is larger than φ'.", Str(mat, "id"));
            }
        }

        // Boreholes and layers
        var holes = Items(m, "boreholes");
        if (holes.Count == 0) Error("There is no borehole. Add one in Soil mode: it gives the soil layers and the water head.");
        var counts = holes.Select(b => (b["layers"] as JsonArray)?.Count ?? 0).Distinct().ToList();
        if (counts.Count > 1) Error("The boreholes do not have the same number of layers. Every borehole needs every layer (a layer can be 0 thick).");
        foreach (var b in holes)
        {
            var name = Str(b, "name") ?? "borehole";
            var top = Num(b, "top") ?? 0;
            var layers = (b["layers"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            if (layers.Count == 0) Error($"{name} has no soil layers.", Str(b, "id"));
            var level = top;
            for (var i = 0; i < layers.Count; i++)
            {
                var bottom = Num(layers[i], "bottom");
                if (bottom is null) { Error($"{name}, layer {i + 1}: no bottom level.", Str(b, "id")); continue; }
                if (bottom > level + 1e-9) Error($"{name}, layer {i + 1}: its bottom ({F(bottom.Value)}) is above its top ({F(level)}).", Str(b, "id"));
                level = bottom.Value;
                var mid = Str(layers[i], "material");
                if (mid is null || !byId.TryGetValue(mid, out var lm)) Error($"{name}, layer {i + 1}: no soil material.", Str(b, "id"));
                else { used.Add(mid); if (Str(lm, "kind") is { } k && k != "soil") Error($"{name}, layer {i + 1}: '{Str(lm, "name")}' is not a soil material.", Str(b, "id")); }
            }
            if (xmin is not null && xmax is not null && (Num(b, "x") < xmin || Num(b, "x") > xmax)) Warn($"{name} is outside the soil contour.", Str(b, "id"));
            if (Num(b, "head") is { } head && layers.Count > 0 && head < level) Info($"{name}: the water head is below the bottom of the model, so the soil is dry.", Str(b, "id"));
        }
        if (!d3 && holes.Count > 0 && c is not null && Num(c, "ymin") is { } cy && holes.Any(b => ((b["layers"] as JsonArray)?.OfType<JsonObject>().LastOrDefault() is { } last) && Math.Abs((Num(last, "bottom") ?? cy) - cy) > 1e-6))
            Info("The bottom of the boreholes sets the bottom of the model; the contour's y min is not used.");

        // Structures
        var structs = Items(m, "structures");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in structs)
        {
            var id = Str(s, "id") ?? "";
            ids.Add(id);
            var type = Str(s, "type") ?? "";
            var name = Str(s, "name") ?? id;
            var pts = (s["points"] as JsonArray)?.OfType<JsonArray>().Select(p => p.Select(v => D(v) ?? 0).ToArray()).ToList() ?? [];
            int needPts = type switch { "pointload" or "fixedanchor" or "tunnel" or "hinge" => 1, "well" when d3 => 2, "polygon" or "surfdisp" or "surfaceload" => 3, _ => 2 };
            if (pts.Count < needPts) { Error($"'{name}' needs {needPts} point{(needPts == 1 ? "" : "s")}, it has {pts.Count}.", id); continue; }
            if (pts.Any(p => p.Length < (d3 ? 3 : 2))) { Error($"'{name}': each point needs {(d3 ? "x, y and z" : "x and y")}.", id); continue; }
            if (needPts == 2 && Dist(pts[0], pts[^1]) < 1e-6) Error($"'{name}' has no length.", id);
            if (type == "polygon" && !d3 && Math.Abs(Area(pts)) < 1e-9) Error($"'{name}' has no area.", id);
            if (MatKind.TryGetValue(type, out var kind))
            {
                var mid = Str(s, "material");
                if (mid is null) { if (type != "polygon") Error($"'{name}' has no material. Pick one in its properties.", id); }
                else if (!byId.TryGetValue(mid, out var sm)) Error($"'{name}': its material is not in the model.", id);
                else { used.Add(mid); if ((Str(sm, "kind") ?? "soil") != kind) Error($"'{name}': '{Str(sm, "name")}' is a {Str(sm, "kind")} material, not a {kind} one.", id); }
            }
            if (xmin is not null && xmax is not null && pts.Any(p => p[0] < xmin - 1e-6 || p[0] > xmax + 1e-6)) Warn($"'{name}' goes outside the soil contour.", id);
            if (d3 && type == "plate" && pts.Count == 2 && (Num(s, "depth") ?? 0) <= 0) Error($"'{name}': a wall plate needs a depth.", id);
            if (d3 && type == "polygon" && (Num(s, "depth") ?? 0) <= 0) Error($"'{name}': a soil volume needs a depth.", id);
            if (d3 && (type is "tunnel" or "drain" or "hinge")) Error($"'{name}': {type switch { "tunnel" => "tunnels", "drain" => "drains", _ => "hinges" }} are for 2D models only here. In 3D add them in Plaxis itself.", id);
            if (type == "tunnel" && !d3)
            {
                var radius = Num(s, "radius") ?? 0;
                if (radius <= 0) Error($"'{name}' has no radius.", id);
                else if (xmin is not null && xmax is not null && (pts[0][0] - radius < xmin || pts[0][0] + radius > xmax)) Warn($"'{name}' goes outside the soil contour.", id);
                else if (holes.Count > 0 && pts[0][1] + radius > holes.Max(h => Num(h, "top") ?? 0)) Warn($"'{name}' comes out of the ground.", id);
            }
            if (type == "hinge")
            {
                var joined = (s["plates"] as JsonArray)?.Select(x => x?.ToString()).ToList() ?? [];
                var plates = joined.Select(j => structs.FirstOrDefault(q => Str(q, "id") == j && Str(q, "type") == "plate")).ToList();
                if (joined.Count != 2 || joined[0] == joined[1] || plates.Any(q => q is null)) Error($"'{name}': pick the two plates it joins.", id);
                else if (plates.Any(q => !((q!["points"] as JsonArray)?.OfType<JsonArray>().Any(e => Dist(e.Select(v => D(v) ?? 0).ToArray(), pts[0]) < 0.01) ?? false))) Error($"'{name}' is not at an end of both plates it joins.", id);
                if (Str(s, "rotation") is "elastic" or "elastoplastic" && Num(s, "stiffness") is not > 0) Error($"'{name}' is a spring with no stiffness.", id);
                if (Str(s, "rotation") == "elastoplastic" && Num(s, "Mp") is not > 0) Error($"'{name}' can yield but has no Mp.", id);
            }
            if (type == "drain" && Num(s, "head") is null) Warn($"'{name}' has no head: give the level the drain keeps the water at.", id);
            if (type == "well" && Num(s, "Q") is not > 0) Error($"'{name}' has no discharge.", id);
            if (type is "linedisp" or "surfdisp" && Num(s, "ux") is null && Num(s, "uy") is null && Num(s, "uz") is null) Warn($"'{name}' prescribes nothing: give ux or uy (0 holds it still).", id);
            if (type == "lineload" && Num(s, "qx") is null && Num(s, "qy") is null && Num(s, "qz") is null) Warn($"'{name}' has no load value.", id);
        }
        foreach (var w in Items(m, "waterlevels"))
        {
            ids.Add(Str(w, "id") ?? "");
            if (((w["points"] as JsonArray)?.Count ?? 0) < 2) Error($"Water level '{Str(w, "name")}' needs 2 points or more.", Str(w, "id"));
        }

        // Phases
        var phases = Items(m, "phases");
        var phaseIds = phases.Select(p => Str(p, "id") ?? "").ToHashSet(StringComparer.Ordinal);
        if (phases.Count == 0) Error("There is no phase. The initial phase is needed.");
        else
        {
            var calc0 = Str(phases[0], "calc") ?? "K0 procedure";
            if (calc0 is not ("K0 procedure" or "Gravity loading")) Error("The initial phase must be K0 procedure or Gravity loading.", Str(phases[0], "id"));
            if (calc0 == "K0 procedure" && !Level(holes)) Warn("K0 procedure is meant for level ground and horizontal layers; these layers or the ground slope. Plaxis suggests Gravity loading then.", Str(phases[0], "id"));
            if (phases.Count == 1) Warn("Only the initial phase: add phases in Staged construction for the work to calculate.");
        }
        var layerIds = Enumerable.Range(0, counts.DefaultIfEmpty(0).Max()).Select(i => "layer" + i.ToString(CultureInfo.InvariantCulture));
        var tunnels = structs.Where(s => Str(s, "type") == "tunnel").Select(s => Str(s, "id") ?? "").ToList();
        var soils = layerIds.Concat(structs.Where(s => Str(s, "type") == "polygon").Select(s => Str(s, "id") ?? "")).Concat(tunnels.Select(t => t + "/soil")).ToHashSet(StringComparer.Ordinal);
        var known = ids.Concat(soils).ToHashSet(StringComparer.Ordinal);
        var approaches = Items(m, "design_approaches").Select(a => Str(a, "id") ?? "").ToHashSet(StringComparer.Ordinal);
        foreach (var a in Items(m, "design_approaches"))
            foreach (var k in new[] { "c", "phi", "su", "load_permanent", "load_variable" })
                if (Num(a, k) is { } v && v is <= 0 or > 5) Error($"Design approach '{Str(a, "name")}': a factor of {F(Num(a, k) ?? 0)} is out of range.");
        var curves = Items(m, "multipliers");
        var curveIds = curves.Select(c2 => Str(c2, "id") ?? "").ToHashSet(StringComparer.Ordinal);
        foreach (var k in curves)
        {
            var name = Str(k, "name") ?? Str(k, "id") ?? "?";
            if (Str(k, "signal") == "table")
            {
                var data = (k["data"] as JsonArray)?.OfType<JsonArray>().Where(r => r.Count >= 2).Select(r => (T: D(r[0]), V: D(r[1]))).ToList() ?? [];
                if (data.Count < 2) Error($"Time curve '{name}' has no points.");
                else if (data.Any(r => r.T is null || r.V is null)) Error($"Time curve '{name}' has a point that is not a number.");
                else if (data.Zip(data.Skip(1)).Any(z => z.Second.T <= z.First.T)) Error($"Time curve '{name}': the times must go up.");
            }
            else if (Num(k, "frequency") is not > 0 || Num(k, "amplitude") is null) Error($"Time curve '{name}' needs an amplitude and a frequency.");
        }
        foreach (var s in structs)
            if (Str(s, "multiplier") is { } mult)
            {
                var name = Str(s, "name") ?? Str(s, "id");
                if (!curveIds.Contains(mult)) Error($"'{name}' uses a time curve that is not there.", Str(s, "id"));
                else if ((Str(curves.First(k => Str(k, "id") == mult), "kind") == "displacement") != (Str(s, "type") is "linedisp" or "surfdisp")) Error($"'{name}': its time curve is for {(Str(s, "type") is "linedisp" or "surfdisp" ? "loads, not displacements" : "displacements, not loads")}.", Str(s, "id"));
            }
        foreach (var p in phases.Skip(1))
        {
            var name = Str(p, "name") ?? "phase";
            var parent = Str(p, "parent");
            if (parent is not null && !phaseIds.Contains(parent)) Error($"Phase '{name}' starts from a phase that is not there.", Str(p, "id"));
            if (Chain(phases, p) is false) Error($"Phase '{name}' is in a loop of phases that start from each other.", Str(p, "id"));
            if (Str(p, "calc") is "K0 procedure" or "Gravity loading") Error($"Phase '{name}': {Str(p, "calc")} is for the initial phase only.", Str(p, "id"));
            if (Str(p, "calc") == "Consolidation" && (Num(p, "time") ?? 0) <= 0) Warn($"Phase '{name}' is a consolidation with no time interval.", Str(p, "id"));
            if (Str(p, "calc") == "Dynamic")
            {
                if (Num(p["dynamic"] as JsonObject, "time") is not > 0) Error($"Phase '{name}' is dynamic but has no duration in seconds.", Str(p, "id"));
                if (!structs.Any(s => Str(s, "multiplier") is not null)) Warn($"Phase '{name}' is dynamic but nothing in the model has a time curve, so nothing shakes.", Str(p, "id"));
            }
            if (Str(p, "water") is { } wl && !ids.Contains(wl)) Error($"Phase '{name}' uses a water level that is not there.", Str(p, "id"));
        }
        foreach (var p in phases)
            if (p["active"] is JsonObject active)
                foreach (var kv in active)
                    if (!known.Contains(kv.Key)) Warn($"Phase '{Str(p, "name")}' switches '{kv.Key}', which is not in the model.", Str(p, "id"));
        foreach (var p in phases)
        {
            var name = Str(p, "name") ?? "phase";
            foreach (var kv in p["materials"] as JsonObject ?? [])
            {
                var target = structs.FirstOrDefault(s => Str(s, "id") == kv.Key);
                var need = soils.Contains(kv.Key) ? "soil" : MatKind.GetValueOrDefault(Str(target, "type") ?? "", "");
                if (kv.Value?.ToString() is not { } mid || !byId.TryGetValue(mid, out var pm)) Error($"Phase '{name}' gives '{kv.Key}' a material that is not in the model.", Str(p, "id"));
                else { used.Add(mid); if (need == "") Error($"Phase '{name}' gives a material to '{kv.Key}', which takes none.", Str(p, "id")); else if ((Str(pm, "kind") ?? "soil") != need) Error($"Phase '{name}': '{Str(pm, "name")}' is not a {need} material.", Str(p, "id")); }
            }
            foreach (var kv in p["water_in"] as JsonObject ?? [])
            {
                if (!soils.Contains(kv.Key)) Error($"Phase '{name}' sets the water in '{kv.Key}', which is not a soil layer or polygon.", Str(p, "id"));
                var w = kv.Value as JsonObject;
                if (Str(w, "mode") is not ("global" or "dry" or "interpolate" or "head" or "pressure")) Error($"Phase '{name}': the water in '{kv.Key}' is not one of the choices.", Str(p, "id"));
                if (Str(w, "mode") == "head" && Num(w, "head") is null) Error($"Phase '{name}': the water in '{kv.Key}' has no head.", Str(p, "id"));
                if (Str(w, "mode") == "pressure" && (Num(w, "pref") is null || Num(w, "yref") is null)) Error($"Phase '{name}': the water pressure in '{kv.Key}' needs a value and its level.", Str(p, "id"));
            }
            foreach (var kv in p["contraction"] as JsonObject ?? [])
            {
                var t = structs.FirstOrDefault(s => Str(s, "id") == kv.Key);
                if (Str(t, "type") != "tunnel") Error($"Phase '{name}' gives a ground loss to '{kv.Key}', which is not a tunnel.", Str(p, "id"));
                else if (t!["contraction"] is null) Error($"Phase '{name}': switch on ground loss in the properties of '{Str(t, "name")}' first.", Str(p, "id"));
                if (D(kv.Value) is null or < 0 or > 20) Error($"Phase '{name}': a ground loss is from 0 to 20 %.", Str(p, "id"));
            }
            if (Str(p, "design") is { Length: > 0 } da && !approaches.Contains(da)) Error($"Phase '{name}' uses a design approach that is not there.", Str(p, "id"));
            if (p["settings"] is JsonObject set)
            {
                if (set["max_steps"] is not null && Num(set, "max_steps") is not (>= 1 and <= 100000)) Error($"Phase '{name}': the most steps is from 1 to 100000.", Str(p, "id"));
                if (set["tolerance"] is not null && Num(set, "tolerance") is not (> 0 and <= 0.5)) Error($"Phase '{name}': the tolerated error is above 0 and at most 0.5 (Plaxis's own is 0.01).", Str(p, "id"));
                else if (Num(set, "tolerance") > 0.03) Warn($"Phase '{name}': a tolerated error of {F(Num(set, "tolerance")!.Value)} is loose. Plaxis's own is 0.01.", Str(p, "id"));
            }
        }
        if (phases.Count > 0 && Str(phases[0], "design") is { Length: > 0 }) Error("The initial phase can't have a design approach: the ground starts with its real strength.", Str(phases[0], "id"));
        if (mats.Any(x => Str(x, "model") == "Soft soil creep" && used.Contains(Str(x, "id") ?? ""))) Info("Soft soil creep needs PLAXIS 2D Advanced or 3D Advanced, as Bentley lists it.");
        if (!phases.Any(p => Str(p, "calc") == "Dynamic"))
            foreach (var s in structs.Where(s => Str(s, "multiplier") is not null && Str(s, "type") is "lineload" or "pointload" or "surfaceload").Where(s => Str(s, "multiplier") is not null))
                Warn($"'{Str(s, "name")}' has a time curve, so it acts only in dynamic phases, and there is none.", Str(s, "id"));
        if (phases.Any(p => Str(p, "calc") == "Dynamic")) Info("Dynamic phases need PLAXIS Ultimate, as Bentley lists it.");
        if (phases.Any(p => Str(p, "calc") == "Consolidation" || Str(p, "calc") == "Fully coupled")) Info("Consolidation and coupled flow need PLAXIS Advanced, as Bentley lists it.");
        var anchors = structs.Where(s => Str(s, "type") is "anchor" or "fixedanchor").Select(s => Str(s, "id") ?? "").ToHashSet(StringComparer.Ordinal);
        foreach (var p in phases)
            if (p["prestress"] is JsonObject prestress)
                foreach (var kv in prestress)
                    if (!anchors.Contains(kv.Key)) Warn($"Phase '{Str(p, "name")}' prestresses '{kv.Key}', which is not an anchor in the model.", Str(p, "id"));
        foreach (var s in structs.Where(s => Str(s, "type") is not ("polygon" or "hinge")))
            if (phases.Count > 1 && !phases.Skip(1).Any(p => (p["active"] as JsonObject)?[Str(s, "id") ?? ""]?.GetValue<bool>() == true) && (phases[0]["active"] as JsonObject)?[Str(s, "id") ?? ""]?.GetValue<bool>() != true)
                Info($"'{Str(s, "name")}' is never switched on in a phase.", Str(s, "id"));

        foreach (var mat in mats) if (Str(mat, "id") is { } mid && !used.Contains(mid)) Info($"Material '{Str(mat, "name")}' is not used.", mid);
        return f.OrderBy(x => x.Level switch { "error" => 0, "warning" => 1, _ => 2 }).ToList();
    }

    public static int Errors(IEnumerable<Finding> f) => f.Count(x => x.Level == "error");

    private static bool Level(List<JsonObject> holes)
    {
        if (holes.Count < 2) return true;
        var levels = holes.Select(b => new[] { Num(b, "top") ?? 0 }.Concat((b["layers"] as JsonArray)?.OfType<JsonObject>().Select(l => Num(l, "bottom") ?? 0) ?? []).ToList()).ToList();
        for (var i = 0; i < levels[0].Count; i++)
            if (levels.Any(l => l.Count > i && Math.Abs(l[i] - levels[0][i]) > 0.01)) return false;
        return true;
    }

    private static bool Chain(List<JsonObject> phases, JsonObject p)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cur = p;
        while (cur is not null)
        {
            var id = Str(cur, "id") ?? "";
            if (!seen.Add(id)) return false;
            var parent = Str(cur, "parent");
            cur = parent is null ? null : phases.FirstOrDefault(q => Str(q, "id") == parent);
        }
        return true;
    }

    internal static List<JsonObject> Items(JsonObject m, string key) => (m[key] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];

    internal static string? Str(JsonObject? o, string key) => o?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    internal static double? Num(JsonObject? o, string key) => D(o?[key]);

    internal static double? D(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return double.IsFinite(d) ? d : null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<decimal>(out var m)) return (double)m;
        return null;
    }

    private static double Dist(double[] a, double[] b) => Math.Sqrt(a.Zip(b, (x, y) => (x - y) * (x - y)).Sum());

    private static double Area(List<double[]> p)
    {
        double a = 0;
        for (int i = 0, j = p.Count - 1; i < p.Count; j = i++) a += (p[j][0] + p[i][0]) * (p[j][1] - p[i][1]);
        return a / 2;
    }

    private static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
}
