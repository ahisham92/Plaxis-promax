using System.Globalization;
using System.Text.Json.Nodes;

namespace PlaxisProMax.Modeller;

/// <summary>
/// Copy, mirror and repeat objects of a model (rows of anchors, piles, struts): the new objects keep the material, the
/// values, the mesh refinement and, unless asked otherwise, what each phase does with the object they came from.
/// </summary>
public static class ModelEdit
{
    /// <param name="Mode">move, copy (count times by a step), or mirror about a vertical line x = at (or y = at in 3D).</param>
    public sealed record Change(string Mode, double Dx = 0, double Dy = 0, double Dz = 0, int Count = 1, double At = 0, string Axis = "x", bool Phases = true);

    private const int Most = 500;

    /// <summary>Applies the change to a copy of the model. Returns it and the ids of the new (or moved) objects.</summary>
    public static (JsonObject Model, List<string> Ids) Apply(JsonObject model, IReadOnlyCollection<string> objects, Change change)
    {
        var m = (JsonObject)model.DeepClone();
        var d3 = m["product"]?.ToString() == "3D";
        var list = (JsonArray)m["structures"]!;
        var picked = objects.Distinct().Select(id => list.OfType<JsonObject>().FirstOrDefault(s => s["id"]?.ToString() == id)
            ?? throw new ArgumentException($"'{id}' is not a structure, soil polygon or load in the model.")).ToList();
        if (picked.Count == 0) throw new ArgumentException("Pick the objects first.");
        var step = d3 ? new[] { change.Dx, change.Dy, change.Dz } : [change.Dx, change.Dy];
        if (change.Mode is "move" or "copy" && step.All(v => Math.Abs(v) < 1e-9)) throw new ArgumentException("Give a distance: x, y or z must be more or less than 0.");
        if (change.Mode == "mirror" && change.Axis is not ("x" or "y")) throw new ArgumentException("The mirror line is x = a value or y = a value.");
        if (change.Mode == "mirror" && !d3 && change.Axis == "y") throw new ArgumentException("In 2D the mirror line is vertical: x = a value.");
        double[] Shift(double[] p, int n) => p.Select((v, i) => Math.Round(v + step[Math.Min(i, step.Length - 1)] * n, 4)).ToArray();
        double[] Flip(double[] p) { var q = (double[])p.Clone(); var i = change.Axis == "y" ? 1 : 0; q[i] = Math.Round(2 * change.At - q[i], 4); return q; }

        if (change.Mode == "move")
        {
            foreach (var s in picked) Place(s, p => Shift(p, 1));
            return (ModelFile.Validate(m), picked.Select(s => s["id"]!.ToString()).ToList());
        }
        var count = change.Mode == "mirror" ? 1 : change.Count;
        if (change.Mode is not ("copy" or "mirror")) throw new ArgumentException("The change is move, copy or mirror.");
        if (count < 1 || count * picked.Count > Most) throw new ArgumentException($"Make 1 to {Most} new objects at a time; this would make {count * picked.Count}.");
        var ids = new ModelImport.Ids(m);
        var names = list.OfType<JsonObject>().Select(s => s["name"]?.ToString() ?? "").ToHashSet(StringComparer.Ordinal);
        var made = new List<string>();
        for (var n = 1; n <= count; n++)
        {
            var twins = new Dictionary<string, string>();
            foreach (var s in picked)
            {
                var old = s["id"]!.ToString();
                var c = (JsonObject)s.DeepClone();
                var id = ids.New(Stem(old));
                c["id"] = id;
                c["name"] = NextName(names, s["name"]?.ToString() ?? old);
                Place(c, change.Mode == "mirror" ? Flip : p => Shift(p, n));
                if (change.Mode == "mirror") Turn(c, change.Axis);
                list.Add(c);
                twins[old] = id;
                made.Add(id);
            }
            // A copied hinge joins the copies of its plates.
            foreach (var c in list.OfType<JsonObject>().Where(x => twins.ContainsValue(x["id"]?.ToString() ?? "")))
                if (c["plates"] is JsonArray joined) c["plates"] = new JsonArray(joined.Select(j => (JsonNode)JsonValue.Create(twins.GetValueOrDefault(j?.ToString() ?? "", j?.ToString() ?? ""))!).ToArray());
            foreach (var (old, id) in twins) Follow(m, old, id, change.Phases, change.Mode == "mirror" && change.Axis == "x");
        }
        return (ModelFile.Validate(m), made);
    }

    private static string Stem(string id) => id.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9') is { Length: > 0 } s ? s : "obj";

    private static string NextName(HashSet<string> names, string name)
    {
        var digits = name.Length - name.TrimEnd("0123456789".ToCharArray()).Length;
        var stem = digits > 0 ? name[..^digits] : name + " ";
        var n = digits > 0 && int.TryParse(name[^digits..], out var was) ? was + 1 : 2;
        while (!names.Add(stem + n.ToString(CultureInfo.InvariantCulture))) n++;
        return stem + n.ToString(CultureInfo.InvariantCulture);
    }

    private static void Place(JsonObject s, Func<double[], double[]> to)
    {
        if (s["points"] is not JsonArray pts) return;
        s["points"] = new JsonArray(pts.OfType<JsonArray>().Select(p => (JsonNode)new JsonArray(to(p.Select(v => ModelChecks.D(v) ?? 0).ToArray()).Select(v => (JsonNode)JsonValue.Create(v)!).ToArray())).ToArray());
    }

    /// <summary>What has a direction turns over in a mirror: sideways loads and displacements, an anchor's angle, an interface's side.</summary>
    private static void Turn(JsonObject s, string axis)
    {
        foreach (var k in axis == "x" ? new[] { "qx", "fx", "ux" } : ["qy", "fy", "uy"])
            if (ModelChecks.Num(s, k) is { } v && v != 0) s[k] = -v;
        if (axis == "x" && s["type"]?.ToString() == "fixedanchor") { var a = 180 - (ModelChecks.Num(s, "angle") ?? 0); s["angle"] = a > 180 ? a - 360 : a <= -180 ? a + 360 : a; }
        if (s["type"]?.ToString() == "interface") s["side"] = s["side"]?.ToString() == "negative" ? "positive" : "negative";
    }

    /// <summary>The new object follows the old one: its mesh refinement, and what each phase does with it.</summary>
    private static void Follow(JsonObject m, string old, string id, bool phases, bool flipX)
    {
        if (m["mesh"]?["refine"] is JsonArray refine && refine.OfType<JsonObject>().FirstOrDefault(r => r["object"]?.ToString() == old) is { } was)
            refine.Add(new JsonObject { ["object"] = id, ["factor"] = was["factor"]?.DeepClone() });
        var first = true;
        foreach (var p in ((JsonArray)m["phases"]!).OfType<JsonObject>())
        {
            foreach (var key in phases ? PhaseMaps : first ? ["active"] : [])
            {
                if (p[key] is not JsonObject map) continue;
                foreach (var (suffix, value) in map.Where(x => x.Key == old || x.Key.StartsWith(old + "/", StringComparison.Ordinal)).Select(x => (x.Key[old.Length..], x.Value?.DeepClone())).ToList())
                {
                    if (key == "loads" && flipX && value is JsonObject load) foreach (var k in new[] { "qx", "fx", "ux" }) if (ModelChecks.Num(load, k) is { } v && v != 0) load[k] = -v;
                    map[id + suffix] = value;
                }
            }
            first = false;
        }
    }

    /// <summary>What a phase keeps per object.</summary>
    internal static readonly string[] PhaseMaps = ["active", "loads", "prestress", "materials", "water_in", "contraction"];
}
