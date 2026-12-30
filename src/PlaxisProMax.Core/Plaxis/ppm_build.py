"""
Plaxis ProMax Modeller: turns a Modeller model (.ppm, JSON) into a Plaxis project, and reads a calculated project's
results into a results file (.ppr) that the Viewer opens with no Plaxis.

This is the only part of the Modeller and the Viewer that needs Plaxis, and so the only part that uses a Plaxis
licence. It runs inside Plaxis ProMax's worker (op build_model and op export_results) and is also written into the
stand-alone script the Modeller exports ("Run script" in Plaxis Input).

Plaxis renames properties between versions (Eref / E, EA / EA1, MaterialName / Identification...). Every value is
set through set_first(), which tries the known names in turn and records the ones Plaxis refused, so nothing is lost
without being said: the answer lists what was made, what was refused and why.

Coordinates: 2D is x (horizontal) and y (up). 3D is x, y (horizontal) and z (up).
"""

import array
import gzip
import hashlib
import json
import math
import struct
import sys
import time

FORMAT_VERSION = 2

# ---- Names Plaxis uses for each value, newest first ------------------------------------------------------------------

SOIL_MODELS = {
    "Linear elastic": (1, "Linear elastic"),
    "Mohr-Coulomb": (2, "Mohr-Coulomb"),
    "Hardening soil": (3, "Hardening soil"),
    "HS small": (4, "HS small"),
    "Soft soil": (5, "Soft soil"),
    # By their words only: a number that means another model in some version would be set without a word.
    "Soft soil creep": (None, "Soft soil creep"),
    "Jointed rock": (None, "Jointed rock"),
    "Hoek-Brown": (None, "Hoek-Brown"),
}

DRAINAGE = {"Drained": 0, "Undrained A": 1, "Undrained B": 2, "Undrained C": 3, "Non-porous": 4}

# Modeller field -> Plaxis property names to try.
SOIL_FIELDS = {
    "gammaUnsat": ["gammaUnsat"],
    "gammaSat": ["gammaSat"],
    "E": ["Eref", "E"],
    "nu": ["nu", "nuUR"],
    "c": ["cref", "cRef"],
    "phi": ["phi"],
    "psi": ["psi"],
    "E50": ["E50ref", "E50Ref"],
    "Eoed": ["EoedRef", "Eoedref"],
    "Eur": ["EurRef", "Eurref"],
    "m": ["powerm"],
    "nuUR": ["nuUR"],
    "G0": ["G0ref", "G0Ref"],
    "gamma07": ["gamma07"],
    "lambda": ["lambdaModified", "lambda*"],
    "kappa": ["kappaModified", "kappa*"],
    "kx": ["PermHorizontalPrimary", "perm_primary_horizontal_axis", "kx"],
    "ky": ["PermVertical", "perm_vertical_axis", "ky"],
    "kz": ["PermVertical", "perm_vertical_axis", "kz"],
    "Rinter": ["Rinter"],
    "K0": ["K0Primary", "K0X"],
    "Su": ["sURef", "Su"],
    "OCR": ["OCR"],
    "POP": ["POP"],
    # Values that grow with depth, below yref.
    "Einc": ["Einc", "EInc"],
    "cinc": ["cInc", "cinc"],
    "Suinc": ["sUInc", "Suinc"],
    "yref": ["verticalRef", "yRef"],
    # Soft soil creep
    "mu": ["muModified", "mu*"],
    # Hoek-Brown (E is the rock mass's)
    "sigmaci": ["UnconfinedCompressiveStrength", "sigmaCI"],
    "mi": ["HoekBrownParameter", "mi"],
    "GSI": ["GeologicalStrengthIndex", "GSI"],
    "D": ["DisturbanceFactor", "D"],
    "psimax": ["MaximumDilatationAngle", "MaximumDilitationAngle", "psiMax"],
    "sigmapsi": ["MinorPrincipalStress", "sigmaPsi"],
    # Jointed rock: the intact rock, then up to three joint directions
    "E1": ["ERef1", "E1"],
    "nu1": ["nu1"],
    "E2": ["ERef2", "E2"],
    "nu2": ["nu2"],
    "G2": ["GRef2", "G2"],
    # Damping, for dynamic phases
    "rayleighA": ["RayleighAlpha"],
    "rayleighB": ["RayleighBeta"],
}
for _n in ("1", "2", "3"):
    SOIL_FIELDS.update({"c_" + _n: ["cRef" + _n], "phi_" + _n: ["phi" + _n], "psi_" + _n: ["psi" + _n],
                        "dip_" + _n: ["alpha1" + _n], "strike_" + _n: ["alpha2" + _n], "tension_" + _n: ["TensileStrength" + _n]})

PLATE_FIELDS = {"EA": ["EA1", "EA"], "EI": ["EI"], "w": ["w", "W"], "nu": ["StructNu", "nu"], "d": ["d"],
                "E": ["E1", "E"], "t": ["d"], "gamma": ["Gamma", "gamma"],
                "Mp": ["Mp"], "Np": ["Np1", "Np"], "Np2": ["Np2"], "rayleighA": ["RayleighAlpha"], "rayleighB": ["RayleighBeta"]}
ANCHOR_FIELDS = {"EA": ["EA"], "Lspacing": ["Lspacing"], "Fmax": ["FMaxTens", "Fmax"]}
GEOGRID_FIELDS = {"EA": ["EA1", "EA"]}
EMBEDDED_FIELDS = {"E": ["E"], "gamma": ["gamma", "Gamma"], "diameter": ["Diameter"], "Lspacing": ["Lspacing"],
                   "Tskin_start": ["TSkinStartMax", "Tskin_start_max"], "Tskin_end": ["TSkinEndMax", "Tskin_end_max"],
                   "Fmax": ["Fmax", "FMax"]}

# The 2D mesh command takes the element size factor; Plaxis's names for it.
MESH_SIZES = {"Very coarse": 0.12, "Coarse": 0.08, "Medium": 0.06, "Fine": 0.04, "Very fine": 0.03}

CALC_TYPES = {
    "K0 procedure": ["K0 procedure", "K0procedure"],
    "Gravity loading": ["Gravity loading", "Gravityloading"],
    "Plastic": ["Plastic"],
    "Consolidation": ["Consolidation"],
    "Safety": ["Safety"],
    "Fully coupled": ["Fully coupled flow-deformation", "Fullycoupled"],
    "Dynamic": ["Dynamic"],
}

# How the Modeller words the water in one soil layer or polygon, and Plaxis's word for it.
WATER_IN = {"global": "Global level", "dry": "Dry", "interpolate": "Interpolate", "head": "Head", "pressure": "User-defined"}


# ---- Small helpers ---------------------------------------------------------------------------------------------------


def _one_line(ex):
    text = str(ex).strip().splitlines()
    text = [t for t in text if t.strip() and not t.startswith("Unsuccessful command")]
    return (text[-1] if text else type(ex).__name__)[:300]


def _stop_if_gone(ex):
    """Ends the build when Plaxis itself is gone, instead of listing every later step as failed."""
    text = (type(ex).__name__ + " " + str(ex)).lower()
    if any(w in text for w in ("connectionerror", "connection refused", "max retries", "connection aborted", "remotedisconnected", "forcibly closed")):
        raise ex


def _label(obj):
    for name in ("Name", "Identification", "MaterialName"):
        try:
            v = getattr(obj, name)
            v = getattr(v, "value", v)
            if isinstance(v, str) and v:
                return v
        except Exception:
            continue
    return str(obj)


def _pick(made, prefix):
    """The object of a kind among what a Plaxis command made (plate() gives points, a line and the plate)."""
    items = made if isinstance(made, (list, tuple)) else [made]
    for obj in reversed(items):
        if _label(obj).startswith(prefix):
            return obj
    return items[-1] if items else None


class Log:
    """What the build did: objects made, values Plaxis refused, and steps that failed (with the reason)."""

    def __init__(self):
        self.made = []
        self.refused = []
        self.failed = []
        self.ids = {}
        self.names = {}  # Plaxis's name of each object -> the Modeller's id, to label the results

    def ok(self, what, obj=None, ident=None):
        self.made.append(what if obj is None else "{} ({})".format(what, "{} parts".format(len(obj)) if isinstance(obj, list) else _label(obj)))
        if ident and obj is not None:
            self.ids[ident] = _label(obj)
            for part in obj if isinstance(obj, list) else [obj]:
                self.names[_label(part)] = ident

    def refuse(self, where, field, why):
        self.refused.append({"object": where, "value": field, "why": why})

    def fail(self, what, ex):
        _stop_if_gone(ex)
        self.failed.append({"step": what, "why": _one_line(ex)})

    def answer(self):
        return {"made": self.made, "refused": self.refused, "failed": self.failed, "plaxis_names": self.ids}


def all_values(answer):
    """
    Every value of a getresults answer. Looping over it asks Plaxis for 100 values at a time, which is a thousand
    requests for one result of a big model; a slice comes in one request.
    """
    if isinstance(answer, (int, float)):
        return [answer]
    if isinstance(answer, str):
        raise ValueError(answer or "no values")
    if isinstance(answer, (list, tuple)):
        return list(answer)
    try:
        count = len(answer)
        out = []
        while len(out) < count:
            part = answer[len(out):min(len(out) + 20000, count)]
            if not part:
                break
            out.extend(part)
        if len(out) == count:
            return out
    except (TypeError, AttributeError):
        pass
    return list(answer)


def _property_names(obj):
    """The names Plaxis gives this object (properties and commands), or None when they can't be read."""
    try:
        names = obj.attr_cache
    except Exception:
        return None
    return names if isinstance(names, dict) else None


def choice(member, value):
    """A choice given by its word ("Undrained A", "K0 procedure") as Plaxis's number for it, spaces and case aside."""
    words = getattr(member, "enum_dict", None) if isinstance(value, str) else None
    if not isinstance(words, dict):
        return value

    def bare(text):
        return "".join(c for c in str(text).lower() if c.isalnum())
    return next((number for word, number in words.items() if bare(word) == bare(value)), value)


def set_first(obj, names, value, log, where, field):
    """
    Sets the first of names that Plaxis takes; records a refusal when none does. plxscripting lets Python assign ANY
    name to a Plaxis object without a word, so a name Plaxis doesn't have is never assigned: it would look set, the
    next name would never be tried, and the value would be lost.
    """
    last = None
    known = _property_names(obj)
    for name in names:
        real = name
        if known is not None:
            real = name if name in known else next((k for k in known if k.lower() == name.lower()), None)
        try:
            obj.setproperties(real or name, value)
            return real or name
        except Exception as ex:
            _stop_if_gone(ex)
            last = ex
        if known is not None and real is None:
            last = ValueError("Plaxis has no property {} here".format(" or ".join(names)))
            continue
        try:
            setattr(obj, real, choice(known[real], value) if known is not None else value)
            return real
        except Exception as ex:
            _stop_if_gone(ex)
            last = ex
    log.refuse(where, field, _one_line(last) if last else "no name to try")
    return None


def _assign(obj, name, value):
    """obj.name = value, but an error when Plaxis has no such property (plxscripting would take it without a word)."""
    known = _property_names(obj)
    if known is not None and name not in known:
        raise ValueError("Plaxis has no property {} here".format(name))
    setattr(obj, name, value)


def _num(v):
    return v is not None and isinstance(v, (int, float)) and not (isinstance(v, float) and math.isnan(v))


def _pt(p, is_3d):
    return (float(p[0]), float(p[1]), float(p[2])) if is_3d else (float(p[0]), float(p[1]))


# ---- Partial factors -----------------------------------------------------------------------------------------------


def _factored_soil(m, f, ident, name):
    """A soil with its strength divided by the partial factors (on tan phi for the friction angle)."""
    out = dict(m, id=ident, name=name)

    def over(field, factor):
        if _num(m.get(field)) and _num(factor) and factor > 0:
            out[field] = m[field] / factor
    for field in ["c", "cinc"] + ["c_" + n for n in "123"]:
        over(field, f.get("c"))
    for field in ("Su", "Suinc"):
        over(field, f.get("su"))
    for phi, psi in [("phi", "psi")] + [("phi_" + n, "psi_" + n) for n in "123"]:
        if _num(m.get(phi)) and _num(f.get("phi")) and f["phi"] > 0:
            out[phi] = round(math.degrees(math.atan(math.tan(math.radians(m[phi])) / f["phi"])), 6)
            if _num(m.get(psi)) and m[psi] > out[phi]:
                out[psi] = out[phi]
    return out


def with_design(model, log=None):
    """
    The model with its design approaches worked out: a phase with one uses soils of factored strength and factored
    loads, and so do the phases that start from it, until one asks for the plain values again (design ""). The soils
    are ordinary materials with the approach in their name, so Plaxis shows exactly what was calculated.
    """
    approaches = {a.get("id"): a for a in model.get("design_approaches") or []}
    phases = model.get("phases") or []
    if not any(p.get("design") in approaches for p in phases if p.get("design")):
        return model
    model = dict(model, materials=list(model.get("materials") or []))
    base = {m.get("id"): m for m in model["materials"]}
    made = {}

    def soil(mid, approach):
        m = base.get(mid)
        if m is None or approach is None or m.get("kind", "soil") != "soil" or m.get("model") == "Linear elastic":
            return mid
        if m.get("model") == "Hoek-Brown":
            if log is not None:
                log.refuse(m.get("name"), "design approach", "partial factors are not applied to Hoek-Brown rock")
            return mid
        key = (mid, approach["id"])
        if key not in made:
            made[key] = "{}~{}".format(mid, approach["id"])
            model["materials"].append(_factored_soil(m, approach, made[key], "{} ({})".format(m.get("name") or mid, approach.get("name") or approach["id"])))
        return made[key]
    at_start = {}
    holes = model.get("boreholes") or []
    for i, layer in enumerate((holes[0].get("layers") if holes else None) or []):
        at_start["layer{}".format(i)] = layer.get("material")
    structs = {s.get("id"): s for s in model.get("structures") or []}
    for sid, s in structs.items():
        if s.get("type") == "polygon" and s.get("material"):
            at_start[sid] = s["material"]
    load_keys = ("qx", "qy", "qz", "fx", "fy", "fz")
    loads0 = {sid: {k: s[k] for k in load_keys if _num(s.get(k))} for sid, s in structs.items() if s.get("type") in ("lineload", "pointload", "surfaceload")}
    state, out = {}, []
    for p in _parents_first(phases):
        parent = state.get(p.get("parent"))
        mats0, loads, approach = (dict(parent[0]), {k: dict(v) for k, v in parent[1].items()}, parent[2]) if parent else (dict(at_start), {k: dict(v) for k, v in loads0.items()}, None)
        before = approach
        if "design" in p and p["design"] is not None:
            approach = approaches.get(p["design"])
        mats0.update(p.get("materials") or {})
        for sid, v in (p.get("loads") or {}).items():
            if sid in loads:
                loads[sid].update({k: x for k, x in v.items() if _num(x)})
        state[p.get("id")] = (mats0, loads, approach)
        if approach is None and before is None:
            out.append(p)
            continue
        q = dict(p)
        touched = set(mats0) if approach is not before else set(p.get("materials") or {})
        q["materials"] = dict(p.get("materials") or {}, **{sid: soil(mats0[sid], approach) for sid in touched if mats0.get(sid)})
        touched = set(loads) if approach is not before else set(p.get("loads") or {}) & set(loads)
        q["loads"] = dict(p.get("loads") or {})
        for sid in touched:
            permanent = structs[sid].get("nature") == "permanent"
            f = (approach or {}).get("load_permanent" if permanent else "load_variable")
            f = f if _num(f) else 1.0
            q["loads"][sid] = {k: x * f for k, x in loads[sid].items()}
        out.append(q)
    order = {p.get("id"): i for i, p in enumerate(phases)}
    model["phases"] = sorted(out, key=lambda p: order.get(p.get("id"), 0))
    return model


# ---- Build ---------------------------------------------------------------------------------------------------------

# The last build's objects: Plaxis's name -> the Modeller's id (the results come out under Plaxis's names).
LAST_NAMES = {}


def build(s_i, g_i, model, new_project=True):
    """Builds the whole model in the open Plaxis Input. Returns the log's answer and the map of object ids."""
    log = Log()
    LAST_NAMES.clear()
    is_3d = model.get("product") == "3D"
    model = with_design(model, log)
    if new_project:
        try:
            s_i.new()
        except Exception as ex:
            log.fail("new project", ex)
    project = getattr(g_i, "Project", None)
    if project is not None:
        if model.get("title"):
            set_first(project, ["Title"], model["title"], log, "project", "title")
        if not is_3d:
            set_first(project, ["ModelType"], "Axisymmetry" if model.get("model") == "axisymmetric" else "Plane strain", log, "project", "model")
            set_first(project, ["ElementType"], "6-Noded" if model.get("elements") == 6 else "15-Noded", log, "project", "elements")
        units = model.get("units") or {}
        for field, name in (("length", "UnitLength"), ("force", "UnitForce"), ("time", "UnitTime")):
            if units.get(field):
                set_first(project, [name], units[field], log, "project", field)

    _soil_mode(g_i)
    c = model.get("contour") or {}
    try:
        if is_3d:
            g_i.SoilContour.initializerectangular(float(c["xmin"]), float(c["ymin"]), float(c["xmax"]), float(c["ymax"]))
        else:
            g_i.SoilContour.initializerectangular(float(c["xmin"]), float(c.get("ymin", -50)), float(c["xmax"]), float(c.get("ymax", 0)))
        log.ok("soil contour")
    except Exception as ex:
        log.fail("soil contour", ex)

    mats = _materials(g_i, model, log, is_3d)
    objects = {}
    _boreholes(g_i, model, mats, log, is_3d, objects)
    _structures(g_i, model, mats, log, is_3d, objects)
    if model.get("multipliers"):
        model = dict(model, _curves=_multipliers(g_i, model, log))
    _water(g_i, model, log, is_3d, objects)
    _mesh(g_i, model, log, is_3d, objects)
    _phases(g_i, model, log, is_3d, objects, mats)
    LAST_NAMES.update(log.names)
    out = log.answer()
    out["counts"] = {"materials": len(mats), "objects": len(objects), "phases": len(model.get("phases") or [])}
    return out, objects


def _soil_mode(g_i):
    try:
        g_i.gotosoil()
    except Exception:
        pass


def _materials(g_i, model, log, is_3d=False):
    mats = {}
    for m in model.get("materials") or []:
        kind = m.get("kind", "soil")
        name = m.get("name") or m.get("id")
        try:
            if kind == "soil":
                mat = g_i.soilmat()
                fields = SOIL_FIELDS
                if is_3d:
                    # The Modeller gives one horizontal permeability (kx) and the vertical one (kz; ky in older models).
                    # Plaxis 3D has two horizontal ones: both take kx.
                    fields = dict(SOIL_FIELDS, ky=["PermHorizontalSecondary", "perm_secondary_horizontal_axis", "ky"])
                    m = dict(m, ky=m.get("kx"), kz=m.get("kz") if _num(m.get("kz")) else m.get("ky"))
            elif kind == "plate":
                mat = g_i.platemat()
                fields = PLATE_FIELDS
            elif kind == "anchor":
                mat = g_i.anchormat()
                fields = ANCHOR_FIELDS
            elif kind == "geogrid":
                mat = g_i.geogridmat()
                fields = GEOGRID_FIELDS
            elif kind == "embedded":
                mat = g_i.embeddedbeammat()
                fields = EMBEDDED_FIELDS
            else:
                log.refuse(name, "kind", "unknown material kind " + kind)
                continue
        except Exception as ex:
            log.fail("material " + name, ex)
            continue
        set_first(mat, ["MaterialName", "Identification"], name, log, name, "name")
        if m.get("colour"):
            try:
                rgb = int(m["colour"].lstrip("#"), 16)
                set_first(mat, ["Colour"], ((rgb & 0xFF) << 16) | (rgb & 0xFF00) | (rgb >> 16), log, name, "colour")
            except ValueError:
                pass
        if kind == "soil":
            model_name = m.get("model", "Mohr-Coulomb")
            number, text = SOIL_MODELS.get(model_name, (2, "Mohr-Coulomb"))
            if set_first(mat, ["SoilModel"], text, Log() if number else log, name, "model") is None and number:
                set_first(mat, ["SoilModel"], number, log, name, "model")
            drainage = m.get("drainage", "Drained")
            if set_first(mat, ["DrainageType"], drainage, Log(), name, "drainage") is None:
                set_first(mat, ["DrainageType"], DRAINAGE.get(drainage, 0), log, name, "drainage")
            if _num(m.get("Rinter")):
                set_first(mat, ["InterfaceStrengthDetermination"], "Manual", Log(), name, "Rinter")
            if _num(m.get("K0")):
                set_first(mat, ["K0Determination"], "Manual", Log(), name, "K0")
            if model_name == "Jointed rock":
                planes = max([int(n) for n in "123" if _num(m.get("phi_" + n))] or [1])
                set_first(mat, ["NumberOfPlanes", "NumberOfPlanesIndex"], "{} plane{}".format(planes, "" if planes == 1 else "s"), log, name, "number of joint directions")
        if kind == "plate" and m.get("isotropic", True):
            set_first(mat, ["Isotropic", "IsIsotropic"], True, Log(), name, "isotropic")
        if kind == "plate" and _num(m.get("Mp")):
            # Before Mp and Np: Plaxis has no such values while the plate is elastic.
            set_first(mat, ["MaterialType", "Elasticity"], "Elastoplastic", log, name, "yielding plate")
        for field, names in fields.items():
            if _num(m.get(field)):
                set_first(mat, names, float(m[field]), log, name, field)
        mats[m.get("id")] = mat
        log.ok("material " + name, mat, m.get("id"))
    return mats


def _boreholes(g_i, model, mats, log, is_3d, objects):
    holes = model.get("boreholes") or []
    if not holes:
        return
    _soil_mode(g_i)
    layer_count = 0
    for index, hole in enumerate(holes):
        name = hole.get("name") or hole.get("id")
        try:
            bh = g_i.borehole(float(hole["x"]), float(hole.get("y", 0))) if is_3d else g_i.borehole(float(hole["x"]))
        except Exception as ex:
            log.fail("borehole " + name, ex)
            continue
        objects[hole.get("id")] = bh
        if _num(hole.get("head")):
            set_first(bh, ["Head"], float(hole["head"]), log, name, "head")
        layers = hole.get("layers") or []
        top = float(hole.get("top", 0))
        if layer_count == 0 and layers:
            level = top
            for layer in layers:
                try:
                    g_i.soillayer(max(0.01, level - float(layer["bottom"])))
                except Exception as ex:
                    log.fail("soil layer under {}".format(level), ex)
                level = float(layer["bottom"])
            layer_count = len(layers)
        levels = [top] + [float(l["bottom"]) for l in layers[:layer_count]]
        for i, level in enumerate(levels):
            try:
                g_i.setsoillayerlevel(bh, i, level)
            except Exception as ex:
                log.fail("{} level {}".format(name, i), ex)
        if len(layers) != layer_count:
            log.refuse(name, "layers", "{} layers given, the model has {}; boreholes must have the same layers (a layer can be 0 thick)".format(len(layers), layer_count))
        if index == 0:
            soil_layers = _list(lambda: g_i.SoilLayers) or _list(lambda: g_i.Soillayers)
            for i, layer in enumerate(soil_layers):
                # The Modeller calls the layers layer0, layer1... in its phases: a stage can switch a whole layer off.
                soil = getattr(layer, "Soil", None)
                objects["layer{}".format(i)] = getattr(soil, "value", soil)
            for i, layer in enumerate(layers[: len(soil_layers)]):
                mat = mats.get(layer.get("material"))
                if mat is None:
                    log.refuse(name, "layer {}".format(i + 1), "no material " + str(layer.get("material")))
                    continue
                try:
                    _assign(soil_layers[i].Soil, "Material", mat)
                except Exception as ex:
                    log.fail("layer {} material".format(i + 1), ex)
        log.ok("borehole " + name, bh, hole.get("id"))


def _list(fn):
    try:
        return list(fn())
    except Exception:
        return []


def _structures(g_i, model, mats, log, is_3d, objects):
    items = model.get("structures") or []
    if not items:
        return
    try:
        g_i.gotostructures()
    except Exception as ex:
        log.fail("structures mode", ex)
    for s in sorted(items, key=lambda q: q.get("type") == "hinge"):  # a hinge needs its plates first
        kind = s.get("type")
        name = s.get("name") or s.get("id")
        pts = [_pt(p, is_3d) for p in s.get("points") or []]
        if kind == "tunnel" and not is_3d:
            _tunnel(g_i, s, name, pts, mats, log, objects)
            continue
        if kind == "hinge":
            _hinge(g_i, s, name, log, objects)
            continue
        try:
            obj = _make(g_i, s, kind, pts, is_3d)
        except Exception as ex:
            log.fail("{} {}".format(kind, name), ex)
            continue
        if obj is None:
            log.refuse(name, "type", "not made: " + str(kind))
            continue
        objects[s.get("id")] = obj
        mat = mats.get(s.get("material"))
        if mat is not None:
            target = obj
            if kind == "polygon":
                target = getattr(obj, "Soil", obj)
            try:
                _assign(target, "Material", mat)
            except Exception as ex:
                log.refuse(name, "material", _one_line(ex))
        _loads_values(obj, s, log, name, is_3d, None)
        if kind in ("linedisp", "surfdisp"):
            for axis in ("x", "y", "z") if is_3d else ("x", "y"):
                v = s.get("u" + axis)
                set_first(obj, ["Displacement_" + axis], "Free" if not _num(v) else "Fixed" if v == 0 else "Prescribed", log, name, "u" + axis)
                if _num(v) and v != 0:
                    set_first(obj, ["u{}_start".format(axis), "u" + axis] if kind == "linedisp" else ["u" + axis, "u{}_start".format(axis)], float(v), log, name, "u" + axis)
        if kind == "drain" and _num(s.get("head")):
            set_first(obj, ["h"], float(s["head"]), log, name, "head")
        if kind == "well":
            set_first(obj, ["Behaviour"], "Infiltration" if s.get("behaviour") == "infiltration" else "Extraction", log, name, "behaviour")
            if _num(s.get("Q")):
                set_first(obj, ["Q", "Q_well"], abs(float(s["Q"])), log, name, "discharge")
            if _num(s.get("hmin")):
                set_first(obj, ["Hmin", "h_min"], float(s["hmin"]), log, name, "lowest head")
        if kind == "fixedanchor":
            angle = math.radians(float(s.get("angle", 0)))
            set_first(obj, ["Direction_x"], math.cos(angle), log, name, "direction")
            set_first(obj, ["Direction_y"], math.sin(angle), log, name, "direction")
            if _num(s.get("length")):
                set_first(obj, ["EquivalentLength"], float(s["length"]), log, name, "length")
        if s.get("interfaces") and kind in ("plate", "geogrid", "line"):
            line = getattr(obj, "_ppm_line", None)
            if line is None:
                # Parent is a property; the command takes the line or surface itself, which is its value.
                parent = getattr(obj, "Parent", None)
                line = getattr(parent, "value", parent)
            for side in ("posinterface", "neginterface"):
                try:
                    getattr(g_i, side)(line if line is not None else obj)
                except Exception as ex:
                    log.fail("{} {}".format(name, side), ex)
        log.ok("{} {}".format(kind, name), obj, s.get("id"))


def _make(g_i, s, kind, pts, is_3d):
    if kind == "plate":
        if is_3d:
            if len(pts) == 2 and _num(s.get("depth")):
                (x1, y1, z1), (x2, y2, z2) = pts
                d = float(s["depth"])
                pts = [(x1, y1, z1), (x2, y2, z2), (x2, y2, z2 - d), (x1, y1, z1 - d)]
            return _pick(g_i.plate(*pts), "Plate")
        made = g_i.plate(*pts)
        plate = _pick(made, "Plate")
        line = _pick(made, "Line")
        try:
            object.__setattr__(plate, "_ppm_line", line)
        except Exception:
            pass
        return plate
    if kind == "anchor":
        return _pick(g_i.n2nanchor(*pts), "NodeToNodeAnchor")
    if kind == "fixedanchor":
        return _pick(g_i.fixedendanchor(*pts[:1]), "FixedEndAnchor")
    if kind == "geogrid":
        return _pick(g_i.geogrid(*pts), "Geogrid")
    if kind == "embedded":
        if is_3d:
            return _pick(g_i.embeddedbeam(*pts), "EmbeddedBeam")
        return _pick(g_i.embeddedbeamrow(*pts), "EmbeddedBeamRow")
    if kind == "interface":
        return _pick(g_i.posinterface(*pts) if s.get("side", "positive") == "positive" else g_i.neginterface(*pts), "Interface")
    if kind == "polygon":
        if is_3d:
            surface = _pick(g_i.surface(*pts), "Polygon")
            depth = float(s.get("depth", 1))
            return _pick(g_i.extrude(surface, 0, 0, -depth), "Volume")
        made = g_i.polygon(*pts)
        poly = _pick(made, "Polygon")
        soil = _pick(made, "Soil")
        try:
            object.__setattr__(poly, "Soil", soil)
        except Exception:
            pass
        return poly
    if kind == "lineload":
        return _pick(g_i.lineload(*pts), "LineLoad")
    if kind == "pointload":
        return _pick(g_i.pointload(*pts[:1]), "PointLoad")
    if kind == "surfaceload" and is_3d:
        return _pick(g_i.surfload(*pts), "SurfaceLoad")
    if kind == "linedisp":
        return _pick(g_i.linedispl(*pts), "LineDisplacement")
    if kind == "surfdisp" and is_3d:
        return _pick(g_i.surfdispl(*pts), "SurfaceDisplacement")
    if kind == "drain" and not is_3d:
        return _pick(g_i.drain(*pts), "Drain")
    if kind == "well":
        return _pick(g_i.well(*pts), "Well")
    return None


def tunnel_points(s):
    """The corners of a round tunnel's lining, counter-clockwise from its right-hand side."""
    x, y = float(s["points"][0][0]), float(s["points"][0][1])
    r, n = float(s["radius"]), max(8, min(72, int(s.get("segments") or 24)))
    return [(round(x + r * math.cos(2 * math.pi * i / n), 6), round(y + r * math.sin(2 * math.pi * i / n), 6)) for i in range(n)]


def _tunnel(g_i, s, name, pts, mats, log, objects):
    """
    A round tunnel as a ring of straight plates round a soil polygon: "<id>" is the lining, "<id>/soil" the ground
    inside, "<id>/contraction" the ground loss. Made of the same commands as any plate, so it needs no tunnel designer.
    """
    ident = s.get("id")
    try:
        ring = tunnel_points(s)
        inside = _make(g_i, {"type": "polygon"}, "polygon", ring, False)
        objects[ident + "/soil"] = inside
        log.ok("ground inside " + name, inside, ident + "/soil")
    except Exception as ex:
        log.fail("tunnel " + name, ex)
        return
    mat = mats.get(s.get("material"))
    plates, losses = [], []
    for i, a in enumerate(ring):
        try:
            plate = _make(g_i, {"type": "plate"}, "plate", [a, ring[(i + 1) % len(ring)]], False)
            plates.append(plate)
            if mat is not None:
                _assign(plate, "Material", mat)
            line = getattr(plate, "_ppm_line", None)
            if s.get("interfaces"):
                g_i.neginterface(line if line is not None else plate)  # counter-clockwise: the right-hand side is outside
            if s.get("contraction"):
                losses.append(_pick(_first_command(g_i, ("contraction", "linecontraction"))(line if line is not None else plate), "LineContraction"))
        except Exception as ex:
            log.fail("{}: lining part {}".format(name, i + 1), ex)
    objects[ident] = plates
    if losses:
        objects[ident + "/contraction"] = losses
    log.ok("tunnel " + name, plates, ident)


def _first_command(g_i, names):
    for name in names:
        command = getattr(g_i, name, None)
        if command is not None:
            return command
    raise ValueError("Plaxis has no command " + " or ".join(names))


def _hinge(g_i, s, name, log, objects):
    """A hinge where two plates meet: Plaxis calls it a connection, between one plate and the other."""
    pair = [objects.get(p) for p in s.get("plates") or []]
    if len(pair) != 2 or any(p is None or isinstance(p, list) for p in pair):
        log.refuse(name, "hinge", "it needs the two plates it joins")
        return
    try:
        made = _pick(g_i.connection(pair[0], pair[1]), "Connection")
    except Exception as ex:
        log.fail("hinge " + name, ex)
        return
    kind = {"free": "Free", "elastic": "Elastic spring", "elastoplastic": "Elastoplastic spring"}.get(s.get("rotation") or "free", "Free")
    set_first(made, ["Rotation"], kind, log, name, "rotation")
    if kind != "Free" and _num(s.get("stiffness")):
        set_first(made, ["Stiffness"], float(s["stiffness"]), log, name, "stiffness")
    if kind == "Elastoplastic spring" and _num(s.get("Mp")):
        set_first(made, ["M_p", "Mp"], float(s["Mp"]), log, name, "Mp")
    objects[s.get("id")] = made
    log.ok("hinge " + name, made, s.get("id"))


def _multipliers(g_i, model, log):
    """The time curves of dynamic loads and displacements, by the Modeller's id."""
    out = {}
    for m in model.get("multipliers") or []:
        name = m.get("name") or m.get("id")
        try:
            curve = _pick(_first_command(g_i, ("displmultiplier",) if m.get("kind") == "displacement" else ("loadmultiplier",))(), "")
        except Exception as ex:
            log.fail("time curve " + name, ex)
            continue
        table = m.get("signal") == "table"
        set_first(curve, ["Signal"], "Table" if table else "Harmonic", log, name, "signal")
        if table:
            points = [[float(t), float(v)] for t, v in m.get("data") or []]
            try:
                getattr(curve, "Table").set(points)
            except Exception as first:
                _stop_if_gone(first)
                try:
                    for t, v in points:
                        curve.Table.add(t, v)
                except Exception as ex:
                    log.fail("time curve {}: its {} points".format(name, len(points)), ex)
            if m.get("kind") == "displacement":
                set_first(curve, ["DataType"], {"velocity": "Velocities", "acceleration": "Accelerations"}.get(m.get("data_type"), "Displacements"), log, name, "kind of values")
                if m.get("drift_correction"):
                    set_first(curve, ["DriftCorrection"], True, log, name, "drift correction")
        else:
            for field, names in (("amplitude", ["Amplitude"]), ("frequency", ["Frequency"]), ("phase", ["Phase"])):
                if _num(m.get(field)):
                    set_first(curve, names, float(m[field]), log, name, field)
        out[m.get("id")] = curve
        log.ok("time curve " + name, curve, m.get("id"))
    return out


def _loads_values(obj, s, log, name, is_3d, phase):
    """A load's values (in the structures, or per phase when phase is given: Plaxis keeps a value per phase)."""
    kind = s.get("type")
    if kind not in ("lineload", "pointload", "surfaceload"):
        return
    if kind == "lineload":
        pairs = [("qx", ["qx_start"]), ("qy", ["qy_start"]), ("qz", ["qz_start"])]
    elif kind == "pointload":
        pairs = [("fx", ["Fx"]), ("fy", ["Fy"]), ("fz", ["Fz"])]
    else:
        pairs = [("qz", ["sigz", "sigmaz"])]
    values = s if phase is None else phase
    for field, names in pairs:
        if not _num(values.get(field)):
            continue
        if phase is None:
            set_first(obj, names, float(values[field]), log, name, field)


def _water(g_i, model, log, is_3d, objects):
    levels = model.get("waterlevels") or []
    if not levels:
        return
    try:
        g_i.gotoflow()
    except Exception as ex:
        log.fail("flow conditions mode", ex)
        return
    for w in levels:
        name = w.get("name") or w.get("id")
        pts = [_pt(p, is_3d) for p in w.get("points") or []]
        try:
            made = g_i.waterlevel(*pts)
            wl = _pick(made, "UserWaterLevel")
            objects[w.get("id")] = wl
            if w.get("name"):
                set_first(wl, ["Name"], name.replace(" ", "_"), Log(), name, "name")
            log.ok("water level " + name, wl, w.get("id"))
        except Exception as ex:
            log.fail("water level " + name, ex)


def _mesh(g_i, model, log, is_3d, objects):
    mesh = model.get("mesh") or {}
    try:
        g_i.gotomesh()
    except Exception as ex:
        log.fail("mesh mode", ex)
        return
    for r in mesh.get("refine") or []:
        obj = objects.get(r.get("object"))
        if obj is None or not _num(r.get("factor")):
            continue
        for part in obj if isinstance(obj, list) else [obj]:
            target = getattr(part, "_ppm_line", None) or part
            set_first(target, ["CoarsenessFactor"], float(r["factor"]), log, r.get("object"), "mesh refinement")
    size = mesh.get("factor") if _num(mesh.get("factor")) else MESH_SIZES.get(mesh.get("coarseness", "Medium"), 0.06)
    try:
        g_i.mesh(float(size))
        log.ok("mesh ({})".format(mesh.get("coarseness", "Medium")))
    except Exception as ex:
        log.fail("mesh", ex)


def _staged(g_i, design, label):
    """Plaxis's staged objects that come from a design object (a polygon's soil becomes Soil_7_1, Soil_7_2...)."""
    out = []
    if design is None:
        return out
    if isinstance(design, list):
        return [part for d in design for part in _staged(g_i, d, label)]
    soil = getattr(design, "Soil", None)
    names = [_label(design)]
    if soil is not None:
        names.append(_label(soil))
    for coll in ("Soils", "Plates", "Geogrids", "EmbeddedBeamRows", "EmbeddedBeams", "NodeToNodeAnchors",
                 "FixedEndAnchors", "LineLoads", "PointLoads", "SurfaceLoads", "Interfaces", "Drains", "Wells",
                 "LineDisplacements", "SurfaceDisplacements", "LineContractions"):
        for obj in _list(lambda c=coll: getattr(g_i, c)):
            n = _label(obj)
            if any(n == k + "_1" or n.startswith(k + "_") for k in names):
                out.append(obj)
    return out


def _set_in_phase(g_i, design, ident, prop, phase, value):
    """
    A value that Plaxis keeps per phase, on the object or, where other objects cut it, on each of its parts. False when
    any of them did not take it.
    """
    if isinstance(design, list):
        return bool(design) and all([_set_in_phase(g_i, d, ident, prop, phase, value) for d in design])
    try:
        getattr(design, prop)[phase] = value
        return True
    except Exception as ex:
        _stop_if_gone(ex)
    parts = _staged(g_i, design, ident)
    try:
        for part in parts:
            getattr(part, prop)[phase] = value
    except Exception as ex:
        _stop_if_gone(ex)
        return False
    return bool(parts)


def _parents_first(phases):
    """The phases with each one after the phase it starts from, whatever order they are listed in."""
    out, left = [], list(phases)
    listed = {p.get("id") for p in phases}
    while left:
        placed = {p.get("id") for p in out}
        ready = [p for p in left if p.get("parent") in placed or p.get("parent") not in listed]
        if not ready:
            return out + left  # a loop: the model check says so
        nxt = ready[0]
        out.append(nxt)
        left.remove(nxt)
    return out


def _switch(g_i, what, obj, ident, phase, name, log):
    """Switches an object on or off in a phase; a cut object through its parts."""
    for one in obj if isinstance(obj, list) else [obj]:
        target = getattr(one, "Soil", None) or one
        try:
            getattr(g_i, what)(target, phase)
        except Exception as first:
            staged = _staged(g_i, one, ident)
            if not staged:
                log.fail("{}: {} {}".format(name, what, ident), first)
                continue
            for st in staged:
                try:
                    getattr(g_i, what)(st, phase)
                except Exception as ex:
                    log.fail("{}: {} {}".format(name, what, _label(st)), ex)


def _soil_of(obj):
    return getattr(obj, "Soil", None) or obj


def _water_in(g_i, obj, ident, phase, name, w, log):
    """The water in one soil layer or polygon in a phase: dry, a head of its own, between its neighbours, or a pressure."""
    word = WATER_IN.get(w.get("mode"))
    if word is None:
        log.refuse(name, "water in " + ident, "unknown choice " + str(w.get("mode")))
        return
    soil = _soil_of(obj)
    values = [("Conditions", word)]
    if w.get("mode") == "head" and _num(w.get("head")):
        values.append(("RefPos", float(w["head"])))
    if w.get("mode") == "pressure":
        values += [(prop, float(w[k])) for k, prop in (("yref", "RefPos"), ("pref", "Pref"), ("pinc", "Pinc")) if _num(w.get(k))]
    parts = [soil]
    try:
        getattr(soil, "WaterConditions").Conditions[phase] = word
    except Exception as ex:
        _stop_if_gone(ex)
        parts = _staged(g_i, obj, ident)
    try:
        if not parts:
            raise ValueError("its soil was not found in this phase")
        for part in parts:
            for prop, value in values:
                getattr(part.WaterConditions, prop)[phase] = value
    except Exception as ex:
        log.refuse(name, "water in " + ident, _one_line(ex))


def _deform_settings(phase, name, ph, log):
    """Calculation settings of a phase. Plaxis's own stay where the model gives none."""
    c = ph.get("settings") or {}
    d = ph.get("dynamic") or {}
    deform = getattr(phase, "Deform", None)
    if c.get("pore_pressures"):
        set_first(phase, ["PorePresCalcType"], c["pore_pressures"], log, name, "pore pressures")
    if deform is None:
        if c or d:
            log.refuse(name, "calculation settings", "Plaxis has no settings for this phase")
        return
    if c.get("loading"):
        set_first(deform, ["LoadingType"], c["loading"], log, name, "loading")
    if any(_num(c.get(k)) for k in ("max_steps", "tolerance", "max_load_fraction")) or _num(d.get("steps")):
        set_first(deform, ["UseDefaultIterationParams"], False, log, name, "own iteration settings")
    for field, names, kind in (("max_steps", ["MaxSteps"], int), ("tolerance", ["ToleratedError"], float), ("max_load_fraction", ["MaxLoadFractionPerStep"], float)):
        if _num(c.get(field)):
            set_first(deform, names, kind(c[field]), log, name, field.replace("_", " "))
    for field, names in (("updated_mesh", ["UseUpdatedMesh"]), ("ignore_undrained", ["IgnoreUndrainedBehaviour"])):
        if c.get(field):
            set_first(deform, names, True, log, name, field.replace("_", " "))
    if ph.get("calc") == "Dynamic":
        if _num(d.get("time")):
            set_first(deform, ["TimeIntervalSeconds"], float(d["time"]), log, name, "duration")
        if _num(d.get("steps")):
            set_first(deform, ["TimeStepDetermType"], "Manual", log, name, "time steps")
            set_first(deform, ["MaxSteps"], int(d["steps"]), log, name, "time steps")
            if _num(d.get("substeps")):
                set_first(deform, ["SubSteps"], int(d["substeps"]), log, name, "steps within a step")


BOUNDARIES = {"none": "None", "viscous": "Viscous", "free-field": "Free-field", "compliant base": "Compliant base"}


def _dynamic(g_i, ph, phase, name, structs, objects, curves, log):
    """A dynamic phase's edges, and the time curve of each load and displacement that has one."""
    edges = (ph.get("dynamic") or {}).get("boundaries") or {}
    for edge, prop in (("xmin", "BoundaryXMin"), ("xmax", "BoundaryXMax"), ("ymin", "BoundaryYMin"), ("ymax", "BoundaryYMax"), ("zmin", "BoundaryZMin")):
        if edge in edges:
            try:
                getattr(g_i.Dynamics, prop)[phase] = BOUNDARIES.get(edges[edge], edges[edge])
            except Exception as ex:
                _stop_if_gone(ex)
                log.refuse(name, "edge " + edge, _one_line(ex))
    for ident, s in structs.items():
        if not s.get("multiplier") or not (ph.get("_on") or {}).get(ident):
            continue
        curve, obj = curves.get(s["multiplier"]), objects.get(ident)
        if curve is None or obj is None:
            log.refuse(name, "{}: time curve".format(ident), "the curve or the object was not made")
            continue
        load = s.get("type") in ("lineload", "pointload", "surfaceload")
        twins = _dynamic_parts(g_i, obj)
        targets = twins if load else twins or [obj]
        if load and not targets:
            log.refuse(name, "{}: time curve".format(ident), "Plaxis gave no dynamic load for it (dynamics needs PLAXIS Ultimate)")
            continue
        for axis in "xyz":
            v = next((s[k] for k in ("u" + axis, "q" + axis, "f" + axis) if _num(s.get(k))), None)
            if not v:
                continue
            for t in targets:
                if load:
                    # The dynamic load is Plaxis's second load on the same line: it has its own values and its own switch.
                    prop = {"lineload": "q{}_start", "pointload": "F{}", "surfaceload": "sig{}"}[s["type"]].format(axis)
                    _set_in_phase(g_i, t, ident, prop, phase, float(v))
                    _switch(g_i, "activate", t, ident, phase, name, log)
                elif t is not obj:
                    _switch(g_i, "activate", t, ident, phase, name, log)
                if not _set_in_phase(g_i, t, ident, "Multiplier" + axis, phase, curve):
                    log.refuse(name, "{}: time curve in {}".format(ident, axis), "Plaxis did not take it")


def _dynamic_parts(g_i, obj):
    """The dynamic twins of a load: LineLoad_1 has DynLineLoad_1."""
    wanted, out = "Dyn" + _label(obj), []
    for coll in ("DynLineLoads", "DynPointLoads", "DynSurfaceLoads", "DynLineDisplacements", "DynSurfaceDisplacements"):
        out += [o for o in _list(lambda c=coll: getattr(g_i, c)) if _label(o) == wanted or _label(o).startswith(wanted + "_")]
    return out


def _on_in(phases):
    """What is switched on in each phase, following the phases each one starts from."""
    out = {}
    for p in _parents_first(phases):
        out[p.get("id")] = dict(out.get(p.get("parent"), {}), **(p.get("active") or {}))
    return out


def _phases(g_i, model, log, is_3d, objects, mats=None):
    phases = _parents_first(model.get("phases") or [])
    if not phases:
        return
    try:
        g_i.gotostages()
    except Exception as ex:
        log.fail("staged construction mode", ex)
        return
    structs = {s.get("id"): s for s in model.get("structures") or []}
    curves = model.get("_curves") or {}
    on_in = _on_in(phases)
    made = {}
    for index, ph in enumerate(phases):
        name = ph.get("name") or ph.get("id")
        try:
            if index == 0:
                phase = getattr(g_i, "InitialPhase", None) or _list(lambda: g_i.Phases)[0]
            else:
                wanted = ph.get("parent") or phases[index - 1].get("id")
                if wanted not in made:
                    raise ValueError("the phase it starts from was not made")
                phase = g_i.phase(made[wanted])
        except Exception as ex:
            log.fail("phase " + name, ex)
            continue
        made[ph.get("id")] = phase
        set_first(phase, ["Identification"], name, log, name, "name")
        calc = ph.get("calc") or ("K0 procedure" if index == 0 else "Plastic")
        set_first(phase, ["DeformCalcType"], CALC_TYPES.get(calc, [calc])[0], Log(), name, "calculation") or \
            set_first(phase, ["DeformCalcType"], CALC_TYPES.get(calc, [calc])[-1], log, name, "calculation")
        if _num(ph.get("time")):
            set_first(phase, ["TimeInterval"], float(ph["time"]), log, name, "time")
        if ph.get("reset_displacements"):
            deform = getattr(phase, "Deform", None)
            if deform is not None:
                set_first(deform, ["ResetDisplacementsToZero"], True, log, name, "reset displacements")
        for ident, active in (ph.get("active") or {}).items():
            what = "activate" if active else "deactivate"
            obj = objects.get(ident)
            if obj is None:
                # Said, never skipped: a stage that stays as it was calculates something else than what was drawn.
                log.refuse(name, "{} {}".format(what, ident), "it was not made in Plaxis")
                continue
            if active and (structs.get(ident) or {}).get("multiplier") and structs[ident].get("type") in ("lineload", "pointload", "surfaceload"):
                continue  # a load with a time curve acts only through its dynamic twin, in dynamic phases
            _switch(g_i, what, obj, ident, phase, name, log)
        for ident, mid in (ph.get("materials") or {}).items():
            obj, mat = objects.get(ident), (mats or {}).get(mid)
            if obj is None or mat is None:
                log.refuse(name, "{} material".format(ident), "the object or the material was not made in Plaxis")
                continue
            targets = obj if isinstance(obj, list) else _soil_of(obj)
            if not _set_in_phase(g_i, targets, ident, "Material", phase, mat):
                log.refuse(name, "{} material".format(ident), "Plaxis did not take another material in this phase")
        for ident, percent in (ph.get("contraction") or {}).items():
            losses = objects.get(ident + "/contraction")
            if not _num(percent):
                continue
            if not losses:
                log.refuse(name, "{} ground loss".format(ident), "it was not made in Plaxis")
                continue
            _switch(g_i, "activate", losses, ident, phase, name, log)
            if not (_set_in_phase(g_i, losses, ident, "C", phase, float(percent)) or _set_in_phase(g_i, losses, ident, "C_ref", phase, float(percent))):
                log.refuse(name, "{} ground loss".format(ident), "Plaxis did not take the value for this phase")
        for ident, values in (ph.get("loads") or {}).items():
            obj = objects.get(ident)
            s = structs.get(ident) or {}
            if obj is None:
                continue
            fields = {"lineload": {"qx": "qx_start", "qy": "qy_start", "qz": "qz_start"},
                      "pointload": {"fx": "Fx", "fy": "Fy", "fz": "Fz"},
                      "surfaceload": {"qz": "sigz"},
                      "linedisp": {"ux": "ux_start", "uy": "uy_start"},
                      "surfdisp": {"ux": "ux", "uy": "uy", "uz": "uz"}}.get(s.get("type"), {})
            for field, value in values.items():
                prop = fields.get(field)
                if prop is None or not _num(value):
                    continue
                if not _set_in_phase(g_i, obj, ident, prop, phase, float(value)):
                    log.refuse(name, "{} {}".format(ident, field), "Plaxis did not take the value for this phase")
        for ident, force in (ph.get("prestress") or {}).items():
            obj = objects.get(ident)
            if not _num(force):
                continue
            if obj is None:
                log.refuse(name, "{} prestress".format(ident), "it was not made in Plaxis")
            elif not (_set_in_phase(g_i, obj, ident, "AdjustPrestress", phase, True)
                      and _set_in_phase(g_i, obj, ident, "PrestressForce", phase, float(force))):
                log.refuse(name, "{} prestress".format(ident), "Plaxis did not take the prestress force for this phase")
        wl = objects.get(ph.get("water")) if ph.get("water") else None
        if wl is not None:
            try:
                g_i.setglobalwaterlevel(wl, phase)
            except Exception as ex:
                log.fail(name + ": water level", ex)
        for ident, w in (ph.get("water_in") or {}).items():
            if objects.get(ident) is None:
                log.refuse(name, "water in " + ident, "it was not made in Plaxis")
            else:
                _water_in(g_i, objects[ident], ident, phase, name, w or {}, log)
        _deform_settings(phase, name, ph, log)
        if calc == "Dynamic":
            _dynamic(g_i, dict(ph, _on=on_in.get(ph.get("id"))), phase, name, structs, objects, curves, log)
        log.ok("phase " + name, phase, ph.get("id"))


# ---- Results -------------------------------------------------------------------------------------------------------

NODE_RESULTS_2D = [("Ux", ["Ux"]), ("Uy", ["Uy"]), ("Utot", ["Utot"]), ("GroundwaterHead", ["GroundwaterHead"])]
NODE_RESULTS_3D = [("Ux", ["Ux"]), ("Uy", ["Uy"]), ("Uz", ["Uz"]), ("Utot", ["Utot"])]
STRESS_RESULTS_2D = [
    ("SigxxE", ["SigxxE"]), ("SigyyE", ["SigyyE"]), ("SigzzE", ["SigzzE"]), ("Sigxy", ["Sigxy", "SigxyE"]),
    ("Sig1", ["SigmaEffective1"]), ("Sig3", ["SigmaEffective3"]),
    ("PActive", ["PActive"]), ("PExcess", ["PExcess"]), ("PSteady", ["PSteady"]),
    ("TauRel", ["RelativeShearStress", "TauRel"]), ("Plastic", ["PlasticPointType", "IsPlastic"]),
]
STRESS_RESULTS_3D = [
    ("SigxxE", ["SigxxE"]), ("SigyyE", ["SigyyE"]), ("SigzzE", ["SigzzE"]),
    ("Sig1", ["SigmaEffective1"]), ("Sig3", ["SigmaEffective3"]),
    ("PActive", ["PActive"]), ("PExcess", ["PExcess"]), ("TauRel", ["RelativeShearStress", "TauRel"]),
]
PLATE_RESULTS_2D = [("N", ["Nx2D", "N"]), ("Q", ["Q2D", "Q"]), ("M", ["M2D", "M"]), ("Ux", ["Ux"]), ("Uy", ["Uy"])]
PLATE_RESULTS_3D = [("N1", ["N1"]), ("N2", ["N2"]), ("M11", ["M11"]), ("M22", ["M22"]), ("Utot", ["Utot"])]
EMBEDDED_RESULTS = [("N", ["N", "Nx2D"]), ("Q", ["Q2D", "Q12"]), ("M", ["M2D", "M3"])]


# What "keep" can choose, by group: Calculate in Plaxis can leave out what a review does not need, so a big model's
# results file stays small.
RESULT_GROUPS = {
    "displacements": {"Ux", "Uy", "Uz", "Utot"},
    "stresses": {"SigxxE", "SigyyE", "SigzzE", "Sigxy", "Sig1", "Sig3", "TauRel"},
    "pore_pressures": {"PActive", "PExcess", "PSteady", "GroundwaterHead"},
    "plastic_points": {"Plastic"},
    "structures": set(),
}


def _kept(keep):
    """The result keys and phases to write (None: all)."""
    keep = keep or {}
    groups = keep.get("results")
    keys = None
    if groups:
        keys = set()
        for g in groups:
            keys |= RESULT_GROUPS.get(g, {g})
    phases = keep.get("phases")
    return keys, (set(str(p) for p in phases) if phases else None), (not groups or "structures" in groups)


def _rt(g_o, group, names):
    rt = getattr(g_o.ResultTypes, group, None)
    if rt is None:
        return None, None
    for n in names:
        t = getattr(rt, n, None)
        if t is not None:
            return t, n
    return None, None


def _round(values, digits=6):
    out = []
    for v in values:
        try:
            f = float(v)
            out.append(round(f, digits) if math.isfinite(f) else None)
        except (TypeError, ValueError):
            out.append(None)
    return out


def _get(g_o, args, missing, label):
    try:
        return all_values(g_o.getresults(*args))
    except Exception as ex:
        _stop_if_gone(ex)
        missing.append("{}: {}".format(label, _one_line(ex)))
        return None


def export(g_i, g_o, model, path, phases_info=None, plaxis_version="", most_nodes=200000, keep=None):
    """
    Reads every calculated phase from Plaxis Output into a results file: node displacements, stresses and pore
    pressures at stress points, and forces in plates, embedded beams and anchors. Everything is copied from Plaxis's
    own results; nothing is computed here. Returns a summary of what was written and what Plaxis did not give.
    keep: {"phases": [names or model ids], "results": [groups of RESULT_GROUPS]} to leave the rest out.
    """
    keys, keep_phases, keep_structures = _kept(keep)
    most_sp = most_nodes * 3  # a 3D mesh has about three stress points per node

    def cut(vals, most, what):
        if len(vals) > most:
            note = "{}: only the first {} of {} kept".format(what, most, len(vals))
            if note not in missing:
                missing.append(note)
        return vals[:most]
    ids = {str(p.get("name")): str(p.get("id")) for p in (model.get("phases") or [])}
    is_3d = model.get("product") == "3D"
    started = time.time()
    phases_out = []
    missing = []
    out_phases = _list(lambda: g_o.Phases)
    # By Plaxis's own name first: two phases may share the name the user gave.
    info = {}
    for p in phases_info or []:
        info.setdefault(p.get("name"), p)
    info.update({p["plaxis"]: p for p in (phases_info or []) if p.get("plaxis")})
    for phase in out_phases:
        name = _label(phase)
        ident = name
        try:
            ident = getattr(phase, "Identification").value
        except Exception:
            pass
        entry = {"name": ident, "plaxis": name}
        entry.update({k: v for k, v in (info.get(name) or info.get(ident) or {}).items() if k not in ("name", "plaxis")})
        if keep_phases is not None and ident not in keep_phases and ids.get(ident) not in keep_phases:
            entry["skipped"] = "left out of the results file, as chosen before the run"
            phases_out.append(entry)
            continue
        coords = ["X", "Y", "Z"] if is_3d else ["X", "Y"]
        nodes = {}
        for c in coords:
            t, _ = _rt(g_o, "Soil", [c])
            vals = _get(g_o, (phase, t, "node"), missing, ident + " node " + c) if t is not None else None
            if vals is None:
                break
            nodes[c.lower()] = _round(cut(vals, most_nodes, ident + " nodes"), 4)
        if len(nodes) != len(coords):
            entry["skipped"] = "no node coordinates (is this phase calculated?)"
            phases_out.append(entry)
            continue
        entry["nodes"] = nodes
        entry["node"] = {}
        for key, names in (NODE_RESULTS_3D if is_3d else NODE_RESULTS_2D):
            if keys is not None and key not in keys:
                continue
            t, _ = _rt(g_o, "Soil", names)
            if t is None:
                missing.append("{}: Soil.{} not in this Plaxis".format(ident, names[0]))
                continue
            vals = _get(g_o, (phase, t, "node"), missing, ident + " " + key)
            if vals is not None:
                entry["node"][key] = _round(cut(vals, most_nodes, ident + " nodes"))
        sp = {}
        stress_keys = [(k, n) for k, n in (STRESS_RESULTS_3D if is_3d else STRESS_RESULTS_2D) if keys is None or k in keys]
        for c in (coords if stress_keys else []):
            t, _ = _rt(g_o, "Soil", [c])
            vals = _get(g_o, (phase, t, "stresspoint"), missing, ident + " stress point " + c) if t is not None else None
            if vals is not None:
                sp[c.lower()] = _round(cut(vals, most_sp, ident + " stress points"), 4)
        if stress_keys and len(sp) == len(coords):
            for key, names in stress_keys:
                t, _ = _rt(g_o, "Soil", names)
                if t is None:
                    missing.append("{}: Soil.{} not in this Plaxis".format(ident, names[0]))
                    continue
                vals = _get(g_o, (phase, t, "stresspoint"), missing, ident + " " + key)
                if vals is not None:
                    sp[key] = _round(cut(vals, most_sp, ident + " stress points"), 3)
            entry["sp"] = sp
        if not keep_structures:
            phases_out.append(entry)
            continue
        entry["plates"] = _members(g_o, phase, "Plate", "Plates", PLATE_RESULTS_3D if is_3d else PLATE_RESULTS_2D, coords, missing, ident)
        entry["embedded"] = _members(g_o, phase, "EmbeddedBeam" if is_3d else "EmbeddedBeamRow",
                                     "EmbeddedBeams" if is_3d else "EmbeddedBeamRows", EMBEDDED_RESULTS, coords, missing, ident)
        entry["anchors"] = _anchors(g_o, phase, missing, ident)
        _name_members(entry, model)
        phases_out.append(entry)
    pack = {
        "format": "ppr", "version": FORMAT_VERSION, "title": model.get("title") or "Untitled",
        "product": model.get("product", "2D"), "plaxis": plaxis_version,
        "created": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()), "made_with": "Plaxis ProMax",
        "units": model.get("units") or {"length": "m", "force": "kN", "time": "day"},
        "model": model, "phases": phases_out, "missing": missing[:200],
    }
    if keep:
        pack["kept"] = keep
    size = write_pack(pack, path)
    return {
        "path": path, "phases": [p["name"] for p in phases_out if "nodes" in p],
        "skipped": [{"phase": p["name"], "why": p["skipped"]} for p in phases_out if "skipped" in p],
        "nodes": max([len(p.get("nodes", {}).get("x", [])) for p in phases_out] or [0]),
        "missing": missing[:40], "seconds": round(time.time() - started, 1), "bytes": size,
    }


# ---- The results file -----------------------------------------------------------------------------------------------
#
# Version 2, made small for big models: gzip of
#   "PPR2", the length of the header (4 bytes, little-endian), the header (JSON), then the numbers.
# In the header each long list of numbers under "phases" points into the numbers, stored byte plane by byte plane (all
# first bytes, then all second bytes...), which gzip packs far better than the numbers as they are:
#   {"$f": [offset, count]}            4-byte floats (coordinates, structure forces): NaN is a missing value.
#   {"$q": [offset, count, low, step]} 2-byte steps (soil results at nodes and stress points): value = low + q * step,
#                                      65535 is a missing value. 65534 steps over each list's own range, so a value is
#                                      within 1/131068 of that list's range of Plaxis's (0.0002 mm on a 30 mm range).
# A list that is the same as one already written (node coordinates, phase after phase) is written once and pointed at
# again. Version 1 (plain gzip JSON) still opens.

PACK_MAGIC = b"PPR2"
_PACKED_MIN = 8


def _numbers(v):
    return isinstance(v, list) and len(v) >= _PACKED_MIN and all(
        x is None or (isinstance(x, (int, float)) and not isinstance(x, bool)) for x in v)


_QUANTISED = ("node", "sp")
_COORDS = ("x", "y", "z")
_Q_MISSING = 65535
_Q_TOP = 65534


def write_pack(pack, path):
    """Writes a results file (version 2). Returns its size in bytes."""
    blob = bytearray()
    seen = {}

    def store(raw, width):
        planes = b"".join(raw[i::width] for i in range(width))
        key = hashlib.sha1(planes + bytes([width])).digest()
        if key not in seen:
            seen[key] = len(blob)
            blob.extend(planes)
        return seen[key]

    def floats(values):
        f = array.array("f", (float("nan") if x is None else float(x) for x in values))
        if sys.byteorder != "little":
            f.byteswap()
        return {"$f": [store(f.tobytes(), 4), len(values)]}

    def steps(values):
        real = [float(x) for x in values if x is not None and math.isfinite(float(x))]
        low = min(real) if real else 0.0
        high = max(real) if real else 0.0
        step = (high - low) / _Q_TOP if high > low else 1.0
        q = array.array("H", (_Q_MISSING if x is None or not math.isfinite(float(x)) else int(round((float(x) - low) / step)) for x in values))
        if sys.byteorder != "little":
            q.byteswap()
        return {"$q": [store(q.tobytes(), 2), len(values), low, step]}

    def walk(v, parent=None, key=None):
        if _numbers(v):
            return steps(v) if parent in _QUANTISED and key not in _COORDS else floats(v)
        if isinstance(v, dict):
            return {k: walk(x, key, k) for k, x in v.items()}
        if isinstance(v, list):
            return [walk(x, parent, key) for x in v]
        return v

    head = dict(pack)
    head["phases"] = walk(pack.get("phases") or [])
    text = json.dumps(head, separators=(",", ":")).encode("utf-8")
    with open(path, "wb") as raw_file:
        with gzip.GzipFile(fileobj=raw_file, mode="wb", compresslevel=6) as f:
            f.write(PACK_MAGIC)
            f.write(struct.pack("<I", len(text)))
            f.write(text)
            f.write(bytes(blob))
        return raw_file.tell()


def read_pack(path):
    """Reads a results file, version 1 or 2, into plain lists (missing values back to None)."""
    with gzip.open(path, "rb") as f:
        data = f.read()
    if not data.startswith(PACK_MAGIC):
        return json.loads(data.decode("utf-8"))
    n = struct.unpack("<I", data[4:8])[0]
    head = json.loads(data[8:8 + n].decode("utf-8"))
    blob = data[8 + n:]

    def planes(offset, count, width, code):
        part = blob[offset:offset + width * count]
        raw = bytearray(width * count)
        for i in range(width):
            raw[i::width] = part[i * count:(i + 1) * count]
        a = array.array(code)
        a.frombytes(bytes(raw))
        if sys.byteorder != "little":
            a.byteswap()
        return a

    def walk(v):
        if isinstance(v, dict):
            if set(v) == {"$f"}:
                return [None if math.isnan(x) else float("%.7g" % x) for x in planes(v["$f"][0], v["$f"][1], 4, "f")]
            if set(v) == {"$q"}:
                offset, count, low, step = v["$q"]
                return [None if q == _Q_MISSING else float("%.7g" % (low + q * step)) for q in planes(offset, count, 2, "H")]
            return {k: walk(x) for k, x in v.items()}
        if isinstance(v, list):
            return [walk(x) for x in v]
        return v

    head["phases"] = walk(head.get("phases") or [])
    return head


def _members(g_o, phase, group, collection, results, coords, missing, ident):
    out = []
    for obj in _list(lambda: getattr(g_o, collection)):
        row = {"name": _label(obj)}
        ok = True
        for c in coords:
            t, _ = _rt(g_o, group, [c])
            vals = _get(g_o, (obj, phase, t, "node"), missing, "{} {} {}".format(ident, row["name"], c)) if t is not None else None
            if vals is None:
                ok = False
                break
            row[c.lower()] = _round(vals, 4)
        if not ok:
            continue
        for key, names in results:
            t, _ = _rt(g_o, group, names)
            if t is None:
                continue
            vals = _get(g_o, (obj, phase, t, "node"), missing, "{} {} {}".format(ident, row["name"], key))
            if vals is not None:
                row[key] = _round(vals, 3)
        out.append(row)
    return out


def _name_members(entry, model):
    """
    Says which object of the model each result belongs to: by the name Plaxis gave it when it was built (a cut plate
    is Plate_1_1, Plate_1_2), else, for a line, by where it lies (a project built or changed by hand).
    """
    structs = model.get("structures") or []

    def on(s, x, y):
        pts = s.get("points") or []
        if s.get("type") == "tunnel":
            r = float(s.get("radius") or 0)
            return abs(math.hypot(x - pts[0][0], y - pts[0][1]) - r) < 0.02 * r + 1e-6
        if len(pts) < 2:
            return False
        (x1, y1), (x2, y2) = pts[0][:2], pts[1][:2]
        length = math.hypot(x2 - x1, y2 - y1) or 1e-9
        t = ((x - x1) * (x2 - x1) + (y - y1) * (y2 - y1)) / length ** 2
        return -0.001 <= t <= 1.001 and abs((x - x1) * (y2 - y1) - (y - y1) * (x2 - x1)) / length < 0.005
    for group, kinds in (("plates", ("plate", "tunnel")), ("embedded", ("embedded",)), ("anchors", ("anchor", "fixedanchor"))):
        for row in entry.get(group) or []:
            name = row.get("name") or ""
            stem = name
            while stem and stem not in LAST_NAMES and "_" in stem:
                stem = stem.rsplit("_", 1)[0]
            ident = LAST_NAMES.get(stem)
            if ident is None and row.get("x") and model.get("product") != "3D":
                hits = [s.get("id") for s in structs if s.get("type") in kinds and all(on(s, x, y) for x, y in zip(row["x"], row["y"]))]
                ident = hits[0] if len(hits) == 1 else None
            if ident is not None:
                row["struct"] = ident


def _anchors(g_o, phase, missing, ident):
    out = []
    for coll, group, names in (("NodeToNodeAnchors", "NodeToNodeAnchor", ["AnchorForce2D", "AnchorForce3D"]),
                               ("FixedEndAnchors", "FixedEndAnchor", ["AnchorForce2D", "AnchorForce3D"])):
        for obj in _list(lambda c=coll: getattr(g_o, c)):
            t, _ = _rt(g_o, group, names)
            if t is None:
                continue
            vals = _get(g_o, (obj, phase, t, "node"), missing, "{} {}".format(ident, _label(obj)))
            if vals:
                out.append({"name": _label(obj), "kind": group, "F": _round(vals[:1], 3)[0]})
    return out


# ---- Stand-alone script ------------------------------------------------------------------------------------------

def standalone_main(namespace, model):
    """
    What the exported script runs in Plaxis Input (Expert > Python > Run script): Plaxis hands it the scripting
    server's port and password; it builds the model in a new project and says what it did.
    """
    from plxscripting.easy import new_server
    port = namespace.get("AppServerPort") or 10000
    password = namespace.get("AppServerPassword") or ""
    s_i, g_i = new_server("localhost", port, password=password)
    answer, _ = build(s_i, g_i, model)
    print("Plaxis ProMax: built '{}': {} objects made.".format(model.get("title"), len(answer["made"])))
    for r in answer["refused"]:
        print("  not set: {} {}: {}".format(r["object"], r["value"], r["why"]))
    for f in answer["failed"]:
        print("  failed: {}: {}".format(f["step"], f["why"]))
