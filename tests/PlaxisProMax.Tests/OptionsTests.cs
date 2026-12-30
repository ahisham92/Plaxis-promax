using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using PlaxisProMax.Modeller;
using PlaxisProMax.Tools;

/// <summary>
/// The options of 0.7.0 on this side: ready-made models, import into the Modeller, copy and mirror, what-if runs, the
/// report, and the checks of the new structures, soils, settings and dynamics. None of it uses Plaxis.
/// </summary>
internal static class OptionsTests
{
    public static void Run(Action<string, bool, string> check)
    {
        var scratch = Path.Combine(Path.GetTempPath(), "ppm-options-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(scratch);
        ModelFile.FolderOverride = Path.Combine(scratch, "Models");
        try { Ready(check); Import(check); Edit(check); Cases(check, scratch); New(check); Report(check, scratch); }
        finally
        {
            ModelFile.FolderOverride = null;
            try { Directory.Delete(scratch, true); } catch (IOException) { }
        }
    }

    private static string Errors(JsonObject m) => string.Join("; ", ModelChecks.Check(m).Where(f => f.Level is "error").Select(f => f.Text));

    private static string Refusal(Action a)
    {
        try { a(); return ""; }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or InvalidOperationException or FormatException) { return ex.Message; }
    }

    private static JsonObject Struct(JsonObject m, string id) => m["structures"]!.AsArray().OfType<JsonObject>().First(s => s["id"]!.ToString() == id);

    private static void Ready(Action<string, bool, string> check)
    {
        foreach (var kind in ReadyModels.Kinds)
        {
            var m = ReadyModels.Make(kind.Id, null);
            var findings = ModelChecks.Check(m).Where(f => f.Level is "error" or "warning").ToList();
            check("ready: " + kind.Id + " is a whole model with phases and nothing to fix", findings.Count == 0 && m["phases"]!.AsArray().Count > 1, string.Join("; ", findings.Select(f => f.Level + ": " + f.Text)));
            // The ends of every range, one value at a time: a form that takes a value gives a model with no errors, or says why not.
            var broken = new List<string>();
            foreach (var f in kind.Fields)
            {
                IEnumerable<JsonNode> tries = f.Choices is { } c ? c.Select(x => (JsonNode)JsonValue.Create(x)!) : new[] { f.Min, f.Max }.Where(double.IsFinite).Select(x => (JsonNode)JsonValue.Create(x)!);
                foreach (var v in tries)
                    try { var e = Errors(ReadyModels.Make(kind.Id, new JsonObject { [f.Key] = v })); if (e.Length > 0) broken.Add($"{f.Key}={v}: {e}"); }
                    catch (ArgumentException) { }
            }
            check("ready: " + kind.Id + " at the ends of its ranges gives no broken model", broken.Count == 0, string.Join(" | ", broken.Take(6)));
        }
        // Every form runs on the Standard licence as it comes; the embankment's day by day says that it needs Advanced.
        var beyond = ReadyModels.Kinds.Where(k => LicenceNeeds.Of(ReadyModels.Make(k.Id, null)).Count > 0).Select(k => k.Id).ToList();
        check("licence: every ready-made model runs on Standard as it comes", beyond.Count == 0, string.Join(", ", beyond));
        var bank = ReadyModels.Make("embankment", null);
        var ends = bank["phases"]!.AsArray().OfType<JsonObject>().ToList();
        check("ready: the embankment's long term starts from the first phase and ignores undrained behaviour", ends[^2]["parent"]!.ToString() == "p0" && ends[^2]["settings"]!["ignore_undrained"]!.GetValue<bool>()
            && ends[^2]["active"]!.AsObject().Count == 2 && ends[^1]["parent"]!.ToString() == ends[^2]["id"]!.ToString() && ends[^1]["settings"]!["ignore_undrained"]!.GetValue<bool>(), bank["phases"]!.ToJsonString());
        var days = ReadyModels.Make("embankment", new JsonObject { ["settlement"] = ReadyModels.Kinds.First(k => k.Id == "embankment").Fields.First(f => f.Key == "settlement").Choices![1] });
        var warned = ModelChecks.Check(days, "Standard").Where(f => f.Level == "warning").ToList();
        check("licence: consolidation on Standard is one warning that names the licence and the phase", warned.Count == 1 && warned[0].Text.Contains("Advanced") && warned[0].Text.Contains("yours is Standard") && warned[0].Text.Contains("'Lift 1'"), string.Join("; ", warned.Select(w => w.Text)));
        check("licence: nothing is said when the licence has it", ModelChecks.Check(days, "Advanced").All(f => f.Level != "warning") && LicenceNeeds.Missing(days, "ultimate").Count == 0, "");
        check("licence: not known counts as Standard, without claiming it", LicenceNeeds.Missing(days, null).Count == 1 && !LicenceNeeds.Say(LicenceNeeds.Of(days)[0], "").Contains("yours is Standard"), "");
        check("licence: the chat stops until the user says to run it anyway", LicenceNeeds.Stop(days, "Standard", false)?.StartsWith("Not started") == true && LicenceNeeds.Stop(days, "Standard", true) is null && LicenceNeeds.Stop(bank, "Standard", false) is null, "");
        days["phases"]![1]!["calc"] = "Dynamic"; days["phases"]![2]!["calc"] = "Fully coupled"; days["phases"]![3]!["design"] = "da1";
        days["materials"]![0]!["model"] = "Soft soil creep"; days["structures"]!.AsArray().Add(new JsonObject { ["id"] = "w1", ["type"] = "well", ["name"] = "Well" });
        var levels = LicenceNeeds.Of(days).Select(n => n.Level + ":" + n.What.Split(' ')[0]).ToList();
        check("licence: each need has Bentley's level", levels.SequenceEqual(["Ultimate:earthquake", "Ultimate:fully", "Advanced:consolidation", "Advanced:design", "Advanced:soft", "Advanced:wells"]), string.Join(", ", levels));
        check("licence: Advanced still lacks what is Ultimate", LicenceNeeds.Missing(days, "Advanced").Count == 2, "");
        check("ready: an unknown value is refused, not ignored", Refusal(() => ReadyModels.Make("excavation", new JsonObject { ["nonsense"] = 1 })).Length > 0, "");
        check("ready: a value out of range is refused", Refusal(() => ReadyModels.Make("excavation", new JsonObject { [ReadyModels.Kinds[0].Fields.First(f => double.IsFinite(f.Max)).Key] = 1e12 })).Length > 0, "");
    }

    private static string Dxf(params string[] entities) => "0\nSECTION\n2\nENTITIES\n" + string.Join("", entities) + "0\nENDSEC\n0\nEOF\n";
    private static string Line(string layer, double x1, double y1, double x2, double y2) => FormattableString.Invariant($"0\nLINE\n8\n{layer}\n10\n{x1}\n20\n{y1}\n30\n0\n11\n{x2}\n21\n{y2}\n31\n0\n");
    private static string Poly(string layer, bool closed, params (double X, double Y)[] p) => $"0\nLWPOLYLINE\n8\n{layer}\n90\n{p.Length}\n70\n{(closed ? 1 : 0)}\n" + string.Concat(p.Select(q => FormattableString.Invariant($"10\n{q.X}\n20\n{q.Y}\n")));

    private static void Import(Action<string, bool, string> check)
    {
        var dxf = Encoding.ASCII.GetBytes(Dxf(
            Line("GROUND", 0, 0, 60000, 0), Line("GROUND", 0, -8000, 60000, -10000), Line("GROUND", 0, -30000, 60000, -30000),
            Line("DWALL", 20000, 0, 20000, -15000), Poly("DIG", true, (20000, 0), (40000, 0), (40000, -5000), (20000, -5000)), Line("NOTES", 1, 1, 2, 2)));
        var look = ModelImport.LookAtDrawing("section.dxf", dxf);
        check("import: the drawing's layers are listed", new[] { "GROUND", "DWALL", "DIG", "NOTES" }.All(l => look.ToJsonString().Contains(l)), look.ToJsonString());
        var (m, report) = ModelImport.AddDrawing(ModelFile.Blank("2D"), "section.dxf", dxf, new JsonObject { ["GROUND"] = "soil layers", ["DWALL"] = "plate", ["DIG"] = "excavation", ["NOTES"] = "ignore" }, 0.001);
        var layers = m["boreholes"]![0]!["layers"]!.AsArray();
        var wall = m["structures"]!.AsArray().OfType<JsonObject>().FirstOrDefault(s => s["type"]!.ToString() == "plate");
        check("import: soil lines make boreholes with two layers, in metres", layers.Count == 2 && Math.Abs(ModelChecks.Num((JsonObject)layers[0]!, "bottom")!.Value + 8) < 0.01, m["boreholes"]!.ToJsonString());
        check("import: a wall comes in with its length", wall is not null && wall["points"]!.ToJsonString() == "[[20,0],[20,-15]]", wall?.ToJsonString() ?? report.ToJsonString());
        check("import: the excavation is a polygon without a material", m["structures"]!.AsArray().OfType<JsonObject>().Any(s => s["type"]!.ToString() == "polygon" && s["material"] is null), "");
        check("import: a file that is no drawing is refused", Refusal(() => ModelImport.LookAtDrawing("x.dxf", Encoding.ASCII.GetBytes("hello"))).Length > 0, "");

        var (t, tr) = ModelImport.AddTable(ModelFile.Blank("2D"), "example.xlsx", ModelImport.ExampleTable());
        check("import: the example table gives boreholes and soils that pass the checks", t["boreholes"]!.AsArray().Count > 0 && t["materials"]!.AsArray().Count > 0 && !ModelChecks.Check(t).Any(f => f.Level == "error"), Errors(t) + tr.ToJsonString());
    }

    private static void Edit(Action<string, bool, string> check)
    {
        var m = ReadyModels.Make("excavation", null);
        var wall = m["structures"]!.AsArray().OfType<JsonObject>().First(s => s["type"]!.ToString() == "plate")["id"]!.ToString();
        var before = m.ToJsonString();
        var (c, ids) = ModelEdit.Apply(m, [wall], new ModelEdit.Change("copy", Dx: 1.5, Count: 3));
        double X(string id) => ModelChecks.D(Struct(c, id)["points"]![0]![0])!.Value;
        check("copy: three more, each a step further, with names and ids of their own", ids.Count == 3 && Math.Abs(X(ids[2]) - X(wall) - 4.5) < 1e-9 && c["structures"]!.AsArray().Select(s => s!["name"]!.ToString()).Distinct().Count() == c["structures"]!.AsArray().Count, "");
        check("copy: they follow the old one through the phases", c["phases"]!.AsArray().OfType<JsonObject>().Where(p => p["active"]?[wall] is not null).All(p => ids.All(i => p["active"]![i]?.ToJsonString() == p["active"]![wall]!.ToJsonString())), "");
        check("copy: the model given is not changed", m.ToJsonString() == before, "");
        var h = New2();
        var (hc, hids) = ModelEdit.Apply(h, ["a", "b", "h"], new ModelEdit.Change("mirror", At: 30));
        var twin = hids.Select(i => Struct(hc, i)).First(s => s["type"]!.ToString() == "hinge");
        check("mirror: a hinge joins the mirrored plates", twin["plates"]!.AsArray().All(p => hids.Contains(p!.ToString())) && ModelChecks.D(twin["points"]![0]![0]) == 50 && Errors(hc) == "", Errors(hc));
        check("copy: no distance is refused", Refusal(() => ModelEdit.Apply(m, [wall], new ModelEdit.Change("copy"))).Length > 0, "");
        check("copy: too many is refused", Refusal(() => ModelEdit.Apply(m, [wall], new ModelEdit.Change("copy", Dx: 1, Count: 9999))).Length > 0, "");
    }

    private static void Cases(Action<string, bool, string> check, string scratch)
    {
        var m = ReadyModels.Make("excavation", null);
        var soil = m["materials"]!.AsArray().OfType<JsonObject>().First(x => x["kind"]!.ToString() == "soil" && ModelChecks.Num(x, "phi") is not null);
        var wall = m["structures"]!.AsArray().OfType<JsonObject>().First(s => s["type"]!.ToString() == "plate");
        var vary = WhatIf.Read(new JsonArray(new JsonObject { ["what"] = "material", ["object"] = soil["id"]!.ToString(), ["field"] = "phi", ["from"] = 25, ["to"] = 35, ["steps"] = 3 },
            new JsonObject { ["what"] = "water", ["values"] = new JsonArray(0, -1) }));
        var (cases, labels, models) = WhatIf.Plan(m, vary, scratch);
        check("what-if: every combination is a case", cases.Count == 6 && labels.Count == 2 && models.Select(x => x["title"]!.ToString()).Distinct().Count() == 6, string.Join(" | ", cases.Select(c => c.Name)));
        var longer = WhatIf.With(m, new WhatIf.Vary("length", wall["id"]!.ToString(), null, [20]), 20);
        var pts = Struct(longer, wall["id"]!.ToString())["points"]!.AsArray().Select(p => p!.AsArray().Select(v => ModelChecks.D(v)!.Value).ToArray()).ToList();
        check("what-if: a wall gets longer at its toe, its top stays", Math.Abs(pts.Max(p => p[1]) - pts.Min(p => p[1]) - 20) < 1e-6 && Math.Abs(pts.Max(p => p[1]) - wall["points"]!.AsArray().Max(p => ModelChecks.D(p![1])!.Value)) < 1e-9, "");
        check("what-if: one value is nothing to compare", Refusal(() => WhatIf.Plan(m, [new("water", null, null, [1])], "")).Length > 0, "");
        check("what-if: too many runs are refused", Refusal(() => WhatIf.Plan(m, [new("water", null, null, Enumerable.Range(0, 61).Select(i => i * 0.01).ToList())], "")).Contains("60"), "");
        check("what-if: a case with an error is refused before any licence is used", Refusal(() => WhatIf.Plan(m, [new("material", soil["id"]!.ToString(), soil["model"]!.ToString() == "Mohr-Coulomb" ? "E" : "phi", [30, 70]), new("length", wall["id"]!.ToString(), null, [10, -1])], "")).Length > 0, "");
        // A whole set with a stand-in for Plaxis: the second case fails, the third still runs, and the table has all three.
        var session = new StudioSession(() => null, "worker.py") { CaseRunner = (model, file) =>
        {
            if (file.EndsWith("Case 02.ppm")) return PlaxisRun.Ended(null, "No licence was free.");
            using (var gz = new System.IO.Compression.GZipStream(File.Create(ModelFile.ResultsPath(file)), System.IO.Compression.CompressionMode.Compress)) gz.Write(Encoding.UTF8.GetBytes(Results().ToJsonString()));
            return PlaxisRun.Ended(ModelFile.ResultsPath(file));
        } };
        session.New("2D"); session.Put((JsonObject)m.DeepClone());
        var w = session.StartWhatIf([new("water", null, null, [-1, 0, 1])], new PlaxisRun.Options(null));
        w.Done.Wait(20000);
        var status = w.Status();
        check("what-if: a failed case doesn't stop the rest, and says why", w.State == "done" && string.Join(",", w.Cases.Select(c => c.State)) == "done,failed,done" && w.Cases[1].Note.Contains("licence"), status.ToJsonString());
        check("what-if: the table is written with every case", w.Table is { } table && File.Exists(table), w.Table ?? "");
        check("what-if: each case keeps its own model file", w.Cases.All(c => File.Exists(c.Path)) && ModelFile.Load(w.Cases[0].Path)["boreholes"]!.ToJsonString() != ModelFile.Load(w.Cases[2].Path)["boreholes"]!.ToJsonString(), "");
        var f = WhatIf.Figures(ResultsSummary.Of(Results()));
        check("what-if: figures leave out safety displacements and phases that failed", ModelChecks.Num(f, "Displacement [mm]") == 30 && ModelChecks.Num(f, "Safety factor") == 1.45 && ModelChecks.Num(f, "Plate M [kNm/m]") == -120, f.ToJsonString());
    }

    private static JsonObject New2()
    {
        var m = ModelFile.Blank("2D", "New");
        m["contour"] = JsonNode.Parse("""{"xmin":0,"ymin":-30,"xmax":60,"ymax":5}""");
        m["materials"] = JsonNode.Parse("""[{"id":"clay","kind":"soil","name":"Clay","model":"Mohr-Coulomb","gammaUnsat":17,"gammaSat":19,"E":1e4,"nu":0.3,"c":10,"phi":25,"psi":0},{"id":"w","kind":"plate","name":"Wall","EA":1e7,"EI":1e5,"w":5,"nu":0.2}]""");
        m["boreholes"] = JsonNode.Parse("""[{"id":"bh1","name":"BH1","x":0,"top":0,"head":-2,"layers":[{"bottom":-30,"material":"clay"}]}]""");
        m["structures"] = JsonNode.Parse("""[{"id":"a","type":"plate","name":"A","points":[[10,0],[10,-10]],"material":"w"},{"id":"b","type":"plate","name":"B","points":[[10,0],[20,0]],"material":"w"},{"id":"h","type":"hinge","name":"H","points":[[10,0]],"plates":["a","b"],"rotation":"free"},{"id":"t","type":"tunnel","name":"T","points":[[40,-15]],"radius":3,"material":"w","contraction":true}]""");
        m["phases"]!.AsArray().Add(JsonNode.Parse("""{"id":"p1","name":"Work","parent":"p0","calc":"Plastic","active":{"a":true,"b":true,"t":true,"t/soil":false},"contraction":{"t":1},"water_in":{"t/soil":{"mode":"dry"}}}"""));
        if (m["phases"]![0]!["id"]!.ToString() is var first && first != "p0") m["phases"]![1]!["parent"] = first;
        return m;
    }

    private static void New(Action<string, bool, string> check)
    {
        check("checks: a tunnel, its soil, its ground loss and a hinge pass", Errors(New2()) == "", Errors(New2()));
        void Bad(string name, string expect, Action<JsonObject> change)
        {
            var m = New2(); change(m); var e = Errors(m);
            check("checks: " + name, e.Contains(expect), e);
        }
        Bad("a hinge away from its plates", "not at an end", m => Struct(m, "h")["points"] = JsonNode.Parse("[[12,-3]]"));
        Bad("a tunnel in 3D is said to be 2D only", "2D models only", m => { m["product"] = "3D"; Struct(m, "t")["points"] = JsonNode.Parse("[[40,0,-15]]"); });
        Bad("a material of the wrong kind in a phase", "not a soil material", m => m["phases"]![1]!["materials"] = new JsonObject { ["layer0"] = "w" });
        Bad("water in something that is not soil", "not a soil layer", m => m["phases"]![1]!["water_in"] = new JsonObject { ["a"] = new JsonObject { ["mode"] = "dry" } });
        Bad("a dynamic phase without a duration", "no duration", m => m["phases"]![1]!["calc"] = "Dynamic");
        Bad("a time curve going back in time", "times must go up", m => m["multipliers"] = JsonNode.Parse("""[{"id":"q","name":"Q","kind":"load","signal":"table","data":[[0,0],[2,1],[1,1]]}]"""));
        Bad("a loose tolerance out of range", "tolerated error", m => m["phases"]![1]!["settings"] = new JsonObject { ["tolerance"] = 5 });
        Bad("a design approach that is not there", "design approach that is not there", m => m["phases"]![1]!["design"] = "ec7");
        Bad("strength growing with depth from nowhere", "reference level", m => m["materials"]![0]!["cinc"] = 2);
        Bad("creep without its creep index", "mu", m => { m["materials"]![0]!["model"] = "Soft soil creep"; m["materials"]![0]!["lambda"] = 0.1; m["materials"]![0]!["kappa"] = 0.02; });

        var path = Path.Combine(ModelFile.Folder, "versions", "v.ppm");
        ModelFile.Save(New2(), path);
        check("model file: one with new options is saved as version 2, so an older program refuses it", ModelFile.Load(path)["version"]!.GetValue<int>() == 2, "");
        ModelFile.Save(ReadyModels.Make("excavation", null), path);
        check("model file: one without them stays version 1", ModelFile.Load(path)["version"]!.GetValue<int>() == 1, "");

        var edit = New2();
        ModelPath.Apply(edit, "set", "phases/1/active/t/soil", true);
        check("chat edits: a tunnel's inside is reached by path", edit["phases"]![1]!["active"]!["t/soil"]!.GetValue<bool>(), edit["phases"]![1]!.ToJsonString());
        var registry = ToolRegistry.CreateDefault();
        check("the chat has the new tools", new[] { "ready_model", "import_to_modeller", "modeller_copy", "what_if_runs", "results_report" }.All(n => registry.Find(n) is not null), "");
    }

    private static JsonObject Results()
    {
        var m = New2();
        return new JsonObject
        {
            ["format"] = "ppr", ["product"] = "2D", ["title"] = "Test results", ["model"] = m, ["plaxis"] = "2024.2",
            ["phases"] = JsonNode.Parse("""
            [{"name":"Initial","calc":"K0 procedure","ended":"OK","nodes":{},"node":{"Utot":[0,0]}},
             {"name":"Dig","calc":"Plastic","ended":"OK","nodes":{},"node":{"Utot":[0.01,0.03]},"plates":[{"name":"Plate_1_1","struct":"a","M":[10,-120],"Q":[5,6],"N":[-50,-60]},{"name":"Plate_1_2","struct":"a","M":[90,20],"Q":[1,2],"N":[-1,-2]}]},
             {"name":"Broken","calc":"Plastic","ended":"Failed","nodes":{},"node":{"Utot":[9,9]},"plates":[{"name":"Plate_1_1","struct":"a","M":[9999],"Q":[1],"N":[1]}]},
             {"name":"Safety","calc":"Safety","ended":"OK","SumMsf":1.45,"nodes":{},"node":{"Utot":[55,66]},"plates":[{"name":"Plate_1_1","struct":"a","M":[-7777],"Q":[1],"N":[1]}]}]
            """),
        };
    }

    private static void Report(Action<string, bool, string> check, string scratch)
    {
        var env = ResultsReport.Envelope(Results()).OfType<JsonObject>().ToList();
        var m = env.First(e => e["force"]!.ToString() == "M");
        check("report: a wall cut in parts is one wall, with its own name", env.Count == 3 && m["name"]!.ToString() == "A", env.Count + " " + m["name"]);
        check("report: largest and smallest leave out failed and safety phases", ModelChecks.Num(m, "max") == 90 && ModelChecks.Num(m, "min") == -120 && m["min_in"]!.ToString() == "Dig", m.ToJsonString());
        var text = ResultsReport.Text(Results(), []);
        check("report: it says which phase did not end OK and gives the safety factor", text.Contains("did not end OK") && text.Contains("Broken") && text.Contains("1.45") && !text.Contains("66000") && !text.Contains("9999"), text);
        foreach (var format in new[] { "docx", "pdf" })
        {
            var file = ResultsReport.Write(Results(), format, scratch, null, "Tester", [new("Displacements", Png())]);
            check("report: a " + format + " is written", new FileInfo(file).Length > 1500 && file.EndsWith("." + format), file);
            var again = ResultsReport.Write(Results(), format, scratch, null, null, []);
            check("report: a second " + format + " does not replace the first", again != file && File.Exists(file), again);
        }
        check("report: a picture that is no picture is refused", Refusal(() => ResultsReport.Write(Results(), "docx", scratch, null, null, [new("x", [1, 2, 3])])).Length > 0, "");
    }

    private static byte[] Png() => Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
}
