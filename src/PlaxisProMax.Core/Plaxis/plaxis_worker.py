"""
Plaxis ProMax's worker: the only part that talks to Plaxis.

It runs on Plaxis's own Python (which ships Bentley's plxscripting package) and is started by the Plaxis ProMax
window. It reads one JSON request per line on stdin and writes one JSON answer per line on stdout:

    {"id": 1, "op": "status", "args": {}}          ->  {"id": 1, "ok": true, "result": {...}}
                                                   ->  {"id": 1, "ok": false, "error": "..."}

Every op is a plain function below. Answers carry what changed (names, counts, values) so the chat can check its own
work instead of claiming it (Sketch ProMax bugs 95, 96, 123, 132). Lists are paged (bug 78).

Nothing here waits on a person: no input(), no dialogs. The window enforces the time limit on each request.
"""

import contextlib
import io
import json
import os
import re
import sys
import time
import traceback

PROTOCOL = 1
MAX_LIST = 200
MAX_ROWS = 1048575  # an Excel sheet's rows, less the headings

_state = {
    "address": "localhost",
    "input_port": None,
    "password": "",
    "s_i": None,
    "g_i": None,
    "s_o": None,
    "g_o": None,
    "output_port": None,
}


class UserError(Exception):
    """A problem the chat can act on: said in one line, without a traceback."""


# ---- Connection ---------------------------------------------------------------------------------------------------


def _new_server(port):
    try:
        from plxscripting.easy import new_server
    except ImportError:
        raise UserError(
            "This Python has no plxscripting. Plaxis ProMax must run on Plaxis's own Python "
            "(Settings > Plaxis Python)."
        )
    try:
        s, g = new_server(_state["address"], port, password=_state["password"])
        # new_server gives a server back even when nothing listens on the port or the password is wrong: only the
        # first request fails. So ask for something here, or "connected" would mean nothing.
        if not s.server_full_name:
            raise Exception("the program on that port is not Plaxis")
        dir(g)
        return s, g
    except Exception as ex:
        raise UserError(
            "Plaxis didn't answer on port {}: {}. In Plaxis Input, open Expert > Configure remote scripting server, "
            "start the server, and check the port and password.".format(port, _one_line(ex))
        )


def op_connect(args):
    """Connects to Plaxis Input (port and password as Plaxis set them)."""
    _state["address"] = args.get("address") or "localhost"
    _state["input_port"] = int(args.get("input_port") or 10000)
    _state["password"] = args.get("password") or ""
    _state["s_o"] = _state["g_o"] = _state["output_port"] = None
    s_i, g_i = _new_server(_state["input_port"])
    _state["s_i"], _state["g_i"] = s_i, g_i
    _count_commands(s_i)
    return op_status({})


def _input():
    if _state["g_i"] is None:
        if _state["input_port"] is None:
            raise UserError("Not connected to Plaxis yet.")
        _state["s_i"], _state["g_i"] = _new_server(_state["input_port"])
        _count_commands(_state["s_i"])
    return _state["s_i"], _state["g_i"]


def _fresh():
    """
    Forgets what plxscripting remembers. It keeps every value it has read until the next command goes through it, so
    what the user changes in Plaxis by hand in between would never be seen: each request starts from Plaxis itself.
    """
    for server, top in ((_state["s_i"], _state["g_i"]), (_state["s_o"], _state["g_o"])):
        if server is None:
            continue
        reset = getattr(server, "reset_caches", None)
        if callable(reset):
            reset()
        if isinstance(getattr(top, "__dict__", {}).get("_attr_cache"), dict):
            top._attr_cache = {}


def _port_of(answer):
    """The port in g_i.view's answer: a number, the number as text, or either in a list."""
    if isinstance(answer, (list, tuple)) and answer:
        answer = answer[0]
    m = re.search(r"\d{2,5}", str(answer))
    if not m:
        raise UserError("Plaxis opened Output but gave no port to read it on: {}".format(_one_line(answer)))
    return int(m.group(0))


def _output_for(phase):
    """Opens Output on a phase (g_i.view) and connects to it; reused while the port stays the same."""
    s_i, g_i = _input()
    try:
        port = _port_of(g_i.view(phase))
    except UserError:
        raise
    except Exception as ex:
        if _looks_disconnected(ex):
            raise
        # Name the phase and how it ended, not a bare "is it calculated?": Plaxis refuses a phase that has no results.
        ended = _ended(phase)
        raise UserError("Plaxis didn't open Output for phase '{}' ({}). Calculate it first, or ask for a phase that ended OK{}.".format(
            _label(phase), "it ended: {}".format(ended) if ended not in (None, "") else "not calculated", _ok_list(g_i)))
    if _state["g_o"] is None or _state["output_port"] != port:
        _state["s_o"], _state["g_o"] = _new_server(port)
        _state["output_port"] = port
    return _state["s_o"], _state["g_o"]


def op_status(args):
    """What Plaxis is open: 2D or 3D, version, project, and the phases."""
    s_i, g_i = _input()
    full = _safe(lambda: s_i.server_full_name, "")
    info = {
        "connected": True,
        "server": full,
        "product": "PLAXIS 3D" if _safe(lambda: s_i.is_3d, False) else ("PLAXIS 2D" if _safe(lambda: s_i.is_2d, False) else "unknown"),
        "version": "{}.{}".format(_safe(lambda: s_i.major_version, "?"), _safe(lambda: s_i.minor_version, "?")),
        "python": sys.version.split()[0],
        "worker_protocol": PROTOCOL,
    }
    project = _safe(lambda: g_i.Project, None)
    if project is not None:
        for name in ("Title", "Filename", "Company", "UnitLength", "UnitForce", "UnitTime"):
            value = _value_of(project, name)
            if value is not None:
                info[name[0].lower() + name[1:]] = value
    phases = _safe(lambda: list(g_i.Phases), [])
    info["phases"] = [_label(p) for p in phases[:MAX_LIST]]
    return info


# ---- Looking at the model -----------------------------------------------------------------------------------------

# The collections a Plaxis model has; each version and product has some of them.
COLLECTIONS = [
    "Phases", "Materials", "Boreholes", "Soils", "SoilLayers", "Points", "Lines", "Polygons", "Surfaces", "Volumes",
    "Plates", "Beams", "Geogrids", "Interfaces", "NodeToNodeAnchors", "FixedEndAnchors", "EmbeddedBeams",
    "EmbeddedBeamRows", "Wells", "Drains", "LineLoads", "PointLoads", "SurfaceLoads", "LineDisplacements",
    "PointDisplacements", "SurfaceDisplacements", "WaterLevels", "Waterlevels", "GroundwaterFlowBCs", "Tunnels",
]


def op_list_model(args):
    """Every collection of the open model with its count and the first names (paged)."""
    s_i, g_i = _input()
    only = set(args.get("collections") or [])
    limit = min(int(args.get("limit") or 30), MAX_LIST)
    out = {}
    for name in COLLECTIONS:
        if only and name not in only:
            continue
        items = _safe(lambda: list(getattr(g_i, name)), None)
        if items is None:
            continue
        out[name] = {"count": len(items), "names": [_label(i) for i in items[:limit]]}
        if len(items) > limit:
            out[name]["more"] = len(items) - limit
    return {"collections": out}


_PATH_PART = re.compile(r"([A-Za-z_][A-Za-z0-9_]*)(?:\[(-?\d+)\])?")


def _resolve(path):
    """'Phases[1].PreviousPhase' from g_i, or 'output:ResultTypes.Soil' from g_o. No eval: attribute and index steps only."""
    if path.startswith("output:"):
        if _state["g_o"] is None:
            raise UserError("Output isn't connected: read results with get_results first, then inspect output: paths.")
        obj, path = _state["g_o"], path[len("output:"):]
    else:
        obj = _input()[1]
    walked = []
    for part in [p for p in path.split(".") if p.strip()]:
        m = _PATH_PART.fullmatch(part.strip())
        if not m:
            raise UserError("Can't read '{}': use names and [index] only, like Phases[1].Identification.".format(part))
        name, index = m.group(1), m.group(2)
        if name.startswith("_"):
            raise UserError("Can't read '{}': names starting with _ belong to Python, not Plaxis.".format(name))
        try:
            obj = getattr(obj, name)
        except AttributeError:
            raise UserError("'{}' has no '{}'. It has: {}.".format(".".join(walked) or "g_i", name, ", ".join(_members(obj)[:40])))
        walked.append(name)
        if index is not None:
            items = list(obj)
            i = int(index)
            if not -len(items) <= i < len(items):
                raise UserError("{} has {} items; [{}] is outside.".format(".".join(walked), len(items), i))
            obj = items[i]
            walked[-1] += "[{}]".format(i)
    return obj


def op_inspect(args):
    """An object's properties (with values), its commands and its items, so the chat reads Plaxis instead of guessing."""
    path = (args.get("path") or "").strip()
    obj = _resolve(path) if path else _input()[1]
    limit = min(int(args.get("limit") or 80), MAX_LIST)
    result = {"path": path or "g_i", "label": _label(obj), "type": type(obj).__name__}
    value = _plain(obj)
    if value is not _NOT_PLAIN:
        result["value"] = value
        return result
    items = _safe(lambda: list(obj), None) if _is_listable(obj) else None
    if items is not None:
        result["count"] = len(items)
        result["items"] = [_label(i) for i in items[:limit]]
    props, commands = {}, []
    for name in _members(obj):
        if len(props) + len(commands) >= limit * 2:
            result["truncated"] = True
            break
        member = _safe(lambda: getattr(obj, name), None)
        if member is None:
            continue
        if callable(member) and not hasattr(member, "value"):
            commands.append(name)
            continue
        v = _value_of(obj, name)
        props[name] = v if v is not None else _label(member)
    result["properties"] = props
    result["commands"] = commands
    return result


_ECHO_LINE = re.compile(r"^\s*([A-Za-z_][A-Za-z0-9_\[\]\.]*)\s*[:=]\s*(.*?)\s*$")
SNAPSHOT_PER_COLLECTION = 2000
SNAPSHOT_PROPS = 120


def _echo_props(obj):
    """An object's properties from Plaxis's own echo of it (one request instead of one per property); {} when it gives none."""
    text = _safe(lambda: obj.echo(), None)
    if not isinstance(text, str):
        return {}
    props = {}
    for line in text.splitlines():
        m = _ECHO_LINE.match(line)
        if m and m.group(2) != "" and len(props) < SNAPSHOT_PROPS:
            props[m.group(1)] = m.group(2)
    return props if len(props) >= 2 else {}


def _read_props(obj):
    props = {}
    for name in _members(obj):
        if len(props) >= SNAPSHOT_PROPS:
            break
        member = _safe(lambda: getattr(obj, name), None)
        if member is None or (callable(member) and not hasattr(member, "value")):
            continue
        v = _value_of(obj, name)
        if v is not None:
            props[name] = v
    return props


def op_snapshot(args):
    """Every object of the model with its properties, by collection and name, to keep and to compare later."""
    s_i, g_i = _input()
    only = set(args.get("collections") or [])
    use_echo = args.get("echo", True)
    out, cut = {}, []
    for name in COLLECTIONS:
        if only and name not in only:
            continue
        items = _safe(lambda: list(getattr(g_i, name)), None)
        if items is None:
            continue
        objects, seen = {}, {}
        for item in items[:SNAPSHOT_PER_COLLECTION]:
            label = str(_label(item))
            seen[label] = seen.get(label, 0) + 1
            key = label if seen[label] == 1 else "{} ({})".format(label, seen[label])
            props = _echo_props(item) if use_echo else {}
            objects[key] = props or _read_props(item)
        if len(items) > SNAPSHOT_PER_COLLECTION:
            cut.append("{}: the first {} of {}".format(name, SNAPSHOT_PER_COLLECTION, len(items)))
        if objects or name in ("Phases", "Materials"):
            out[name] = objects
    result = {"collections": out}
    if cut:
        result["cut"] = cut
    return result


# ---- Changing the model -------------------------------------------------------------------------------------------


def op_run_commands(args):
    """Plaxis command-line commands, one after the other; stops at the first that fails and says which."""
    s_i, g_i = _input()
    commands = [c for c in (args.get("commands") or []) if isinstance(c, str) and c.strip()]
    if not commands:
        raise UserError("No commands given.")
    done = []
    for cmd in commands:
        try:
            answer = s_i.call_and_handle_command(cmd)
        except Exception as ex:
            return {"done": done, "failed": cmd, "error": _one_line(ex), "not_run": commands[len(done) + 1:]}
        done.append({"command": cmd, "result": _label_any(answer), "feedback": _one_line(_safe(lambda: s_i.last_response, ""))})
    return {"done": done}


def op_run_code(args):
    """
    Python the chat wrote (or kept code), run with g_i and s_i, and helpers: output(phase) connects Output and returns
    (s_o, g_o); label(obj) names an object. Whatever it prints comes back, and the value of `result` if it sets one.
    """
    s_i, g_i = _input()
    code = args.get("code") or ""
    if not code.strip():
        raise UserError("No code given.")
    namespace = {
        "s_i": s_i, "g_i": g_i, "s_o": _state["s_o"], "g_o": _state["g_o"],
        "output": _output_for, "label": _label, "inputs": args.get("inputs") or {}, "result": None,
    }
    printed = io.StringIO()
    started = time.time()
    try:
        with contextlib.redirect_stdout(printed):
            exec(compile(code, "<plaxis_promax>", "exec"), namespace)
    except Exception as ex:
        tb = traceback.extract_tb(sys.exc_info()[2])
        line = next((f.lineno for f in reversed(tb) if f.filename == "<plaxis_promax>"), None)
        return {"ok": False, "error": _one_line(ex), "line": line, "printed": _cut(printed.getvalue()), "hint": _hint(ex, namespace)}
    finally:
        if namespace.get("g_o") is not None:
            _state["g_o"] = namespace["g_o"]
    return {"ok": True, "printed": _cut(printed.getvalue()), "result": _label_any(namespace.get("result")), "seconds": round(time.time() - started, 1)}


def op_new_project(args):
    s_i, g_i = _input()
    s_i.new()
    _forget_steps()
    _state["s_o"] = _state["g_o"] = _state["output_port"] = None
    return op_status({})


def op_open_project(args):
    s_i, g_i = _input()
    path = args.get("path") or ""
    if not os.path.exists(path):
        raise UserError("There is no project at {}.".format(path))
    s_i.open(path)
    _forget_steps()
    _state["s_o"] = _state["g_o"] = _state["output_port"] = None
    return op_status({})


def op_save_project(args):
    s_i, g_i = _input()
    path = args.get("path")
    if path:
        g_i.save(path)
    else:
        g_i.save()
    return {"saved": path or _value_of(g_i.Project, "Filename") or "(the project's own file)"}


def op_undo(args):
    s_i, g_i = _input()
    steps = max(1, min(int(args.get("steps") or 1), 50))
    done = 0
    for _ in range(steps):
        try:
            s_i.call_and_handle_command("undo")
        except Exception as ex:
            return {"undone": done, "stopped": _one_line(ex)}
        done += 1
    return {"undone": done}


# Undo all: every command that goes to Plaxis is counted, so a whole job can be taken back with Plaxis's own undo.
_steps = {"era": 0, "sure": 0, "maybe": 0}

# Commands that Plaxis may not keep as a step to undo. They are counted apart, and an undo goes that much further only
# when the project does not yet look as it did.
_NOT_A_STEP = {
    "echo", "tabulate", "info", "infolist", "help", "commands", "commandsrt", "map", "view", "preview", "previewphase", "viewmesh", "viewflowmesh",
    "gotosoil", "gotostructures", "gotomesh", "gotoflow", "gotostages", "save", "saveas", "calculate", "mesh", "selectmeshpoints", "exportmodel", "undo", "redo",
}


def _forget_steps():
    """Another project is open: the steps counted so far belong to the one before."""
    _steps["era"] += 1
    _steps["sure"] = _steps["maybe"] = 0


def _count_commands(server):
    """Counts what goes to Plaxis, at the one place in plxscripting that every command passes."""
    _forget_steps()
    holder, name = getattr(server, "connection", None), "request_commands"
    if not callable(getattr(holder, name, None)):
        holder, name = server, "call_and_handle_command"
    send = getattr(holder, name, None)
    if not callable(send) or getattr(send, "counts", False):
        return

    def counted(*commands, **more):
        answer = send(*commands, **more)
        for command in commands:
            for one in command if isinstance(command, (list, tuple)) else (command,):
                words = str(one).split()
                word = words[0].lower() if words else ""
                if word == "undo":
                    _steps["sure"] = max(0, _steps["sure"] - 1)
                elif word == "redo":
                    _steps["sure"] += 1
                elif word:
                    _steps["maybe" if word in _NOT_A_STEP else "sure"] += 1
        return answer

    counted.counts = True
    try:
        setattr(holder, name, counted)
    except Exception:
        pass  # counted as nothing: Undo all then says that it can't tell how far to go


def _names_now(g_i):
    """The names in every collection: enough to see whether the project holds what it held before."""
    _fresh()
    out = {}
    for name in COLLECTIONS:
        items = _safe(lambda: list(getattr(g_i, name)), None)
        if items:
            out[name] = [re.sub(r" at 0x[0-9a-fA-F]+", "", str(_label(i))) for i in items[:SNAPSHOT_PER_COLLECTION]]
    return out


def _names_differ(before, now):
    """What is still different, in a few words each."""
    out = []
    for name in COLLECTIONS:
        a, b = list(before.get(name) or []), list(now.get(name) or [])
        if a == b:
            continue
        more, less = [x for x in b if x not in a], [x for x in a if x not in b]
        if more:
            out.append("{}: still has {}".format(name, ", ".join(more[:5])))
        if less:
            out.append("{}: is missing {}".format(name, ", ".join(less[:5])))
        if not more and not less:
            out.append("{}: {} before, {} now".format(name, len(a), len(b)))
    return out


def op_undo_mark(args):
    """Where a job starts: how many steps Plaxis has had, and what the project holds."""
    s_i, g_i = _input()
    return {"era": _steps["era"], "sure": _steps["sure"], "maybe": _steps["maybe"],
            "file": str(_value_of(g_i.Project, "Filename") or ""), "names": _names_now(g_i)}


UNDO_FURTHER = 20


def op_undo_to(args):
    """
    Takes back everything since a mark, with Plaxis's own undo. The commands counted since then say how many steps that
    is; the names in the project say whether it is right. Where they don't match, it looks a few steps further and then
    goes back to the counted place, and says what is different instead of calling it done.
    """
    s_i, g_i = _input()
    mark = args.get("mark") or {}
    if mark.get("era") != _steps["era"] or str(_value_of(g_i.Project, "Filename") or "") != (mark.get("file") or "") and mark.get("file"):
        raise UserError("Another project was opened since then, or Plaxis was started again, so Plaxis can't take those steps back.")
    names = mark.get("names") or {}
    wanted = max(0, _steps["sure"] - int(mark.get("sure") or 0))
    extra = max(0, _steps["maybe"] - int(mark.get("maybe") or 0))

    def step(word):
        try:
            s_i.call_and_handle_command(word)
            return None
        except Exception as ex:
            if _looks_disconnected(ex):
                raise
            return _one_line(ex)

    done, stopped = 0, None
    while done < wanted and stopped is None:
        stopped = step("undo")
        done += stopped is None
    now = _names_now(g_i)
    same, further = now == names, 0
    while not same and stopped is None and further < extra + UNDO_FURTHER:
        if step("undo") is not None:
            break
        further += 1
        same = _names_now(g_i) == names
    if not same and further:
        for _ in range(further):
            if step("redo") is not None:
                break
            further -= 1
        now = _names_now(g_i)
    out = {"undone": done + further, "counted": wanted, "same_objects": same}
    if stopped:
        out["stopped"] = stopped
    if not same:
        out["different"] = _names_differ(names, now)
    return out


MODES = {"soil": "gotosoil", "structures": "gotostructures", "mesh": "gotomesh", "flow": "gotoflow", "stages": "gotostages"}


def op_go_to_mode(args):
    s_i, g_i = _input()
    mode = (args.get("mode") or "").lower()
    if mode not in MODES:
        raise UserError("Mode is one of: {}.".format(", ".join(MODES)))
    getattr(g_i, MODES[mode])()
    return {"mode": mode}


def op_soil_contour(args):
    s_i, g_i = _input()
    xmin, xmax = float(args["xmin"]), float(args["xmax"])
    ymin, ymax = float(args["ymin"]), float(args["ymax"])
    g_i.gotosoil()
    g_i.SoilContour.initializerectangular(xmin, ymin, xmax, ymax)
    return {"contour": {"xmin": xmin, "ymin": ymin, "xmax": xmax, "ymax": ymax}}


# Plaxis renamed a material's name property: MaterialName in recent versions, Identification before.
NAME_PROPERTIES = ("MaterialName", "Identification")


def op_create_soil_material(args):
    """A soil material with its properties; reports the ones Plaxis refused by name, so nothing fails silently."""
    s_i, g_i = _input()
    name = args.get("name") or ""
    props = dict(args.get("properties") or {})
    if args.get("model") is not None:
        props.setdefault("SoilModel", args["model"])
    existing = [m for m in _safe(lambda: list(g_i.Materials), []) if _label(m) == name]
    if existing and not args.get("replace_existing"):
        raise UserError("A material named '{}' already exists. Pick another name, or pass replace_existing.".format(name))
    # Replacing changes the material that is there, so the soils that use it follow; a second one of the same name would not.
    mat = existing[0] if existing else g_i.soilmat()
    named = bool(existing)
    for key in () if existing else NAME_PROPERTIES:
        try:
            mat.setproperties(key, name)
            named = True
            break
        except Exception:
            continue
    refused = {}
    for key, value in props.items():
        try:
            mat.setproperties(key, value)
        except Exception as ex:
            refused[key] = _one_line(ex)
    return {"material": _label(mat), "named": named, "replaced": bool(existing), "set": [k for k in props if k not in refused], "refused": refused}


def op_create_boreholes(args):
    """
    Boreholes with soil layers, given top-down: the borehole's top (ground level) and each layer's bottom level and
    material. The first borehole makes the layers when the model has none; every borehole sets its own levels (level 0
    is the top of layer 1, level i the bottom of layer i). Head is the water level in the borehole.
    """
    s_i, g_i = _input()
    holes = args.get("boreholes") or []
    if not holes:
        raise UserError("No boreholes given.")
    g_i.gotosoil()
    is_3d = _safe(lambda: s_i.is_3d, False)
    materials = {_label(m): m for m in _safe(lambda: list(g_i.Materials), [])}
    layer_count = len((_safe(lambda: list(g_i.SoilLayers), []) or _safe(lambda: list(g_i.Soillayers), [])))
    made = []
    for h_index, hole in enumerate(holes):
        x = float(hole["x"])
        bh = g_i.borehole(x, float(hole.get("y", 0))) if is_3d else g_i.borehole(x)
        if hole.get("head") is not None:
            _set(bh, "Head", float(hole["head"]))
        layers = hole.get("layers") or []
        top = float(hole.get("top", 0))
        notes = []
        if layer_count == 0 and layers:
            level = top
            for layer in layers:
                g_i.soillayer(max(0.01, level - float(layer["bottom"])))
                level = float(layer["bottom"])
            layer_count = len(layers)
        if len(layers) != layer_count:
            notes.append("{} layers given, the model has {}: only the first {} were set".format(len(layers), layer_count, min(len(layers), layer_count)))
        levels = [top] + [float(l["bottom"]) for l in layers[:layer_count]]
        for i, level in enumerate(levels):
            try:
                g_i.setsoillayerlevel(bh, i, level)
            except Exception as ex:
                notes.append("level {} ({}): {}".format(i, level, _one_line(ex)))
        if h_index == 0:
            soil_layers = (_safe(lambda: list(g_i.SoilLayers), []) or _safe(lambda: list(g_i.Soillayers), []))
            for i, layer in enumerate(layers[: len(soil_layers)]):
                mat = materials.get(layer.get("material") or "")
                if mat is None:
                    notes.append("layer {}: no material named '{}'".format(i + 1, layer.get("material")))
                    continue
                try:
                    soil_layers[i].Soil.Material = mat
                except Exception as ex:
                    notes.append("layer {} material: {}".format(i + 1, _one_line(ex)))
        made.append({"borehole": _label(bh), "x": x, "top": top, "layers": len(layers), "notes": notes})
    return {"boreholes": made, "soil_layers": layer_count}


def op_generate_mesh(args):
    s_i, g_i = _input()
    g_i.gotomesh()
    coarseness = args.get("coarseness")
    answer = g_i.mesh(float(coarseness)) if coarseness is not None else g_i.mesh()
    return {"meshed": True, "answer": _label_any(answer), "feedback": _one_line(_safe(lambda: s_i.last_response, ""))}


PHASE_FIELDS = ("Identification", "Name", "PreviousPhase", "DeformCalcType", "PorePresCalcType", "ShouldCalculate", "CalculationResult", "MaxCores", "MaxStepsStored")


def op_list_phases(args):
    s_i, g_i = _input()
    out = []
    for p in _safe(lambda: list(g_i.Phases), [])[:MAX_LIST]:
        row = {"label": _label(p)}
        for f in PHASE_FIELDS:
            v = _ended(p) if f == "CalculationResult" else _value_of(p, f)
            if v is not None:
                row[f] = v
        out.append(row)
    return {"phases": out}


def _phase(g_i, name):
    phases = _safe(lambda: list(g_i.Phases), [])
    if name in (None, "", "last"):
        if not phases:
            raise UserError("The project has no phases.")
        return phases[-1]
    for p in phases:
        if name in (_label(p), _value_of(p, "Identification"), _value_of(p, "Name")):
            return p
    raise UserError("No phase named '{}'. The phases are: {}.".format(name, ", ".join(_label(p) for p in phases)))


def op_add_phase(args):
    s_i, g_i = _input()
    g_i.gotostages()
    previous = _phase(g_i, args.get("after"))
    phase = g_i.phase(previous)
    if args.get("name"):
        _set(phase, "Identification", args["name"])
    refused = {}
    for key, value in (args.get("settings") or {}).items():
        try:
            _set(phase, key, value)
        except Exception as ex:
            refused[key] = _one_line(ex)
    return {"phase": _label(phase), "after": _label(previous), "refused": refused}


def _ended(phase):
    """How the phase's last calculation ended, as a word: "OK", or Plaxis's own word for anything else."""
    v = _value_of(phase, "CalculationResult")
    return "OK" if str(v).strip().lower() in ("ok", "1") else v


def _ended_ok(phase):
    return _ended(phase) == "OK"


def _phase_in(phases, phase):
    """
    The same phase in Output's list. By its internal Name first (Phase_3), which Plaxis keeps unique: two phases can
    share the name the user sees, and matching on that would give one phase the other's results.
    """
    for key in ("Name", "Identification"):
        wanted = _value_of(phase, key)
        same = [p for p in phases if wanted not in (None, "") and _value_of(p, key) == wanted]
        if len(same) == 1 or (same and key == "Name"):
            return same[0]
    return None


def _last_calculated(g_i):
    """The last phase whose calculation ended OK, or None: the phase to open Output on when none is named."""
    ok = [p for p in _safe(lambda: list(g_i.Phases), []) if _ended_ok(p)]
    return ok[-1] if ok else None


def _ok_list(g_i):
    ok = [_label(p) for p in _safe(lambda: list(g_i.Phases), []) if _ended_ok(p)]
    return " (these did: {})".format(", ".join(ok[:12])) if ok else " (no phase has yet)"


def _set_stored_steps(phase, steps):
    """How many steps of a phase Plaxis keeps on disk: 1 keeps only the last, which is what a big model needs."""
    for owner in (phase, _safe(lambda: phase.Deform, None)):
        if owner is None:
            continue
        try:
            _set(owner, "MaxStepsStored", int(steps))
            return None
        except Exception as ex:
            problem = _one_line(ex)
    return problem


def op_calculate(args):
    """
    Calculates (the named phases, or every phase set to calculate) and reads back how each phase ended.
    stored_steps: the steps kept per phase (1 for a big model: only the last step, so the files stay small).
    one_by_one: one phase at a time, saving after each. A phase that fails stops only the phases that build on it, so
    a long run keeps what it has done and does what it can.
    """
    s_i, g_i = _input()
    names = args.get("phases") or []
    all_phases = _safe(lambda: list(g_i.Phases), [])
    g_i.gotostages()
    if names:
        wanted = [_phase(g_i, n) for n in names]
        for p in all_phases:
            try:
                _set(p, "ShouldCalculate", p in wanted)
            except Exception:
                pass
    else:
        wanted = [p for p in all_phases if _value_of(p, "ShouldCalculate")]
    result = {}
    if args.get("stored_steps") is not None:
        refused = {}
        for p in wanted:
            problem = _set_stored_steps(p, args["stored_steps"])
            if problem:
                refused[_label(p)] = problem
        result["stored_steps"] = {"steps": int(args["stored_steps"]), "phases": len(wanted) - len(refused), "refused": refused}
    started = time.time()
    if args.get("one_by_one"):
        order = [p for p in all_phases if p in wanted]
        parents = {id(p): _safe(lambda p=p: p.PreviousPhase.value, None) for p in all_phases}
        done, failed, left = [], [], []

        def follows_a_failure(p):
            """Whether p starts from a phase that failed in this run, directly or further back."""
            seen = []
            while p is not None and p not in seen:
                if p in failed:
                    return True
                seen.append(p)
                p = parents.get(id(p))
            return False

        def finish(p, began, ended, problem=None):
            row = {"phase": _label(p), "ended": ended, "seconds": round(time.time() - began, 1)}
            if problem:
                row["problem"] = problem
            done.append(row)

        for p in order:
            # A failed phase stops only the phases that build on it: a safety phase that fails says nothing about the
            # next excavation stage, and an overnight run should not lose the rest of the night to it.
            if follows_a_failure(p):
                left.append(p)
                continue
            for q in order:
                _safe(lambda q=q: _set(q, "ShouldCalculate", q is p), None)
            began = time.time()
            try:
                g_i.calculate()
            except Exception as ex:
                if _looks_disconnected(ex):
                    raise UserError("Plaxis closed while it calculated '{}' ({}). Finished before that, and saved after each: {}. Open the project again and calculate the rest.".format(
                        _label_or(p, "a phase"), _one_line(ex), ", ".join("{} {}".format(d["phase"], d["ended"]) for d in done) or "none"))
                finish(p, began, "failed", _one_line(ex))
                failed.append(p)
                continue
            ok = _ended_ok(p)
            finish(p, began, str(_ended(p)))
            if not ok:
                failed.append(p)
            if args.get("save", True):
                saved = _safe(lambda: g_i.save() or True, False)
                if not saved:
                    result["not_saved"] = "The project could not be saved after {} (has it a file yet?).".format(_label(p))
        # The phases not reached stay marked, so the next run carries on from there.
        for p in left:
            _safe(lambda p=p: _set(p, "ShouldCalculate", True), None)
        if failed:
            result["stopped_at"] = _label(failed[0])
            result["failed"] = [_label(p) for p in failed]
        result.update({"one_by_one": done, "not_calculated": [_label(p) for p in left]})
    else:
        result["answer"] = _label_any(g_i.calculate())
        if args.get("save"):
            _safe(lambda: g_i.save(), None)
    result["seconds"] = round(time.time() - started, 1)
    result["phases"] = op_list_phases({})["phases"]
    return result


def _result_type(g_o, path):
    rt = g_o.ResultTypes
    for part in path.split("."):
        try:
            rt = getattr(rt, part)
        except AttributeError:
            raise UserError("ResultTypes has no '{}'. Inspect output:ResultTypes to see the names.".format(path))
    return rt


def op_results_to_excel(args):
    """
    Many results in one go, for a big model: every asked result type of every asked phase, read through one Output
    connection and written to one .xlsx (a sheet per phase, a column per result, and a Summary sheet with the
    figures). Each column is one call to Output, so it takes seconds where clicking through tables takes hours.
    """
    s_i, g_i = _input()
    path = args.get("path") or ""
    if not path.lower().endswith(".xlsx"):
        raise UserError("Give 'path' as an .xlsx file to write.")
    columns_in = args.get("results") or []
    if not columns_in:
        raise UserError("Give 'results': the result types to read, e.g. [{\"type\": \"Plate.M2D\", \"object\": \"Wall\"}, \"Soil.Utot\"].")
    specs = []
    for c in columns_in:
        if isinstance(c, str):
            c = {"type": c}
        if not c.get("type"):
            raise UserError("Every entry of 'results' needs a 'type' (a path under ResultTypes).")
        specs.append({"type": c["type"], "object": c.get("object") or "", "location": c.get("location") or "node"})
    phases_in = [_phase(g_i, n) for n in args.get("phases") or []] or [p for p in _safe(lambda: list(g_i.Phases), []) if _ended_ok(p)]
    if not phases_in:
        raise UserError("No phase is calculated yet. Calculate first.")
    s_o, g_o = _output_for(phases_in[-1])
    out_phases = _safe(lambda: list(g_o.Phases), [])
    started = time.time()
    sheets = []
    summary = [["Phase", "Result", "Object", "Location", "Count", "Min", "Max", "Max abs"]]
    problems = []
    for phase in phases_in:
        target = _label(phase)
        phase_out = _phase_in(out_phases, phase)
        if phase_out is None:
            problems.append("{}: not in Output (calculate it first)".format(target))
            continue
        headers, data = [], []
        for spec in specs:
            title = spec["type"] + (" · " + spec["object"] if spec["object"] else "")
            try:
                rt = _result_type(g_o, spec["type"])
                values = _read_results(g_o, _output_objects(g_o, spec["object"]), phase_out, rt, spec["location"])
            except UserError as ex:
                problems.append("{} / {}: {}".format(target, title, ex))
                continue
            except Exception as ex:
                problems.append("{} / {}: {}".format(target, title, _one_line(ex)))
                continue
            headers.append(title)
            data.append(values)
            if values:
                summary.append([target, spec["type"], spec["object"], spec["location"], len(values), min(values), max(values), max(abs(v) for v in values)])
            else:
                summary.append([target, spec["type"], spec["object"], spec["location"], 0, "", "", ""])
        rows = [headers]
        longest = max((len(v) for v in data), default=0)
        if longest > MAX_ROWS:
            problems.append("{}: Excel holds {} rows; the last {} are left out (the figures are of all of them)".format(target, MAX_ROWS, longest - MAX_ROWS))
        for i in range(min(longest, MAX_ROWS)):
            rows.append([v[i] if i < len(v) else "" for v in data])
        sheets.append((target, rows))
    if len(summary) == 1:
        raise UserError("Nothing could be read. " + "; ".join(problems[:6]))
    os.makedirs(os.path.dirname(path) or ".", exist_ok=True)
    _write_xlsx(path, [("Summary", summary)] + sheets)
    return {"file": path, "xlsx": path, "phases": len(sheets), "columns": len(summary) - 1, "values": sum(r[4] for r in summary[1:]),
            "seconds": round(time.time() - started, 1), "problems": problems[:30],
            "figures": [dict(zip(("phase", "result", "object", "location", "count", "min", "max", "max_abs"), r)) for r in summary[1:61]]}


def _write_xlsx(path, sheets):
    """A plain .xlsx (numbers and text) written with the standard library only: Plaxis's Python has no Excel package."""
    import zipfile
    from xml.sax.saxutils import escape

    def col(n):
        name = ""
        n += 1
        while n:
            n, r = divmod(n - 1, 26)
            name = chr(65 + r) + name
        return name

    def sheet_xml(rows):
        out = ['<?xml version="1.0" encoding="UTF-8" standalone="yes"?>',
               '<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>']
        for r, row in enumerate(rows, 1):
            cells = []
            for c, v in enumerate(row):
                ref = "{}{}".format(col(c), r)
                if isinstance(v, bool) or v is None or v == "":
                    continue
                if isinstance(v, (int, float)):
                    if v != v or v in (float("inf"), float("-inf")):
                        continue
                    cells.append('<c r="{}"><v>{}</v></c>'.format(ref, repr(float(v)) if isinstance(v, float) else v))
                else:
                    cells.append('<c r="{}" t="inlineStr"><is><t xml:space="preserve">{}</t></is></c>'.format(ref, escape(str(v))))
            out.append('<row r="{}">{}</row>'.format(r, "".join(cells)))
        out.append("</sheetData></worksheet>")
        return "".join(out)

    names = []
    for name, _ in sheets:
        clean = "".join("_" if ch in "[]:*?/\\" else ch for ch in str(name)).strip("'")[:31] or "Sheet"
        base, n = clean, 2
        while clean.lower() in (x.lower() for x in names):
            suffix = " ({})".format(n)
            clean = base[:31 - len(suffix)] + suffix
            n += 1
        names.append(clean)
    with zipfile.ZipFile(path, "w", zipfile.ZIP_DEFLATED) as z:
        z.writestr("[Content_Types].xml",
                   '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">'
                   '<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/>'
                   '<Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>'
                   + "".join('<Override PartName="/xl/worksheets/sheet{}.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>'.format(i + 1) for i in range(len(sheets)))
                   + "</Types>")
        z.writestr("_rels/.rels",
                   '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'
                   '<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>')
        z.writestr("xl/workbook.xml",
                   '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" '
                   'xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets>'
                   + "".join('<sheet name="{}" sheetId="{}" r:id="rId{}"/>'.format(escape(n, {'"': "&quot;"}), i + 1, i + 1) for i, n in enumerate(names))
                   + "</sheets></workbook>")
        z.writestr("xl/_rels/workbook.xml.rels",
                   '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'
                   + "".join('<Relationship Id="rId{}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet{}.xml"/>'.format(i + 1, i + 1) for i in range(len(sheets)))
                   + "</Relationships>")
        for i, (_, rows) in enumerate(sheets):
            z.writestr("xl/worksheets/sheet{}.xml".format(i + 1), sheet_xml(rows))


def op_get_results(args):
    """
    One or more result types for a phase, as figures (count, min, max, mean) and the first values; all of them to a
    CSV file when asked. Result types are paths under Output's ResultTypes, like Soil.Utot or Plate.M2D.
    """
    s_i, g_i = _input()
    # No phase named (or "last"): the last phase that has results, not the last phase of the list, which after a run
    # that stopped at a failed phase was never calculated.
    phase_in = (_last_calculated(g_i) if args.get("phase") in (None, "", "last") else None) or _phase(g_i, args.get("phase"))
    s_o, g_o = _output_for(phase_in)
    target = _label(phase_in)
    phase_out = _phase_in(_safe(lambda: list(g_o.Phases), []), phase_in)
    if phase_out is None:
        raise UserError("Output has no phase '{}' (calculate it first).".format(target))
    location = args.get("location") or "node"
    parts = _output_objects(g_o, args.get("object"))
    columns = {}
    for path in args.get("result_types") or ["Soil.Utot"]:
        rt = _result_type(g_o, path)
        columns[path] = _read_results(g_o, parts, phase_out, rt, location)
    figures = {}
    for path, values in columns.items():
        if values:
            figures[path] = {"count": len(values), "min": min(values), "max": max(values), "mean": sum(values) / len(values),
                             "max_abs": max(abs(v) for v in values)}
        else:
            figures[path] = {"count": 0}
    result = {"phase": target, "location": location, "object": args.get("object"), "figures": figures}
    if len(parts) > 1:
        result["parts"] = [_label(p) for p in parts]
    first = min(int(args.get("first") or 0), 50)
    if first:
        result["first"] = {path: values[:first] for path, values in columns.items()}
    if args.get("csv_path"):
        path = args["csv_path"]
        os.makedirs(os.path.dirname(path) or ".", exist_ok=True)
        names = list(columns)
        rows = max((len(v) for v in columns.values()), default=0)
        with open(path, "w", encoding="utf-8", newline="") as f:
            f.write(",".join(names) + "\n")
            for i in range(rows):
                f.write(",".join(repr(columns[n][i]) if i < len(columns[n]) else "" for n in names) + "\n")
        result["csv"] = path
    return result


def _output_objects(g_o, name):
    """
    A structure in Output by name. Plaxis cuts a structure where others cross it, so Plate_1 can be Plate_1_1,
    Plate_1_2... there: those parts together are what was asked. No name: [] (the whole model).
    """
    if not name:
        return []
    known, parts = [], []
    part = re.compile(re.escape(str(name)) + r"(_\d+)+$", re.IGNORECASE)
    for collection in COLLECTIONS:
        if collection in ("Phases", "Materials"):
            continue
        for item in _safe(lambda: list(getattr(g_o, collection)), []):
            label = str(_label(item))
            if label == name:
                return [item]
            if part.match(label) and label not in [str(_label(p)) for p in parts]:
                parts.append(item)
            if len(known) < 40:
                known.append(label)
    if parts:
        return parts
    raise UserError("Output has no object named '{}'. It has: {}.".format(name, ", ".join(known) or "none"))


def _read_results(g_o, parts, phase, rt, location):
    """The values of one result type, of the whole model or of the parts one after the other."""
    read = _ppm().all_values
    if not parts:
        return [float(v) for v in read(g_o.getresults(phase, rt, location))]
    return [float(v) for part in parts for v in read(g_o.getresults(part, phase, rt, location))]


# ---- Helpers ------------------------------------------------------------------------------------------------------

_NOT_PLAIN = object()


def _safe(fn, fallback):
    try:
        return fn()
    except Exception as ex:
        # Plaxis closed or crashed: an empty list here would read as "the model is empty".
        if _looks_disconnected(ex):
            raise
        return fallback


def _members(obj):
    return sorted(n for n in _safe(lambda: dir(obj), []) if not n.startswith("_") and n not in _PY_NOISE)


_PY_NOISE = {"attr_cache", "enum_dict", "strvalue", "set_stagedIP_value", "reset_cache", "get_cmd_line_repr", "get_equivalent", "selection", "value", "echo", "info", "commands"}


def _is_listable(obj):
    return hasattr(obj, "__iter__") and not isinstance(obj, (str, bytes, dict))


def _plain(obj):
    if obj is None or isinstance(obj, (bool, int, float, str)):
        return obj
    return _NOT_PLAIN


def _value_of(obj, name):
    """A property's plain value (number, text, true/false) or an object's name; None when there is none."""
    member = _safe(lambda: getattr(obj, name), None)
    if member is None:
        return None
    if hasattr(member, "value"):
        v = _safe(lambda: member.value, None)
        # A choice (DeformCalcType, SoilModel...) is a number in Plaxis: give its word, which says something.
        if isinstance(v, int) and hasattr(type(member), "strvalue"):
            v = _safe(lambda: member.strvalue, v)
        plain = _plain(v)
        return plain if plain is not _NOT_PLAIN else _label(v)
    plain = _plain(member)
    return plain if plain is not _NOT_PLAIN else None


def _label(obj):
    """How the chat names an object: its Plaxis name when it has one."""
    plain = _plain(obj)
    if plain is not _NOT_PLAIN:
        return plain
    # Phases and materials show their Identification (or MaterialName); Name is Plaxis's internal name (Phase_1).
    for name in ("Identification", "MaterialName", "Name"):
        v = _safe(lambda: getattr(obj, name).value, None)
        if isinstance(v, str) and v:
            return v
    return _safe(lambda: repr(obj), "?")


def _label_or(obj, fallback):
    """The object's name when Plaxis can still be asked for it."""
    try:
        return _label(obj)
    except Exception:
        return fallback


def _label_any(value):
    if isinstance(value, (list, tuple)):
        return [_label_any(v) for v in list(value)[:MAX_LIST]]
    if isinstance(value, dict):
        return {str(k): _label_any(v) for k, v in list(value.items())[:MAX_LIST]}
    return _label(value)


def _set(obj, name, value):
    member = getattr(obj, name)
    value = _ppm().choice(member, value)
    if hasattr(member, "set"):
        member.set(value)
    else:
        setattr(obj, name, value)


def _one_line(ex):
    text = str(ex).strip().replace("\r", "")
    lines = [l.strip() for l in text.split("\n") if l.strip()]
    return " ".join(lines)[:600] if lines else type(ex).__name__


def _cut(text, limit=12000):
    return text if len(text) <= limit else text[:limit] + "\n... ({} more characters)".format(len(text) - limit)


def _hint(ex, namespace):
    """When an attribute is missing, the real names it could have been: read them instead of guessing again."""
    m = re.search(r"attribute '([A-Za-z_0-9]+)'", str(ex))
    if not m:
        return None
    wanted = m.group(1).lower()
    names = set()
    for root in ("g_i", "g_o"):
        obj = namespace.get(root)
        if obj is not None:
            names.update(_safe(lambda: dir(obj), []))
    close = sorted(n for n in names if wanted[:4] in n.lower())[:15]
    return "Close names: " + ", ".join(close) if close else None


# ---- The Modeller: build a Modeller model in Plaxis, and read results into a results file ---------------------------


def _ppm():
    """The Modeller's builder (ppm_build.py), which ships beside this worker."""
    here = os.path.dirname(os.path.abspath(__file__))
    if here not in sys.path:
        sys.path.insert(0, here)
    import ppm_build
    return ppm_build


def _model_arg(args):
    model = args.get("model")
    if model is None and args.get("path"):
        with open(args["path"], "r", encoding="utf-8") as f:
            model = json.load(f)
    if not isinstance(model, dict):
        raise UserError("No model given (model, or path to a .ppm file).")
    return model


def op_build_model(args):
    """Builds a Modeller model (.ppm) in Plaxis Input: a new project unless new_project is false, then saves it to save_as."""
    s_i, g_i = _input()
    model = _model_arg(args)
    is_3d = _safe(lambda: s_i.is_3d, False)
    if (model.get("product") == "3D") != bool(is_3d):
        raise UserError("This is a PLAXIS {} model and the open Plaxis is {}.".format(model.get("product", "2D"), "3D" if is_3d else "2D"))
    answer, _ = _ppm().build(s_i, g_i, model, new_project=args.get("new_project", True))
    _state["s_o"] = _state["g_o"] = _state["output_port"] = None
    if args.get("save_as"):
        try:
            g_i.save(args["save_as"])
            answer["saved"] = args["save_as"]
        except Exception as ex:
            answer["not_saved"] = _one_line(ex)
    return answer


def _phase_info(g_i):
    out = []
    for p in _safe(lambda: list(g_i.Phases), []):
        row = {"name": _value_of(p, "Identification") or _label(p), "plaxis": _value_of(p, "Name"), "ended": str(_ended(p))}
        for key, path in (("calc", "DeformCalcType"), ("previous", "PreviousPhase")):
            v = _value_of(p, path)
            if v is not None:
                row[key] = _label_any(v)
        reached = _safe(lambda p=p: p.Reached, None)
        for key in ("SumMstage", "SumMsf"):
            v = _value_of(reached, key) if reached is not None else None
            if v is not None:
                row[key] = v
        out.append(row)
    return out


def op_export_results(args):
    """Reads every calculated phase from Plaxis Output into a results file (.ppr) for the Viewer."""
    s_i, g_i = _input()
    model = _model_arg(args)
    path = args.get("save_as") or ""
    if not path:
        raise UserError("No save_as path for the results file.")
    phases = _safe(lambda: list(g_i.Phases), [])
    if not phases:
        raise UserError("The project has no phases.")
    info = _phase_info(g_i)
    # Output is opened on the last phase that ended OK: the last phase of the list may never have been calculated (a run
    # can end at a phase that failed), and opening Output on it would lose every result.
    shown = _last_calculated(g_i)
    if shown is None:
        raise UserError("No phase ended OK, so there are no results to read yet. How the phases ended: {}.".format(
            "; ".join("{}: {}".format(r["name"], r["ended"]) for r in info[:12])))
    s_o, g_o = _output_for(shown)
    version = "{}.{}".format(_safe(lambda: s_i.major_version, "?"), _safe(lambda: s_i.minor_version, "?"))
    return _ppm().export(g_i, g_o, model, path, info, plaxis_version=version, most_nodes=int(args.get("most_nodes") or 200000),
                         keep=args.get("keep") or None)


def op_close_project(args):
    """Closes the project in Plaxis Input (after saving it), so its licence can be given back."""
    s_i, g_i = _input()
    saved = _safe(lambda: g_i.save() or True, False) if args.get("save", True) else False
    closed = _safe(lambda: s_i.close() or True, False)
    _state["s_o"] = _state["g_o"] = _state["output_port"] = None
    return {"saved": saved, "closed": closed}


OPS = {name[3:]: fn for name, fn in globals().items() if name.startswith("op_") and callable(fn)}


def handle(request):
    rid = request.get("id")
    op = request.get("op") or ""
    fn = OPS.get(op)
    if fn is None:
        return {"id": rid, "ok": False, "error": "Unknown op '{}'.".format(op)}
    try:
        _fresh()
        return {"id": rid, "ok": True, "result": fn(request.get("args") or {})}
    except UserError as ex:
        return {"id": rid, "ok": False, "error": str(ex)}
    except KeyError as ex:
        return {"id": rid, "ok": False, "error": "Missing argument {}.".format(ex)}
    except Exception as ex:
        if _looks_disconnected(ex):
            _state["s_i"] = _state["g_i"] = _state["s_o"] = _state["g_o"] = None
            return {"id": rid, "ok": False, "error": "Lost the connection to Plaxis ({}). Is Plaxis Input still open?".format(_one_line(ex))}
        return {"id": rid, "ok": False, "error": "{}: {}".format(type(ex).__name__, _one_line(ex))}


def _looks_disconnected(ex):
    text = (type(ex).__name__ + " " + str(ex)).lower()
    return any(w in text for w in ("connectionerror", "connection refused", "max retries", "connection aborted", "remotedisconnected", "connection broken", "forcibly closed"))


def main():
    stdin = io.TextIOWrapper(sys.stdin.buffer, encoding="utf-8")
    out = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", newline="\n", write_through=True)
    # Anything a library prints must not break the protocol: plain prints go to stderr.
    sys.stdout = sys.stderr
    out.write(json.dumps({"ready": True, "protocol": PROTOCOL, "python": sys.version.split()[0]}) + "\n")
    for line in stdin:
        line = line.strip()
        if not line:
            continue
        try:
            request = json.loads(line)
        except ValueError:
            out.write(json.dumps({"id": None, "ok": False, "error": "Not JSON."}) + "\n")
            continue
        answer = handle(request)
        try:
            text = json.dumps(answer, default=_label)
        except (TypeError, ValueError) as ex:
            text = json.dumps({"id": answer.get("id"), "ok": False, "error": "Answer not JSON: " + _one_line(ex)})
        out.write(text + "\n")


if __name__ == "__main__":
    main()
