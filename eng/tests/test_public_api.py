"""Tests of eng/public-api.py (run: python3 -m unittest discover -s eng/tests)."""
import importlib.util, os, unittest

HERE = os.path.dirname(os.path.abspath(__file__))
spec = importlib.util.spec_from_file_location("public_api", os.path.join(os.path.dirname(HERE), "public-api.py"))
public_api = importlib.util.module_from_spec(spec)
spec.loader.exec_module(public_api)


def missing(name, *siblings):
    return {"ruleId": "RS0016", "properties": {"customProperties": {"APIName": name, "ApiNamesOfSiblingsToRemove": ";;".join(siblings)}}}


def gone(name):
    return {"ruleId": "RS0017", "properties": {"customProperties": {"APIName": name}}}


def log(*results):
    return {"runs": [{"results": [*results, {"ruleId": "CA1822"}]}]}


class RecordWithANewMember(unittest.TestCase):
    """`record Hit(int A, string B)` gets `IReadOnlyList<Mark>? Marks`, a type that is new too: what PublicApiAnalyzers 5.6.0 logs."""

    KEPT = ["P.Hit", "P.Hit.A.get -> int", "P.Hit.Equals(P.Hit? other) -> bool", "override P.Hit.ToString() -> string!",
            "static P.Hit.operator ==(P.Hit? left, P.Hit? right) -> bool"]
    OLD = ["P.Hit.Deconstruct(out int A, out string! B) -> void", "P.Hit.Hit(int A, string! B) -> void"]
    NEW = ["P.Hit.Deconstruct(out int A, out string! B, out System.Collections.Generic.IReadOnlyList<P.Mark!>? Marks) -> void",
           "P.Hit.Hit(int A, string! B, System.Collections.Generic.IReadOnlyList<P.Mark!>? Marks = null) -> void",
           "P.Hit.Marks.get -> System.Collections.Generic.IReadOnlyList<P.Mark!>?", "P.Hit.Marks.init -> void"]

    def merged(self, shipped, unshipped):
        # the siblings name members that exist (Equals, ToString, the operator) beside those that are gone
        siblings = [*self.OLD, *self.KEPT[2:]]
        add, remove = public_api.reported(log(*(missing(n, *siblings) for n in self.NEW), missing("P.Mark"), *map(gone, self.OLD)))
        return public_api.merge(shipped, unshipped, add, remove)

    def test_one_run_ends_with_the_lines_of_the_code(self):
        shipped, unshipped = self.merged([], self.KEPT + self.OLD)
        self.assertEqual(shipped, [])
        self.assertEqual(sorted(unshipped), sorted([*self.KEPT, *self.NEW, "P.Mark"]))

    def test_what_is_shipped_and_exists_stays_shipped(self):
        shipped, unshipped = self.merged(self.KEPT + self.OLD, [])
        self.assertEqual(shipped, self.KEPT)
        self.assertEqual(sorted(unshipped), sorted([*self.NEW, "P.Mark"]))


class Merge(unittest.TestCase):
    def test_nothing_reported_changes_nothing(self):
        add, remove = public_api.reported(log())
        self.assertEqual(public_api.merge(["P.A"], ["P.B"], add, remove), (["P.A"], ["P.B"]))

    def test_a_removed_symbol_leaves_both_files(self):
        add, remove = public_api.reported(log(gone("P.A"), gone("P.B")))
        self.assertEqual(public_api.merge(["P.A", "P.C"], ["P.B"], add, remove), (["P.C"], []))


if __name__ == "__main__":
    unittest.main()
