"""
A stand-in for Bentley's plxscripting, for the tests: enough of PLAXIS 2D Input and Output to run every worker op
without Plaxis. Objects behave like plxscripting's proxies: properties have .value and .set(), collections iterate,
commands are methods, and a wrong name raises AttributeError.

It also copies the habits of the real library (plxscripting 1.0.4) that catch code out:
- assigning a name Plaxis doesn't have raises nothing and changes nothing in Plaxis;
- values are remembered until reset_caches() or a command, so a change made by hand in Plaxis stays unseen;
- new_server gives a server back even when nothing listens or the password is wrong: the first request fails;
- a choice such as CalculationResult is a number, with its words in enum_dict;
- getresults gives a list held by Plaxis, 100 values per request when looped over, all in one when sliced.
"""
import os

PASSWORD = os.environ.get("FAKE_PLAXIS_PASSWORD", "secret")
PRODUCT = os.environ.get("FAKE_PLAXIS_PRODUCT", "PLAXIS 2D")


REMEMBERED = {}


class Prop:
    def __init__(self, value):
        self.real = value  # what Plaxis has; changing it directly is the user changing it by hand

    @property
    def value(self):
        return REMEMBERED.setdefault(id(self), (self, self.real))[1]

    @value.setter
    def value(self, value):
        self.set(value)

    def set(self, value):
        REMEMBERED.clear()
        self.real = value

    def __repr__(self):
        return repr(self.value)


class Choice(Prop):
    enum_dict = {}

    def set(self, value):
        if isinstance(value, str):
            raise Exception("Unsuccessful command:\n{} is not a valid value".format(value))
        super().set(value)

    @property
    def strvalue(self):
        for word, number in self.enum_dict.items():
            if number == self.value:
                return word
        raise ValueError("Invalid enum value '{}'".format(self.value))


class Ended(Choice):
    enum_dict = {"NotCalculated": 0, "ok": 1, "Failed": 2}


class Obj:
    def __init__(self, kind, name, **props):
        object.__setattr__(self, "_kind", kind)
        object.__setattr__(self, "_props", {"Name": Prop(name)})
        for k, v in props.items():
            self._props[k] = v if isinstance(v, Prop) else Prop(v)

    @property
    def attr_cache(self):
        return {n: getattr(self, n) for n in dir(self)}

    def __getattr__(self, name):
        props = object.__getattribute__(self, "_props")
        if name in props:
            return props[name]
        raise AttributeError("Requested attribute '{}' is not present".format(name))

    def __setattr__(self, name, value):
        props = object.__getattribute__(self, "_props")
        if name in props:
            props[name].set(value)
        else:
            object.__setattr__(self, name, value)  # as the real library: no error, and nothing in Plaxis

    def __dir__(self):
        return list(object.__getattribute__(self, "_props"))

    def __repr__(self):
        return "<{} {}>".format(self._kind, self._props["Name"].value)


class Material(Obj):
    def __dir__(self):
        return list(object.__getattribute__(self, "_props")) + ["setproperties"]

    ALLOWED = {"MaterialName", "SoilModel", "gammaUnsat", "gammaSat", "ERef", "nu", "cRef", "phi"}

    @property
    def attr_cache(self):
        return dict({n: Prop(None) for n in self.ALLOWED}, setproperties=self.setproperties, **object.__getattribute__(self, "_props"))

    def setproperties(self, *pairs):
        for i in range(0, len(pairs), 2):
            key, value = pairs[i], pairs[i + 1]
            if key not in self.ALLOWED:
                raise Exception("Unsuccessful command:\nProperty {} is not present".format(key))
            self._props[key] = Prop(value)
        REMEMBERED.clear()


class Model:
    def __init__(self):
        self.reset()

    def reset(self):
        self.Phases = [Obj("Phase", "Initial phase", Identification="Initial phase", ShouldCalculate=True, DeformCalcType="K0 procedure", PreviousPhase=None, CalculationResult=Ended(0))]
        self.Materials = []
        self.Boreholes = []
        self.SoilLayers = []
        self.Plates = []
        self.log = []
        self.mode = "soil"
        self.calculated = False
        self.requests = 0
        self.gone = False
        REMEMBERED.clear()
        self.calculations = 0
        self.saves = 0


MODEL = Model()


class Commands:
    def __init__(self, model):
        object.__setattr__(self, "m", model)

    def __dir__(self):
        return ["Phases", "Materials", "Boreholes", "SoilLayers", "Plates", "Project", "SoilContour", "soilmat", "borehole",
                "soillayer", "setsoillayerlevel", "mesh", "phase", "calculate", "view", "save", "gotosoil", "gotostructures",
                "gotomesh", "gotoflow", "gotostages"]

    def __getattr__(self, name):
        m = object.__getattribute__(self, "m")
        if m.gone:
            raise ConnectionError("Connection refused")
        if name in ("Phases", "Materials", "Boreholes", "SoilLayers", "Plates"):
            return getattr(m, name)
        if name == "Project":
            return Obj("Project", "Project", Title="Test project", Filename="C:\\Work\\test.p2dx", UnitLength="m", UnitForce="kN", UnitTime="day")
        if name == "SoilContour":
            return Contour(m)
        if name.startswith("goto"):
            def go():
                m.mode = name[4:]
                return "OK"
            return go
        raise AttributeError("Requested attribute '{}' is not present".format(name))

    def soilmat(self, *pairs):
        mat = Material("SoilMat", "Material_{}".format(len(self.m.Materials) + 1))
        self.m.Materials.append(mat)
        if pairs:
            mat.setproperties(*pairs)
        return mat

    def borehole(self, x, *yz):
        bh = Obj("Borehole", "Borehole_{}".format(len(self.m.Boreholes) + 1), x=x, Head=0.0)
        bh._props["levels"] = Prop({})
        self.m.Boreholes.append(bh)
        return bh

    def soillayer(self, thickness):
        layer = Obj("SoilLayer", "Soillayer_{}".format(len(self.m.SoilLayers) + 1), Thickness=thickness)
        layer._props["Soil"] = Obj("Soil", "Soil_{}".format(len(self.m.SoilLayers) + 1), Material=None)
        self.m.SoilLayers.append(layer)
        return layer

    def setsoillayerlevel(self, bh, index, level):
        if index > len(self.m.SoilLayers):
            raise Exception("Unsuccessful command:\nLevel index out of range")
        bh.levels.value[index] = level

    def mesh(self, *coarseness):
        if not self.m.SoilLayers:
            raise Exception("Unsuccessful command:\nNo geometry to mesh")
        self.m.meshed = True
        return "Generated 812 elements, 6851 nodes"

    def phase(self, previous):
        p = Obj("Phase", "Phase_{}".format(len(self.m.Phases)), Identification="Phase_{}".format(len(self.m.Phases)), ShouldCalculate=True, DeformCalcType="Plastic", PreviousPhase=previous, MaxStepsStored=1, CalculationResult=Ended(0))
        self.m.Phases.append(p)
        return p

    def calculate(self):
        # As Plaxis: only the phases marked to calculate; a phase after one that failed isn't reached.
        for p in self.m.Phases:
            if not p.ShouldCalculate.value:
                continue
            failed = "fail" in str(p.Identification.value).lower()
            if "crash" in str(p.Identification.value).lower():
                self.m.gone = True
                raise ConnectionError("Connection aborted")
            p.CalculationResult = 2 if failed else 1
            p.ShouldCalculate = False
            self.m.calculations += 1
            if failed:
                break
        self.m.calculated = True
        return "OK"

    def view(self, phase):
        # As Plaxis: Output opens only on a phase that has results.
        if not self.m.calculated or phase.CalculationResult.value != 1:
            raise Exception("Unsuccessful command:\nPhase not calculated")
        return "10001"

    def save(self, *path):
        self.m.saves += 1
        return "Project saved"


class Contour:
    def __init__(self, m):
        self.m = m

    def initializerectangular(self, xmin, ymin, xmax, ymax):
        self.m.contour = (xmin, ymin, xmax, ymax)
        return "OK"


class Server:
    def __init__(self, model):
        self.m = model
        self.last_response = ""

    server_full_name = "{} Input 2024.2.0.1144".format(PRODUCT)

    def reset_caches(self):
        REMEMBERED.clear()

    major_version = 2024
    minor_version = 2
    is_2d = PRODUCT == "PLAXIS 2D"
    is_3d = PRODUCT == "PLAXIS 3D"

    def call_and_handle_command(self, command):
        word = command.split()[0] if command.split() else ""
        if word == "fail":
            raise Exception("Unsuccessful command:\nThe command 'fail' is not known")
        if word == "undo":
            if not self.m.log:
                raise Exception("Unsuccessful command:\nNothing to undo")
            self.m.log.pop()
            return "OK"
        if word == "slow":
            import time
            time.sleep(float(command.split()[1]))
        self.m.log.append(command)
        self.last_response = "OK: " + command
        return "Added " + command

    def new(self):
        self.m.reset()
        return "OK"

    def open(self, path):
        self.m.reset()
        return "OK"


class Values:
    """A getresults answer: held by Plaxis, read in requests."""

    def __init__(self, model, values):
        self.m, self.values = model, values

    def __len__(self):
        return len(self.values)

    def __getitem__(self, key):
        self.m.requests += 1
        return self.values[key]

    def __iter__(self):
        for start in range(0, len(self.values), 100):
            yield from self[start:start + 100]


class Unreachable:
    """What new_server gives when nothing listens, or the password is wrong: it fails at the first request."""

    def __init__(self, why):
        object.__setattr__(self, "why", why)

    def __getattr__(self, name):
        raise object.__getattribute__(self, "why")

    def __dir__(self):
        raise object.__getattribute__(self, "why")


class ResultTypes:
    class Soil:
        Utot = "Soil.Utot"
        Ux = "Soil.Ux"

    class Plate:
        M2D = "Plate.M2D"


class OutputCommands:
    def __init__(self, model):
        self.m = model
        self.ResultTypes = ResultTypes
        self.Plates = [Obj("Plate", "Plate_1_1"), Obj("Plate", "Plate_1_2"), Obj("Plate", "Plate_10")]

    @property
    def Phases(self):
        return self.m.Phases

    def getresults(self, *args):
        rt = args[-2]
        if len(args) == 4:  # a structure's own results: its number, so the parts can be told apart
            return Values(self.m, [float(args[0].Name.value.split("_")[-1])])
        if rt == "Soil.Utot":
            return Values(self.m, getattr(self.m, "big", None) or [0.0, 0.012, 0.031, 0.025])
        if rt == "Soil.Ux":
            return Values(self.m, [-0.01, 0.0, 0.02, 0.005])
        return Values(self.m, [10.0, -42.5, 7.0])


def new_server(address=None, port=None, timeout=5.0, request_timeout=None, password=None, error_mode=()):
    if password != PASSWORD:
        bad = Unreachable(Exception("Invalid password"))
        return bad, bad
    if port == 10000:
        return Server(MODEL), Commands(MODEL)
    if port == 10001:
        return Server(MODEL), OutputCommands(MODEL)
    nobody = Unreachable(ConnectionError("Connection refused on port {}".format(port)))
    return nobody, nobody
