"""
The options of 0.7.0 in the Modeller's builder: tunnels, drains, wells, hinges, yielding plates, prescribed
displacements, the new soil models, materials and water per phase, calculation settings, design approaches and dynamics.
The stand-in here is strict: an object takes only the property names Bentley publishes for its kind, so a wrong name
is a failed test. It is still not Plaxis.
"""
import copy
import importlib.util
import math
import os
import unittest

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
spec = importlib.util.spec_from_file_location("ppm_build", os.path.join(ROOT, "src", "PlaxisProMax.Core", "Plaxis", "ppm_build.py"))
ppm = importlib.util.module_from_spec(spec)
spec.loader.exec_module(ppm)


class Value:
    """A property: one value, and a value per phase."""

    def __init__(self, value=None):
        self.value, self.by_phase = value, {}

    def set(self, value):
        self.value = value

    def __setitem__(self, phase, value):
        self.by_phase[phase.Name.value] = value

    def add(self, *row):
        self.value = (self.value or []) + [list(row)]


class Thing:
    def __init__(self, kind, name, props=(), subs=None):
        object.__setattr__(self, "p", dict({n: Value() for n in props}, Name=Value(name)))
        object.__setattr__(self, "kind", kind)
        object.__setattr__(self, "subs", subs or {})

    @property
    def attr_cache(self):
        return dict(self.p, **self.subs)

    def __getattr__(self, name):
        if name in self.p:
            return self.p[name]
        if name in self.subs:
            return self.subs[name]
        raise AttributeError("Requested attribute '{}' is not present".format(name))

    def __setattr__(self, name, value):
        if name in self.p:
            self.p[name].set(value)
        else:
            object.__setattr__(self, name, value)

    def setproperties(self, *pairs):
        for n, v in zip(pairs[::2], pairs[1::2]):
            if n not in self.p:
                raise Exception("Property {} is not present".format(n))
            self.p[n].set(v)


DEFORM = ["TimeIntervalSeconds", "UseDefaultIterationParams", "MaxSteps", "ToleratedError", "MaxLoadFractionPerStep", "UseUpdatedMesh",
          "IgnoreUndrainedBehaviour", "LoadingType", "TimeStepDetermType", "SubSteps"]
SOIL = ["MaterialName", "Identification", "SoilModel", "DrainageType", "gammaUnsat", "gammaSat", "ERef", "nu", "cRef", "phi", "psi", "E50Ref", "EoedRef", "EurRef", "powerm",
        "PermHorizontalPrimary", "PermVertical", "InterfaceStrengthDetermination", "Rinter", "K0Determination", "K0Primary", "einit", "Colour",
        "lambdaModified", "kappaModified", "muModified", "Einc", "cInc", "verticalRef", "UnconfinedCompressiveStrength", "HoekBrownParameter",
        "GeologicalStrengthIndex", "DisturbanceFactor", "ERef1", "nu1", "ERef2", "nu2", "GRef2", "NumberOfPlanes", "cRef1", "phi1", "psi1", "alpha11",
        "cRef2", "phi2", "psi2", "alpha12", "RayleighAlpha", "RayleighBeta"]
PLATE = ["MaterialName", "Identification", "MaterialType", "EA1", "EI", "w", "StructNu", "Mp", "Np1", "Np2", "Isotropic", "PreventPunching", "Colour"]


class Plaxis:
    """Enough of g_i for the builder in 2D."""

    def __init__(self):
        self.n = {}
        self.calls = []
        self.DynLineLoads = []
        self.LineDisplacements = []
        self.Dynamics = Thing("Dynamics", "Dynamics", ["BoundaryXMin", "BoundaryXMax", "BoundaryYMin", "BoundaryYMax"])
        self.Phases = []
        self.InitialPhase = self._phase("InitialPhase")
        self.Phases.append(self.InitialPhase)
        self.Project = Thing("Project", "Project", ["Title", "ModelType", "ElementType"])
        self.SoilContour = Thing("SoilContour", "SoilContour")
        object.__setattr__(self.SoilContour, "initializerectangular", lambda *a: "OK")
        self.Soillayers = []

    def _new(self, kind, props=(), subs=None):
        self.n[kind] = self.n.get(kind, 0) + 1
        return Thing(kind, "{}_{}".format(kind, self.n[kind]), props, subs)

    def _phase(self, name):
        return Thing("Phase", name, ["Identification", "DeformCalcType", "PorePresCalcType", "TimeInterval", "PreviousPhase", "ShouldCalculate"], {"Deform": Thing("Deform", "Deform", DEFORM)})

    def __getattr__(self, name):
        if name.startswith("goto") or name in ("mesh", "setglobalwaterlevel", "setsoillayerlevel", "set"):
            return lambda *a: self.calls.append((name,) + a) or "OK"
        if name in ("activate", "deactivate"):
            return lambda o, p: self.calls.append((name, o.Name.value, p.Name.value))
        raise AttributeError("no command " + name)

    def _soil(self):
        return self._new("Soil", ["Material"], {"WaterConditions": Thing("WaterConditions", "WaterConditions", ["Conditions", "RefPos", "Pref", "Pinc"])})

    def soilmat(self, *a):
        return self._new("SoilMat", SOIL)

    def platemat(self, *a):
        return self._new("PlateMat", PLATE)

    def borehole(self, *a):
        return self._new("Borehole", ["Head"])

    def soillayer(self, *a):
        layer = self._new("Soillayer", [], {"Soil": self._soil()})
        self.Soillayers.append(layer)
        return layer

    def polygon(self, *pts):
        return [self._new("Polygon", [], {"Soil": self._soil()}), self._soil()]

    def plate(self, *pts):
        return [self._new("Point"), self._new("Point"), self._new("Line", ["CoarsenessFactor"]), self._new("Plate", ["Material"])]

    def lineload(self, *a):
        load = self._new("LineLoad", ["qx_start", "qy_start", "Distribution"])
        dyn = Thing("DynLineLoad", "Dyn" + load.Name.value, ["qx_start", "qy_start", "Multiplierx", "Multipliery"])
        self.DynLineLoads.append(dyn)
        return [self._new("Point"), self._new("Line"), load, dyn]

    def linedispl(self, *a):
        return self._new("LineDisplacement", ["Displacement_x", "Displacement_y", "ux_start", "uy_start", "Multiplierx", "Multipliery"])

    def drain(self, *a):
        return self._new("Drain", ["Behaviour", "h"])

    def well(self, *a):
        return self._new("Well", ["Behaviour", "Q", "Hmin"])

    def connection(self, a, b):
        self.calls.append(("connection", a.Name.value, b.Name.value))
        return self._new("Connection", ["Rotation", "Stiffness", "M_p"])

    def contraction(self, line):
        return self._new("LineContraction", ["C"])

    def neginterface(self, line):
        return self._new("NegativeInterface", ["Material"])

    posinterface = neginterface

    def loadmultiplier(self):
        return self._new("LoadMultiplier", ["Signal", "Amplitude", "Frequency", "Phase", "Table"])

    def displmultiplier(self):
        return self._new("DisplacementMultiplier", ["Signal", "Amplitude", "Frequency", "Phase", "Table", "DataType", "DriftCorrection"])

    def phase(self, parent):
        p = self._phase("Phase_{}".format(len(self.Phases)))
        self.Phases.append(p)
        return p


def base():
    return {
        "format": "ppm", "version": 2, "product": "2D", "title": "Options", "model": "plane strain", "elements": 15,
        "contour": {"xmin": 0, "ymin": -30, "xmax": 60, "ymax": 0},
        "materials": [
            {"id": "clay", "kind": "soil", "name": "Clay", "model": "Mohr-Coulomb", "gammaUnsat": 17, "gammaSat": 19, "E": 10000, "nu": 0.3, "c": 10, "phi": 25, "psi": 0, "Einc": 500, "yref": 0},
            {"id": "grout", "kind": "soil", "name": "Grout", "model": "Mohr-Coulomb", "gammaUnsat": 20, "gammaSat": 20, "E": 100000, "nu": 0.2, "c": 100, "phi": 30},
            {"id": "wall", "kind": "plate", "name": "Wall", "EA": 1e7, "EI": 1e5, "w": 5, "nu": 0.2, "Mp": 400, "Np": 5000},
        ],
        "boreholes": [{"id": "bh1", "name": "BH1", "x": 0, "top": 0, "head": -2, "layers": [{"bottom": -30, "material": "clay"}]}],
        "structures": [], "waterlevels": [], "mesh": {"coarseness": 0.06, "refine": []},
        "phases": [{"id": "p0", "name": "Initial", "calc": "K0 procedure"}, {"id": "p1", "name": "Work", "parent": "p0", "calc": "Plastic", "active": {}}],
    }


class Session:
    is_3d = False

    def new(self):
        return "OK"


class OptionTests(unittest.TestCase):
    def build(self, model):
        g = Plaxis()
        answer, objects = ppm.build(Session(), g, copy.deepcopy(model))
        self.assertEqual(answer.get("failed") or [], [])
        return g, answer, objects

    def refused(self, answer):
        return [str(r) for r in answer.get("refused") or []]

    def test_tunnel_is_a_closed_ring_with_soil_inside_and_ground_loss(self):
        m = base()
        m["structures"] = [{"id": "tun", "type": "tunnel", "name": "Tunnel", "points": [[30, -15]], "radius": 3, "segments": 12, "material": "wall", "interfaces": True, "contraction": True}]
        m["phases"][1].update(active={"tun": True, "tun/soil": False}, contraction={"tun": 0.8}, materials={}, water_in={"tun/soil": {"mode": "dry"}})
        g, answer, objects = self.build(m)
        self.assertEqual(len(objects["tun"]), 12)
        self.assertEqual(g.n["NegativeInterface"], 12)
        points = ppm.tunnel_points(m["structures"][0])
        self.assertTrue(all(abs(math.hypot(x - 30, y + 15) - 3) < 1e-5 for x, y in points))
        self.assertGreater(sum(a[0] * b[1] - b[0] * a[1] for a, b in zip(points, points[1:] + points[:1])), 0)  # counter-clockwise
        on = [c for c in g.calls if c[0] == "activate" and c[1].startswith("Plate_") and c[2] == "Phase_1"]
        self.assertEqual(len(on), 12)
        self.assertTrue(any(c[0] == "deactivate" and c[1].startswith("Soil") for c in g.calls))
        self.assertEqual({c.C.by_phase.get("Phase_1") for c in objects["tun/contraction"]}, {0.8})
        self.assertEqual(self.refused(answer), [])

    def test_plate_that_yields_and_a_hinge(self):
        m = base()
        m["structures"] = [
            {"id": "h", "type": "hinge", "name": "Hinge", "points": [[10, 0]], "plates": ["a", "b"], "rotation": "elastoplastic", "stiffness": 5000, "Mp": 120},
            {"id": "a", "type": "plate", "name": "A", "points": [[10, 0], [10, -10]], "material": "wall"},
            {"id": "b", "type": "plate", "name": "B", "points": [[10, 0], [20, 0]], "material": "wall"}]
        g, answer, objects = self.build(m)
        self.assertEqual((objects["h"].Rotation.value, objects["h"].Stiffness.value, objects["h"].M_p.value), ("Elastoplastic spring", 5000, 120))
        wall = objects["a"].Material.value
        self.assertEqual((wall.MaterialType.value, wall.Mp.value, wall.Np1.value), ("Elastoplastic", 400, 5000))
        self.assertEqual(self.refused(answer), [])

    def test_drain_well_and_prescribed_displacement(self):
        m = base()
        m["structures"] = [
            {"id": "d", "type": "drain", "name": "D", "points": [[10, -5], [20, -5]], "head": -5},
            {"id": "w", "type": "well", "name": "W", "points": [[25, 0], [25, -10]], "Q": 2.5, "hmin": -8},
            {"id": "u", "type": "linedisp", "name": "U", "points": [[0, -30], [60, -30]], "ux": 0.05, "uy": 0}]
        m["phases"][1]["active"] = {"d": True, "w": True, "u": True}
        g, answer, o = self.build(m)
        self.assertEqual((o["d"].h.value, o["w"].Q.value, o["w"].Hmin.value, o["w"].Behaviour.value), (-5, 2.5, -8, "Extraction"))
        self.assertEqual((o["u"].Displacement_x.value, o["u"].ux_start.value, o["u"].Displacement_y.value), ("Prescribed", 0.05, "Fixed"))
        self.assertEqual(self.refused(answer), [])

    def test_new_soil_models_go_in_by_their_words(self):
        m = base()
        m["materials"] += [
            {"id": "ssc", "kind": "soil", "name": "Peat", "model": "Soft soil creep", "gammaUnsat": 11, "gammaSat": 12, "lambda": 0.1, "kappa": 0.02, "mu": 0.005, "phi": 23, "c": 2},
            {"id": "hb", "kind": "soil", "name": "Rock", "model": "Hoek-Brown", "gammaUnsat": 25, "gammaSat": 25, "E": 5e6, "nu": 0.2, "sigmaci": 30000, "mi": 10, "GSI": 50, "D": 0},
            {"id": "jr", "kind": "soil", "name": "Slate", "model": "Jointed rock", "gammaUnsat": 25, "gammaSat": 25, "E1": 1e7, "nu1": 0.2, "E2": 5e6, "nu2": 0.2, "G2": 2e6,
             "c_1": 10, "phi_1": 25, "psi_1": 0, "dip_1": 45, "c_2": 20, "phi_2": 30, "dip_2": 80}]
        g = Plaxis()
        log = ppm.Log()
        mats = ppm._materials(g, m, log, False)
        self.assertEqual([str(r) for r in log.refused], [])
        self.assertEqual([mats[k].SoilModel.value for k in ("ssc", "hb", "jr")], ["Soft soil creep", "Hoek-Brown", "Jointed rock"])
        self.assertEqual((mats["ssc"].muModified.value, mats["hb"].GeologicalStrengthIndex.value, mats["jr"].NumberOfPlanes.value, mats["jr"].alpha12.value), (0.005, 50, "2 planes", 80))
        self.assertEqual((mats["clay"].Einc.value, mats["clay"].verticalRef.value), (500, 0))

    def test_material_water_and_settings_per_phase(self):
        m = base()
        m["structures"] = [{"id": "block", "type": "polygon", "name": "Block", "points": [[10, 0], [20, 0], [20, -5], [10, -5]]}]
        m["phases"][1].update(materials={"block": "grout"}, water_in={"layer0": {"mode": "head", "head": -4}, "block": {"mode": "pressure", "yref": 0, "pref": -5, "pinc": -10}},
                              settings={"max_steps": 500, "tolerance": 0.005, "updated_mesh": True})
        g, answer, o = self.build(m)
        self.assertEqual(self.refused(answer), [])
        self.assertEqual(o["block"].Soil.Material.by_phase["Phase_1"].Name.value, "SoilMat_2")
        water = o["layer0"].WaterConditions
        self.assertEqual((water.Conditions.by_phase["Phase_1"], water.RefPos.by_phase["Phase_1"]), ("Head", -4))
        water = o["block"].Soil.WaterConditions
        self.assertEqual((water.Conditions.by_phase["Phase_1"], water.Pref.by_phase["Phase_1"], water.Pinc.by_phase["Phase_1"]), ("User-defined", -5, -10))
        d = g.Phases[1].Deform
        self.assertEqual((d.UseDefaultIterationParams.value, d.MaxSteps.value, d.ToleratedError.value, d.UseUpdatedMesh.value), (False, 500, 0.005, True))
        self.assertIsNone(g.Phases[0].Deform.MaxSteps.value)

    def test_dynamic_phase(self):
        m = base()
        m["multipliers"] = [
            {"id": "quake", "name": "Quake", "kind": "displacement", "signal": "table", "data": [[0, 0], [0.01, 0.3], [0.02, -0.2]], "data_type": "acceleration"},
            {"id": "hum", "name": "Machine", "kind": "load", "signal": "harmonic", "amplitude": 1, "frequency": 10, "phase": 0}]
        m["structures"] = [
            {"id": "u", "type": "linedisp", "name": "Base", "points": [[0, -30], [60, -30]], "ux": 1, "uy": 0, "multiplier": "quake"},
            {"id": "q", "type": "lineload", "name": "Machine", "points": [[20, 0], [24, 0]], "qx": 0, "qy": -8, "multiplier": "hum"}]
        m["phases"][1].update(calc="Dynamic", active={"u": True, "q": True}, dynamic={"time": 12, "steps": 1200, "substeps": 2, "boundaries": {"xmin": "free-field", "xmax": "free-field", "ymin": "compliant base"}})
        g, answer, o = self.build(m)
        self.assertEqual(self.refused(answer), [])
        d = g.Phases[1].Deform
        self.assertEqual((d.TimeIntervalSeconds.value, d.MaxSteps.value, d.SubSteps.value, d.TimeStepDetermType.value), (12, 1200, 2, "Manual"))
        self.assertEqual(g.Dynamics.BoundaryXMin.by_phase["Phase_1"], "Free-field")
        curve = o["u"].Multiplierx.by_phase["Phase_1"]
        self.assertEqual((curve.Signal.value, curve.DataType.value, len(curve.Table.value)), ("Table", "Accelerations", 3))
        self.assertEqual(g.DynLineLoads[0].qy_start.by_phase["Phase_1"], -8)
        self.assertEqual(g.DynLineLoads[0].Multipliery.by_phase["Phase_1"].Frequency.value, 10)
        self.assertIn(("activate", "DynLineLoad_1", "Phase_1"), g.calls)
        self.assertNotIn(("activate", "LineLoad_1", "Phase_1"), g.calls)  # not on top as a steady load too

    def test_design_approach_factors_strength_and_loads_and_ends(self):
        m = base()
        m["design_approaches"] = [{"id": "ec7", "name": "EC7 set M2", "c": 1.25, "phi": 1.25, "su": 1.4, "load_permanent": 1.0, "load_variable": 1.3}]
        m["structures"] = [{"id": "q", "type": "lineload", "name": "Traffic", "points": [[20, 0], [30, 0]], "qx": 0, "qy": -10},
                           {"id": "g", "type": "lineload", "name": "Tank", "points": [[40, 0], [50, 0]], "qx": 0, "qy": -50, "nature": "permanent"}]
        m["phases"][1].update(design="ec7", active={"q": True, "g": True})
        m["phases"] += [{"id": "p2", "name": "Deeper", "parent": "p1", "calc": "Plastic", "loads": {"q": {"qy": -20}}},
                        {"id": "p3", "name": "Real values", "parent": "p2", "calc": "Plastic", "design": ""}]
        out = ppm.with_design(copy.deepcopy(m))
        soft = {x["id"]: x for x in out["materials"]}["clay~ec7"]
        self.assertAlmostEqual(soft["c"], 8)
        self.assertAlmostEqual(math.tan(math.radians(soft["phi"])), math.tan(math.radians(25)) / 1.25, 6)
        p = {x["id"]: x for x in out["phases"]}
        self.assertEqual(p["p1"]["materials"]["layer0"], "clay~ec7")
        self.assertEqual((p["p1"]["loads"]["q"]["qy"], p["p1"]["loads"]["g"]["qy"]), (-13, -50))
        self.assertEqual(p["p2"]["loads"]["q"]["qy"], -26)
        self.assertNotIn("layer0", p["p2"]["materials"])
        self.assertEqual((p["p3"]["materials"]["layer0"], p["p3"]["loads"]["q"]["qy"]), ("clay", -20))
        self.assertEqual([x["id"] for x in out["phases"]], ["p0", "p1", "p2", "p3"])
        self.build(m)

    def test_a_model_without_the_new_options_is_not_touched(self):
        m = base()
        self.assertIs(ppm.with_design(m), m)

    def test_cut_plates_are_named_after_the_object_they_belong_to(self):
        m = base()
        m["structures"] = [{"id": "a", "type": "plate", "name": "A", "points": [[10, 0], [10, -10]], "material": "wall"}, {"id": "b", "type": "plate", "name": "B", "points": [[20, 0], [20, -10]], "material": "wall"}]
        self.build(m)
        entry = {"plates": [{"name": "Plate_1_2", "x": [10, 10], "y": [-5, -10]}, {"name": "Elsewhere_7", "x": [20, 20], "y": [0, -4]}, {"name": "Plate_10", "x": [15, 15], "y": [0, -4]}]}
        ppm._name_members(entry, m)
        self.assertEqual([p.get("struct") for p in entry["plates"]], ["a", "b", None])


if __name__ == "__main__":
    unittest.main()
