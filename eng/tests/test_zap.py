"""Tests of eng/zap/zap.py."""
import importlib.util, os, unittest

HERE = os.path.dirname(os.path.abspath(__file__))
spec = importlib.util.spec_from_file_location("zap", os.path.join(os.path.dirname(HERE), "zap", "zap.py"))
zap = importlib.util.module_from_spec(spec)
spec.loader.exec_module(zap)


def alert(risk, *instances):
    return {"riskcode": risk, "alertRef": "40018", "name": "SQL Injection", "desc": "d", "solution": "s", "instances": [
        {"method": "GET", "uri": uri, "param": "q", "attack": "'", "evidence": ""} for uri in instances]}


def report(*alerts):
    return zap.report({"@version": "2.17.1", "site": [{"alerts": list(alerts)}]}, "Program.cs")


class Zap(unittest.TestCase):
    def test_medium_and_high_fail_low_does_not(self):
        self.assertTrue(report(alert("3", "http://x/a"))[2])
        self.assertTrue(report(alert("2", "http://x/a"))[2])
        self.assertFalse(report(alert("1", "http://x/a"))[2])

    def test_informational_alerts_are_dropped(self):
        sarif, lines, failed = report(alert("0", "http://x/a"))
        self.assertEqual(([], [], False), (sarif["runs"][0]["results"], lines, failed))

    def test_a_result_names_the_endpoint_and_points_into_the_repository(self):
        result = report(alert("3", "http://x/a?q=1"))[0]["runs"][0]["results"][0]
        self.assertEqual("SQL Injection: GET /a, parameter: q, attack: '", result["message"]["text"])
        self.assertEqual("Program.cs", result["locations"][0]["physicalLocation"]["artifactLocation"]["uri"])

    def test_one_result_per_place_with_a_stable_fingerprint(self):
        first = report(alert("3", "http://x/a?q=1", "http://x/a?q=2", "http://x/b"))
        self.assertEqual([("high", "SQL Injection", 2)], first[1])
        marks = [r["partialFingerprints"]["primaryLocationLineHash"] for r in first[0]["runs"][0]["results"]]
        self.assertEqual(2, len(set(marks)))
        self.assertEqual(marks[0], report(alert("3", "http://x/a?q=9"))[0]["runs"][0]["results"][0]["partialFingerprints"]["primaryLocationLineHash"])

    def test_another_id_is_the_same_place(self):
        ids = ("01a2a9d6-9fea-774e-b91c-d3cf3319d6a3", "01a2a9d6-9fea-774e-b91c-d3cf3319d6a4")
        results = [report(alert("3", f"http://x/a/{id}"))[0]["runs"][0]["results"] for id in ids]
        self.assertEqual(results[0], results[1])
        self.assertIn("GET /a/{id}", results[0][0]["message"]["text"])

    def test_prepare_lowers_the_version_and_sets_examples(self):
        document = {"openapi": "3.2.0", "paths": {"/a/{id}": {"get": {"parameters": [{"name": "id", "in": "path"}]}}}}
        prepared = zap.prepare(document, {"id": "7"})
        self.assertEqual(("3.1.1", "7"), (prepared["openapi"], prepared["paths"]["/a/{id}"]["get"]["parameters"][0]["example"]))

    def test_an_example_for_no_parameter_is_an_error(self):
        with self.assertRaises(SystemExit):
            zap.prepare({"openapi": "3.1.1", "paths": {}}, {"renamed": "7"})


if __name__ == "__main__":
    unittest.main()
