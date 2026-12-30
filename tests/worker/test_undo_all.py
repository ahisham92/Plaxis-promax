"""Undo all, against a stand-in that keeps a history the way Plaxis does: one step back per command that changed something."""
import copy
import os
import sys
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, "..", "..", "src", "PlaxisProMax.Core", "Plaxis"))
import plaxis_worker as w  # noqa: E402


class Thing:
    def __init__(self, name):
        self.Name = type("Value", (), {"value": name})()


class Connection:
    def __init__(self, plaxis):
        self.p = plaxis

    def request_commands(self, *commands):
        for c in commands:
            self.p.do(c)
        return ["OK"] * len(commands)


class Plaxis:
    """g_i and s_i in one: `add X`, `drop X`, `set X=v` are steps; `mesh` is one or not, as the test says."""
    Project = type("P", (), {"Filename": "a.p2dx"})()

    def __init__(self, mesh_is_a_step=False):
        self.plates, self.values, self.back, self.forth = [], {}, [], []
        self.mesh_is_a_step = mesh_is_a_step
        self.connection = Connection(self)

    @property
    def Plates(self):
        return [Thing(n) for n in self.plates]

    def state(self):
        return copy.deepcopy((self.plates, self.values))

    def do(self, command):
        word, _, rest = command.partition(" ")
        if word == "undo":
            if not self.back:
                raise Exception("Nothing to undo")
            self.forth.append(self.state())
            self.plates, self.values = self.back.pop()
            return
        if word == "redo":
            if not self.forth:
                raise Exception("Nothing to redo")
            self.back.append(self.state())
            self.plates, self.values = self.forth.pop()
            return
        if word in ("echo", "gotomesh") or word == "mesh" and not self.mesh_is_a_step:
            return
        self.back.append(self.state())
        self.forth = []
        if word == "add":
            self.plates.append(rest)
        elif word == "drop":
            self.plates.remove(rest)
        elif word == "set":
            k, _, v = rest.partition("=")
            self.values[k] = v

    def call_and_handle_command(self, command):
        return self.connection.request_commands(command)[0]


class UndoAll(unittest.TestCase):
    def start(self, **k):
        self.p = Plaxis(**k)
        w._state["s_i"] = w._state["g_i"] = self.p
        w._count_commands(self.p)
        for c in ("add Old", "set Old=1"):
            self.p.call_and_handle_command(c)
        return w.op_undo_mark({})

    def tearDown(self):
        w._state["s_i"] = w._state["g_i"] = None

    def test_takes_back_the_whole_job_and_not_one_step_more(self):
        mark = self.start()
        for c in ("echo Old", "add A", "gotomesh", "mesh 0.06", "set A=5", "drop Old", "add B"):
            self.p.call_and_handle_command(c)
        r = w.op_undo_to({"mark": mark})
        self.assertEqual((self.p.plates, self.p.values), (["Old"], {"Old": "1"}))
        self.assertEqual((r["undone"], r["same_objects"]), (4, True))

    def test_goes_further_when_plaxis_kept_a_step_that_was_not_counted(self):
        mark = self.start(mesh_is_a_step=True)
        for c in ("add A", "mesh 0.06"):
            self.p.call_and_handle_command(c)
        r = w.op_undo_to({"mark": mark})
        self.assertEqual((self.p.plates, self.p.values, r["same_objects"]), (["Old"], {"Old": "1"}, True))

    def test_says_what_is_different_and_does_not_eat_older_work(self):
        mark = self.start()
        self.p.call_and_handle_command("add A")
        self.p.back = [([], {})] * 3  # Plaxis lost its history: no state in it is the one before the job
        r = w.op_undo_to({"mark": mark})
        self.assertFalse(r["same_objects"])
        self.assertTrue(any("Old" in d for d in r["different"]), r)

    def test_what_the_chat_undid_itself_is_not_undone_twice(self):
        mark = self.start()
        for c in ("add A", "undo"):
            self.p.call_and_handle_command(c)
        self.assertEqual(w.op_undo_to({"mark": mark})["undone"], 0)
        self.assertEqual(self.p.values, {"Old": "1"})

    def test_another_project_is_refused(self):
        mark = self.start()
        w._forget_steps()
        with self.assertRaises(w.UserError):
            w.op_undo_to({"mark": mark})


if __name__ == "__main__":
    unittest.main()
